using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Prepaid plans a branded farm sells, plus farm-wide box/days settings.
/// Purchases start awaiting confirmation; the farm sets the first delivery date.
/// </summary>
public static class BrandedSubscriptionEndpoints
{
    private static readonly string[] ViewPermissions = ["crops:view", "crops:manage"];
    private static readonly string[] ManagePermissions = ["crops:manage"];
    private const int PlanLimit = 50;

    public static IEndpointRouteBuilder MapBrandedSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/branded/{orgId:guid}/subscription-plans", ListPublicAsync)
            .WithName("ListBrandedSubscriptionPlans")
            .AllowAnonymous()
            .Produces<BrandedSubscriptionCatalogDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var group = app.MapGroup("/api/v1/storefront").RequireAuthorization().RequireActiveMember();

        group.MapGet("/subscription-settings", GetSettingsAsync)
            .WithName("GetBrandedSubscriptionSettings")
            .RequirePermission(ViewPermissions);

        group.MapPut("/subscription-settings", PutSettingsAsync)
            .WithName("PutBrandedSubscriptionSettings")
            .RequirePermission(ManagePermissions);

        group.MapGet("/subscription-plans", ListFarmPlansAsync)
            .WithName("ListStorefrontSubscriptionPlans")
            .RequirePermission(ViewPermissions);

