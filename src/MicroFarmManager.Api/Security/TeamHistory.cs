using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>What happened, as public.team_history stores it.</summary>
public static class TeamEvents
{
    public const string PersonAdded = "person_added";
    public const string PersonJoined = "person_joined";
    public const string PersonPaused = "person_paused";
    public const string PersonBroughtBack = "person_brought_back";
    public const string PersonRemoved = "person_removed";
    public const string PersonLeft = "person_left";
    public const string InviteRenewed = "invite_renewed";
    public const string InviteCancelled = "invite_cancelled";
    public const string WorkGiven = "work_given";
    public const string AccessChanged = "access_changed";
    public const string RoleMade = "role_made";
    public const string RoleChanged = "role_changed";
    public const string RoleSwitchedOff = "role_switched_off";
    public const string RoleSwitchedOn = "role_switched_on";
}

/// <summary>What someone could do before and after a change, and the names of the roles that gave it.</summary>
public sealed record AccessChange(
    IReadOnlyCollection<string> RolesBefore,
    IReadOnlyCollection<string> RolesAfter,
    IReadOnlySet<string> Before,
    IReadOnlySet<string> After)
{
    public static readonly AccessChange None = new([], [], new HashSet<string>(), new HashSet<string>());

    public string[] Gained => After.Where(code => !Before.Contains(code)).Order(StringComparer.Ordinal).ToArray();

    public string[] Lost => Before.Where(code => !After.Contains(code)).Order(StringComparer.Ordinal).ToArray();

    public bool IsNothing => Gained.Length == 0 && Lost.Length == 0 && RolesBefore.Order().SequenceEqual(RolesAfter.Order());
}

/// <summary>Someone's open work that went to another person.</summary>
public sealed record WorkGiven(string To, int Tasks, int Deliveries);

/// <summary>
/// Adds one line to the brand's team history, in the same transaction as the change. Names are
/// read here, so a line still reads right after someone leaves. For a removal, call it first.
/// </summary>
public static class TeamHistory
{
    public static Task AddPersonAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid? actorId,
        string kind, Guid membershipId, AccessChange change, CancellationToken cancellationToken) =>
        AddAsync(connection, transaction, organizationId, actorId, kind, membershipId, null, change, null, cancellationToken);

    public static Task AddWorkAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid? actorId,
        Guid membershipId, WorkGiven work, CancellationToken cancellationToken) =>
        AddAsync(connection, transaction, organizationId, actorId, TeamEvents.WorkGiven, membershipId, null, AccessChange.None, work, cancellationToken);

    public static Task AddRoleAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid? actorId,
        string kind, Guid roleId, AccessChange change, CancellationToken cancellationToken) =>
        AddAsync(connection, transaction, organizationId, actorId, kind, null, roleId, change, null, cancellationToken);

    private static async Task AddAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, Guid? actorId,
        string kind, Guid? membershipId, Guid? roleId, AccessChange change, WorkGiven? work, CancellationToken cancellationToken)
    {
        await using var add = EndpointHelpers.Sql(connection, transaction, """
            with names as (
                select m.id, m.user_id, coalesce(nullif(btrim(m.display_name), ''), split_part(m.invited_email, '@', 1)) as name
                from public.organization_memberships m
                where m.organization_id = @org_id
            )
            insert into public.team_history (
                organization_id, kind, membership_id, person_name, role_id, role_name,
                roles_before, roles_after, gained, lost, given_to_name, given_tasks, given_deliveries, actor_user_id, actor_name)
            values (
                @org_id, @kind,
                @membership_id, (select name from names where id = @membership_id),
                @role_id, (select r.name from public.roles r where r.id = @role_id and r.organization_id = @org_id),
                @roles_before, @roles_after, @gained, @lost, @given_to, @given_tasks, @given_deliveries,
                @actor_id, (select name from names where user_id = @actor_id));
            """);
        add.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("kind", NpgsqlDbType.Text, kind)
            .AddTyped("membership_id", NpgsqlDbType.Uuid, membershipId)
            .AddTyped("role_id", NpgsqlDbType.Uuid, roleId)
            .AddTyped("roles_before", NpgsqlDbType.Array | NpgsqlDbType.Text, change.RolesBefore.ToArray())
            .AddTyped("roles_after", NpgsqlDbType.Array | NpgsqlDbType.Text, change.RolesAfter.ToArray())
            .AddTyped("gained", NpgsqlDbType.Array | NpgsqlDbType.Text, change.Gained)
            .AddTyped("lost", NpgsqlDbType.Array | NpgsqlDbType.Text, change.Lost)
            .AddTyped("given_to", NpgsqlDbType.Text, work?.To)
            .AddTyped("given_tasks", NpgsqlDbType.Integer, work?.Tasks)
            .AddTyped("given_deliveries", NpgsqlDbType.Integer, work?.Deliveries)
            .AddTyped("actor_id", NpgsqlDbType.Uuid, actorId);
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
