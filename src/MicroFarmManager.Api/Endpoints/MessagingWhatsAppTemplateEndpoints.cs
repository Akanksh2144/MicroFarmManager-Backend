using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Approved WhatsApp template cache for farm messaging campaigns.</summary>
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

        await SaveAsync(connection, tenant.FarmId.Value, templates, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new { synced = templates.Count });
    }

    /// <summary>Keeps our copy of Meta's list. One that Meta doesn't have any more can't be sent.</summary>
    internal static async Task SaveAsync(
        NpgsqlConnection connection, Guid organizationId, IReadOnlyList<WhatsAppTemplateInfo> templates, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            insert into public.whatsapp_templates as t (
                organization_id, meta_template_id, name, language, category, status, components_json, rejected_reason, written_at, last_synced_at)
            select @org, i.meta, i.name, i.language, i.category, i.status, i.components::jsonb, i.reason, case when i.ours then now() end, now()
            from unnest(@meta, @names, @languages, @categories, @statuses, @components, @reasons, @ours)
                as i (meta, name, language, category, status, components, reason, ours)
            on conflict (organization_id, meta_template_id) do update set
                name = excluded.name,
                language = excluded.language,
                category = excluded.category,
                status = excluded.status,
                components_json = excluded.components_json,
                rejected_reason = excluded.rejected_reason,
                written_at = coalesce(t.written_at, excluded.written_at),
                last_synced_at = now();

            -- Meta's list can be a few minutes behind on one that was only just written.
            update public.whatsapp_templates
            set status = 'disabled', last_synced_at = now()
            where organization_id = @org and status <> 'disabled' and meta_template_id <> all (@meta)
              and last_synced_at < now() - interval '15 minutes'
            """, connection);
        command.Parameters.AddTyped("org", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("meta", Texts, templates.Select(t => t.MetaTemplateId).ToArray())
            .AddTyped("names", Texts, templates.Select(t => t.Name).ToArray())
            .AddTyped("languages", Texts, templates.Select(t => t.Language).ToArray())
            .AddTyped("categories", Texts, templates.Select(t => t.Category).ToArray())
            .AddTyped("statuses", Texts, templates.Select(t => WhatsAppOffers.StatusOf(t.Status)).ToArray())
            .AddTyped("components", Texts, templates.Select(t => t.ComponentsJson).ToArray())
            .AddTyped("reasons", Texts, templates.Select(t => t.RejectedReason).ToArray())
            .AddTyped("ours", NpgsqlDbType.Array | NpgsqlDbType.Boolean, templates.Select(t => WhatsAppOffers.IsOurName(t.Name)).ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const NpgsqlDbType Texts = NpgsqlDbType.Array | NpgsqlDbType.Text;
}