        group.MapPost("/subscription-plans", (BrandedSubscriptionPlanWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SavePlanAsync(null, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("CreateStorefrontSubscriptionPlan")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/subscription-plans/{id:guid}", (Guid id, BrandedSubscriptionPlanWrite request, ClaimsPrincipal user, NpgsqlDataSource dataSource, ITenantContext tenant, CancellationToken cancellationToken) =>
            SavePlanAsync(id, request, user, dataSource, tenant.FarmId.Value, cancellationToken))
            .WithName("UpdateStorefrontSubscriptionPlan")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/subscription-plans/{id:guid}", DeletePlanAsync)
            .WithName("DeleteStorefrontSubscriptionPlan")
            .RequirePermission(ManagePermissions);

        group.MapGet("/subscription-purchases", ListPurchasesAsync)
            .WithName("ListStorefrontSubscriptionPurchases")
            .RequirePermission(ViewPermissions);

        group.MapPost("/subscription-purchases", CreatePurchaseAsync)
            .WithName("CreateStorefrontSubscriptionPurchase")
            .RequirePermission(ManagePermissions);

        group.MapPost("/subscription-purchases/{id:guid}/confirm", ConfirmPurchaseAsync)
            .WithName("ConfirmStorefrontSubscriptionPurchase")
            .RequirePermission(ManagePermissions);

        group.MapGet("/subscription-purchases/{id:guid}/deliveries", GetPurchaseDeliveriesAsync)
            .WithName("GetStorefrontSubscriptionPurchaseDeliveries")
            .RequirePermission(ViewPermissions);

        group.MapPost("/subscription-purchases/{id:guid}/actions", ActOnPurchaseAsync)
            .WithName("ActOnStorefrontSubscriptionPurchase")
            .RequirePermission(ManagePermissions);

        return app;
    }

    private static async Task<IResult> ListPublicAsync(Guid orgId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var status = new NpgsqlCommand(
            "select branded_app_status from public.organizations where id = @org_id", connection))
        {
            status.Parameters.AddWithValue("org_id", orgId);
            if (await status.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "active")
            {
                return Results.NotFound();
            }
        }

        var settings = await ReadSettingsAsync(connection, orgId, cancellationToken).ConfigureAwait(false);
        var plans = new List<BrandedSubscriptionPlanDto>();
        await using (var command = new NpgsqlCommand("""
            select id, name, box_size_grams, delivery_count, price, is_visible, sort_order, bullets
            from public.branded_subscription_plans
            where organization_id = @org_id and is_visible
            order by sort_order, created_at
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                plans.Add(ReadPlan(reader));
            }
        }

        return Results.Ok(new BrandedSubscriptionCatalogDto(settings, plans));
    }

    private static async Task<IResult> GetSettingsAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(await ReadSettingsAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> PutSettingsAsync(
        BrandedSubscriptionSettingsWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = ValidateSettings(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        var weekdays = NormalizeWeekdays(request.DeliveryWeekdays);
        var varieties = NormalizeVarieties(request.Varieties);

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (!await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
            }

            await using var command = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_app_settings (
                    organization_id,
                    subscription_box_mode,
                    subscription_days_mode,
                    subscription_delivery_weekdays,
                    subscription_varieties)
                values (
                    @org_id,
                    @box_mode,
                    @days_mode,
                    @weekdays,
                    @varieties)
                on conflict (organization_id) do update set
                    subscription_box_mode = excluded.subscription_box_mode,
                    subscription_days_mode = excluded.subscription_days_mode,
                    subscription_delivery_weekdays = excluded.subscription_delivery_weekdays,
                    subscription_varieties = excluded.subscription_varieties,
                    updated_at = now()
                returning
                    subscription_box_mode,
                    subscription_days_mode,
                    subscription_delivery_weekdays,
                    subscription_varieties
                """);
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("box_mode", NpgsqlDbType.Text, request.BoxMode.Trim().ToLowerInvariant())
                .AddTyped("days_mode", NpgsqlDbType.Text, request.DaysMode.Trim().ToLowerInvariant())
                .AddTyped("weekdays", NpgsqlDbType.Array | NpgsqlDbType.Smallint, weekdays)
                .AddTyped("varieties", NpgsqlDbType.Array | NpgsqlDbType.Text, varieties);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(ReadSettings(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ListFarmPlansAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select id, name, box_size_grams, delivery_count, price, is_visible, sort_order, bullets
            from public.branded_subscription_plans
            where organization_id = @org_id
            order by sort_order, created_at
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var rows = new List<BrandedSubscriptionPlanDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadPlan(reader));
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> SavePlanAsync(
        Guid? id,
        BrandedSubscriptionPlanWrite request,
        ClaimsPrincipal user,
        NpgsqlDataSource dataSource,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null || name.Length > 60)
        {
            return EndpointHelpers.Invalid(nameof(request.Name), "Give the plan a name, up to 60 characters.");
        }

        if (request.BoxSizeGrams is < 1 or > 5000)
        {
            return EndpointHelpers.Invalid(nameof(request.BoxSizeGrams), "Enter a box size from 1 to 5,000 grams.");
        }

        if (request.DeliveryCount is < 1 or > 520)
        {
            return EndpointHelpers.Invalid(nameof(request.DeliveryCount), "Enter how many deliveries, from 1 to 520.");
        }

        if (request.Price is null or <= 0)
        {
            return EndpointHelpers.Invalid(nameof(request.Price), "Enter a price greater than zero.");
        }

        var bullets = NormalizeBullets(request.Bullets);
        if (bullets.Length > 4)
        {
            return EndpointHelpers.Invalid(nameof(request.Bullets), "Add up to four highlights.");
        }

        if (bullets.Any(line => line.Length > 80))
        {
            return EndpointHelpers.Invalid(nameof(request.Bullets), "Keep each highlight to 80 characters.");
        }

        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (!await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
            }

            if (id is null)
            {
                await using var next = EndpointHelpers.Sql(connection, transaction, """
                    select coalesce(max(sort_order), 0), count(*)
                    from public.branded_subscription_plans
                    where organization_id = @org_id
                    """);
                next.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var countReader = await next.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await countReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var sortOrder = Convert.ToInt16(countReader.GetValue(0));
                var count = Convert.ToInt32(countReader.GetValue(1));
                await countReader.CloseAsync().ConfigureAwait(false);

                if (count >= PlanLimit)
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Fifty plans is the limit.");
                }

                await using var insert = EndpointHelpers.Sql(connection, transaction, """
                    insert into public.branded_subscription_plans
                        (organization_id, name, box_size_grams, delivery_count, price, is_visible, sort_order, bullets)
                    values
                        (@org_id, @name, @box_size, @delivery_count, @price, @is_visible, @sort_order, @bullets)
                    returning id, name, box_size_grams, delivery_count, price, is_visible, sort_order, bullets
                    """);
                insert.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("name", NpgsqlDbType.Text, name)
                    .AddTyped("box_size", NpgsqlDbType.Integer, request.BoxSizeGrams)
                    .AddTyped("delivery_count", NpgsqlDbType.Integer, request.DeliveryCount)
                    .AddTyped("price", NpgsqlDbType.Numeric, request.Price)
                    .AddTyped("is_visible", NpgsqlDbType.Boolean, request.IsVisible)
                    .AddTyped("sort_order", NpgsqlDbType.Smallint, (short)(sortOrder + 1))
                    .AddTyped("bullets", NpgsqlDbType.Array | NpgsqlDbType.Text, bullets);
                await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                return Results.Ok(ReadPlan(reader));
            }

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.branded_subscription_plans
                set name = @name,
                    box_size_grams = @box_size,
                    delivery_count = @delivery_count,
                    price = @price,
                    is_visible = @is_visible,
                    bullets = @bullets,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                returning id, name, box_size_grams, delivery_count, price, is_visible, sort_order, bullets
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("box_size", NpgsqlDbType.Integer, request.BoxSizeGrams)
                .AddTyped("delivery_count", NpgsqlDbType.Integer, request.DeliveryCount)
                .AddTyped("price", NpgsqlDbType.Numeric, request.Price)
                .AddTyped("is_visible", NpgsqlDbType.Boolean, request.IsVisible)
                .AddTyped("bullets", NpgsqlDbType.Array | NpgsqlDbType.Text, bullets);
            await using var updated = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await updated.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            return Results.Ok(ReadPlan(updated));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> DeletePlanAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (!await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
            }

            await using var command = EndpointHelpers.Sql(connection, transaction, """
                delete from public.branded_subscription_plans
                where id = @id and organization_id = @org_id
                """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ListPurchasesAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var includeCards = await AppCheckoutEndpoints.PurchaseTableExistsAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var cardRows = includeCards
            ? """
              union all
              select
                  p.id,
                  p.customer_id,
                  c.name,
                  p.variant_id,
                  v.name,
                  p.status,
                  p.boxes_done,
                  p.boxes_total,
                  p.box_size_grams,
                  p.first_delivery_date,
                  p.next_delivery_date,
                  p.paid_amount,
                  p.created_at,
                  r.code,
                  case
                      when so.internal_notes like 'app-checkout method=online%' then 'online'
                      when so.internal_notes like 'app-checkout method=cod%' then 'cod'
                      else null
                  end,
                  case when not exists (
                      select 1 from public.sales_order_lines l
                      where l.sales_order_id = so.id and l.organization_id = so.organization_id
                        and l.line_kind = 'product' and l.product_id is not null) then so.id end
              from public.customer_subscription_purchases p
              join public.customers c
                  on c.id = p.customer_id and c.organization_id = p.organization_id
              join public.customer_subscription_variants v
                  on v.id = p.variant_id and v.organization_id = p.organization_id
              left join public.sales_orders so
                  on so.id = p.sales_order_id and so.organization_id = p.organization_id
              left join public.storefront_coupon_redemptions r
                  on r.sales_order_id = p.sales_order_id and r.organization_id = p.organization_id
              where p.organization_id = @org_id
                and p.status <> 'awaiting_payment'
              """
            : "";
        await using var command = new NpgsqlCommand($"""
            select
                id,
                customer_id,
                customer_name,
                plan_id,
                plan_name,
                status,
                boxes_done,
                boxes_total,
                box_size_grams,
                first_delivery_date,
                next_delivery_date,
                paid_amount,
                created_at,
                coupon_code,
                payment_method,
                plan_only_order_id
            from (
                select
                    p.id,
                    p.customer_id,
                    c.name as customer_name,
                    p.plan_id,
                    pl.name as plan_name,
                    p.status,
                    p.boxes_done,
                    p.boxes_total,
                    p.box_size_grams,
                    p.first_delivery_date,
                    p.next_delivery_date,
                    p.paid_amount,
                    p.created_at,
                    r.code as coupon_code,
                    case
                        when p.sales_order_id is null then 'staff'
                        when so.internal_notes like 'app-checkout method=online%' then 'online'
                        when so.internal_notes like 'app-checkout method=cod%' then 'cod'
                        else null
                    end as payment_method,
                    case when not exists (
                        select 1 from public.sales_order_lines l
                        where l.sales_order_id = so.id and l.organization_id = so.organization_id
                          and l.line_kind = 'product' and l.product_id is not null) then so.id end as plan_only_order_id
                from public.branded_subscription_purchases p
                join public.customers c
                    on c.id = p.customer_id and c.organization_id = p.organization_id
                join public.branded_subscription_plans pl
                    on pl.id = p.plan_id
                left join public.sales_orders so
                    on so.id = p.sales_order_id and so.organization_id = p.organization_id
                left join public.storefront_coupon_redemptions r
                    on r.sales_order_id = p.sales_order_id and r.organization_id = p.organization_id
                where p.organization_id = @org_id
                {cardRows}
            ) purchases
            order by
                case status
                    when 'awaiting_confirmation' then 0
                    when 'active' then 1
                    when 'paused' then 2
                    else 3
                end,
                created_at desc
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var rows = new List<BrandedSubscriptionPurchaseDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadPurchase(reader));
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> CreatePurchaseAsync(
        BrandedSubscriptionPurchaseWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.CustomerId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.CustomerId), "Pick a customer.");
        }

        if (request.PlanId == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.PlanId), "Pick a plan.");
        }

        var varieties = NormalizeVarieties(request.Varieties);
        if (varieties.Length > 40 || varieties.Any(name => name.Length > 40))
        {
            return EndpointHelpers.Invalid(nameof(request.Varieties), "Keep varieties to forty names of forty characters.");
        }

        short? weekday = null;
        if (request.DeliveryWeekday is not null)
        {
            if (request.DeliveryWeekday is < 0 or > 6)
            {
                return EndpointHelpers.Invalid(nameof(request.DeliveryWeekday), "Use a weekday from Sunday (0) to Saturday (6).");
            }

            weekday = (short)request.DeliveryWeekday.Value;
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            if (!await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
            }

            await using var planCmd = EndpointHelpers.Sql(connection, transaction, """
                select name, delivery_count, price, box_size_grams
                from public.branded_subscription_plans
                where id = @plan_id and organization_id = @org_id
                """);
            planCmd.Parameters
                .AddTyped("plan_id", NpgsqlDbType.Uuid, request.PlanId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var planReader = await planCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await planReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            var planName = planReader.GetString(0);
            var boxesTotal = planReader.GetInt32(1);
            var paidAmount = planReader.GetDecimal(2);
            var boxSizeGrams = planReader.GetInt32(3);
            await planReader.CloseAsync().ConfigureAwait(false);

            await using var customerCmd = EndpointHelpers.Sql(connection, transaction, """
                select name from public.customers
                where id = @customer_id and organization_id = @org_id and is_active
                """);
            customerCmd.Parameters
                .AddTyped("customer_id", NpgsqlDbType.Uuid, request.CustomerId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            var customerName = await customerCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            if (customerName is null)
            {
                return EndpointHelpers.NotFound("Customer not found.");
            }

            await using var boxCmd = EndpointHelpers.Sql(connection, transaction, """
                select subscription_box_mode
                from public.branded_app_settings
                where organization_id = @org_id
                """);
            boxCmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            var boxMode = await boxCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
                ?? "farm_mix";

            var (daysMode, deliveryWeekdays) = await LoadSubscriptionDeliveryDaysAsync(
                connection, transaction, orgId, cancellationToken).ConfigureAwait(false);

            if (deliveryWeekdays.Length == 0)
            {
                return EndpointHelpers.Invalid(
                    "deliveryWeekdays",
                    "Set delivery days on Online store → Subscriptions before recording a purchase.");
            }

            if (daysMode == "customer_picks")
            {
                if (weekday is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.DeliveryWeekday), "Pick a delivery weekday.");
                }

                if (!deliveryWeekdays.Contains(weekday.Value))
                {
                    return EndpointHelpers.Invalid(nameof(request.DeliveryWeekday), "That weekday is not one you deliver.");
                }
            }
            else
            {
                weekday = null;
            }

            if (boxMode == "customer_varieties" && varieties.Length == 0)
            {
                return EndpointHelpers.Invalid(nameof(request.Varieties), "Name at least one variety for this purchase.");
            }

            if (boxMode != "customer_varieties")
            {
                varieties = [];
            }

            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_subscription_purchases (
                    organization_id,
                    plan_id,
                    customer_id,
                    status,
                    boxes_total,
                    boxes_done,
                    box_size_grams,
                    delivery_weekday,
                    varieties,
                    paid_amount)
                values (
                    @org_id,
                    @plan_id,
                    @customer_id,
                    'awaiting_confirmation',
                    @boxes_total,
                    0,
                    @box_size,
                    @weekday,
                    @varieties,
                    @paid_amount)
                returning
                    id,
                    customer_id,
                    plan_id,
                    status,
                    boxes_done,
                    boxes_total,
                    box_size_grams,
                    first_delivery_date,
                    next_delivery_date,
                    paid_amount,
                    created_at
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("plan_id", NpgsqlDbType.Uuid, request.PlanId)
                .AddTyped("customer_id", NpgsqlDbType.Uuid, request.CustomerId)
                .AddTyped("boxes_total", NpgsqlDbType.Integer, boxesTotal)
                .AddTyped("box_size", NpgsqlDbType.Integer, boxSizeGrams)
                .AddTyped("weekday", NpgsqlDbType.Smallint, weekday)
                .AddTyped("varieties", NpgsqlDbType.Array | NpgsqlDbType.Text, varieties)
                .AddTyped("paid_amount", NpgsqlDbType.Numeric, paidAmount);

            await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(new BrandedSubscriptionPurchaseDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                customerName,
                reader.GetGuid(2),
                planName,
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateOnly>(8),
                reader.GetDecimal(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                null,
                "staff"));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ConfirmPurchaseAsync(
        Guid id,
        BrandedSubscriptionConfirmWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.FirstDeliveryDate == default)
        {
            return EndpointHelpers.Invalid(nameof(request.FirstDeliveryDate), "Pick the first delivery date.");
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            if (await AppCheckoutEndpoints.PurchaseTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false)
                && await ConfirmCardPurchaseAsync(connection, transaction, orgId, id, request, callerId, cancellationToken).ConfigureAwait(false) is { } card)
            {
                return card;
            }

            if (!await BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.Invalid("brandedAppStatus", "The branded app add-on is not active.");
            }

            await using var load = EndpointHelpers.Sql(connection, transaction, """
                select
                    p.status,
                    p.delivery_weekday,
                    p.plan_id,
                    c.name,
                    pl.name,
                    p.customer_id,
                    p.boxes_done,
                    p.boxes_total,
                    p.box_size_grams,
                    p.paid_amount,
                    p.created_at,
                    p.sales_order_id
                from public.branded_subscription_purchases p
                join public.customers c
                    on c.id = p.customer_id and c.organization_id = p.organization_id
                join public.branded_subscription_plans pl
                    on pl.id = p.plan_id
                where p.id = @id and p.organization_id = @org_id
                for update of p
                """);
            load.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var loaded = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await loaded.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Purchase not found.");
            }

            var status = loaded.GetString(0);
            short? purchaseWeekday = loaded.IsDBNull(1) ? null : loaded.GetFieldValue<short>(1);
            var confirmedPlanId = loaded.GetGuid(2);
            var customerName = loaded.GetString(3);
            var planName = loaded.GetString(4);
            var customerId = loaded.GetGuid(5);
            var boxesDone = loaded.GetInt32(6);
            var boxesTotal = loaded.GetInt32(7);
            var boxSizeGrams = loaded.GetInt32(8);
            var paidAmount = loaded.GetDecimal(9);
            var createdAt = loaded.GetFieldValue<DateTimeOffset>(10);
            Guid? salesOrderId = loaded.IsDBNull(11) ? null : loaded.GetGuid(11);
            await loaded.CloseAsync().ConfigureAwait(false);

            if (status != "awaiting_confirmation")
            {
                return EndpointHelpers.Invalid("status", "This purchase is already confirmed.");
            }

            var (daysMode, deliveryWeekdays) = await LoadSubscriptionDeliveryDaysAsync(
                connection, transaction, orgId, cancellationToken).ConfigureAwait(false);

            if (deliveryWeekdays.Length == 0)
            {
                return EndpointHelpers.Invalid(
                    "deliveryWeekdays",
                    "Set delivery days on Online store → Subscriptions before confirming.");
            }

            var firstDate = request.FirstDeliveryDate;
            var weekdayOfDate = (short)((int)firstDate.DayOfWeek);
            if (daysMode == "customer_picks")
            {
                if (purchaseWeekday is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.FirstDeliveryDate), "This purchase has no delivery weekday.");
                }

                if (weekdayOfDate != purchaseWeekday.Value)
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.FirstDeliveryDate),
                        "Pick a date that falls on the customer's delivery weekday.");
                }
            }
            else if (!deliveryWeekdays.Contains(weekdayOfDate))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.FirstDeliveryDate),
                    "Pick a date on one of your delivery weekdays.");
            }

            var (leadTimeMode, leadTimeFixedDays) = await LoadLeadTimeSettingsAsync(
                connection, transaction, orgId, cancellationToken).ConfigureAwait(false);
            if (IsFixedLeadTooEarly(
                    firstDate,
                    createdAt,
                    leadTimeMode,
                    leadTimeFixedDays,
                    daysMode,
                    purchaseWeekday,
                    deliveryWeekdays,
                    out var earliestStaff))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.FirstDeliveryDate),
                    $"First delivery cannot be before {earliestStaff:dd MMM yyyy}.");
            }

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.branded_subscription_purchases
                set status = 'active',
                    first_delivery_date = @first_date,
                    next_delivery_date = @first_date,
                    confirmed_at = now(),
                    confirmed_by_user_id = @caller_id,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                returning id
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("first_date", NpgsqlDbType.Date, firstDate)
                .AddTyped("caller_id", NpgsqlDbType.Uuid, callerId);
            if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Purchase not found.");
            }

            if (salesOrderId is { } orderId)
            {
                await AppCheckoutEndpoints.SetPrepaidOrderDeliveryDateAsync(
                    connection, transaction, orgId, orderId, firstDate, cancellationToken).ConfigureAwait(false);
            }

            var (couponCode, paymentMethod) = await LoadPurchaseCheckoutExtrasAsync(
                connection, transaction, orgId, salesOrderId, cancellationToken).ConfigureAwait(false);

            return Results.Ok(new BrandedSubscriptionPurchaseDto(
                id,
                customerId,
                customerName,
                confirmedPlanId,
                planName,
                "active",
                boxesDone,
                boxesTotal,
                boxSizeGrams,
                firstDate,
                firstDate,
                paidAmount,
                createdAt,
                couponCode,
                paymentMethod));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, string[]> ValidateSettings(BrandedSubscriptionSettingsWrite request)
    {
        var errors = new Dictionary<string, string[]>();
        var boxMode = EndpointHelpers.TrimOrNull(request.BoxMode)?.ToLowerInvariant();
        if (boxMode is not ("farm_mix" or "customer_varieties"))
        {
            errors["boxMode"] = ["Choose farm mix or customer varieties."];
        }

        var daysMode = EndpointHelpers.TrimOrNull(request.DaysMode)?.ToLowerInvariant();
        if (daysMode is not ("farm_fixed" or "customer_picks"))
        {
            errors["daysMode"] = ["Choose farm-fixed days or customer picks a day."];
        }

        var weekdays = NormalizeWeekdays(request.DeliveryWeekdays);
        if (weekdays.Any(day => day is < 0 or > 6))
        {
            errors["deliveryWeekdays"] = ["Use weekdays from Sunday (0) to Saturday (6)."];
        }
        else if (weekdays.Length > 7)
        {
            errors["deliveryWeekdays"] = ["Seven delivery days is the limit."];
        }

        var varieties = NormalizeVarieties(request.Varieties);
        if (varieties.Length > 40)
        {
            errors["varieties"] = ["Forty varieties is the limit."];
        }
        else if (varieties.Any(name => name.Length > 40))
        {
            errors["varieties"] = ["Keep each variety name to 40 characters."];
        }
        else if (boxMode == "customer_varieties" && varieties.Length == 0)
        {
            errors["varieties"] = ["List the varieties a customer can name."];
        }

        if (daysMode is "farm_fixed" or "customer_picks" && weekdays.Length == 0)
        {
            errors["deliveryWeekdays"] = ["Pick at least one delivery day."];
        }

        return errors;
    }

    private static short[] NormalizeWeekdays(int[]? weekdays) =>
        (weekdays ?? [])
            .Select(day => (short)day)
            .Distinct()
            .OrderBy(day => day)
            .ToArray();

    private static string[] NormalizeVarieties(string[]? varieties) =>
        (varieties ?? [])
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToArray();

    private static string[] NormalizeBullets(string[]? bullets) =>
        (bullets ?? [])
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();

    private static async Task<BrandedSubscriptionSettingsDto> ReadSettingsAsync(
        NpgsqlConnection connection,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select subscription_box_mode, subscription_days_mode, subscription_delivery_weekdays,
                   subscription_varieties
            from public.branded_app_settings
            where organization_id = @org_id
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return EmptySettings();
        }

        return ReadSettings(reader);
    }

    private static BrandedSubscriptionSettingsDto EmptySettings() => new(
        "farm_mix",
        "farm_fixed",
        Array.Empty<int>(),
        Array.Empty<string>());

    private static BrandedSubscriptionSettingsDto ReadSettings(NpgsqlDataReader reader)
    {
        var weekdays = reader.IsDBNull(2)
            ? Array.Empty<int>()
            : reader.GetFieldValue<short[]>(2).Select(day => (int)day).ToArray();
        var varieties = reader.IsDBNull(3)
            ? Array.Empty<string>()
            : reader.GetFieldValue<string[]>(3);
        return new BrandedSubscriptionSettingsDto(
            reader.GetString(0),
            reader.GetString(1),
            weekdays,
            varieties);
    }

    private static BrandedSubscriptionPlanDto ReadPlan(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetInt32(2),
        reader.GetInt32(3),
        reader.GetDecimal(4),
        reader.GetBoolean(5),
        reader.GetInt16(6),
        reader.IsDBNull(7) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(7));

    private static BrandedSubscriptionPurchaseDto ReadPurchase(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetString(2),
        reader.GetGuid(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt32(6),
        reader.GetInt32(7),
        reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetFieldValue<DateOnly>(9),
        reader.IsDBNull(10) ? null : reader.GetFieldValue<DateOnly>(10),
        reader.GetDecimal(11),
        reader.GetFieldValue<DateTimeOffset>(12),
        reader.IsDBNull(13) ? null : reader.GetString(13),
        reader.IsDBNull(14) ? null : reader.GetString(14),
        reader.IsDBNull(15) ? null : reader.GetGuid(15));

    /// <summary>
    /// Coupon code and checkout payment mode for a purchase's sales order.
    /// Staff-recorded purchases (no order) are payment method "staff".
    /// </summary>
    private static async Task<(string? CouponCode, string? PaymentMethod)> LoadPurchaseCheckoutExtrasAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid? salesOrderId,
        CancellationToken cancellationToken)
    {
        if (salesOrderId is null)
        {
            return (null, "staff");
        }

        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select
                so.internal_notes,
                r.code
            from public.sales_orders so
            left join public.storefront_coupon_redemptions r
                on r.sales_order_id = so.id and r.organization_id = so.organization_id
            where so.id = @order_id and so.organization_id = @org_id
            """);
        command.Parameters
            .AddTyped("order_id", NpgsqlDbType.Uuid, salesOrderId.Value)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (null, null);
        }

        var notes = reader.IsDBNull(0) ? null : reader.GetString(0);
        var coupon = reader.IsDBNull(1) ? null : reader.GetString(1);
        string? method = notes switch
        {
            { } n when n.StartsWith("app-checkout method=online", StringComparison.Ordinal) => "online",
            { } n when n.StartsWith("app-checkout method=cod", StringComparison.Ordinal) => "cod",
            _ => null,
        };
        return (coupon, method);
    }

    /// <summary>
    /// Confirms a prepaid card bought in Shiso or a branded app. Returns null when this id
    /// is not one of those purchases, so the staff purchase path can run.
    /// </summary>
    private static async Task<IResult?> ConfirmCardPurchaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid id,
        BrandedSubscriptionConfirmWrite request,
        Guid? callerId,
        CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, """
            select
                p.status,
                p.delivery_weekday,
                p.variant_id,
                c.name,
                v.name,
                p.customer_id,
                p.boxes_done,
                p.boxes_total,
                p.box_size_grams,
                p.paid_amount,
                p.created_at,
                p.sales_order_id
            from public.customer_subscription_purchases p
            join public.customers c
                on c.id = p.customer_id and c.organization_id = p.organization_id
            join public.customer_subscription_variants v
                on v.id = p.variant_id and v.organization_id = p.organization_id
            where p.id = @id and p.organization_id = @org_id
            for update of p
            """);
        load.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var loaded = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await loaded.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var status = loaded.GetString(0);
        short? purchaseWeekday = loaded.IsDBNull(1) ? null : loaded.GetFieldValue<short>(1);
        var variantId = loaded.GetGuid(2);
        var customerName = loaded.GetString(3);
        var cardName = loaded.GetString(4);
        var customerId = loaded.GetGuid(5);
        var boxesDone = loaded.GetInt32(6);
        var boxesTotal = loaded.GetInt32(7);
        var boxSizeGrams = loaded.GetInt32(8);
        var paidAmount = loaded.GetDecimal(9);
        var createdAt = loaded.GetFieldValue<DateTimeOffset>(10);
        var salesOrderId = loaded.GetGuid(11);
        await loaded.CloseAsync().ConfigureAwait(false);

