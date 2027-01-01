using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The brand's roles: the ready-made ones, which never change, and its own. Changing a role
/// changes what everyone who has it can do, from their next click.
/// </summary>
public static class RoleEndpoints
{
    public const int NameMaxLength = 40;
    public const int DescriptionMaxLength = 200;

    /// <summary>Names the ready-made roles use, so a brand's own role can't be mistaken for one.</summary>
    private static readonly HashSet<string> TakenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Owner", "Manager", "Packer", "Customer support", "Products and stock", "Accountant", "Rider", "Viewer",
    };

    /// <summary>The order people see ready-made roles in. A brand's own come after, by name.</summary>
    private static readonly string[] ReadyMadeOrder =
        ["owner", "manager", "packer", "support", "products", "accountant", "driver", "viewer", "grower", "harvester"];

    public static IEndpointRouteBuilder MapRoleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization/roles").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", ListAsync)
            .WithName("ListRoles")
            .RequirePermission("roles:view", "roles:manage", "staff:view", "staff:invite", "staff:manage_roles")
            .Produces<RoleResponse[]>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/", MakeAsync)
            .WithName("MakeRole")
            .RequirePermission("roles:manage")
            .Produces<RoleResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPatch("/{id:guid}", ChangeAsync)
            .WithName("ChangeRole")
            .RequirePermission("roles:manage")
            .Produces<RoleResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        return app;
    }

    private static async Task<IResult> ListAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await conn.BeginTransactionAsync(cancellationToken);
        var roles = await LoadAsync(conn, transaction, tenant.FarmId.Value, null, cancellationToken);
        return Results.Ok(roles
            .OrderBy(r => Array.IndexOf(ReadyMadeOrder, r.Code) is var place and >= 0 && r.IsReadyMade ? place : int.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(RoleResponse.From)
            .ToArray());
    }

    private static Task<IResult> MakeAsync(
        MakeRoleRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        var areas = request.Areas ?? [];
        if (Problem(request.Name, request.Description, areas) is { } problem)
        {
            return Task.FromResult(problem);
        }

        return SaveAsync(dataSource, tenant, user, async (conn, tx, orgId, callerId, mayGive) =>
        {
            // Starting from another role keeps the access the editor has no row for.
            IReadOnlySet<string> start = new HashSet<string>();
            if (request.CopyOf is { } copyOf)
            {
                var copied = (await LoadAsync(conn, tx, orgId, copyOf, cancellationToken)).SingleOrDefault();
                if (copied is null)
                {
                    return EndpointHelpers.Invalid(nameof(request.CopyOf), "That role isn't there any more.");
                }

                if (copied.Code == TeamAuthorization.OwnerRole)
                {
                    return EndpointHelpers.Invalid(nameof(request.CopyOf), "The Owner role can't be copied. Make the person an owner instead.");
                }

                start = copied.Permissions;
            }

            var permissions = MemberAccess.Change(start, areas);
            if (NotAllowed(permissions, new HashSet<string>(), mayGive) is { } refused)
            {
                return refused;
            }

            var id = Guid.NewGuid();
            await using (var make = EndpointHelpers.Sql(conn, tx, """
                insert into public.roles (id, organization_id, code, name, description, updated_by_user_id)
                values (@id, @org_id, @code, @name, @description, @caller_id);
                """))
            {
                make.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("code", NpgsqlDbType.Text, $"own_{id:N}")
                    .AddTyped("name", NpgsqlDbType.Text, request.Name!.Trim())
                    .AddTyped("description", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(request.Description))
                    .AddTyped("caller_id", NpgsqlDbType.Uuid, callerId);
                await make.ExecuteNonQueryAsync(cancellationToken);
            }

            await SetPermissionsAsync(conn, tx, orgId, id, permissions, cancellationToken);
            await TeamHistory.AddRoleAsync(conn, tx, orgId, callerId, TeamEvents.RoleMade, id,
                AccessChange.None with { After = permissions }, cancellationToken);
            var made = (await LoadAsync(conn, tx, orgId, id, cancellationToken)).Single();
            return Results.Created($"/api/v1/organization/roles/{id}", RoleResponse.From(made));
        }, cancellationToken);
    }

    private static Task<IResult> ChangeAsync(
        Guid id,
        ChangeRoleRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken) =>
        SaveAsync(dataSource, tenant, user, async (conn, tx, orgId, callerId, mayGive) =>
        {
            // Whoever is being given this role right now waits for this, or this waits for them.
            await using (var hold = EndpointHelpers.Sql(conn, tx, "select id from public.roles where id = @id and organization_id = @org_id for update;"))
            {
                hold.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await hold.ExecuteNonQueryAsync(cancellationToken);
            }

            if ((await LoadAsync(conn, tx, orgId, id, cancellationToken)).SingleOrDefault() is not { } role)
            {
                return Results.NotFound();
            }

            if (role.IsReadyMade)
            {
                return Conflict("Ready-made roles can't be changed. Copy it and change the copy.");
            }

            var name = request.Name ?? role.Name;
            var description = request.Description ?? role.Description;
            var areas = request.Areas ?? [];
            if (Problem(name, description, areas) is { } problem)
            {
                return problem;
            }

            var isActive = request.IsActive ?? role.IsActive;
            if (!isActive && role.IsActive && role.People > 0)
            {
                return Conflict(role.People == 1
                    ? "1 person has this role. Give them another role first."
                    : $"{role.People} people have this role. Give them another role first.");
            }

            var permissions = MemberAccess.Change(role.Permissions, areas);
            if (NotAllowed(permissions, role.Permissions, mayGive) is { } refused)
            {
                return refused;
            }

            await using (var change = EndpointHelpers.Sql(conn, tx, """
                update public.roles
                set name = @name, description = @description, is_active = @is_active, updated_by_user_id = @caller_id
                where id = @id and organization_id = @org_id;
                """))
            {
                change.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, id)
                    .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("name", NpgsqlDbType.Text, name.Trim())
                    .AddTyped("description", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(description))
                    .AddTyped("is_active", NpgsqlDbType.Boolean, isActive)
                    .AddTyped("caller_id", NpgsqlDbType.Uuid, callerId);
                await change.ExecuteNonQueryAsync(cancellationToken);
            }

            await SetPermissionsAsync(conn, tx, orgId, id, permissions, cancellationToken);
            var access = AccessChange.None with { Before = role.Permissions, After = permissions };
            if (!access.IsNothing || name.Trim() != role.Name || EndpointHelpers.TrimOrNull(description) != role.Description)
            {
                await TeamHistory.AddRoleAsync(conn, tx, orgId, callerId, TeamEvents.RoleChanged, id, access, cancellationToken);
            }

            if (isActive != role.IsActive)
            {
                await TeamHistory.AddRoleAsync(conn, tx, orgId, callerId,
                    isActive ? TeamEvents.RoleSwitchedOn : TeamEvents.RoleSwitchedOff, id, AccessChange.None, cancellationToken);
            }

            return Results.Ok(RoleResponse.From((await LoadAsync(conn, tx, orgId, id, cancellationToken)).Single()));
        }, cancellationToken);

    private delegate Task<IResult> RoleWork(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid callerId, IReadOnlySet<string> mayGive);

    private static async Task<IResult> SaveAsync(
        NpgsqlDataSource dataSource, ITenantContext tenant, ClaimsPrincipal user, RoleWork work, CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } callerId)
        {
            return Results.Unauthorized();
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, callerId, async (conn, tx) =>
        {
            var mayGive = await TeamAuthorization.GetCallerPermissionsAsync(conn, tx, orgId, callerId, cancellationToken);
            try
            {
                return await work(conn, tx, orgId, callerId, mayGive);
            }
            catch (PostgresException exception) when (exception.ConstraintName == "uq_roles_org_own_name")
            {
                return EndpointHelpers.Invalid(nameof(MakeRoleRequest.Name), "You already have a role with this name.");
            }
        }, cancellationToken);
    }

    private static IResult Conflict(string detail) => Results.Problem(title: "Conflict", detail: detail, statusCode: StatusCodes.Status409Conflict);

    private static IResult? Problem(string? name, string? description, IReadOnlyDictionary<string, string> areas)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > NameMaxLength)
        {
            return EndpointHelpers.Invalid(nameof(MakeRoleRequest.Name), $"Give the role a name of up to {NameMaxLength} letters.");
        }

        if (TakenNames.Contains(name.Trim()))
        {
            return EndpointHelpers.Invalid(nameof(MakeRoleRequest.Name), "A ready-made role has this name. Pick another.");
        }

        if (description?.Trim().Length > DescriptionMaxLength)
        {
            return EndpointHelpers.Invalid(nameof(MakeRoleRequest.Description), $"Use up to {DescriptionMaxLength} letters.");
        }

        return MemberAccess.ValidateAreas(areas)?.ToResult();
    }

    private static IResult? NotAllowed(IReadOnlySet<string> wanted, IReadOnlySet<string> already, IReadOnlySet<string> mayGive)
    {
        if (wanted.Count == 0)
        {
            return EndpointHelpers.Invalid(nameof(MakeRoleRequest.Areas), "Pick at least one thing this role can do.");
        }

        return wanted.All(code => already.Contains(code) || mayGive.Contains(code))
            ? null
            : Results.Problem(
                title: "Forbidden",
                detail: "You can't give access you don't have yourself.",
                statusCode: StatusCodes.Status403Forbidden);
    }

    private static async Task SetPermissionsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid roleId, IReadOnlySet<string> permissions, CancellationToken cancellationToken)
    {
        await using var set = EndpointHelpers.Sql(conn, tx, """
            delete from public.role_permissions rp
            using public.permissions p
            where rp.role_id = @role_id and rp.organization_id = @org_id and p.id = rp.permission_id and p.code <> all (@codes);
            insert into public.role_permissions (organization_id, role_id, permission_id)
            select @org_id, @role_id, p.id from public.permissions p where p.code = any (@codes)
            on conflict (role_id, permission_id) do nothing;
            """);
        set.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("role_id", NpgsqlDbType.Uuid, roleId)
            .AddTyped("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, permissions.ToArray());
        await set.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Roles that are on, and the brand's own that are off. Growing roles a brand doesn't use stay hidden.</summary>
    private static async Task<List<RoleRow>> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid? id, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(conn, tx, """
            select r.id, r.code::text, r.name, r.description, r.is_system, r.is_active,
                   array(select p.code::text
                         from public.role_permissions rp
                         join public.permissions p on p.id = rp.permission_id
                         where rp.role_id = r.id and rp.organization_id = r.organization_id),
                   (select count(*)::int from public.membership_roles mr where mr.role_id = r.id and mr.organization_id = r.organization_id)
            from public.roles r
            where r.organization_id = @org_id
              and (r.is_active or not r.is_system)
              and (@id is null or r.id = @id);
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, id);

        var roles = new List<RoleRow>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            roles.Add(new RoleRow(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.GetFieldValue<string[]>(6).ToHashSet(StringComparer.Ordinal),
                reader.GetInt32(7)));
        }

        return roles;
    }
}

internal sealed record RoleRow(
    Guid Id, string Code, string Name, string? Description, bool IsReadyMade, bool IsActive, HashSet<string> Permissions, int People);

/// <param name="Areas">A level for each access area. An area left out is off, or as the copied role has it.</param>
/// <param name="CopyOf">The role to start from, for "Copy and change".</param>
public sealed record MakeRoleRequest(string? Name, string? Description = null, Dictionary<string, string>? Areas = null, Guid? CopyOf = null);

/// <summary>Only what's sent changes. An empty description removes it.</summary>
public sealed record ChangeRoleRequest(
    string? Name = null, string? Description = null, Dictionary<string, string>? Areas = null, bool? IsActive = null);

/// <param name="IsReadyMade">Made by us for every brand. It can be copied, and never changed.</param>
/// <param name="People">How many people have it.</param>
public sealed record RoleResponse(
    Guid Id, string Code, string Name, string? Description, bool IsReadyMade, bool IsActive, int People, Dictionary<string, string> Areas)
{
    internal static RoleResponse From(RoleRow role) => new(
        role.Id, role.Code, role.Name, role.Description, role.IsReadyMade, role.IsActive, role.People,
        role.Code == TeamAuthorization.OwnerRole ? MemberAccess.FullLevels() : MemberAccess.LevelsOf(role.Permissions));
}
