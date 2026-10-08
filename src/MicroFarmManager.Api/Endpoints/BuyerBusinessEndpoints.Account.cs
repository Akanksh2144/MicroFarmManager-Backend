using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

public static partial class BuyerBusinessEndpoints
{
    /// <param name="SignInDeleted">False when the same sign-in also works for a farm, so only the Tatsoi side went.</param>
    public sealed record DeleteAccountResponse(bool SignInDeleted);

    public static IEndpointRouteBuilder MapBuyerAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapDelete("/api/v1/buyer/account", DeleteAccountAsync).RequireAuthorization().WithName("DeleteBuyerAccount");
        return app;
    }

    /// <summary>
    /// Takes the caller off their business and deletes their sign-in. Orders, invoices and the business's links
    /// to farms stay, since farms keep them for their records. The last member closing a business also ends its
    /// standing orders and open invites. Retrying after a failed sign-in deletion only retries that step.
    /// </summary>
    private static async Task<IResult> DeleteAccountAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] IAuthUserAdmin authUsers,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        bool worksForFarm;
        await using (var farm = EndpointHelpers.Sql(conn, tx, """
            select exists (select 1 from public.organization_memberships where user_id = @user_id)
                or exists (select 1 from public.platform_admins where user_id = @user_id)
            """))
        {
            farm.Parameters.AddWithValue("user_id", userId);
            worksForFarm = (bool)(await farm.ExecuteScalarAsync(cancellationToken))!;
        }

        if (!worksForFarm && !authUsers.IsConfigured)
        {
            return Results.Problem(
                "Deleting accounts isn’t available right now. Try again later.", statusCode: StatusCodes.Status503ServiceUnavailable, title: "Not available");
        }

        if (await BuyerAccess.LoadAsync(conn, tx, user, cancellationToken) is { } member)
        {
            await LockBusinessAsync(conn, tx, member.BusinessId, cancellationToken);
            long others;
            await using (var count = EndpointHelpers.Sql(conn, tx, """
                select count(*) from public.buyer_business_members
                where business_id = @business_id and status = 'active' and id <> @member_id
                """))
            {
                count.Parameters.AddWithValue("business_id", member.BusinessId);
                count.Parameters.AddWithValue("member_id", member.MemberId);
                others = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
            }

            if (member.IsAdmin && others > 0 && await AdminCountAsync(conn, tx, member.BusinessId, cancellationToken) <= 1)
            {
                return Results.Problem(
                    "Make someone else an admin first, so your team can keep ordering.", statusCode: StatusCodes.Status409Conflict, title: "Last admin");
            }

            if (others == 0)
            {
                await using var close = EndpointHelpers.Sql(conn, tx, """
                    delete from public.buyer_standing_orders where buyer_business_id = @business_id;
                    update public.buyer_business_members set status = 'removed'
                    where business_id = @business_id and status = 'invited';
                    """);
                close.Parameters.AddWithValue("business_id", member.BusinessId);
                await close.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using (var leave = EndpointHelpers.Sql(conn, tx, """
            update public.buyer_order_approvals
            set status = 'withdrawn', decided_by = @user_id, decided_at = now()
            where placed_by = @user_id and status = 'pending';
            update public.buyer_business_members
            set status = 'removed', user_id = null, name = null, invited_email = null
            where user_id = @user_id;
            delete from public.buyer_push_tokens where user_id = @user_id;
            delete from public.buyer_notification_prefs where user_id = @user_id;
            delete from public.buyer_stock_watches where user_id = @user_id;
            delete from public.buyer_statement_sends where user_id = @user_id;
            """))
        {
            leave.Parameters.AddWithValue("user_id", userId);
            await leave.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        if (worksForFarm)
        {
            return Results.Ok(new DeleteAccountResponse(SignInDeleted: false));
        }

        return await authUsers.DeleteAsync(userId, cancellationToken) == AuthUserDeleteResult.Deleted
            ? Results.Ok(new DeleteAccountResponse(SignInDeleted: true))
            : Results.Problem(
                "You’re off the business, but your sign-in couldn’t be deleted. Try again in a moment.",
                statusCode: StatusCodes.Status502BadGateway,
                title: "Sign-in not deleted");
    }
}