        if (status == "awaiting_payment")
        {
            return EndpointHelpers.Invalid("status", "This purchase is not paid yet.");
        }

        if (status != "awaiting_confirmation")
        {
            return EndpointHelpers.Invalid("status", "This purchase is already confirmed.");
        }

        var (daysMode, deliveryWeekdays) = await LoadSubscriptionDeliveryDaysAsync(
            connection, transaction, orgId, cancellationToken).ConfigureAwait(false);
        var (leadTimeMode, leadTimeFixedDays) = await LoadLeadTimeSettingsAsync(
            connection, transaction, orgId, cancellationToken).ConfigureAwait(false);

        if (deliveryWeekdays.Length == 0)
        {
            return EndpointHelpers.Invalid(
                "deliveryWeekdays",
                "Set delivery days on Online store → Subscriptions before confirming.");
        }

        var firstDate = request.FirstDeliveryDate;
        var weekdayOfDate = (short)(int)firstDate.DayOfWeek;
        if (daysMode == "customer_picks")
        {
            if (purchaseWeekday is null)
            {
                return EndpointHelpers.Invalid(nameof(request.FirstDeliveryDate), "This purchase has no delivery weekday.");
            }

            if (weekdayOfDate != purchaseWeekday.Value)
            {
                return EndpointHelpers.Invalid(
                    nameof(request.FirstDeliveryDate),
                    "Pick a date that falls on the customer's delivery weekday.");
            }
        }
        else if (!deliveryWeekdays.Contains(weekdayOfDate))
        {
            return EndpointHelpers.Invalid(
                nameof(request.FirstDeliveryDate),
                "Pick a date on one of your delivery weekdays.");
        }

