using System.Net;
using System.Text;
using MicroFarmManager.Api.Integrations;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// After an MGM (MicroGreens de Manikonda) stop is marked delivered, email the
/// test inbox and send the Interakt delivered template to the customer phone.
/// Other farms are left alone; a failed send never undoes the delivery.
/// </summary>
public static class MgmDeliveredWhatsApp
{
    public static readonly Guid OrganizationId = Guid.Parse("3e1b75d2-a8fe-4595-89e2-034a7d6ad909");

    /// <summary>Testing copy of each MGM delivery. Not a customer address.</summary>
    public const string TestEmail = "akanksh2144@gmail.com";

    public static async Task TryNotifyAsync(
        IInteraktWhatsApp whatsApp,
        IEmailSender email,
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid orderId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (organizationId != OrganizationId)
        {
            return;
        }

        string? phone;
        string name;
        string? orderNumber;
        string? address;
        await using (var command = dataSource.CreateCommand("""
            select coalesce(nullif(btrim(o.delivery_phone), ''), nullif(btrim(c.phone), '')),
                   coalesce(nullif(btrim(o.delivery_recipient_name), ''), nullif(btrim(c.name), ''), 'there'),
                   nullif(btrim(o.order_number), ''),
                   nullif(btrim(o.delivery_address_line1), '')
            from public.sales_orders o
            left join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            where o.id = @id and o.organization_id = @org
            """))
        {
            command.Parameters.AddWithValue("id", orderId);
            command.Parameters.AddWithValue("org", organizationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            phone = reader.IsDBNull(0) ? null : reader.GetString(0);
            name = reader.IsDBNull(1) ? "there" : reader.GetString(1);
            orderNumber = reader.IsDBNull(2) ? null : reader.GetString(2);
            address = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        await MailTestAsync(email, logger, orderId, name, orderNumber, phone, address, cancellationToken)
            .ConfigureAwait(false);

        if (!whatsApp.Configured)
        {
            return;
        }

        var mobile = DemoDeliveryNotice.IndianMobile(phone);
        if (mobile is null)
        {
            logger.LogWarning("MGM delivered WhatsApp skipped for {OrderId}: no Indian mobile on the stop.", orderId);
            return;
        }

        try
        {
            await whatsApp.SendDeliveredAsync(mobile.Value.CountryCode, mobile.Value.Number, name, cancellationToken)
                .ConfigureAwait(false);
            logger.LogInformation("MGM delivered WhatsApp sent for {OrderId} to {Phone}.", orderId, mobile.Value.Number);
        }
        catch (Exception ex) when (ex is InteraktSendException or HttpRequestException)
        {
            logger.LogWarning(ex, "MGM delivered WhatsApp failed for {OrderId}.", orderId);
        }
    }

    private static async Task MailTestAsync(
        IEmailSender email,
        ILogger logger,
        Guid orderId,
        string name,
        string? orderNumber,
        string? phone,
        string? address,
        CancellationToken cancellationToken)
    {
        if (!email.Configured)
        {
            logger.LogWarning("MGM delivered email skipped for {OrderId}: email is not set up.", orderId);
            return;
        }

        var lines = new (string Label, string? Value)[]
        {
            ("Customer", name),
            ("Order", orderNumber),
            ("Phone", phone),
            ("Address", address),
        };
        var text = new StringBuilder("A stop was marked delivered.");
        var html = new StringBuilder("<p>A stop was marked delivered.</p>");
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Value))
            {
                continue;
            }

            text.Append('\n').Append(line.Label).Append(": ").Append(line.Value);
            html.Append("<p><strong>").Append(WebUtility.HtmlEncode(line.Label)).Append(":</strong> ")
                .Append(WebUtility.HtmlEncode(line.Value)).Append("</p>");
        }

        try
        {
            await email.SendAsync(TestEmail, $"Delivered: {name}", html.ToString(), text.ToString(), cancellationToken)
                .ConfigureAwait(false);
            logger.LogInformation("MGM delivered email sent for {OrderId}.", orderId);
        }
        catch (Exception ex) when (ex is EmailSendException or HttpRequestException)
        {
            logger.LogWarning(ex, "MGM delivered email failed for {OrderId}.", orderId);
        }
    }
}
