using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// One person saved twice: who may be, the two side by side, and joining them. Nobody is ever joined by itself,
/// and joining can't be undone.
/// </summary>
public static partial class CustomerEndpoints
{
    private static readonly string[] JoinDetails = ["name", "phone", "email", "address"];

    private static void MapJoinRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/twins", ListTwinsAsync).WithName("ListCustomerTwins").RequirePermission("customers:manage");
        group.MapPut("/twins/apart", KeepApartAsync).WithName("KeepCustomersApart").RequirePermission("customers:manage");
        group.MapGet("/{id:guid}/beside/{otherId:guid}", GetBesideAsync).WithName("GetCustomersBeside").RequirePermission("customers:manage");
        group.MapPost("/{id:guid}/join", JoinAsync).WithName("JoinCustomers").RequirePermission("customers:manage");
    }

    /// <summary>Customers who share a phone or email, in pairs, with the one to keep first. A limit of 0 only counts them.</summary>
    private static async Task<IResult> ListTwinsAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (limit is < 0 or > MaxCustomerPage)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 0 and {MaxCustomerPage}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        var orgId = tenant.FarmId.Value;
        var pairs = new List<(Guid Keep, Guid Other, bool SamePhone, bool SameEmail)>();
        var total = 0;
        await using (var command = dataSource.CreateCommand("""
            with twins as materialized (
                select t.*, row_number() over () as place from private.customer_twins(@org_id) t
            )
            select (select count(*) from twins)::int, p.keep_id, p.other_id, p.same_phone, p.same_email
            from (select 1) one
            left join lateral (select * from twins t order by t.place offset @offset limit @limit) p on true
            order by p.place
            """))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
                .AddTyped("limit", NpgsqlDbType.Integer, limit ?? DefaultCustomerPage);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                total = reader.GetInt32(0);
                if (!reader.IsDBNull(1))
                {
                    pairs.Add((reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetBoolean(4)));
                }
            }
        }

        var people = await ReadSidesAsync(
            http, dataSource, orgId, permissions, [.. pairs.SelectMany(p => new[] { p.Keep, p.Other }).Distinct()], cancellationToken);
        var items = pairs
            .Where(p => people.ContainsKey(p.Keep) && people.ContainsKey(p.Other))
            .Select(p => new CustomerTwins(people[p.Keep], people[p.Other], p.SamePhone, p.SameEmail))
            .ToList();
        return Results.Ok(new CustomerTwinList(items, total));
    }

    /// <summary>Two customers side by side, before joining them.</summary>
    private static async Task<IResult> GetBesideAsync(
        Guid id,
        Guid otherId,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        if (id == otherId)
        {
            return SameCustomer();
        }

        var people = await ReadSidesAsync(http, dataSource, tenant.FarmId.Value, permissions, [id, otherId], cancellationToken);
        return people.TryGetValue(id, out var keep) && people.TryGetValue(otherId, out var other)
            ? Results.Ok(new CustomersBeside(keep, other))
            : EndpointHelpers.NotFound("One of these customers isn't here any more.");
    }

    private static async Task<Dictionary<Guid, CustomerSide>> ReadSidesAsync(
        HttpContext http,
        NpgsqlDataSource dataSource,
        Guid orgId,
        IPermissionChecker permissions,
        Guid[] ids,
        CancellationToken cancellationToken)
    {
        var people = new Dictionary<Guid, CustomerSide>();
        if (ids.Length == 0)
        {
            return people;
        }

        await using var command = dataSource.CreateCommand($"""
            with {PeopleSql}
            select p.id, p.name, p.company_name, p.phone, p.email, p.delivery_address_line1, p.delivery_address_line2, p.delivery_city,
                   p.delivery_state_province, p.delivery_postal_code, p.delivery_country, p.orders, p.spent, p.owed, btrim(p.currency),
                   p.last_on, o.agreed,
                   exists (select 1 from public.app_customer_farm_links l where l.customer_id = p.id and l.organization_id = @org_id),
                   p.created_at, p.is_active
            from people p
            left join private.customer_offers(@org_id, @only) o on o.customer_id = p.id
            """);
        await BindPeopleAsync(
            command.Parameters, http, orgId, await permissions.HasPermissionAsync("orders:view", cancellationToken), ids, cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            people[reader.GetGuid(0)] = new CustomerSide(
                reader.GetGuid(0), reader.GetString(1), Text(reader, 2), Text(reader, 3), Text(reader, 4), Text(reader, 5), Text(reader, 6),
                Text(reader, 7), Text(reader, 8), Text(reader, 9), reader.GetString(10), reader.GetInt32(11), reader.GetDecimal(12),
                reader.GetDecimal(13), reader.GetString(14),
                reader.IsDBNull(15) ? null : reader.GetFieldValue<DateOnly>(15),
                reader.IsDBNull(16) ? null : reader.GetBoolean(16),
                reader.GetBoolean(17), reader.GetFieldValue<DateTimeOffset>(18), reader.GetBoolean(19));
        }

        return people;
    }

    /// <summary>Says that two customers are two people, so nobody is asked about them again, or takes that back.</summary>
    private static Task<IResult> KeepApartAsync(
        [FromBody] KeepCustomersApartRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        if (request.CustomerId == request.OtherId)
        {
            return Task.FromResult(SameCustomer());
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var save = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customers_kept_apart (organization_id, customer_id, other_customer_id, apart, decided_by)
                select a.organization_id, least(a.id, b.id), greatest(a.id, b.id), @apart, @user_id
                from public.customers a
                join public.customers b on b.id = @other_id and b.organization_id = a.organization_id and b.joined_into is null
                where a.id = @customer_id and a.organization_id = @org_id and a.joined_into is null
                on conflict (customer_id, other_customer_id) do update
                set apart = excluded.apart, decided_by = excluded.decided_by, decided_at = now()
                """);
            save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("customer_id", NpgsqlDbType.Uuid, request.CustomerId)
                .AddTyped("other_id", NpgsqlDbType.Uuid, request.OtherId)
                .AddTyped("apart", NpgsqlDbType.Boolean, request.Apart)
                .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
            return await save.ExecuteNonQueryAsync(cancellationToken) == 0
                ? EndpointHelpers.NotFound("One of these customers isn't here any more.")
                : Results.NoContent();
        }, cancellationToken);
    }

    /// <summary>
    /// Moves everything <c>otherId</c> has to this customer. <c>take</c> says which details to use from the other one: name,
    /// phone, email or address. A detail only one of them has is kept either way.
    /// </summary>
    private static Task<IResult> JoinAsync(
        Guid id,
        [FromBody] JoinCustomersRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var take = request.Take?.Distinct().ToArray() ?? [];
        if (take.Any(detail => !JoinDetails.Contains(detail)))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.Take), $"Choose from: {string.Join(", ", JoinDetails)}."));
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var join = EndpointHelpers.Sql(connection, transaction, "select private.join_customers(@org_id, @id, @other_id, @take)");
            join.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("id", NpgsqlDbType.Uuid, id)
                .AddTyped("other_id", NpgsqlDbType.Uuid, request.OtherId)
                .AddTyped("take", NpgsqlDbType.Array | NpgsqlDbType.Text, take);
            return await join.ExecuteScalarAsync(cancellationToken) switch
            {
                "joined" => Results.Ok(new JoinedCustomer(id)),
                "same" => SameCustomer(),
                "two_logins" => Results.Problem(
                    title: "Both have their own login",
                    detail: "Both of them sign in to an app with their own account, so they can't be joined.",
                    statusCode: StatusCodes.Status409Conflict,
                    extensions: new Dictionary<string, object?> { ["code"] = "two_logins" }),
                _ => EndpointHelpers.NotFound("One of these customers isn't here any more."),
            };
        }, cancellationToken);
    }

    private static IResult SameCustomer() => EndpointHelpers.Invalid("OtherId", "Choose two different customers.");
}

/// <param name="Offers">Whether they agreed to offers on WhatsApp. Null when nobody asked them.</param>
/// <param name="HasLogin">They have an account in an app. Two who both do can't be joined.</param>
public sealed record CustomerSide(
    Guid Id,
    string Name,
    string? CompanyName,
    string? Phone,
    string? Email,
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? StateProvince,
    string? PostalCode,
    string Country,
    int Orders,
    decimal Spent,
    decimal Owed,
    string Currency,
    DateOnly? LastOrderOn,
    bool? Offers,
    bool HasLogin,
    DateTimeOffset AddedAt,
    bool IsActive);

/// <param name="Keep">The one with more orders, or the older one.</param>
public sealed record CustomerTwins(CustomerSide Keep, CustomerSide Other, bool SamePhone, bool SameEmail);

public sealed record CustomerTwinList(IReadOnlyList<CustomerTwins> Items, int Total);

public sealed record CustomersBeside(CustomerSide Keep, CustomerSide Other);

public sealed record KeepCustomersApartRequest(Guid CustomerId, Guid OtherId, bool Apart);

/// <param name="Take">Which details to use from the other one: name, phone, email or address.</param>
public sealed record JoinCustomersRequest(Guid OtherId, IReadOnlyList<string>? Take);

public sealed record JoinedCustomer(Guid Id);