        if (IsFixedLeadTooEarly(
                firstDate,
                createdAt,
                leadTimeMode,
                leadTimeFixedDays,
                daysMode,
                purchaseWeekday,
                deliveryWeekdays,
                out var earliestCard))
        {
            return EndpointHelpers.Invalid(
                nameof(request.FirstDeliveryDate),
                $"First delivery cannot be before {earliestCard:dd MMM yyyy}.");
        }

        await using var update = EndpointHelpers.Sql(connection, transaction, """
            update public.customer_subscription_purchases
            set status = 'active',
                first_delivery_date = @first_date,
                next_delivery_date = @first_date,
                confirmed_at = now(),
                confirmed_by_user_id = @caller_id,
                updated_at = now()
            where id = @id and organization_id = @org_id
            """);
        update.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("first_date", NpgsqlDbType.Date, firstDate)
            .AddTyped("caller_id", NpgsqlDbType.Uuid, callerId);
        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
        {
            return EndpointHelpers.NotFound("Purchase not found.");
        }

        await AppCheckoutEndpoints.SetPrepaidOrderDeliveryDateAsync(
            connection, transaction, orgId, salesOrderId, firstDate, cancellationToken).ConfigureAwait(false);

        var (couponCode, paymentMethod) = await LoadPurchaseCheckoutExtrasAsync(
            connection, transaction, orgId, salesOrderId, cancellationToken).ConfigureAwait(false);

