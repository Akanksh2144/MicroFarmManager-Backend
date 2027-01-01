using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Settings for the POS: the counters, the device at each one, the staff and their PINs, how much a seller may take off,
/// and what the brand is for GST. Every change answers with the whole page, so the screen never shows something old.
/// </summary>
public static class PosSetupEndpoints
{
    private const int MaxName = 40;
    private const string Letters = "abcdefghijklmnopqrstuvwxyz0123456789";

    public static IEndpointRouteBuilder MapPosSetupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/pos-settings").RequireAuthorization().RequireActiveMember().RequireModule(Modules.Pos);

        group.MapGet("/", GetAsync).WithName("GetPosSettings").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>();
        group.MapPut("/", SaveAsync).WithName("SavePosSettings").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesValidationProblem();

        group.MapPost("/counters", AddCounterAsync).WithName("AddPosCounter").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPatch("/counters/{id:guid}", ChangeCounterAsync).WithName("ChangePosCounter").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/counters/{id:guid}", CloseCounterAsync).WithName("ClosePosCounter").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/counters/{id:guid}/device", SetUpDeviceAsync).WithName("SetUpPosDevice").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapDelete("/counters/{id:guid}/device", SwitchOffDeviceAsync).WithName("SwitchOffPosDevice").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/staff", AddStaffAsync).WithName("AddPosStaff").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPatch("/staff/{id:guid}", ChangeStaffAsync).WithName("ChangePosStaff").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/staff/{id:guid}", RemoveStaffAsync).WithName("RemovePosStaff").RequirePermission("organization:manage")
            .Produces<PosSettingsResponse>().ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await LoadAsync(conn, null, tenant.FarmId.Value, cancellationToken));
    }

    private static async Task<IResult> SaveAsync(
        PosSettingsRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.SellerDiscountPercent is not { } percent || percent is < 0 or > 100 || decimal.Round(percent, 2) != percent)
        {
            errors[nameof(request.SellerDiscountPercent)] = ["Enter a percent from 0 to 100."];
        }

        if (request.LockAfterMinutes is not (>= 1 and <= 60))
        {
            errors[nameof(request.LockAfterMinutes)] = ["Pick from 1 to 60 minutes."];
        }

        if (request.GstType is not null && !GstTypes.All.Contains(request.GstType))
        {
            errors[nameof(request.GstType)] = [$"Pick one of: {string.Join(", ", GstTypes.All)}."];
        }

        if (request.UpiBy is not null && !PosUpiBy.All.Contains(request.UpiBy))
        {
            errors[nameof(request.UpiBy)] = [$"Pick one of: {string.Join(", ", PosUpiBy.All)}."];
        }

        return errors.Count > 0
            ? Results.ValidationProblem(errors)
            : await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
            {
                if (request.GstType is not null && !await permissions.HasPermissionAsync(MoneySettings.Gst, cancellationToken))
                {
                    await using var saved = EndpointHelpers.Sql(conn, tx, "select gst_type from public.organizations where id = @org_id;");
                    saved.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await saved.ExecuteScalarAsync(cancellationToken) as string != request.GstType)
                    {
                        return PermissionAuthorizationExtensions.PermissionDenied(MoneySettings.Gst);
                    }
                }

                if (request.UpiBy is not null)
                {
                    var (upiBy, razorpay) = await UpiByAsync(conn, tx, orgId, cancellationToken);
                    if (upiBy != request.UpiBy && !await permissions.HasPermissionAsync(MoneySettings.Payments, cancellationToken))
                    {
                        return PermissionAuthorizationExtensions.PermissionDenied(MoneySettings.Payments);
                    }

                    if (upiBy != request.UpiBy && request.UpiBy == PosUpiBy.Razorpay && razorpay is null)
                    {
                        return EndpointHelpers.Invalid(nameof(request.UpiBy), "Connect Razorpay first.");
                    }
                }

                await using var save = EndpointHelpers.Sql(conn, tx, """
                    insert into public.pos_settings as p (organization_id, seller_discount_percent, lock_after_minutes, returns_need_manager, upi_by)
                    values (@org_id, @percent, @minutes, coalesce(@returns_need_manager, true), coalesce(@upi_by, 'own'))
                    on conflict (organization_id) do update
                    set seller_discount_percent = excluded.seller_discount_percent, lock_after_minutes = excluded.lock_after_minutes,
                        returns_need_manager = coalesce(@returns_need_manager, p.returns_need_manager), upi_by = coalesce(@upi_by, p.upi_by);
                    update public.organizations set gst_type = @gst_type
                    where id = @org_id and @gst_type is not null and gst_type is distinct from @gst_type;
                    """);
                save.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("percent", NpgsqlDbType.Numeric, request.SellerDiscountPercent)
                    .AddTyped("minutes", NpgsqlDbType.Smallint, (short)request.LockAfterMinutes!.Value)
                    .AddTyped("returns_need_manager", NpgsqlDbType.Boolean, request.ReturnsNeedManager)
                    .AddTyped("upi_by", NpgsqlDbType.Text, request.UpiBy)
                    .AddTyped("gst_type", NpgsqlDbType.Text, request.GstType);
                await save.ExecuteNonQueryAsync(cancellationToken);
                return null;
            }, cancellationToken);
    }

    /// <summary>What the brand picked, and whether its Razorpay is live or test. Null when it has none, or doesn't sell in rupees.</summary>
    private static async Task<(string UpiBy, string? Razorpay)> UpiByAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand("""
            select coalesce(p.upi_by, 'own'), case when btrim(o.currency) = 'INR' then c.client_id end
            from public.organizations o
            left join public.pos_settings p on p.organization_id = o.id
            left join public.integration_connections c on c.organization_id = o.id and c.provider = 'razorpay' and c.credential_type = 'razorpay_keys'
            where o.id = @org_id
            """, conn, tx);
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetString(0), reader.IsDBNull(1) ? null : GatewayMode.IsLiveKeyId(reader.GetString(1)) ? "live" : "test");
    }

    private static async Task<IResult> AddCounterAsync(
        PosCounterRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (BadName(request.Name, "Give the counter a name.") is { } bad)
        {
            return bad;
        }

        return await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            // One at a time in a brand, so two people adding a counter don't get the same letter.
            var used = new HashSet<string>();
            string? orderCode = null;
            await using (var letters = EndpointHelpers.Sql(conn, tx, """
                select o.order_code from public.organizations o where o.id = @org_id for no key update;
                select letter, bill_prefix from public.pos_counters where organization_id = @org_id
                union all
                select prefix, prefix from public.invoice_number_counters where organization_id = @org_id;
                """))
            {
                letters.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await letters.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    orderCode = reader.GetString(0);
                }

                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    used.Add(reader.GetString(0));
                    used.Add(reader.GetString(1));
                }
            }

            var letter = Letters.Select(l => l.ToString()).FirstOrDefault(l => !used.Contains(l) && !used.Contains(orderCode + l));
            if (letter is null)
            {
                return PosProblems.Conflict("no_letters_left", "No more counters", $"A brand can have {Letters.Length} counters in all, with the ones it closed.");
            }

            if (await FacilityAsync(conn, tx, orgId, request.FacilityId, cancellationToken) is not { } facilityId)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Pick one of your shops.");
            }

            await using var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.pos_counters (organization_id, facility_id, name, letter, bill_prefix)
                values (@org_id, @facility_id, @name, @letter, @prefix)
                """);
            add.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId)
                .AddTyped("name", NpgsqlDbType.Text, request.Name!.Trim())
                .AddTyped("letter", NpgsqlDbType.Text, letter)
                .AddTyped("prefix", NpgsqlDbType.Text, orderCode + letter);
            await add.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    private static async Task<IResult> ChangeCounterAsync(
        Guid id,
        PosCounterRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Name is not null && BadName(request.Name, "Give the counter a name.") is { } bad)
        {
            return bad;
        }

        return await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            Guid? facilityId = null;
            if (request.FacilityId is not null
                && (facilityId = await FacilityAsync(conn, tx, orgId, request.FacilityId, cancellationToken)) is null)
            {
                return EndpointHelpers.Invalid(nameof(request.FacilityId), "Pick one of your shops.");
            }

            await using var change = EndpointHelpers.Sql(conn, tx, """
                update public.pos_counters set name = coalesce(@name, name), facility_id = coalesce(@facility_id, facility_id)
                where id = @id and organization_id = @org_id and archived_at is null
                """);
            change.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, request.Name?.Trim())
                .AddTyped("facility_id", NpgsqlDbType.Uuid, facilityId);
            return await change.ExecuteNonQueryAsync(cancellationToken) == 0 ? NoCounter() : null;
        }, cancellationToken);
    }

    /// <summary>Its bills stay, and its letter isn't used again. The device there stops at once.</summary>
    private static async Task<IResult> CloseCounterAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            await using var close = EndpointHelpers.Sql(conn, tx, """
                update public.pos_counters set archived_at = now() where id = @id and organization_id = @org_id and archived_at is null
                """);
            close.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await close.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return NoCounter();
            }

            await SwitchOffAsync(conn, tx, orgId, id, caller.UserId, cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>
    /// The owner types the code on the new device's screen. That device can sell at this counter from now on, and the one
    /// that was there stops, but only once the owner has said so.
    /// </summary>
    private static async Task<IResult> SetUpDeviceAsync(
        Guid id,
        PosDeviceRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var code = new string((request.Code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        return code.Length != PosPairing.CodeLength
            ? EndpointHelpers.Invalid(nameof(request.Code), "Type the six letters and numbers on the device.")
            : await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
            {
                bool inUse;
                await using (var find = EndpointHelpers.Sql(conn, tx, """
                    select exists (select 1 from public.pos_devices d
                                   where d.counter_id = c.id and d.organization_id = c.organization_id and d.switched_off_at is null)
                    from public.pos_counters c
                    where c.id = @id and c.organization_id = @org_id and c.archived_at is null
                    for update of c
                    """))
                {
                    find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                    if (await find.ExecuteScalarAsync(cancellationToken) is not bool used)
                    {
                        return NoCounter();
                    }

                    inUse = used;
                }

                string? tokenHash = null, deviceName = null;
                await using (var claim = EndpointHelpers.Sql(conn, tx, """
                    update public.pos_pairings set claimed_at = now()
                    where code = @code and claimed_at is null and expires_at > now()
                    returning token_hash, device_name
                    """))
                {
                    claim.Parameters.AddTyped("code", NpgsqlDbType.Text, code);
                    await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        (tokenHash, deviceName) = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
                    }
                }

                // The code is checked first, so nobody is asked to replace a device for a code that doesn't work.
                if (tokenHash is null)
                {
                    return PosProblems.Conflict(
                        "wrong_code", "That code didn't work", "Check the code on the device. It changes after ten minutes.");
                }

                if (inUse && request.Replace is not true)
                {
                    return PosProblems.Conflict(
                        "counter_in_use", "This counter has a device", "Only one device can sell at a counter. Switch the other one off and use this one instead?");
                }

                await SwitchOffAsync(conn, tx, orgId, id, caller.UserId, cancellationToken);
                await using var add = EndpointHelpers.Sql(conn, tx, """
                    insert into public.pos_devices (organization_id, counter_id, token_hash, name, created_by)
                    values (@org_id, @counter_id, @hash, @name, @user_id)
                    """);
                add.Parameters
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("counter_id", NpgsqlDbType.Uuid, id)
                    .AddTyped("hash", NpgsqlDbType.Text, tokenHash)
                    .AddTyped("name", NpgsqlDbType.Text, deviceName)
                    .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
                await add.ExecuteNonQueryAsync(cancellationToken);
                return null;
            }, cancellationToken);
    }

    private static async Task<IResult> SwitchOffDeviceAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
            await SwitchOffAsync(conn, tx, orgId, id, caller.UserId, cancellationToken) == 0
                ? EndpointHelpers.NotFound("This counter has no device.")
                : null, cancellationToken);

    private static async Task<IResult> AddStaffAsync(
        PosStaffRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] PosPins pins,
        CancellationToken cancellationToken)
    {
        if (BadName(request.Name, "Enter their name.") is { } badName)
        {
            return badName;
        }

        if (BadKind(request.Kind ?? PosPerson.Seller) is { } badKind)
        {
            return badKind;
        }

        if (BadPin(request.Pin, pins) is { } badPin)
        {
            return badPin;
        }

        return await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            await using var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.pos_staff (organization_id, name, kind, pin_hash) values (@org_id, @name, @kind, @hash)
                """);
            add.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, request.Name!.Trim())
                .AddTyped("kind", NpgsqlDbType.Text, request.Kind ?? PosPerson.Seller)
                .AddTyped("hash", NpgsqlDbType.Text, pins.Hash(request.Pin!));
            await add.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);
    }

    /// <summary>A new PIN also lets someone back in after too many wrong ones.</summary>
    private static async Task<IResult> ChangeStaffAsync(
        Guid id,
        PosStaffRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] PosPins pins,
        CancellationToken cancellationToken)
    {
        if (request.Name is not null && BadName(request.Name, "Enter their name.") is { } badName)
        {
            return badName;
        }

        if (request.Kind is not null && BadKind(request.Kind) is { } badKind)
        {
            return badKind;
        }

        if (request.Pin is not null && BadPin(request.Pin, pins) is { } badPin)
        {
            return badPin;
        }

        return await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            await using var change = EndpointHelpers.Sql(conn, tx, """
                update public.pos_staff
                set name = coalesce(@name, name), kind = coalesce(@kind, kind), pin_hash = coalesce(@hash, pin_hash),
                    wrong_tries = case when @hash is null then wrong_tries else 0 end,
                    locked_until = case when @hash is null then locked_until end
                where id = @id and organization_id = @org_id and archived_at is null
                """);
            change.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("name", NpgsqlDbType.Text, request.Name?.Trim())
                .AddTyped("kind", NpgsqlDbType.Text, request.Kind)
                .AddTyped("hash", NpgsqlDbType.Text, request.Pin is null ? null : pins.Hash(request.Pin));
            return await change.ExecuteNonQueryAsync(cancellationToken) == 0 ? NoStaff() : null;
        }, cancellationToken);
    }

    /// <summary>Their name stays on what they sold. If they have a counter open, it closes.</summary>
    private static async Task<IResult> RemoveStaffAsync(
        Guid id,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        await ChangeAsync(dataSource, tenant, caller, async (conn, tx, orgId) =>
        {
            await using var remove = EndpointHelpers.Sql(conn, tx, """
                update public.pos_staff set archived_at = now() where id = @id and organization_id = @org_id and archived_at is null
                """);
            remove.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await remove.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                return NoStaff();
            }

            await using var end = EndpointHelpers.Sql(conn, tx, """
                update public.pos_unlocks set ended_at = now() where staff_id = @id and organization_id = @org_id and ended_at is null
                """);
            end.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await end.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>Makes one change and answers with the whole page. <paramref name="work"/> returns why not, or null.</summary>
    private static async Task<IResult> ChangeAsync(
        NpgsqlDataSource dataSource,
        ITenantContext tenant,
        ICallerContext caller,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, Task<IResult?>> work,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
        {
            try
            {
                return await work(conn, tx, orgId) ?? Results.Ok(await LoadAsync(conn, tx, orgId, cancellationToken));
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                switch (exception.ConstraintName)
                {
                    case "uq_pos_counters_name":
                        return PosProblems.Conflict("name_taken", "Name already used", "There's a counter with that name. Give this one another.");
                    case "uq_pos_staff_name":
                        return PosProblems.Conflict("name_taken", "Name already used", "Someone with that name is on the list. Add an initial, so staff can tell them apart.");
                    default:
                        throw;
                }
            }
        }, cancellationToken);
    }

    private static async Task<int> SwitchOffAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid counterId, Guid? userId, CancellationToken cancellationToken)
    {
        await using var off = EndpointHelpers.Sql(conn, tx, """
            with gone as (
                update public.pos_devices set switched_off_at = now(), switched_off_by = @user_id
                where counter_id = @counter_id and organization_id = @org_id and switched_off_at is null
                returning id
            ), ended as (
                update public.pos_unlocks set ended_at = now()
                where device_id in (select id from gone) and organization_id = @org_id and ended_at is null
            )
            select count(*)::int from gone
            """);
        off.Parameters
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        return (int)(await off.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>The shop they picked, or the brand's main one. Null when it isn't theirs.</summary>
    private static async Task<Guid?> FacilityAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid? picked, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select id from public.facilities
            where organization_id = @org_id and is_active and (@id::uuid is null or id = @id)
            order by is_primary desc, created_at
            limit 1
            """);
        find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, picked);
        return await find.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task<PosSettingsResponse> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid orgId, CancellationToken cancellationToken)
    {
        var shops = await PosShop.LoadAsync(conn, tx, orgId, null, cancellationToken);
        var (upiBy, razorpay) = await UpiByAsync(conn, tx, orgId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            select coalesce(p.seller_discount_percent, 10), coalesce(p.lock_after_minutes, 5), o.gst_type, o.tax_id, o.fssai, o.upi_id,
                   coalesce(p.returns_need_manager, true)
            from public.organizations o
            left join public.pos_settings p on p.organization_id = o.id
            where o.id = @org_id;

            select counter_id, name, created_at, last_seen_at from public.pos_devices
            where organization_id = @org_id and switched_off_at is null;

            select id, name, kind, case when locked_until > now() then locked_until end from public.pos_staff
            where organization_id = @org_id and archived_at is null
            order by lower(name), id;

            select f.id, f.name, nullif(btrim(f.address_line1), ''), nullif(btrim(f.city), ''), nullif(btrim(f.postal_code), '')
            from public.facilities f
            where f.organization_id = @org_id and f.is_active
            order by f.is_primary desc, f.created_at;
            """, conn, tx);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        string? Text(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        DateTimeOffset? At(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);

        await reader.ReadAsync(cancellationToken);
        var (percent, minutes) = (reader.GetDecimal(0), (int)reader.GetInt16(1));
        var (gstType, taxId, fssai, upiId) = (Text(2), Text(3), Text(4), Text(5));
        var returnsNeedManager = reader.GetBoolean(6);

        var devices = new Dictionary<Guid, PosDeviceResponse>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            devices[reader.GetGuid(0)] = new PosDeviceResponse(Text(1), reader.GetFieldValue<DateTimeOffset>(2), At(3));
        }

        var staff = new List<PosStaffResponse>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            staff.Add(new PosStaffResponse(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2), At(3)));
        }

        var places = new List<PosPlaceResponse>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            places.Add(new PosPlaceResponse(reader.GetGuid(0), reader.GetString(1).Trim(), Text(2) is not null && Text(3) is not null && Text(4) is not null));
        }

        // With no counter yet, the main shop is the one that will need its address.
        var hasAddress = places.FirstOrDefault()?.HasAddress is true ? "yes" : null;
        var missing = shops.Count > 0
            ? shops.SelectMany(s => s.Missing).Distinct().ToList()
            : PosMissing.Of(gstType, taxId, staff.Count, hasAddress, hasAddress, hasAddress).ToList();
        if (shops.Count == 0)
        {
            missing.Add("counter");
        }

        return new PosSettingsResponse(
            percent,
            minutes,
            returnsNeedManager,
            gstType,
            Gstin.IsValid(taxId) ? taxId!.Trim() : null,
            fssai,
            upiId,
            shops.Select(s => new PosCounterResponse(
                s.CounterId, s.CounterName, s.Letter.ToUpperInvariant(), s.FacilityId, s.ShopName, s.NextBillNumber, devices.GetValueOrDefault(s.CounterId))).ToList(),
            staff,
            places,
            missing,
            razorpay is null ? PosUpiBy.Own : upiBy,
            razorpay);
    }

    private static IResult? BadName(string? name, string whenBlank) =>
        string.IsNullOrWhiteSpace(name) ? EndpointHelpers.Invalid(nameof(name), whenBlank)
        : name.Trim().Length > MaxName ? EndpointHelpers.Invalid(nameof(name), $"Keep the name to {MaxName} letters.")
        : null;

    private static IResult? BadKind(string kind) =>
        kind is PosPerson.Seller or PosPerson.Manager ? null : EndpointHelpers.Invalid(nameof(kind), "Pick seller or manager.");

    private static IResult? BadPin(string? pin, PosPins pins) =>
        !PosPins.IsPin(pin) ? EndpointHelpers.Invalid(nameof(pin), "A PIN is four digits.")
        : PosPins.IsEasyToGuess(pin!) ? EndpointHelpers.Invalid(nameof(pin), "That one is easy to guess. Pick four digits that aren't the same or in order.")
        : !pins.IsConfigured ? Results.Problem(
            title: "PINs aren't available", detail: "This server isn't set up to keep PINs yet.", statusCode: StatusCodes.Status503ServiceUnavailable)
        : null;

    private static IResult NoCounter() => EndpointHelpers.NotFound("That counter isn't there any more.");

    private static IResult NoStaff() => EndpointHelpers.NotFound("That person isn't on the list any more.");
}

