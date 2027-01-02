using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// The people who run this product, from the <c>platform_admins</c> list. It's read on every request, so someone who's taken
/// off the list is out at once. Being the owner of a brand gives nobody access here.
/// </summary>
internal static class PlatformTeam
{
    public const string IsMemberSql = "exists (select 1 from public.platform_admins t where t.user_id = @user_id)";

    public static RouteGroupBuilder RequirePlatformTeam(this RouteGroupBuilder group) => group.RequireAuthorization().AddEndpointFilter(async (context, next) =>
    {
        var http = context.HttpContext;
        if (OrganizationAuthorization.CallerId(http.User) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var find = http.RequestServices.GetRequiredService<NpgsqlDataSource>().CreateCommand($"select {IsMemberSql}");
        find.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        return await find.ExecuteScalarAsync(http.RequestAborted) is true
            ? await next(context)
            : Results.Problem(title: "Permission denied", detail: "Only our own team can open this.", statusCode: StatusCodes.Status403Forbidden);
    });
}