        return Results.Ok(new BrandedSubscriptionPurchaseDto(
            id,
            customerId,
            customerName,
            variantId,
            cardName,
            "active",
            boxesDone,
            boxesTotal,
            boxSizeGrams,
            firstDate,
            firstDate,
            paidAmount,
            createdAt,
            couponCode,
            paymentMethod));
    }

    private static async Task<bool> BrandedAppActiveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction,
            "select branded_app_status from public.organizations where id = @org_id");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "active";
    }

    /// <summary>
    /// Delivery days from Online store → Subscriptions defaults, with legacy branded_app_settings as fallback.
    /// </summary>
    private static async Task<(string DaysMode, short[] Weekdays)> LoadSubscriptionDeliveryDaysAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var customerCmd = EndpointHelpers.Sql(connection, transaction, """
            select delivery_days_mode, delivery_weekdays
            from public.customer_subscription_settings
            where organization_id = @org_id
            """);
        customerCmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var customerReader = await customerCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await customerReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var mode = customerReader.IsDBNull(0) ? "farm_assigns" : customerReader.GetString(0);
            var weekdays = customerReader.IsDBNull(1)
                ? Array.Empty<short>()
                : customerReader.GetFieldValue<short[]>(1);
            if (weekdays.Length > 0)
            {
                await customerReader.CloseAsync().ConfigureAwait(false);
                return (mode, weekdays);
            }
        }

        await customerReader.CloseAsync().ConfigureAwait(false);

        await using var brandedCmd = EndpointHelpers.Sql(connection, transaction, """
            select subscription_days_mode, subscription_delivery_weekdays
            from public.branded_app_settings
            where organization_id = @org_id
            """);
        brandedCmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var brandedReader = await brandedCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await brandedReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var mode = brandedReader.IsDBNull(0) ? "farm_fixed" : brandedReader.GetString(0);
            var weekdays = brandedReader.IsDBNull(1)
                ? Array.Empty<short>()
                : brandedReader.GetFieldValue<short[]>(1);
            return (mode, weekdays);
        }

        return ("farm_assigns", Array.Empty<short>());
    }

    private static async Task<(string LeadTimeMode, int? LeadTimeFixedDays)> LoadLeadTimeSettingsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select lead_time_mode, lead_time_fixed_days
            from public.customer_subscription_settings
            where organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ("grow_plus_buffer", null);
        }

        var mode = reader.IsDBNull(0) ? "grow_plus_buffer" : reader.GetString(0);
        int? fixedDays = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        return (mode, fixedDays);
    }

    /// <summary>
    /// When lead time is fixed days, rejects a first delivery before the earliest allowed date.
    /// </summary>
    private static bool IsFixedLeadTooEarly(
        DateOnly firstDate,
        DateTimeOffset createdAt,
        string leadTimeMode,
        int? leadTimeFixedDays,
        string daysMode,
        short? purchaseWeekday,
        short[] deliveryWeekdays,
        out DateOnly earliest)
    {
        earliest = default;
        if (!string.Equals(leadTimeMode, "fixed_days", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var leadDays = leadTimeFixedDays ?? 0;
        short[] weekdaysForLead =
            daysMode == "customer_picks" && purchaseWeekday is not null
                ? [purchaseWeekday.Value]
                : deliveryWeekdays;

        if (weekdaysForLead.Length == 0)
        {
            return false;
        }

        var orderDate = DateOnly.FromDateTime(createdAt.UtcDateTime);
        earliest = CustomerSubscriptionLeadTime.ResolveFirstDeliveryDate(orderDate, leadDays, weekdaysForLead);
        return firstDate < earliest;
    }

    private static async Task<IResult> GetPurchaseDeliveriesAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var schedule = await LoadPurchaseScheduleAsync(connection, null, tenant.FarmId.Value, id, cancellationToken).ConfigureAwait(false);
        return schedule is null ? EndpointHelpers.NotFound("Purchase not found.") : Results.Ok(schedule);
    }

    private static async Task<IResult> ActOnPurchaseAsync(
        Guid id,
        BrandedSubscriptionActionRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var action = request.Action?.Trim().ToLowerInvariant();
        if (action is not ("pause" or "resume" or "skip" or "unskip" or "cancel"))
        {
            return EndpointHelpers.Invalid(nameof(request.Action), "Action must be pause, resume, skip, unskip, or cancel.");
        }

        var orgId = tenant.FarmId.Value;
        var callerId = OrganizationAuthorization.CallerId(user);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (connection, transaction) =>
        {
            var includeCards = await AppCheckoutEndpoints.PurchaseTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            var (source, status, nextDeliveryDate, skippedDates) = await LockPurchaseForActionAsync(
                connection, transaction, orgId, id, includeCards, cancellationToken).ConfigureAwait(false);
            if (source is null)
            {
                return EndpointHelpers.NotFound("Purchase not found.");
            }

            var tableName = source == "card" ? "customer_subscription_purchases" : "branded_subscription_purchases";

            if (action == "pause")
            {
                if (!string.Equals(status, "active", StringComparison.Ordinal))
                {
                    return Results.Problem("Only active subscriptions can be paused.", statusCode: StatusCodes.Status409Conflict);
                }

                await using var pauseCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{tableName}
                    set status = 'paused', paused_after = null, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                pauseCmd.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await pauseCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (action == "resume")
            {
                if (!string.Equals(status, "paused", StringComparison.Ordinal))
                {
                    return Results.Problem("Only paused subscriptions can be resumed.", statusCode: StatusCodes.Status409Conflict);
                }

                var today = await LoadFarmTodayAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false);
                var recorded = await LoadRecordedDeliveryDatesAsync(connection, transaction, orgId, source, id, cancellationToken).ConfigureAwait(false);
                var next = nextDeliveryDate;
                if (next is { } nextDay && nextDay < today)
                {
                    var weekday = (int)nextDay.DayOfWeek;
                    var offset = (weekday - (int)today.DayOfWeek + 7) % 7;
                    next = today.AddDays(offset);
                    while (recorded.Contains(next.Value) || skippedDates.Contains(next.Value))
                    {
                        next = next.Value.AddDays(7);
                    }
                }

                await using var resumeCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{tableName}
                    set status = 'active', next_delivery_date = @next, paused_after = null, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                resumeCmd.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("next", NpgsqlDbType.Date, next);
                await resumeCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (action == "cancel")
            {
                if (status is not ("awaiting_confirmation" or "active" or "paused"))
                {
                    return Results.Problem("Only subscriptions that are not finished can be cancelled.", statusCode: StatusCodes.Status409Conflict);
                }

                // The sync trigger hides every undelivered box once the plan leaves "active".
                // Delivered boxes keep their rows. No refund is issued here.
                await using var cancelCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{tableName}
                    set status = 'cancelled', paused_after = null, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                cancelCmd.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await cancelCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (action == "unskip")
            {
                if (!string.Equals(status, "active", StringComparison.Ordinal))
                {
                    return Results.Problem("Only active subscriptions can restore a delivery.", statusCode: StatusCodes.Status409Conflict);
                }

                // Staff are not bound by the app's deadline, only by today.
                var today = await LoadFarmTodayAsync(connection, transaction, orgId, cancellationToken).ConfigureAwait(false);
                if (request.DeliveryDate is not { } restored || !skippedDates.Contains(restored) || restored < today)
                {
                    return Results.Problem("This delivery cannot be restored.", statusCode: StatusCodes.Status409Conflict);
                }

                await using var unskipCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{tableName}
                    set skipped_dates = @skipped, next_delivery_date = @next, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                unskipCmd.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("skipped", NpgsqlDbType.Array | NpgsqlDbType.Date, skippedDates.Where(d => d != restored).ToArray())
                    .AddTyped("next", NpgsqlDbType.Date, nextDeliveryDate is { } currentNext && currentNext < restored ? currentNext : restored);
                await unskipCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (!string.Equals(status, "active", StringComparison.Ordinal))
                {
                    return Results.Problem("Only active subscriptions can skip a delivery.", statusCode: StatusCodes.Status409Conflict);
                }

                var targetDate = request.DeliveryDate ?? nextDeliveryDate;
                if (targetDate is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.DeliveryDate), "Pick a delivery date to skip.");
                }

                await using var checkOrder = EndpointHelpers.Sql(connection, transaction, """
                    select 1
                    from public.sales_orders
                    where organization_id = @org_id
                      and subscription_delivery_source = @source
                      and subscription_delivery_purchase_id = @id
                      and target_delivery_date = @target_date
                      and not subscription_delivery_hidden
                      and status::text not in ('delivered', 'out_for_delivery', 'cancelled')
                    limit 1
                    """);
                checkOrder.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("source", NpgsqlDbType.Text, source)
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("target_date", NpgsqlDbType.Date, targetDate.Value);
                if (await checkOrder.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
                {
                    return Results.Problem("This delivery cannot be skipped.", statusCode: StatusCodes.Status409Conflict);
                }

                var recorded = await LoadRecordedDeliveryDatesAsync(connection, transaction, orgId, source, id, cancellationToken).ConfigureAwait(false);
                var updatedSkipped = skippedDates.Append(targetDate.Value).Distinct().Order().ToArray();
                var next = nextDeliveryDate;
                if (next is { } currentNext && currentNext == targetDate.Value)
                {
                    next = currentNext.AddDays(7);
                    while (updatedSkipped.Contains(next.Value) || recorded.Contains(next.Value))
                    {
                        next = next.Value.AddDays(7);
                    }
                }

                await using var skipCmd = EndpointHelpers.Sql(connection, transaction, $"""
                    update public.{tableName}
                    set skipped_dates = @skipped, next_delivery_date = @next, updated_at = now()
                    where id = @id and organization_id = @org_id
                    """);
                skipCmd.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("skipped", NpgsqlDbType.Array | NpgsqlDbType.Date, updatedSkipped)
                    .AddTyped("next", NpgsqlDbType.Date, next);
                await skipCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var schedule = await LoadPurchaseScheduleAsync(connection, transaction, orgId, id, cancellationToken).ConfigureAwait(false);
            return schedule is null ? EndpointHelpers.NotFound("Purchase not found.") : Results.Ok(schedule);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(string? Source, string Status, DateOnly? NextDeliveryDate, DateOnly[] SkippedDates)> LockPurchaseForActionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid id,
        bool includeCards,
        CancellationToken cancellationToken)
    {
        await using var brandedCmd = EndpointHelpers.Sql(connection, transaction, """
            select status, next_delivery_date, coalesce(skipped_dates, '{}'::date[])
            from public.branded_subscription_purchases
            where id = @id and organization_id = @org_id
            for update
            """);
        brandedCmd.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using (var reader = await brandedCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return (
                    "branded",
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetFieldValue<DateOnly>(1),
                    reader.GetFieldValue<DateOnly[]>(2));
            }
        }

        if (!includeCards)
        {
            return (null, string.Empty, null, []);
        }

        await using var cardCmd = EndpointHelpers.Sql(connection, transaction, """
            select status, next_delivery_date, coalesce(skipped_dates, '{}'::date[])
            from public.customer_subscription_purchases
            where id = @id and organization_id = @org_id
            for update
            """);
        cardCmd.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var cardReader = await cardCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await cardReader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (
                "card",
                cardReader.GetString(0),
                cardReader.IsDBNull(1) ? null : cardReader.GetFieldValue<DateOnly>(1),
                cardReader.GetFieldValue<DateOnly[]>(2));
        }

        return (null, string.Empty, null, []);
    }

    private static async Task<DateOnly> LoadFarmTodayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction,
            "select timezone from public.organizations where id = @org_id");
        cmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var zone = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return FarmCalendar.Today(zone);
    }

    private static async Task<HashSet<DateOnly>> LoadRecordedDeliveryDatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        string source,
        Guid purchaseId,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, """
            select target_delivery_date
            from public.sales_orders
            where organization_id = @org_id
              and subscription_delivery_source = @source
              and subscription_delivery_purchase_id = @id
              and status = 'delivered'
            """);
        cmd.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("source", NpgsqlDbType.Text, source)
            .AddTyped("id", NpgsqlDbType.Uuid, purchaseId);
        var dates = new HashSet<DateOnly>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            dates.Add(reader.GetFieldValue<DateOnly>(0));
        }

        return dates;
    }

    private static async Task<BrandedSubscriptionScheduleDto?> LoadPurchaseScheduleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid orgId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var includeCards = await AppCheckoutEndpoints.PurchaseTableExistsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        string? source = null;
        string status = string.Empty;
        int boxesDone = 0;
        int boxesTotal = 0;
        DateOnly? nextDeliveryDate = null;
        DateOnly[] skippedDates = [];
        DateOnly? pausedAfter = null;

        await using (var brandedCmd = new NpgsqlCommand("""
            select status, boxes_done, boxes_total, next_delivery_date, coalesce(skipped_dates, '{}'::date[]), paused_after
            from public.branded_subscription_purchases
            where id = @id and organization_id = @org_id
            """, connection, transaction))
        {
            brandedCmd.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await brandedCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                source = "branded";
                status = reader.GetString(0);
                boxesDone = reader.GetInt32(1);
                boxesTotal = reader.GetInt32(2);
                nextDeliveryDate = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3);
                skippedDates = reader.GetFieldValue<DateOnly[]>(4);
                pausedAfter = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5);
            }
        }

        if (source is null && includeCards)
        {
            await using var cardCmd = new NpgsqlCommand("""
                select status, boxes_done, boxes_total, next_delivery_date, coalesce(skipped_dates, '{}'::date[]), paused_after
                from public.customer_subscription_purchases
                where id = @id and organization_id = @org_id
                """, connection, transaction);
            cardCmd.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await cardCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                source = "card";
                status = reader.GetString(0);
                boxesDone = reader.GetInt32(1);
                boxesTotal = reader.GetInt32(2);
                nextDeliveryDate = reader.IsDBNull(3) ? null : reader.GetFieldValue<DateOnly>(3);
                skippedDates = reader.GetFieldValue<DateOnly[]>(4);
                pausedAfter = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5);
            }
        }

        if (source is null)
        {
            return null;
        }

        var deliveries = new List<BrandedSubscriptionDeliveryDto>();
        var deliveredDates = new HashSet<DateOnly>();
        await using (var ordersCmd = new NpgsqlCommand("""
            select id, subscription_delivery_number, target_delivery_date, status::text, subscription_delivery_hidden
            from public.sales_orders
            where organization_id = @org_id
              and subscription_delivery_source = @source
              and subscription_delivery_purchase_id = @id
            order by target_delivery_date, subscription_delivery_number
            """, connection, transaction))
        {
            ordersCmd.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("source", NpgsqlDbType.Text, source)
                .AddTyped("id", NpgsqlDbType.Uuid, id);
            await using var reader = await ordersCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var orderId = reader.GetGuid(0);
                var deliveryNumber = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1);
                var date = reader.GetFieldValue<DateOnly>(2);
                var orderStatus = reader.GetString(3);
                var hidden = reader.GetBoolean(4);
                var effectiveStatus = orderStatus == "delivered"
                    ? "delivered"
                    : hidden
                        ? "paused"
                        : "scheduled";
                if (orderStatus == "delivered")
                {
                    deliveredDates.Add(date);
                }

                deliveries.Add(new BrandedSubscriptionDeliveryDto(
                    orderId,
                    deliveryNumber,
                    date,
                    effectiveStatus,
                    orderStatus,
                    hidden));
            }
        }

        foreach (var skipped in skippedDates)
        {
            if (!deliveredDates.Contains(skipped))
            {
                deliveries.Add(new BrandedSubscriptionDeliveryDto(null, null, skipped, "skipped", null, false));
            }
        }

        deliveries.Sort((a, b) =>
        {
            var byDate = a.Date.CompareTo(b.Date);
            if (byDate != 0)
            {
                return byDate;
            }

            return (a.DeliveryNumber ?? int.MaxValue).CompareTo(b.DeliveryNumber ?? int.MaxValue);
        });

        return new BrandedSubscriptionScheduleDto(
            id,
            status,
            boxesDone,
            boxesTotal,
            nextDeliveryDate,
            skippedDates,
            deliveries,
            status == "paused" && pausedAfter is { } locked && nextDeliveryDate is { } due && due <= locked
                ? pausedAfter
                : null);
    }
}

