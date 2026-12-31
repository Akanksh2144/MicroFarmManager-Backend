using System.Text.Json.Nodes;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <param name="Source">spreadsheet or shopify.</param>
public sealed record StartCustomerImport(string? Source, string? FileName);

public sealed record AddCustomerFileRows(IReadOnlyList<CustomerFileLine>? Rows);

/// <param name="OffersConfirmed">The brand says that everyone marked yes really agreed to offers on WhatsApp.</param>
public sealed record BringInCustomers(bool OffersConfirmed);

/// <summary>What the check found, and once it runs, what happened.</summary>
/// <param name="Done">How many rows are finished.</param>
/// <param name="Filled">Here already, and the file adds something they didn't have.</param>
/// <param name="Same">Here already, and the file adds nothing.</param>
/// <param name="Archived">Here already, but archived. Nothing about them changes.</param>
/// <param name="Repeated">The same person as a row further up.</param>
/// <param name="LeftOut">Rows that can't come in.</param>
/// <param name="Problems">Rows with something that can't be used, whether they come in or not.</param>
/// <param name="OffersYes">People marked as agreeing to offers. Zero once the import has ended.</param>
/// <param name="OffersNo">People marked as not wanting them. Zero once the import has ended.</param>
public sealed record CustomerImportCounts(
    int Rows, int Done, int Added, int Filled, int Same, int Archived, int Repeated, int LeftOut, int Problems, int OffersYes, int OffersNo);

/// <param name="State">reading, checked, running, done, stopped or undone.</param>
public sealed record CustomerImportResponse(
    Guid Id,
    string Source,
    string? FileName,
    string State,
    CustomerImportCounts Counts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? UndoneAt,
    string? By);

/// <param name="What">added, filled, same, archived, repeat or left_out. Before the import runs, what will happen. not_reached when it was stopped first.</param>
/// <param name="Problems">bad_phone, bad_email, bad_gst or bad_country for a part that was left out; nobody, plan_limit or not_saved for the whole row.</param>
/// <param name="CustomerId">The customer it is, once we know.</param>
/// <param name="CustomerName">Their name here, when it's someone the brand has.</param>
/// <param name="Fills">What it will add to someone who is here already: name, phone, email, address, business, note, offers or past_orders.</param>
public sealed record CustomerImportRow(
    int Row,
    string? Name,
    string? Phone,
    string? Email,
    string? City,
    string What,
    IReadOnlyList<string> Problems,
    Guid? CustomerId,
    string? CustomerName,
    IReadOnlyList<string> Fills);

public sealed record CustomerImportRows(IReadOnlyList<CustomerImportRow> Items, int Total);

/// <param name="Reason">ordered, app, joined or changed.</param>
public sealed record KeptCustomer(string Name, string Reason);

public sealed record UndoneCustomerImport(int Removed, IReadOnlyList<KeptCustomer> Kept);

/// <summary>
/// Bringing in customers from a file. The panel reads the file and sends its rows; they're tidied up, checked against
/// the customers the brand has, and nothing is saved until someone says so. The server then brings them in by itself,
/// so the page can be closed. What an import added can be undone.
/// </summary>
public static class CustomerImportEndpoints
{
    private const int MaxPeople = 50_000;
    private const int MaxRowsAtOnce = 2000;
    private const int MaxRowNumber = 1_100_000;
    private const int MaxRowsShown = 1000;
    private const int DefaultRowsShown = 50;
    private const int MaxListed = 10;
    private const int MaxFileName = 200;

    /// <summary>The rows of the import <c>i</c>, with what will happen to each, or once it ended what did. Null for one it never got to.</summary>
    private const string RowsSql = """
        (select t.*, case when i.finished_at is null then coalesce(t.outcome, t.plan) else t.outcome end as what
         from public.customer_import_rows t
         where t.import_id = i.id and t.organization_id = i.organization_id) r
        """;

    /// <summary>The groups of rows the panel can ask for. Fixed SQL for a row of <see cref="RowsSql"/>.</summary>
    private static readonly Dictionary<string, string> RowGroups = new(StringComparer.Ordinal)
    {
        ["all"] = "true",
        ["added"] = "r.what in ('new', 'added')",
        ["here"] = "r.what in ('fill', 'filled', 'same', 'archived')",
        ["repeated"] = "r.what = 'repeat'",
        ["problems"] = "r.problems <> '{}'",
    };

