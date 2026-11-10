using MicroFarmManager.Api.Integrations;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// After an MGM (MicroGreens de Manikonda) stop is marked delivered, send the
/// Interakt delivered template to the customer phone on the order. Other farms
/// are left alone; a failed send never undoes the delivery.
/// </summary>
public static class MgmDeliveredWhatsApp
{
    public static readonly Guid OrganizationId = Guid.Parse("3e1b75d2-a8fe-4595-89e2-034a7d6ad909");

    public static async Task TryNotifyAsync(
        IInteraktWhatsApp whatsApp,
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid orderId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (organizationId != OrganizationId || !whatsApp.Configured)
        {
            return;
        }

        string? phone;
        string? name;
        await using (var command = dataSource.CreateCommand("""
            select coalesce(nullif(btrim(o.delivery_phone), ''), nullif(btrim(c.phone), '')),
                   coalesce(nullif(btrim(o.delivery_recipient_name), ''), nullif(btrim(c.name), ''), 'there')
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
}
