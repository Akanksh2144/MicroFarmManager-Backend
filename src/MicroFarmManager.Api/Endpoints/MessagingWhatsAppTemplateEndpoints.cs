using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Approved WhatsApp template cache for branded-app campaigns.</summary>
public static class MessagingWhatsAppTemplateEndpoints
{
    public static IEndpointRouteBuilder MapMessagingWhatsAppTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/messaging/whatsapp")
            .RequireAuthorization()
            .RequireActiveMember();

        group.MapGet("/templates", List).RequirePermission("customers:view", "organization:manage");
        group.MapPost("/templates/refresh", Refresh).RequirePermission("organization:manage");

        return app;
    }

    private static async Task<IResult> List(
        [FromQuery] string? status,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        var statusFilter = string.IsNullOrWhiteSpace(status) ? "" : " and status = @status";
        await using var cmd = new NpgsqlCommand($"""
            select id, name, language, category, status, components_json::text, last_synced_at
            from public.whatsapp_templates
            where organization_id = @org
            {statusFilter}
            order by name, language
            """, connection);
        cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
        if (!string.IsNullOrWhiteSpace(status))
        {
            cmd.Parameters.AddWithValue("status", status.Trim().ToLowerInvariant());
        }

        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new
            {
                id = reader.GetGuid(0),
                name = reader.GetString(1),
                language = reader.GetString(2),
                category = reader.IsDBNull(3) ? null : reader.GetString(3),
                status = reader.GetString(4),
                componentsJson = reader.GetString(5),
                lastSyncedAt = reader.GetDateTime(6),
            });
        }

        return Results.Ok(rows);
    }

    private static async Task<IResult> Refresh(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] SecretBox secrets,
        [FromServices] IWhatsAppClient whatsApp,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (!await BrandedMessaging.IsActiveAsync(connection, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false))
        {
            return BrandedMessaging.NotActive();
        }

        string? wabaId;
        byte[]? tokenCipher;
        await using (var load = new NpgsqlCommand("""
            select business_account_id, access_token_ciphertext
            from public.whatsapp_connections where organization_id = @org
            """, connection))
        {
            load.Parameters.AddWithValue("org", tenant.FarmId.Value);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
            {
                return Results.BadRequest(new { error = "Connect a WhatsApp Business account first." });
            }

            wabaId = reader.GetString(0);
            tokenCipher = (byte[])reader[1];
        }

        var accessToken = secrets.Open(tokenCipher!, WhatsAppInbox.TokenContext(tenant.FarmId.Value));
        IReadOnlyList<WhatsAppTemplateInfo> templates;
        try
        {
            templates = await whatsApp.ListTemplatesAsync(wabaId!, accessToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WhatsAppApiException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }

        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var t in templates)
        {
            var status = t.Status.ToLowerInvariant() switch
            {
                "approved" => "approved",
                "rejected" => "rejected",
                "paused" => "paused",
                "disabled" => "disabled",
                _ => "pending",
            };
            await using var upsert = new NpgsqlCommand("""
                insert into public.whatsapp_templates (
                    organization_id, meta_template_id, name, language, category, status, components_json, last_synced_at)
                values (@org, @meta, @name, @lang, @cat, @status, @components::jsonb, now())
                on conflict (organization_id, meta_template_id) do update set
                    name = excluded.name,
                    language = excluded.language,
                    category = excluded.category,
                    status = excluded.status,
                    components_json = excluded.components_json,
                    last_synced_at = now()
                """, connection, tx);
            upsert.Parameters.AddWithValue("org", tenant.FarmId.Value);
            upsert.Parameters.AddWithValue("meta", t.MetaTemplateId);
            upsert.Parameters.AddWithValue("name", t.Name);
            upsert.Parameters.AddWithValue("lang", t.Language);
            upsert.Parameters.AddWithValue("cat", (object?)t.Category ?? DBNull.Value);
            upsert.Parameters.AddWithValue("status", status);
            upsert.Parameters.AddWithValue("components", t.ComponentsJson);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { synced = templates.Count });
    }
}