/// <param name="SellerDiscountPercent">The most a seller can take off a bill. Above it, a manager enters their PIN.</param>
/// <param name="LockAfterMinutes">Quiet minutes before the POS locks itself.</param>
/// <param name="GstType">registered, composition or unregistered. Null leaves it as it is.</param>
/// <param name="ReturnsNeedManager">Whether a seller's return needs a manager's PIN. Null leaves it as it is.</param>
/// <param name="UpiBy">own or razorpay. Null leaves it as it is. Changing it takes <see cref="MoneySettings.Payments"/>.</param>
public sealed record PosSettingsRequest(
    decimal? SellerDiscountPercent, int? LockAfterMinutes, string? GstType, bool? ReturnsNeedManager = null, string? UpiBy = null);

/// <param name="FacilityId">The shop it's in. Null is the brand's main one for a new counter, and no change for one that's there.</param>
public sealed record PosCounterRequest(string? Name, Guid? FacilityId);

/// <param name="Code">The six letters and numbers on the device's screen.</param>
/// <param name="Replace">Switch off the device that's there. Without it, a counter in use answers <c>counter_in_use</c>.</param>
public sealed record PosDeviceRequest(string? Code, bool? Replace);

/// <param name="Kind">seller or manager. A manager can also approve a larger discount.</param>
/// <param name="Pin">Four digits. Never sent back.</param>
public sealed record PosStaffRequest(string? Name, string? Kind, string? Pin);

