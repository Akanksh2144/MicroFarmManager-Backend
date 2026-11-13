using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Shared prepaid catalog: plans, sizes, terms, and priced cards.
/// Public catalog is not gated on branded_app_status so Shiso can browse it.
/// </summary>
public static class CustomerSubscriptionCatalogEndpoints
{
    private static readonly string[] ViewPermissions = ["customers:view", "customers:manage", "orders:view", "orders:manage", "crops:view", "crops:manage"];
    private static readonly string[] ManagePermissions = ["customers:manage", "orders:manage", "crops:manage"];
    private static readonly string[] GroupByValues = ["size", "term", "zone"];
    private const int PlanLimit = 50;
    private const int SizeLimit = 12;

    public static IEndpointRouteBuilder MapCustomerSubscriptionCatalogEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/customer-subscriptions/catalog/{orgId:guid}", ListPublicAsync)
            .WithName("ListCustomerSubscriptionCatalog")
            .AllowAnonymous()
            .Produces<CustomerSubscriptionCatalogDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var group = app.MapGroup("/api/v1/customer-subscriptions").RequireAuthorization().RequireActiveMember();

        group.MapGet("/plans", ListFarmPlansAsync)
            .WithName("ListCustomerSubscriptionPlans")
            .RequirePermission(ViewPermissions);

        group.MapPost("/plans", CreatePlanAsync)
            .WithName("CreateCustomerSubscriptionPlan")
            .RequirePermission(ManagePermissions)
            .Produces<CustomerSubscriptionPlanIdentityDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        group.MapGet("/plans/{planId:guid}", GetPlanAsync)
            .WithName("GetCustomerSubscriptionPlan")
            .RequirePermission(ViewPermissions)
            .Produces<CustomerSubscriptionPlanDto>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPatch("/plans/{planId:guid}", UpdatePlanAsync)
            .WithName("UpdateCustomerSubscriptionPlan")
            .RequirePermission(ManagePermissions)
            .Produces<CustomerSubscriptionPlanIdentityDto>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapDelete("/plans/{planId:guid}", DeletePlanAsync)
            .WithName("DeleteCustomerSubscriptionPlan")
            .RequirePermission(ManagePermissions)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/plans/{planId:guid}/sizes", CreateSizeAsync)
            .WithName("CreateCustomerSubscriptionSize")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/sizes/{id:guid}", UpdateSizeAsync)
            .WithName("UpdateCustomerSubscriptionSize")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/sizes/{id:guid}", DeleteSizeAsync)
            .WithName("DeleteCustomerSubscriptionSize")
            .RequirePermission(ManagePermissions);

        group.MapPost("/plans/{planId:guid}/cards", CreateCardAsync)
            .WithName("CreateCustomerSubscriptionCard")
            .RequirePermission(ManagePermissions);

        group.MapPatch("/cards/{id:guid}", UpdateCardAsync)
            .WithName("UpdateCustomerSubscriptionCard")
            .RequirePermission(ManagePermissions);

        group.MapDelete("/cards/{id:guid}", DeleteCardAsync)
            .WithName("DeleteCustomerSubscriptionCard")
            .RequirePermission(ManagePermissions);