    private static readonly string ImportSql = $$"""
        select i.id, i.source, i.file_name, i.state, i.created_at, i.finished_at, i.undone_at, {{CustomerEndpoints.TeamNameSql}},
               n.*
        from public.customer_imports i
        left join auth.users u on u.id = i.created_by
        left join public.organization_memberships m on m.user_id = u.id and m.organization_id = i.organization_id
        cross join lateral (
            select count(*)::int,
                   count(r.outcome)::int,
                   count(*) filter (where {{RowGroups["added"]}})::int,
                   count(*) filter (where r.what in ('fill', 'filled'))::int,
                   count(*) filter (where r.what = 'same')::int,
                   count(*) filter (where r.what = 'archived')::int,
                   count(*) filter (where {{RowGroups["repeated"]}})::int,
                   count(*) filter (where r.what = 'left_out')::int,
                   count(*) filter (where {{RowGroups["problems"]}})::int,
                   count(*) filter (where r.details -> 'offers' = 'true' and r.plan in ('new', 'fill', 'same'))::int,
                   count(*) filter (where r.details -> 'offers' = 'false' and r.plan in ('new', 'fill', 'same'))::int
            from {{RowsSql}}
        ) n
        """;

    public static IEndpointRouteBuilder MapCustomerImportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/customers/imports").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", ListAsync).WithName("ListCustomerImports").RequirePermission("customers:manage");
        group.MapPost("/", StartAsync).WithName("StartCustomerImport").RequirePermission("customers:manage").WithIdempotency();
        group.MapGet("/{id:guid}", GetAsync).WithName("GetCustomerImport").RequirePermission("customers:manage");
        group.MapGet("/{id:guid}/rows", ListRowsAsync).WithName("ListCustomerImportRows").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/rows", AddRowsAsync).WithName("AddCustomerImportRows").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/check", CheckAsync).WithName("CheckCustomerImport").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/start", BringInAsync).WithName("BringInCustomers").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/stop", StopAsync).WithName("StopCustomerImport").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/undo", UndoAsync).WithName("UndoCustomerImport").RequirePermission("customers:manage");
        return app;
    }

    /// <summary>The latest files that were brought in, or are being brought in now.</summary>
    private static async Task<IResult> ListAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            {ImportSql}
            where i.organization_id = @org_id and i.started_at is not null
            order by i.started_at desc
            limit {MaxListed}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var imports = new List<CustomerImportResponse>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            imports.Add(ReadImport(reader));
        }

        return Results.Ok(imports);
    }

    private static async Task<IResult> StartAsync(
        [FromBody] StartCustomerImport request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var source = EndpointHelpers.TrimOrNull(request.Source)?.ToLowerInvariant();
        if (source is not ("spreadsheet" or "shopify"))
        {
            return EndpointHelpers.Invalid(nameof(request.Source), "Choose spreadsheet or shopify.");
        }

        var fileName = EndpointHelpers.TrimOrNull(request.FileName);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            // The file they picked before and didn't bring in goes now.
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                select private.forget_customer_files(@org_id, @user_id);
                insert into public.customer_imports (organization_id, source, file_name, created_by)
                values (@org_id, @source, @file_name, @user_id)
                returning id
                """);
            insert.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("source", NpgsqlDbType.Text, source)
                .AddTyped("file_name", NpgsqlDbType.Varchar, fileName is { Length: > MaxFileName } ? fileName[..MaxFileName] : fileName)
                .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
            Guid id;
            await using (var reader = await insert.ExecuteReaderAsync(cancellationToken))
            {
                await reader.NextResultAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                id = reader.GetGuid(0);
            }

            return Results.Created(
                $"/api/v1/customers/imports/{id}", await FindAsync(connection, transaction, tenant.FarmId.Value, id, cancellationToken));
        }, cancellationToken);
    }

    /// <summary>How far an import is. The panel asks again and again while one runs.</summary>
    private static async Task<IResult> GetAsync(
        Guid id, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await FindAsync(connection, null, tenant.FarmId.Value, id, cancellationToken) is { } import ? Results.Ok(import) : NoImport();
    }

    /// <summary>
    /// The people in a file, in its order. <c>show</c> is all, added, here, repeated or problems. Once an import has
    /// ended, the file's details are gone, so a row has a name only when its customer is still here.
    /// </summary>
    private static async Task<IResult> ListRowsAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        string? show,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!RowGroups.TryGetValue(EndpointHelpers.TrimOrNull(show) ?? "all", out var group))
        {
            return EndpointHelpers.Invalid(nameof(show), $"Choose one of: {string.Join(", ", RowGroups.Keys)}.");
        }

        if (limit is <= 0 or > MaxRowsShown)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxRowsShown}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        await using var command = dataSource.CreateCommand($$"""
            select (select count(*) from {{RowsSql}} where {{group}})::int,
                   p.row_number, coalesce(p.details ->> 'name', c.name), coalesce(p.details ->> 'phone', c.phone),
                   coalesce(p.details ->> 'email', c.email), coalesce(p.details ->> 'city', c.delivery_city),
                   case p.what when 'new' then 'added' when 'fill' then 'filled' else coalesce(p.what, 'not_reached') end,
                   p.problems, c.id, c.name,
                   case when p.outcome is null and p.plan = 'fill' then private.file_fills(c.id, p.details, true) end
            from public.customer_imports i
            left join lateral (
                select r.* from {{RowsSql}}
                where {{group}}
                order by r.row_number
                offset @offset limit @limit
            ) p on true
            left join public.customers c on c.id = p.customer_id and c.organization_id = i.organization_id
            where i.id = @id and i.organization_id = @org_id
            order by p.row_number
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("limit", NpgsqlDbType.Integer, limit ?? DefaultRowsShown);
        var items = new List<CustomerImportRow>();
        var total = -1;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = reader.GetInt32(0);
            if (reader.IsDBNull(1))
            {
                break;
            }

            items.Add(new(
                reader.GetInt32(1),
                Text(reader, 2),
                Text(reader, 3),
                Text(reader, 4),
                Text(reader, 5),
                reader.GetString(6),
                reader.GetFieldValue<string[]>(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8),
                Text(reader, 9),
                reader.IsDBNull(10) ? [] : reader.GetFieldValue<string[]>(10)));
        }

        return total < 0 ? NoImport() : Results.Ok(new CustomerImportRows(items, total));
    }

    /// <summary>Adds rows of the file. A row that was sent before is skipped, so sending some again is safe.</summary>
    private static async Task<IResult> AddRowsAsync(
        Guid id,
        [FromBody] AddCustomerFileRows request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        if (request.Rows is not { Count: > 0 and <= MaxRowsAtOnce } lines)
        {
            return EndpointHelpers.Invalid(nameof(request.Rows), $"Send 1 to {MaxRowsAtOnce} rows at a time.");
        }

        if (lines.Any(line => line is null || line.Row is < 1 or > MaxRowNumber))
        {
            return EndpointHelpers.Invalid(nameof(request.Rows), "Each row needs its row number in the file.");
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            string source, state, country;
            int already;
            await using (var find = EndpointHelpers.Sql(connection, transaction, """
                select i.source, i.state,
                       coalesce((select btrim(f.country::text) from public.facilities f
                                 where f.organization_id = i.organization_id order by f.is_primary desc, f.created_at limit 1), 'IN'),
                       (select count(*) from public.customer_import_rows r where r.import_id = i.id)::int
                from public.customer_imports i
                where i.id = @id and i.organization_id = @org_id
                for update of i
                """))
            {
                find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    return NoImport();
                }

                (source, state, country, already) = (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3));
            }

            if (state != "reading")
            {
                return AlreadyStarted();
            }

            if (already + lines.Count > MaxPeople)
            {
                return EndpointHelpers.Invalid(nameof(request.Rows), $"A file can have up to {MaxPeople:N0} people. Split it into smaller files.");
            }

            var rows = new JsonArray([.. lines.Select(line =>
            {
                var person = CustomerFileRules.Read(line, source == "shopify", country);
                return new JsonObject
                {
                    ["row"] = line.Row,
                    ["details"] = person.Details,
                    ["problems"] = new JsonArray([.. person.Problems.Select(p => (JsonNode)p)]),
                };
            })]);
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_import_rows (import_id, organization_id, row_number, details, phone_key, email, problems, plan)
                select @id, @org_id, t.row, nullif(t.details, 'null'), private.phone_key(t.details ->> 'phone'), t.details ->> 'email', t.problems,
                       case when 'nobody' = any (t.problems) then 'left_out' end
                from jsonb_to_recordset(@rows) as t (row integer, details jsonb, problems text[])
                on conflict (import_id, row_number) do nothing
                """);
            insert.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("rows", NpgsqlDbType.Jsonb, rows.ToJsonString());
            await insert.ExecuteNonQueryAsync(cancellationToken);
            return Results.NoContent();
        }, cancellationToken);
    }

    /// <summary>Works out who is new and who is here already. Nothing about the customers changes.</summary>
    private static async Task<IResult> CheckAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            var moved = await CallAsync(
                connection, transaction, "select private.check_customer_import(@org_id, @id)", orgId, id, cancellationToken);
            return await AnswerAsync(connection, transaction, orgId, id, moved, AlreadyStarted, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Starts bringing them in. The server goes on by itself until every row is done.</summary>
    private static async Task<IResult> BringInAsync(
        Guid id,
        [FromBody] BringInCustomers request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] CustomerImportBell bell,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var result = await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var start = EndpointHelpers.Sql(connection, transaction, """
                update public.customer_imports
                set state = 'running', offers_confirmed = @offers, started_at = now(), created_by = @user_id
                where id = @id and organization_id = @org_id and state = 'checked'
                returning true
                """);
            start.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("offers", NpgsqlDbType.Boolean, request.OffersConfirmed)
                .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
            var moved = await start.ExecuteScalarAsync(cancellationToken) is true;
            return await AnswerAsync(connection, transaction, orgId, id, moved, AlreadyStarted, cancellationToken);
        }, cancellationToken);
        if (EndpointHelpers.IsSuccess(result))
        {
            bell.Ring();
        }

        return result;
    }

    /// <summary>Stops a running import. Everyone who came in stays.</summary>
    private static async Task<IResult> StopAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            // It may have finished a moment ago. That's no mistake, so the answer is how it ended.
            await CallAsync(connection, transaction, "select private.stop_customer_import(@org_id, @id)", orgId, id, cancellationToken);
            return await AnswerAsync(connection, transaction, orgId, id, true, AlreadyStarted, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>Takes out the customers an import added. Anyone who ordered or was changed since then stays, and so does what it filled in.</summary>
    private static async Task<IResult> UndoAsync(
        Guid id,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            if (await FindAsync(connection, transaction, orgId, id, cancellationToken) is not { } import)
            {
                return NoImport();
            }

            if (import.State is not ("done" or "stopped"))
            {
                return CantUndo(import.State);
            }

            await using var undo = EndpointHelpers.Sql(
                connection, transaction, "select u.name, u.reason from private.undo_customer_import(@org_id, @id) u");
            undo.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);
            var kept = new List<KeptCustomer>();
            var removed = 0;
            try
            {
                await using var reader = await undo.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.IsDBNull(1))
                    {
                        removed++;
                    }
                    else
                    {
                        kept.Add(new(reader.GetString(0), reader.GetString(1)));
                    }
                }
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.NoDataFound)
            {
                // Someone else undid it a moment before.
                return CantUndo("undone");
            }

            return Results.Ok(new UndoneCustomerImport(removed, kept));
        }, cancellationToken);
    }

    private static async Task<bool> CallAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, sql);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<IResult> AnswerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid id,
        bool moved,
        Func<IResult> refused,
        CancellationToken cancellationToken) =>
        await FindAsync(connection, transaction, orgId, id, cancellationToken) is not { } import ? NoImport()
            : moved ? Results.Ok(import)
            : refused();

    private static async Task<CustomerImportResponse?> FindAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid orgId, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"{ImportSql} where i.id = @id and i.organization_id = @org_id", connection, transaction);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadImport(reader) : null;
    }

    private static CustomerImportResponse ReadImport(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        Text(reader, 2),
        reader.GetString(3),
        new CustomerImportCounts(
            reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13),
            reader.GetInt32(14), reader.GetInt32(15), reader.GetInt32(16), reader.GetInt32(17), reader.GetInt32(18)),
        reader.GetFieldValue<DateTimeOffset>(4),
        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        Text(reader, 7));

    private static string? Text(NpgsqlDataReader reader, int at) =>
        reader.IsDBNull(at) ? null : EndpointHelpers.TrimOrNull(reader.GetString(at));

    private static IResult NoImport() => EndpointHelpers.NotFound("Import not found.");

    private static IResult AlreadyStarted() => Results.Problem(
        title: "Already started",
        detail: "This file was already checked or brought in. Choose the file again.",
        statusCode: StatusCodes.Status409Conflict);

    private static IResult CantUndo(string state) => Results.Problem(
        title: state == "undone" ? "Already undone" : "Not finished yet",
        detail: state == "undone" ? "This import was undone." : "Stop this import first, or wait until it finishes.",
        statusCode: StatusCodes.Status409Conflict);
}