/// <param name="Gstin">The brand's tax number, when it is a GST number. It's changed with the brand's other details.</param>
/// <param name="Missing">What's needed before a counter can sell: gst_type, gstin, shop_address, staff or counter.</param>
/// <param name="UpiBy">own, or razorpay when each sale gets a Razorpay QR that's marked paid by itself.</param>
/// <param name="Razorpay">live or test, when it's connected. Null when it isn't, so only the brand's own QR can be picked.</param>
public sealed record PosSettingsResponse(
    decimal SellerDiscountPercent,
    int LockAfterMinutes,
    bool ReturnsNeedManager,
    string? GstType,
    string? Gstin,
    string? Fssai,
    string? UpiId,
    IReadOnlyList<PosCounterResponse> Counters,
    IReadOnlyList<PosStaffResponse> Staff,
    IReadOnlyList<PosPlaceResponse> Shops,
    IReadOnlyList<string> Missing,
    string UpiBy,
    string? Razorpay);

/// <param name="NextBillNumber">Such as VFARA-2627-00012.</param>
/// <param name="Device">Null when no device sells there yet.</param>
public sealed record PosCounterResponse(
    Guid Id, string Name, string Letter, Guid ShopId, string ShopName, string NextBillNumber, PosDeviceResponse? Device);

public sealed record PosDeviceResponse(string? Name, DateTimeOffset SetUpAt, DateTimeOffset? LastSeenAt);

/// <param name="LockedUntil">After too many wrong PINs. Null when they can sell.</param>
public sealed record PosStaffResponse(Guid Id, string Name, string Kind, DateTimeOffset? LockedUntil);

public sealed record PosPlaceResponse(Guid Id, string Name, bool HasAddress);
