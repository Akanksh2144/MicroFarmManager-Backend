using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Push;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What each buyer-app user wants to be told and where: which kinds of push, a WhatsApp copy of
/// alerts on a number they give, and a monthly emailed statement. Channels whose outside service
/// is not set up report themselves unavailable so the app can hide them.
/// </summary>
public static class BuyerNotificationEndpoints
{
    private static readonly string[] Kinds = BuyerNoticeKinds.All;

    /// <param name="PushOff">Notice kinds to leave out: order, money, approval, surplus, price, farm.</param>
    /// <param name="WhatsappPhone">Where WhatsApp alerts go; Indian mobiles may be given without +91.</param>
    public sealed record UpdateRequest(string[]? PushOff, bool? Whatsapp, string? WhatsappPhone, bool? EmailStatements);

    public static IEndpointRouteBuilder MapBuyerNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer/notification-prefs").RequireAuthorization();
        group.MapGet("/", GetAsync).WithName("GetMyNotificationPrefs");
        group.MapPut("/", UpdateAsync).WithName("UpdateMyNotificationPrefs");
        return app;
    }

    private static async Task<IResult> GetAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITatsoiWhatsApp whatsApp,
        [FromServices] IEmailSender email,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return Results.Ok(await LoadAsync(conn, userId, whatsApp, email, cancellationToken));
    }

    private static async Task<IResult> UpdateAsync(
        ClaimsPrincipal user,
        [FromBody] UpdateRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITatsoiWhatsApp whatsApp,
        [FromServices] IEmailSender email,
        CancellationToken cancellationToken)
    {
        if (OrganizationAuthorization.CallerId(user) is not { } userId)
        {
            return Results.Unauthorized();
        }

        string[]? pushOff = null;
        if (request.PushOff is { } off)
        {
            if (off.FirstOrDefault(k => !Kinds.Contains(k)) is { } unknown)
            {
                return EndpointHelpers.Invalid("pushOff", $"'{unknown}' is not a kind of notice. Use {string.Join(", ", Kinds)}.");
            }

            pushOff = off.Distinct().Order(StringComparer.Ordinal).ToArray();
        }

        string? phone = null;
        var phoneGiven = request.WhatsappPhone is not null;
        if (phoneGiven && request.WhatsappPhone!.Trim().Length > 0)
        {
            phone = TatsoiWhatsApp.NormalizePhone(request.WhatsappPhone);
            if (phone is null)
            {
                return EndpointHelpers.Invalid("whatsappPhone", "Enter a WhatsApp number with its country code, like +91 98765 43210.");
            }
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        var current = await LoadAsync(conn, userId, whatsApp, email, cancellationToken);
        var nextPhone = phoneGiven ? phone : current.WhatsappPhone;
        var nextWhatsapp = request.Whatsapp ?? current.Whatsapp;
        if (nextWhatsapp && nextPhone is null)
        {
            if (request.Whatsapp == true)
            {
                return EndpointHelpers.Invalid("whatsappPhone", "Add the WhatsApp number alerts should go to.");
            }

            nextWhatsapp = false;
        }

        if (request.Whatsapp == true && !whatsApp.Configured)
        {
            return EndpointHelpers.Invalid("whatsapp", "WhatsApp alerts are not available yet.");
        }

        if (request.EmailStatements == true && !email.Configured)
        {
            return EndpointHelpers.Invalid("emailStatements", "Emailed statements are not available yet.");
        }

        if (request.EmailStatements == true && current.Email is null)
        {
            return EndpointHelpers.Invalid("emailStatements", "Your account has no email address to send statements to.");
        }

        await using (var cmd = new NpgsqlCommand("""
            insert into public.buyer_notification_prefs (user_id, push_off, whatsapp, whatsapp_phone, email_statements)
            values (@user_id, @push_off, @whatsapp, @phone, @email_statements)
            on conflict (user_id) do update set
                push_off = excluded.push_off, whatsapp = excluded.whatsapp,
                whatsapp_phone = excluded.whatsapp_phone, email_statements = excluded.email_statements
            """, conn))
        {
            cmd.Parameters.AddWithValue("user_id", userId);
            cmd.Parameters.AddWithValue("push_off", pushOff ?? current.PushOff);
            cmd.Parameters.AddWithValue("whatsapp", nextWhatsapp);
            cmd.Parameters.AddTyped("phone", NpgsqlDbType.Text, nextPhone);
            cmd.Parameters.AddWithValue("email_statements", request.EmailStatements ?? current.EmailStatements);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return Results.Ok(await LoadAsync(conn, userId, whatsApp, email, cancellationToken));
    }

    private static async Task<BuyerNotificationPrefsResponse> LoadAsync(
        NpgsqlConnection conn, Guid userId, ITatsoiWhatsApp whatsApp, IEmailSender email, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            select p.push_off, p.whatsapp, p.whatsapp_phone, p.email_statements, u.email
            from auth.users u
            left join public.buyer_notification_prefs p on p.user_id = u.id
            where u.id = @user_id
            """, conn);
        cmd.Parameters.AddWithValue("user_id", userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var found = await reader.ReadAsync(cancellationToken);
        return new BuyerNotificationPrefsResponse(
            found && !reader.IsDBNull(0) ? reader.GetFieldValue<string[]>(0) : [],
            found && !reader.IsDBNull(1) && reader.GetBoolean(1),
            found && !reader.IsDBNull(2) ? reader.GetString(2) : null,
            found && !reader.IsDBNull(3) && reader.GetBoolean(3),
            found && !reader.IsDBNull(4) ? reader.GetString(4) : null,
            whatsApp.Configured,
            email.Configured);
    }
}

/// <param name="PushOff">Notice kinds this user turned off.</param>
/// <param name="Email">Where statements are emailed: the address the user signed in with.</param>
/// <param name="WhatsappAvailable">False while the buyer app's WhatsApp number is not set up; hide the option.</param>
/// <param name="EmailAvailable">False while email is not set up; hide the option.</param>
public sealed record BuyerNotificationPrefsResponse(
    string[] PushOff,
    bool Whatsapp,
    string? WhatsappPhone,
    bool EmailStatements,
    string? Email,
    bool WhatsappAvailable,
    bool EmailAvailable);