        return app;
    }

    private static async Task<IResult> ListPublicAsync(Guid orgId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var exists = new NpgsqlCommand("select 1 from public.organizations where id = @org_id", connection))
        {
            exists.Parameters.AddWithValue("org_id", orgId);
            if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return Results.NotFound();
            }
        }

        return Results.Ok(await ReadCatalogAsync(connection, orgId, visibleOnly: true, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> ListFarmPlansAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(await ReadCatalogAsync(connection, tenant.FarmId.Value, visibleOnly: false, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IResult> CreatePlanAsync(
        CustomerSubscriptionPlanWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null || name.Length > 60)
        {
            return EndpointHelpers.Invalid(nameof(request.Name), "Give the plan a name, up to 60 characters.");
        }

        var description = EndpointHelpers.TrimOrNull(request.Description);
        if (description is { Length: > 2000 })
        {
            return EndpointHelpers.Invalid(nameof(request.Description), "Keep the description to 2,000 characters.");
        }

        if (!TryGroupBy(request.GroupBy, defaultWhenOmitted: true, out var groupBy, out var groupByError))
        {
            return EndpointHelpers.Invalid(nameof(request.GroupBy), groupByError);
        }

        var isActive = request.IsActive ?? true;
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var countCmd = EndpointHelpers.Sql(connection, transaction, """
                select count(*)::int
                from public.customer_subscription_plans
                where organization_id = @org_id
                """);
            countCmd.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            var count = (int)(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
            if (count >= PlanLimit)
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Fifty plans is the limit.");
            }

            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_subscription_plans
                    (organization_id, name, description, group_by, is_active, sort_order)
                values
                    (@org_id, @name, @description, @group_by, @is_active, @sort_order)
                returning id, name, description, group_by, is_active, sort_order
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("description", NpgsqlDbType.Text, description)
                .AddTyped("group_by", NpgsqlDbType.Text, groupBy)
                .AddTyped("is_active", NpgsqlDbType.Boolean, isActive)
                .AddTyped("sort_order", NpgsqlDbType.Smallint, (short)(count + 1));
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(ReadPlanIdentity(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> GetPlanAsync(
        Guid planId,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var catalog = await ReadCatalogAsync(connection, tenant.FarmId.Value, visibleOnly: false, cancellationToken).ConfigureAwait(false);
        var plan = catalog.Plans.FirstOrDefault(item => item.Id == planId);
        return plan is null ? EndpointHelpers.NotFound("Plan not found.") : Results.Ok(plan);
    }

    private static async Task<IResult> UpdatePlanAsync(
        Guid planId,
        CustomerSubscriptionPlanPatch request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        string? name = null;
        if (request.Name is not null)
        {
            name = EndpointHelpers.TrimOrNull(request.Name);
            if (name is null || name.Length > 60)
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Give the plan a name, up to 60 characters.");
            }
        }

        var descriptionSet = request.Description is { IsSet: true };
        string? description = null;
        if (descriptionSet)
        {
            description = EndpointHelpers.TrimOrNull(request.Description!.Value);
            if (description is { Length: > 2000 })
            {
                return EndpointHelpers.Invalid(nameof(request.Description), "Keep the description to 2,000 characters.");
            }
        }

        string? groupBy = null;
        if (request.GroupBy is not null)
        {
            if (!TryGroupBy(request.GroupBy, defaultWhenOmitted: false, out groupBy, out var groupByError))
            {
                return EndpointHelpers.Invalid(nameof(request.GroupBy), groupByError);
            }
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var currentCmd = EndpointHelpers.Sql(connection, transaction, """
                select id, name, description, group_by, is_active, sort_order
                from public.customer_subscription_plans
                where id = @id and organization_id = @org_id
                for update
                """);
            currentCmd.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, planId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var current = await currentCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await current.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            var nextName = name ?? current.GetString(1);
            var nextDescription = descriptionSet
                ? description
                : current.IsDBNull(2) ? null : current.GetString(2);
            var nextGroupBy = groupBy ?? current.GetString(3);
            var nextActive = request.IsActive ?? current.GetBoolean(4);
            await current.CloseAsync().ConfigureAwait(false);

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.customer_subscription_plans
                set name = @name,
                    description = @description,
                    group_by = @group_by,
                    is_active = @is_active,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                returning id, name, description, group_by, is_active, sort_order
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, planId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, nextName)
                .AddTyped("description", NpgsqlDbType.Text, nextDescription)
                .AddTyped("group_by", NpgsqlDbType.Text, nextGroupBy)
                .AddTyped("is_active", NpgsqlDbType.Boolean, nextActive);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(ReadPlanIdentity(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> DeletePlanAsync(
        Guid planId,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                delete from public.customer_subscription_plans
                where id = @id and organization_id = @org_id
                """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, planId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryGroupBy(string? value, bool defaultWhenOmitted, out string groupBy, out string error)
    {
        if (value is null && defaultWhenOmitted)
        {
            groupBy = "size";
            error = "";
            return true;
        }

        groupBy = value?.Trim() ?? "";
        if (GroupByValues.Contains(groupBy))
        {
            error = "";
            return true;
        }

        error = "Group by size, term, or zone.";
        return false;
    }

    private static CustomerSubscriptionPlanIdentityDto ReadPlanIdentity(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetString(3),
        reader.GetBoolean(4),
        reader.GetInt16(5));

    private static async Task<CustomerSubscriptionCatalogDto> ReadCatalogAsync(
        NpgsqlConnection connection,
        Guid orgId,
        bool visibleOnly,
        CancellationToken cancellationToken)
    {
        var plans = new List<CustomerSubscriptionPlanDto>();
        await using (var command = new NpgsqlCommand("""
            select id, name, description, group_by, is_active, sort_order
            from public.customer_subscription_plans
            where organization_id = @org_id
              and (@visible_only = false or is_active)
            order by sort_order, created_at
            """, connection))
        {
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("visible_only", NpgsqlDbType.Boolean, visibleOnly);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                plans.Add(new CustomerSubscriptionPlanDto(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    reader.GetBoolean(4),
                    reader.GetInt16(5),
                    Array.Empty<CustomerSubscriptionSizeDto>(),
                    Array.Empty<CustomerSubscriptionCardDto>()));
            }
        }

        var sizesByPlan = new Dictionary<Guid, List<CustomerSubscriptionSizeDto>>();
        await using (var command = new NpgsqlCommand("""
            select id, plan_id, name, box_size_grams, sort_order
            from public.customer_subscription_sizes
            where organization_id = @org_id
            order by sort_order, created_at
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var planId = reader.GetGuid(1);
                if (!sizesByPlan.TryGetValue(planId, out var list))
                {
                    list = [];
                    sizesByPlan[planId] = list;
                }

                list.Add(new CustomerSubscriptionSizeDto(
                    reader.GetGuid(0),
                    planId,
                    reader.GetString(2),
                    reader.GetInt32(3),
                    reader.GetInt16(4)));
            }
        }

        var cardsByPlan = new Dictionary<Guid, List<CustomerSubscriptionCardDto>>();
        await using (var command = new NpgsqlCommand("""
            select id, plan_id, size_id, term_id, name, box_size_grams, deliveries_total, price_total,
                   highlights, is_active, sort_order, legacy_branded_plan_id
            from public.customer_subscription_variants
            where organization_id = @org_id
              and (@visible_only = false or is_active)
            order by sort_order, created_at
            """, connection))
        {
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("visible_only", NpgsqlDbType.Boolean, visibleOnly);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var planId = reader.GetGuid(1);
                if (!cardsByPlan.TryGetValue(planId, out var list))
                {
                    list = [];
                    cardsByPlan[planId] = list;
                }

                list.Add(new CustomerSubscriptionCardDto(
                    reader.GetGuid(0),
                    planId,
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetInt32(6),
                    reader.GetDecimal(7),
                    reader.IsDBNull(8) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(8),
                    reader.GetBoolean(9),
                    reader.GetInt16(10),
                    reader.IsDBNull(11) ? null : reader.GetGuid(11)));
            }
        }

        var terms = new List<CustomerSubscriptionTermDto>();
        await using (var command = new NpgsqlCommand("""
            select id, name, months, sort_order
            from public.customer_subscription_terms
            where organization_id = @org_id
            order by sort_order, created_at
            """, connection))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                terms.Add(new CustomerSubscriptionTermDto(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetInt32(2),
                    reader.GetInt16(3)));
            }
        }

        var withChildren = plans.Select(plan => plan with
        {
            Sizes = sizesByPlan.TryGetValue(plan.Id, out var sizes) ? sizes : Array.Empty<CustomerSubscriptionSizeDto>(),
            Cards = cardsByPlan.TryGetValue(plan.Id, out var cards) ? cards : Array.Empty<CustomerSubscriptionCardDto>()
        }).ToList();

        return new CustomerSubscriptionCatalogDto(withChildren, terms);
    }

    private static async Task<IResult> CreateSizeAsync(
        Guid planId,
        CustomerSubscriptionSizeWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null || name.Length > 40)
        {
            return EndpointHelpers.Invalid(nameof(request.Name), "Give the size a name up to 40 characters.");
        }

        if (request.BoxSizeGrams is < 1 or > 5000)
        {
            return EndpointHelpers.Invalid(nameof(request.BoxSizeGrams), "Enter a box size from 1 to 5,000 grams.");
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var planLock = EndpointHelpers.Sql(connection, transaction, """
                select id from public.customer_subscription_plans
                where id = @plan_id and organization_id = @org_id
                for update
                """);
            planLock.Parameters
                .AddTyped("plan_id", NpgsqlDbType.Uuid, planId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await planLock.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            await using var countCmd = EndpointHelpers.Sql(connection, transaction, """
                select count(*)::int from public.customer_subscription_sizes
                where plan_id = @plan_id
                """);
            countCmd.Parameters.AddTyped("plan_id", NpgsqlDbType.Uuid, planId);
            var count = (int)(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
            if (count >= SizeLimit)
            {
                return EndpointHelpers.Invalid("sizes", $"A plan can have at most {SizeLimit} sizes.");
            }

            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_subscription_sizes
                    (organization_id, plan_id, name, box_size_grams, sort_order)
                values
                    (@org_id, @plan_id, @name, @box_size, @sort_order)
                returning id, plan_id, name, box_size_grams, sort_order
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("plan_id", NpgsqlDbType.Uuid, planId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("box_size", NpgsqlDbType.Integer, request.BoxSizeGrams)
                .AddTyped("sort_order", NpgsqlDbType.Smallint, (short)(count + 1));
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(new CustomerSubscriptionSizeDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt16(4)));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> UpdateSizeAsync(
        Guid id,
        CustomerSubscriptionSizeWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var name = EndpointHelpers.TrimOrNull(request.Name);
        if (name is null || name.Length > 40)
        {
            return EndpointHelpers.Invalid(nameof(request.Name), "Give the size a name up to 40 characters.");
        }

        if (request.BoxSizeGrams is < 1 or > 5000)
        {
            return EndpointHelpers.Invalid(nameof(request.BoxSizeGrams), "Enter a box size from 1 to 5,000 grams.");
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.customer_subscription_sizes
                set name = @name,
                    box_size_grams = @box_size,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                returning id, plan_id, name, box_size_grams, sort_order
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("box_size", NpgsqlDbType.Integer, request.BoxSizeGrams);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Size not found.");
            }

            var size = new CustomerSubscriptionSizeDto(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt16(4));
            await reader.CloseAsync().ConfigureAwait(false);

            // Fan out to cards only. Purchases keep their snapshot.
            await using var fanOut = EndpointHelpers.Sql(connection, transaction, """
                update public.customer_subscription_variants
                set box_size_grams = @box_size,
                    updated_at = now()
                where size_id = @id and organization_id = @org_id
                """);
            fanOut.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("box_size", NpgsqlDbType.Integer, request.BoxSizeGrams);
            await fanOut.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return Results.Ok(size);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> DeleteSizeAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                delete from public.customer_subscription_sizes
                where id = @id and organization_id = @org_id
                """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Size not found.");
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> CreateCardAsync(
        Guid planId,
        CustomerSubscriptionCardWrite request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = ValidateCardWrite(request, requireName: true);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        var name = EndpointHelpers.TrimOrNull(request.Name)!;
        var highlights = NormalizeHighlights(request.Highlights);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            int boxSize;
            if (request.SizeId is Guid sizeId)
            {
                await using var sizeCmd = EndpointHelpers.Sql(connection, transaction, """
                    select box_size_grams from public.customer_subscription_sizes
                    where id = @size_id and plan_id = @plan_id and organization_id = @org_id
                    """);
                sizeCmd.Parameters
                    .AddTyped("size_id", NpgsqlDbType.Uuid, sizeId)
                    .AddTyped("plan_id", NpgsqlDbType.Uuid, planId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                var grams = await sizeCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (grams is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.SizeId), "That size is not on this plan.");
                }

                boxSize = (int)grams;
            }
            else if (request.BoxSizeGrams is int grams && grams is >= 1 and <= 5000)
            {
                boxSize = grams;
            }
            else
            {
                return EndpointHelpers.Invalid(nameof(request.BoxSizeGrams), "Enter a box size, or pick a size group.");
            }

            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_subscription_variants (
                    organization_id, plan_id, size_id, term_id, name, box_size_grams,
                    deliveries_total, price_total, highlights, is_active, sort_order)
                select
                    @org_id, @plan_id, @size_id, @term_id, @name, @box_size,
                    @deliveries, @price, @highlights, @is_active,
                    coalesce((select max(sort_order) + 1 from public.customer_subscription_variants where plan_id = @plan_id), 1)
                where exists (
                    select 1 from public.customer_subscription_plans
                    where id = @plan_id and organization_id = @org_id
                )
                returning id, plan_id, size_id, term_id, name, box_size_grams, deliveries_total, price_total,
                          highlights, is_active, sort_order, legacy_branded_plan_id
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("plan_id", NpgsqlDbType.Uuid, planId)
                .AddTyped("size_id", NpgsqlDbType.Uuid, request.SizeId)
                .AddTyped("term_id", NpgsqlDbType.Uuid, request.TermId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("box_size", NpgsqlDbType.Integer, boxSize)
                .AddTyped("deliveries", NpgsqlDbType.Integer, request.DeliveriesTotal!.Value)
                .AddTyped("price", NpgsqlDbType.Numeric, request.PriceTotal!.Value)
                .AddTyped("highlights", NpgsqlDbType.Array | NpgsqlDbType.Text, highlights)
                .AddTyped("is_active", NpgsqlDbType.Boolean, request.IsActive ?? true);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Plan not found.");
            }

            return Results.Ok(ReadCard(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> UpdateCardAsync(
        Guid id,
        CustomerSubscriptionCardPatch request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var load = EndpointHelpers.Sql(connection, transaction, """
                select plan_id, size_id, term_id, name, box_size_grams, deliveries_total, price_total,
                       highlights, is_active, sort_order, legacy_branded_plan_id
                from public.customer_subscription_variants
                where id = @id and organization_id = @org_id
                for update
                """);
            load.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var loaded = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await loaded.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return EndpointHelpers.NotFound("Card not found.");
            }

            var planId = loaded.GetGuid(0);
            var sizeId = loaded.IsDBNull(1) ? (Guid?)null : loaded.GetGuid(1);
            var termId = loaded.IsDBNull(2) ? (Guid?)null : loaded.GetGuid(2);
            var name = loaded.GetString(3);
            var boxSize = loaded.GetInt32(4);
            var deliveries = loaded.GetInt32(5);
            var price = loaded.GetDecimal(6);
            var highlights = loaded.IsDBNull(7) ? Array.Empty<string>() : loaded.GetFieldValue<string[]>(7);
            var isActive = loaded.GetBoolean(8);
            var sortOrder = loaded.GetInt16(9);
            var legacyId = loaded.IsDBNull(10) ? (Guid?)null : loaded.GetGuid(10);
            await loaded.CloseAsync().ConfigureAwait(false);

            if (request.Name is not null)
            {
                var trimmed = EndpointHelpers.TrimOrNull(request.Name);
                if (trimmed is null || trimmed.Length > 60)
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Keep the name to 60 characters.");
                }

                name = trimmed;
            }

            if (request.DeliveriesTotal is not null)
            {
                if (request.DeliveriesTotal is < 1 or > 520)
                {
                    return EndpointHelpers.Invalid(nameof(request.DeliveriesTotal), "Enter deliveries from 1 to 520.");
                }

                deliveries = request.DeliveriesTotal.Value;
            }

            if (request.PriceTotal is not null)
            {
                if (request.PriceTotal <= 0)
                {
                    return EndpointHelpers.Invalid(nameof(request.PriceTotal), "Enter a price greater than zero.");
                }

                price = request.PriceTotal.Value;
            }

            if (request.Highlights is not null)
            {
                highlights = NormalizeHighlights(request.Highlights);
            }

            if (request.IsActive is not null)
            {
                isActive = request.IsActive.Value;
            }

            // Missing ClearSize and SizeId: leave membership. ClearSize true: ungroup. SizeId set: assign.
            if (request.ClearSize)
            {
                sizeId = null;
            }
            else if (request.SizeId is Guid nextSize)
            {
                await using var sizeCmd = EndpointHelpers.Sql(connection, transaction, """
                    select box_size_grams from public.customer_subscription_sizes
                    where id = @size_id and plan_id = @plan_id and organization_id = @org_id
                    """);
                sizeCmd.Parameters
                    .AddTyped("size_id", NpgsqlDbType.Uuid, nextSize)
                    .AddTyped("plan_id", NpgsqlDbType.Uuid, planId)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                var grams = await sizeCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (grams is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.SizeId), "That size is not on this plan.");
                }

                sizeId = nextSize;
                boxSize = (int)grams;
            }

            if (sizeId is null && request.BoxSizeGrams is int ungroupedGrams && ungroupedGrams is >= 1 and <= 5000)
            {
                boxSize = ungroupedGrams;
            }
            else if (sizeId is null && request.BoxSizeGrams is not null)
            {
                return EndpointHelpers.Invalid(nameof(request.BoxSizeGrams), "Enter a box size from 1 to 5,000 grams.");
            }

            if (request.TermIdSpecified)
            {
                termId = request.TermId;
            }

            await using var update = EndpointHelpers.Sql(connection, transaction, """
                update public.customer_subscription_variants
                set size_id = @size_id,
                    term_id = @term_id,
                    name = @name,
                    box_size_grams = @box_size,
                    deliveries_total = @deliveries,
                    price_total = @price,
                    highlights = @highlights,
                    is_active = @is_active,
                    updated_at = now()
                where id = @id and organization_id = @org_id
                returning id, plan_id, size_id, term_id, name, box_size_grams, deliveries_total, price_total,
                          highlights, is_active, sort_order, legacy_branded_plan_id
                """);
            update.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("size_id", NpgsqlDbType.Uuid, sizeId)
                .AddTyped("term_id", NpgsqlDbType.Uuid, termId)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("box_size", NpgsqlDbType.Integer, boxSize)
                .AddTyped("deliveries", NpgsqlDbType.Integer, deliveries)
                .AddTyped("price", NpgsqlDbType.Numeric, price)
                .AddTyped("highlights", NpgsqlDbType.Array | NpgsqlDbType.Text, highlights)
                .AddTyped("is_active", NpgsqlDbType.Boolean, isActive);
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(ReadCard(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> DeleteCardAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                delete from public.customer_subscription_variants
                where id = @id and organization_id = @org_id
                """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            {
                return EndpointHelpers.NotFound("Card not found.");
            }

            return Results.NoContent();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, string[]> ValidateCardWrite(CustomerSubscriptionCardWrite request, bool requireName)
    {
        var errors = new Dictionary<string, string[]>();
        if (requireName)
        {
            var name = EndpointHelpers.TrimOrNull(request.Name);
            if (name is null || name.Length > 60)
            {
                errors[nameof(request.Name)] = ["Give the card a distinct name up to 60 characters."];
            }
        }

        if (request.DeliveriesTotal is null or < 1 or > 520)
        {
            errors[nameof(request.DeliveriesTotal)] = ["Enter deliveries from 1 to 520."];
        }

        if (request.PriceTotal is null or <= 0)
        {
            errors[nameof(request.PriceTotal)] = ["Enter a price greater than zero."];
        }

        var highlights = NormalizeHighlights(request.Highlights);
        if (highlights.Length > 4 || highlights.Any(line => line.Length > 80))
        {
            errors[nameof(request.Highlights)] = ["Add up to four highlights of 80 characters."];
        }

        return errors;
    }

    private static string[] NormalizeHighlights(string[]? lines) =>
        (lines ?? [])
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .Take(4)
            .ToArray();

    private static CustomerSubscriptionCardDto ReadCard(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.IsDBNull(2) ? null : reader.GetGuid(2),
        reader.IsDBNull(3) ? null : reader.GetGuid(3),
        reader.GetString(4),
        reader.GetInt32(5),
        reader.GetInt32(6),
        reader.GetDecimal(7),
        reader.IsDBNull(8) ? Array.Empty<string>() : reader.GetFieldValue<string[]>(8),
        reader.GetBoolean(9),
        reader.GetInt16(10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11));
}

public sealed record CustomerSubscriptionCatalogDto(
    IReadOnlyList<CustomerSubscriptionPlanDto> Plans,
    IReadOnlyList<CustomerSubscriptionTermDto> Terms);

public sealed record CustomerSubscriptionPlanDto(
    Guid Id,
    string Name,
    string? Description,
    string GroupBy,
    bool IsActive,
    int SortOrder,
    IReadOnlyList<CustomerSubscriptionSizeDto> Sizes,
    IReadOnlyList<CustomerSubscriptionCardDto> Cards);

/// <summary>Plan fields without sizes or cards. Create and patch return this.</summary>
public sealed record CustomerSubscriptionPlanIdentityDto(
    Guid Id,
    string Name,
    string? Description,
    string GroupBy,
    bool IsActive,
    int SortOrder);

public sealed record CustomerSubscriptionPlanWrite(
    string? Name,
    string? Description,
    string? GroupBy,
    bool? IsActive);

/// <summary>
/// Partial update. Omit a field to keep it. JSON null for description clears it.
/// </summary>
public sealed record CustomerSubscriptionPlanPatch(
    string? Name,
    OptionalText? Description,
    string? GroupBy,
    bool? IsActive);

/// <summary>
/// A PATCH field that tells "left out" (null) apart from JSON null, which clears it.
/// A class, not a struct: the OpenAPI schema exporter serializes an optional parameter's
/// default, and a struct default arrives as a null it cannot unbox.
/// </summary>
[JsonConverter(typeof(OptionalTextConverter))]
public sealed record OptionalText(bool IsSet, string? Value);

public sealed class OptionalTextConverter : JsonConverter<OptionalText>
{
    public override bool HandleNull => true;

    public override OptionalText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Null => new(true, null),
        JsonTokenType.String => new(true, reader.GetString()),
        _ => throw new JsonException("Expected a string or null."),
    };

    public override void Write(Utf8JsonWriter writer, OptionalText value, JsonSerializerOptions options)
    {
        if (value is null || value.Value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(value.Value);
    }
}

public sealed record CustomerSubscriptionSizeDto(
    Guid Id,
    Guid PlanId,
    string Name,
    int BoxSizeGrams,
    int SortOrder);

public sealed record CustomerSubscriptionSizeWrite(
    string Name,
    int BoxSizeGrams);

public sealed record CustomerSubscriptionTermDto(
    Guid Id,
    string Name,
    int Months,
    int SortOrder);

public sealed record CustomerSubscriptionCardDto(
    Guid Id,
    Guid PlanId,
    Guid? SizeId,
    Guid? TermId,
    string Name,
    int BoxSizeGrams,
    int DeliveriesTotal,
    decimal PriceTotal,
    IReadOnlyList<string> Highlights,
    bool IsActive,
    int SortOrder,
    Guid? LegacyBrandedPlanId);

public sealed record CustomerSubscriptionCardWrite(
    string Name,
    Guid? SizeId,
    Guid? TermId,
    int? BoxSizeGrams,
    int? DeliveriesTotal,
    decimal? PriceTotal,
    string[]? Highlights,
    bool? IsActive);

/// <summary>
/// Partial update. Omit SizeId and leave ClearSize false to keep membership.
/// Set ClearSize true to ungroup. Set SizeId to assign or move.
/// </summary>
public sealed record CustomerSubscriptionCardPatch(
    string? Name,
    Guid? SizeId,
    bool ClearSize,
    Guid? TermId,
    bool TermIdSpecified,
    int? BoxSizeGrams,
    int? DeliveriesTotal,
    decimal? PriceTotal,
    string[]? Highlights,
    bool? IsActive);