public sealed record BrandedSubscriptionCatalogDto(
    BrandedSubscriptionSettingsDto Settings,
    IReadOnlyList<BrandedSubscriptionPlanDto> Plans);

public sealed record BrandedSubscriptionSettingsDto(
    string BoxMode,
    string DaysMode,
    IReadOnlyList<int> DeliveryWeekdays,
    IReadOnlyList<string> Varieties);

public sealed record BrandedSubscriptionSettingsWrite(
    string BoxMode,
    string DaysMode,
    int[]? DeliveryWeekdays,
    string[]? Varieties);

public sealed record BrandedSubscriptionPlanDto(
    Guid Id,
    string Name,
    int BoxSizeGrams,
    int DeliveryCount,
    decimal Price,
    bool IsVisible,
    int SortOrder,
    IReadOnlyList<string> Bullets);

public sealed record BrandedSubscriptionPlanWrite(
    string Name,
    int BoxSizeGrams,
    int DeliveryCount,
    decimal? Price,
    bool IsVisible,
    string[]? Bullets);

/// <param name="PlanOnlyOrderId">
/// The checkout order when it only paid for the plan, so it is not a delivery itself. Null when it also
/// sold products or there is none. Filled in by the purchase list only.
/// </param>
public sealed record BrandedSubscriptionPurchaseDto(
    Guid Id,
    Guid CustomerId,
    string CustomerName,
    Guid PlanId,
    string PlanName,
    string Status,
    int BoxesDone,
    int BoxesTotal,
    int BoxSizeGrams,
    DateOnly? FirstDeliveryDate,
    DateOnly? NextDeliveryDate,
    decimal PaidAmount,
    DateTimeOffset CreatedAt,
    string? CouponCode,
    string? PaymentMethod,
    Guid? PlanOnlyOrderId = null);

public sealed record BrandedSubscriptionPurchaseWrite(
    Guid CustomerId,
    Guid PlanId,
    int? DeliveryWeekday,
    string[]? Varieties);

public sealed record BrandedSubscriptionConfirmWrite(DateOnly FirstDeliveryDate);

public sealed record BrandedSubscriptionActionRequest(string Action, DateOnly? DeliveryDate);

public sealed record BrandedSubscriptionDeliveryDto(
    Guid? Id,
    int? DeliveryNumber,
    DateOnly Date,
    string Status,
    string? OrderStatus,
    bool Hidden);

public sealed record BrandedSubscriptionScheduleDto(
    Guid PurchaseId,
    string Status,
    int BoxesDone,
    int BoxesTotal,
    DateOnly? NextDeliveryDate,
    IReadOnlyList<DateOnly> SkippedDates,
    IReadOnlyList<BrandedSubscriptionDeliveryDto> Deliveries,
    DateOnly? PausedAfter);
