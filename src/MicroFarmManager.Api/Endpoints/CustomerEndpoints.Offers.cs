using System.Security.Cryptography;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Messaging;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Offers on WhatsApp to a group of customers. The brand writes a message here, Meta approves it, and it goes to everyone in
/// the group who agreed to offers, from the brand's own number. The brand pays Meta itself.
/// </summary>
public static partial class CustomerEndpoints
{
    private const string SendOffers = "customers:message";
    private const int MaxOfferMessages = 200;
    private const int MaxOffersListed = 500;
    private const int MaxOfferPeople = 100;
    private const int MaxAudienceName = 200;

    private static readonly string[] OfferShows = ["all", "sent", "delivered", "read", "not_delivered"];

    private static void MapOfferRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/offers", ListOffersAsync).WithName("ListOffers").RequirePermission(ViewCustomers);
        group.MapPost("/offers/refresh", RefreshOffersAsync).WithName("RefreshOffers").RequirePermission(SendOffers);
        group.MapPost("/offers/messages", WriteOfferMessageAsync).WithName("WriteOfferMessage").RequirePermission(SendOffers).WithIdempotency();
        group.MapPatch("/offers/messages/{messageId:guid}", ChangeOfferMessageAsync).WithName("ChangeOfferMessage").RequirePermission(SendOffers);
        group.MapPost("/offers/check", CheckOfferAsync).WithName("CheckOffer").RequirePermission(SendOffers);
        group.MapPost("/offers/tests", TestOfferAsync).WithName("TestOffer").RequirePermission(SendOffers).WithIdempotency();
        group.MapGet("/offers/tests/{testId:guid}", GetOfferTestAsync).WithName("GetOfferTest").RequirePermission(SendOffers);
        group.MapPost("/offers", SendOfferAsync).WithName("SendOffer").RequirePermission(SendOffers).WithIdempotency();
        group.MapGet("/offers/{offerId:guid}", GetOfferAsync).WithName("GetOffer").RequirePermission(ViewCustomers);
        group.MapGet("/offers/{offerId:guid}/people", ListOfferPeopleAsync).WithName("ListOfferPeople").RequirePermission(ViewCustomers);
        group.MapPost("/offers/{offerId:guid}/stop", StopOfferAsync).WithName("StopOffer").RequirePermission(SendOffers);
        group.MapPost("/offers/{offerId:guid}/again", SendOfferAgainAsync).WithName("SendOfferAgain").RequirePermission(SendOffers).WithIdempotency();
    }

    private static async Task<IResult> ListOffersAsync(
        [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken) =>
        Results.Ok(await ReadOffersPageAsync(dataSource, tenant.FarmId.Value, null, cancellationToken));

    /// <summary>Asks Meta which messages are approved and how many people the brand may reach, and answers the list again.</summary>
    private static async Task<IResult> RefreshOffersAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] SecretBox secrets,
        [FromServices] IWhatsAppClient whatsApp,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        string? problem = null;
        try
        {
            if (await OpenWhatsAppAsync(dataSource, secrets, orgId, cancellationToken) is { AccountId: { } account } number)
            {
                var messages = whatsApp.ListTemplatesAsync(account, number.Token, cancellationToken);
                var reach = whatsApp.GetReachAsync(number.PhoneNumberId, number.Token, cancellationToken);
                await Task.WhenAll(messages, reach);
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                await MessagingWhatsAppTemplateEndpoints.SaveAsync(connection, orgId, await messages, cancellationToken);
                await using var save = new NpgsqlCommand("""
                    update public.whatsapp_connections
                    set messaging_limit_tier = coalesce(@limit, messaging_limit_tier), quality_rating = coalesce(@quality, quality_rating),
                        messaging_checked_at = now()
                    where organization_id = @org_id
                    """, connection);
                save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("limit", NpgsqlDbType.Text, (await reach).Limit)
                    .AddTyped("quality", NpgsqlDbType.Text, (await reach).Quality);
                await save.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (WhatsAppApiException exception)
        {
            problem = ProblemOf(exception);
        }

        return Results.Ok(await ReadOffersPageAsync(dataSource, orgId, problem, cancellationToken));
    }

    /// <summary>Sends a message the brand wrote to Meta, which usually answers in minutes and at most a day.</summary>
    private static async Task<IResult> WriteOfferMessageAsync(
        [FromBody] WriteOfferMessageRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] SecretBox secrets,
        [FromServices] IWhatsAppClient whatsApp,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var text = WhatsAppOffers.Tidy(request.Text);
        var (buttonText, buttonUrl) = (EndpointHelpers.TrimOrNull(request.ButtonText), EndpointHelpers.TrimOrNull(request.ButtonUrl));
        if (WhatsAppOffers.Check(text, buttonText, buttonUrl) is { } wrong)
        {
            return EndpointHelpers.Invalid(wrong.Field, wrong.Message);
        }

        var orgId = tenant.FarmId.Value;
        WhatsAppTemplateInfo made;
        try
        {
            if (await OpenWhatsAppAsync(dataSource, secrets, orgId, cancellationToken) is not { AccountId: { } account } number)
            {
                return NotReady();
            }

            made = await whatsApp.CreateMarketingTemplateAsync(
                account,
                number.Token,
                WhatsAppOffers.NewName(clock.GetUtcNow()),
                WhatsAppOffers.LanguageOf(text),
                WhatsAppOffers.Components(text, buttonText, buttonUrl),
                cancellationToken);
        }
        catch (WhatsAppApiException exception)
        {
            return MetaSaidNo("Couldn't send this message to Meta", exception);
        }

        await using var command = dataSource.CreateCommand($"""
            insert into public.whatsapp_templates as t
                (organization_id, meta_template_id, name, language, category, status, components_json, rejected_reason, written_at, written_by)
            values (@org_id, @meta_id, @name, @language, @category, @status, @components, @reason, now(), @user_id)
            on conflict (organization_id, meta_template_id) do update set written_at = now(), written_by = excluded.written_by
            returning {MessageColumns}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("meta_id", NpgsqlDbType.Text, made.MetaTemplateId)
            .AddTyped("name", NpgsqlDbType.Text, made.Name)
            .AddTyped("language", NpgsqlDbType.Text, made.Language)
            .AddTyped("category", NpgsqlDbType.Text, made.Category)
            .AddTyped("status", NpgsqlDbType.Text, WhatsAppOffers.StatusOf(made.Status))
            .AddTyped("components", NpgsqlDbType.Jsonb, made.ComponentsJson)
            .AddTyped("reason", NpgsqlDbType.Text, made.RejectedReason)
            .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Results.Created($"/api/v1/customers/offers/messages/{reader.GetGuid(0)}", ReadMessage(reader));
    }

    /// <summary>Takes a message off the list, or puts it back.</summary>
    private static async Task<IResult> ChangeOfferMessageAsync(
        Guid messageId,
        [FromBody] ChangeOfferMessageRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            update public.whatsapp_templates
            set removed_at = case when @removed then coalesce(removed_at, now()) end
            where id = @id and organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("id", NpgsqlDbType.Uuid, messageId)
            .AddTyped("removed", NpgsqlDbType.Boolean, request.Removed);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0 ? EndpointHelpers.NotFound("No message with that id.") : Results.NoContent();
    }

    /// <summary>Who of a group would get an offer now, who wouldn't and why, what Meta charges and how long it takes.</summary>
    private static async Task<IResult> CheckOfferAsync(
        [FromBody] CheckOfferRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (CheckAudience(request.Filters, out var filters) is { } invalid)
        {
            return invalid;
        }

        var orgId = tenant.FarmId.Value;
        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var (aDay, before) = await ReadReachAsync(connection, null, orgId, cancellationToken);
        await using var command = new NpgsqlCommand { Connection = connection };
        await BindPeopleAsync(command.Parameters, http, orgId, seesOrders, null, cancellationToken);
        command.CommandText = $"""
            with {PeopleSql}, {ReachedSql(Narrow(filters, command.Parameters))}
            select coalesce(r.why, 'gets'), count(*)::int, count(*) filter (where r.why is null and r.number not like '+91%')::int
            from reached r
            group by r.why
            """;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var abroad = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
            abroad += reader.GetInt32(2);
        }

        counts.Remove("gets", out var gets);
        var price = WhatsAppOffers.PriceEach(configuration);
        return Results.Ok(new OfferCheck(
            gets, counts, abroad, price, decimal.Round((gets - abroad) * price, 2), aDay == int.MaxValue ? null : aDay, WhatsAppOffers.Days(gets, aDay, before)));
    }

    /// <summary>Sends the message to one number, such as the person's own. Meta charges for it like any other.</summary>
    private static async Task<IResult> TestOfferAsync(
        [FromBody] TestOfferRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] SecretBox secrets,
        [FromServices] IWhatsAppClient whatsApp,
        CancellationToken cancellationToken)
    {
        if (WhatsAppNumbers.Normalize(request.Phone) is not { } phone)
        {
            return EndpointHelpers.Invalid(nameof(request.Phone), "Use a full mobile number.");
        }

        var orgId = tenant.FarmId.Value;
        if (await ReadSendableAsync(dataSource, null, orgId, request.MessageId, cancellationToken) is not { } message)
        {
            return EndpointHelpers.NotFound("No message with that id.");
        }

        if (message.Refusal is not null)
        {
            return message.Refusal;
        }

        bool stopped;
        long tests;
        string? name;
        await using (var before = dataSource.CreateCommand("""
            select exists (select 1 from public.messaging_suppressions s
                           where s.organization_id = @org_id and private.phone_key(s.phone_e164) = private.phone_key(@phone)),
                   (select count(*) from public.messaging_send_audit a
                    where a.organization_id = @org_id and a.outcome is not null and a.created_at > now() - interval '24 hours'),
                   (select m.display_name from public.organization_memberships m where m.organization_id = @org_id and m.user_id = @user_id limit 1)
            """))
        {
            before.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("phone", NpgsqlDbType.Text, phone)
                .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
            await using var reader = await before.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            (stopped, tests, name) = (reader.GetBoolean(0), reader.GetInt64(1), Text(reader, 2));
        }

        if (stopped)
        {
            return EndpointHelpers.Invalid(nameof(request.Phone), "This number said no to offers. To try it, send START to your shop from that phone.");
        }

        if (tests >= WhatsAppOffers.MaxTestsADay)
        {
            return EndpointHelpers.InUse($"You've sent {WhatsAppOffers.MaxTestsADay} tests in a day, which is the most. Try again tomorrow.");
        }

        string wamid;
        try
        {
            if (await OpenWhatsAppAsync(dataSource, secrets, orgId, cancellationToken) is not { } number)
            {
                return NotReady();
            }

            wamid = await whatsApp.SendMarketingTemplateAsync(
                number.PhoneNumberId,
                number.Token,
                phone.TrimStart('+'),
                message.Name,
                message.Language,
                message.UsesName ? [new { type = "text", text = WhatsAppOffers.FirstName(name) }] : [],
                cancellationToken);
        }
        catch (WhatsAppApiException exception)
        {
            return MetaSaidNo("Couldn't send the test", exception);
        }

        await using var save = dataSource.CreateCommand("""
            insert into public.messaging_send_audit
                (organization_id, actor_user_id, channel, template_name, template_language, provider_message_id, outcome)
            values (@org_id, @user_id, 'whatsapp', @name, @language, @wamid, 'sent')
            returning id
            """);
        save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId)
            .AddTyped("name", NpgsqlDbType.Text, message.Name)
            .AddTyped("language", NpgsqlDbType.Text, message.Language)
            .AddTyped("wamid", NpgsqlDbType.Text, wamid);
        return Results.Ok(new OfferTest((Guid)(await save.ExecuteScalarAsync(cancellationToken))!, "sent", null));
    }

    /// <summary>Whether a test arrived. Meta tells us a moment after it's sent, also when it couldn't.</summary>
    private static async Task<IResult> GetOfferTestAsync(
        Guid testId, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select a.outcome, a.error_code from public.messaging_send_audit a
            where a.id = @id and a.organization_id = @org_id and a.outcome is not null
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, testId).AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(new OfferTest(testId, reader.GetString(0), reader.GetString(0) == "failed" ? WhatsAppOffers.ReasonOf(Text(reader, 1)) : null))
            : EndpointHelpers.NotFound("No test with that id.");
    }

    /// <summary>
    /// Puts an offer in the queue for everyone in the group who agreed, each number once. More people than Meta allows in 24
    /// hours are spread over the next days, the ones who bought last first.
    /// </summary>
    private static async Task<IResult> SendOfferAsync(
        [FromBody] SendOfferRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [FromServices] ICallerContext caller,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (CheckAudience(request.Filters, out var filters) is { } invalid)
        {
            return invalid;
        }

        if (EndpointHelpers.TrimOrNull(request.GroupName) is not { Length: <= MaxAudienceName } groupName)
        {
            return EndpointHelpers.Invalid(nameof(request.GroupName), $"Name the group in up to {MaxAudienceName} characters.");
        }

        var orgId = tenant.FarmId.Value;
        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            // Two offers at the same moment would both think that today's people are free.
            await LockOffersAsync(connection, transaction, orgId, cancellationToken);
            if (await ReadSendableAsync(dataSource, (connection, transaction), orgId, request.MessageId, cancellationToken) is not { } message)
            {
                return EndpointHelpers.NotFound("No message with that id.");
            }

            if (message.Refusal is not null)
            {
                return message.Refusal;
            }

            var (aDay, before) = await ReadReachAsync(connection, transaction, orgId, cancellationToken);
            Guid offerId;
            await using (var add = EndpointHelpers.Sql(connection, transaction, """
                insert into public.messaging_campaigns
                    (organization_id, name, created_by, channel_mode, reaches, audience_name, audience_filter_json, template_id,
                     message_text, button_text, button_url, price_each, status, started_at)
                values (@org_id, @group, auth.uid(), 'whatsapp', 'customers', @group, @filters, @template_id,
                        @text, @button_text, @button_url, @price, 'sending', now())
                returning id
                """))
            {
                add.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("group", NpgsqlDbType.Text, groupName)
                    .AddTyped("filters", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(new { filters = ToKeep(filters) }, FilterJson))
                    .AddTyped("template_id", NpgsqlDbType.Uuid, request.MessageId)
                    .AddTyped("text", NpgsqlDbType.Text, WhatsAppOffers.ToMeta(message.Parts!.Text))
                    .AddTyped("button_text", NpgsqlDbType.Text, message.Parts.ButtonText)
                    .AddTyped("button_url", NpgsqlDbType.Text, message.Parts.ButtonUrl)
                    .AddTyped("price", NpgsqlDbType.Numeric, WhatsAppOffers.PriceEach(configuration));
                offerId = (Guid)(await add.ExecuteScalarAsync(cancellationToken))!;
            }

            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            await using (var fill = EndpointHelpers.Sql(connection, transaction, string.Empty))
            {
                await BindPeopleAsync(fill.Parameters, http, orgId, seesOrders, null, cancellationToken);
                fill.Parameters.AddTyped("offer_id", NpgsqlDbType.Uuid, offerId)
                    .AddTyped("a_day", NpgsqlDbType.Bigint, (long)aDay)
                    .AddTyped("before", NpgsqlDbType.Bigint, (long)before);
                fill.CommandText = $"""
                    with {PeopleSql}, {ReachedSql(Narrow(filters, fill.Parameters))},
                    added as (
                        insert into public.messaging_campaign_recipients
                            (campaign_id, organization_id, customer_id, channel, resolved_address, claimed_until)
                        select @offer_id, @org_id, t.id, 'whatsapp', t.number, {NotBeforeSql("t.turn")}
                        from (select r.*, row_number() over (order by r.last_on desc nulls last, lower(r.name), r.id) as turn
                              from reached r where r.why is null) t
                        order by t.turn
                    )
                    select coalesce(r.why, 'gets'), count(*)::int from reached r group by r.why
                    """;
                await using var reader = await fill.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    counts[reader.GetString(0)] = reader.GetInt32(1);
                }
            }

            if (!counts.Remove("gets", out var gets))
            {
                return Refused("nobody", "Nobody to send to", "Nobody in this group has agreed to offers on WhatsApp.");
            }

            if (gets > WhatsAppOffers.MaxPeople)
            {
                return Refused("too_many", "Too many people", $"One offer can go to {WhatsAppOffers.MaxPeople:N0} people. Choose a smaller group.");
            }

            await using var done = EndpointHelpers.Sql(connection, transaction, """
                update public.messaging_campaigns set total_recipients = @gets, left_out = @left_out where id = @id
                """);
            done.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId)
                .AddTyped("gets", NpgsqlDbType.Integer, gets)
                .AddTyped("left_out", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(counts, FilterJson));
            await done.ExecuteNonQueryAsync(cancellationToken);
            return Results.Created($"/api/v1/customers/offers/{offerId}", new OfferSent(offerId, gets));
        }, cancellationToken);
    }

    private static async Task<IResult> GetOfferAsync(
        Guid offerId, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select {OfferColumns}, g.button_text, g.button_url, g.price_each, g.left_out::text, g.completed_at, t.components_json::text
            {OfferFrom}
            where g.id = @id and g.organization_id = @org_id and g.reaches = 'customers';

            select coalesce(r.error_code, r.skip_reason, 'other'), count(*)::int
            from public.messaging_campaign_recipients r
            where r.campaign_id = @id and r.organization_id = @org_id and r.state in ('failed', 'skipped')
            group by 1;

            select count(*) filter (where r.state in ('delivered', 'read') and r.resolved_address like '+91%')::int,
                   min(r.claimed_until) filter (where r.state = 'queued' and r.claimed_until > now() + interval '30 minutes')
            from public.messaging_campaign_recipients r
            where r.campaign_id = @id and r.organization_id = @org_id
            having count(*) filter (where r.state = 'queued' and (r.claimed_until is null or r.claimed_until <= now() + interval '30 minutes')) >= 0
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId).AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return EndpointHelpers.NotFound("No offer with that id.");
        }

        var offer = ReadSentOffer(reader);
        var (buttonText, buttonUrl) = (Text(reader, OfferColumnCount), Text(reader, OfferColumnCount + 1));
        var price = reader.IsDBNull(OfferColumnCount + 2) ? 0m : reader.GetDecimal(OfferColumnCount + 2);
        var leftOut = reader.IsDBNull(OfferColumnCount + 3)
            ? []
            : JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(OfferColumnCount + 3), FilterJson)!;
        var finishedAt = reader.IsDBNull(OfferColumnCount + 4) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(OfferColumnCount + 4);
        var footer = Text(reader, OfferColumnCount + 5) is { } components ? WhatsAppOffers.Read(components, writtenHere: false)?.Footer : null;

        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var reason = WhatsAppOffers.ReasonOf(reader.GetString(0));
            reasons[reason] = reasons.GetValueOrDefault(reason) + reader.GetInt32(1);
        }

        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Results.Ok(new OfferPage(
            offer,
            footer,
            buttonText,
            buttonUrl,
            leftOut,
            [.. reasons.OrderByDescending(r => r.Value).Select(r => new OfferMiss(r.Key, r.Value, WhatsAppOffers.CanTryAgain(r.Key)))],
            decimal.Round(reader.GetInt32(0) * price, 2),
            finishedAt,
            reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1)));
    }

    private static async Task<IResult> ListOfferPeopleAsync(
        Guid offerId,
        [FromQuery] string? show,
        [FromQuery] int? offset,
        [FromQuery] int? limit,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        show = EndpointHelpers.TrimOrNull(show)?.ToLowerInvariant() ?? "all";
        if (!OfferShows.Contains(show))
        {
            return EndpointHelpers.Invalid(nameof(show), $"Choose one of: {string.Join(", ", OfferShows)}.");
        }

        if (offset is < 0 || limit is < 1 or > MaxOfferPeople)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Ask for 1 to {MaxOfferPeople} people at a time.");
        }

        var states = show switch
        {
            "sent" => "'sent', 'delivered', 'read'",
            "delivered" => "'delivered', 'read'",
            "read" => "'read'",
            "not_delivered" => "'failed', 'skipped'",
            _ => "'queued', 'sending', 'sent', 'delivered', 'read', 'failed', 'skipped'",
        };
        await using var command = dataSource.CreateCommand($"""
            select 1 from public.messaging_campaigns where id = @id and organization_id = @org_id and reaches = 'customers';

            select c.id, c.name, r.resolved_address, r.state, coalesce(r.error_code, r.skip_reason),
                   coalesce(r.read_at, r.delivered_at, r.sent_at), count(*) over ()::int
            from public.messaging_campaign_recipients r
            join public.customers c on c.id = r.customer_id and c.organization_id = r.organization_id
            where r.campaign_id = @id and r.organization_id = @org_id and r.state in ({states})
            order by lower(c.name), r.id
            offset @offset limit @limit
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("limit", NpgsqlDbType.Integer, limit ?? MaxOfferPeople);
        var people = new List<OfferPerson>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return EndpointHelpers.NotFound("No offer with that id.");
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var state = reader.GetString(3) switch { "queued" or "sending" => "waiting", "failed" or "skipped" => "not_delivered", var other => other };
            people.Add(new OfferPerson(
                reader.GetGuid(0), reader.GetString(1), Text(reader, 2), state,
                state == "not_delivered" ? WhatsAppOffers.ReasonOf(Text(reader, 4)) : null,
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
            total = reader.GetInt32(6);
        }

        return Results.Ok(new OfferPeople(people, total));
    }

    /// <summary>Stops an offer for everyone who is still waiting. What was sent can't be taken back.</summary>
    private static Task<IResult> StopOfferAsync(
        Guid offerId,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var stop = EndpointHelpers.Sql(connection, transaction, """
                with stopped as (
                    update public.messaging_campaigns set status = 'cancelled'
                    where id = @id and organization_id = @org_id and reaches = 'customers' and status = 'sending'
                    returning id
                ),
                left_waiting as (
                    update public.messaging_campaign_recipients r
                    set state = 'skipped', skip_reason = 'stopped', claimed_until = null
                    from stopped
                    where r.campaign_id = stopped.id and r.state = 'queued'
                    returning r.id
                )
                select exists (select 1 from stopped), (select count(*)::int from left_waiting),
                       exists (select 1 from public.messaging_campaigns where id = @id and organization_id = @org_id and reaches = 'customers')
                """);
            stop.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId).AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
            bool stopped, exists;
            int people;
            await using (var reader = await stop.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                (stopped, people, exists) = (reader.GetBoolean(0), reader.GetInt32(1), reader.GetBoolean(2));
            }

            if (!exists)
            {
                return EndpointHelpers.NotFound("No offer with that id.");
            }

            if (stopped)
            {
                await OfferDelivery.RefreshCountsAsync(connection, offerId, cancellationToken);
            }

            return Results.Ok(new OfferStopped(people, stopped));
        }, cancellationToken);

    /// <summary>Sends an offer again to those who didn't get it for a reason that may be gone, such as a payment.</summary>
    private static Task<IResult> SendOfferAgainAsync(
        Guid offerId,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await LockOffersAsync(connection, transaction, orgId, cancellationToken);
            Guid? templateId = null;
            var codes = new List<string>();
            await using (var find = EndpointHelpers.Sql(connection, transaction, """
                select g.template_id, r.code
                from public.messaging_campaigns g
                left join lateral (
                    select distinct coalesce(r.error_code, r.skip_reason, 'other') as code
                    from public.messaging_campaign_recipients r where r.campaign_id = g.id and r.state in ('failed', 'skipped')) r on true
                where g.id = @id and g.organization_id = @org_id and g.reaches = 'customers'
                """))
            {
                find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
                await using var reader = await find.ExecuteReaderAsync(cancellationToken);
                var exists = false;
                while (await reader.ReadAsync(cancellationToken))
                {
                    exists = true;
                    templateId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
                    if (!reader.IsDBNull(1) && WhatsAppOffers.CanTryAgain(WhatsAppOffers.ReasonOf(reader.GetString(1))))
                    {
                        codes.Add(reader.GetString(1));
                    }
                }

                if (!exists)
                {
                    return EndpointHelpers.NotFound("No offer with that id.");
                }
            }

            if (templateId is not { } messageId
                || await ReadSendableAsync(dataSource, (connection, transaction), orgId, messageId, cancellationToken) is not { } message)
            {
                return Refused("message", "Message not there", "This message isn't at Meta any more. Write a new one.");
            }

            if (message.Refusal is not null)
            {
                return message.Refusal;
            }

            var (aDay, before) = await ReadReachAsync(connection, transaction, orgId, cancellationToken);
            await using var again = EndpointHelpers.Sql(connection, transaction, $"""
                with waiting as (
                    select r.id, row_number() over (order by r.queued_at, r.id) as turn
                    from public.messaging_campaign_recipients r
                    where r.campaign_id = @id and r.organization_id = @org_id and r.state in ('failed', 'skipped')
                      and coalesce(r.error_code, r.skip_reason, 'other') = any(@codes)
                ),
                queued as (
                    update public.messaging_campaign_recipients r
                    set state = 'queued', skip_reason = null, error_code = null, error_message = null, attempts = 0,
                        provider_message_id = null, sending_at = null, sent_at = null, claimed_until = {NotBeforeSql("w.turn")}
                    from waiting w
                    where r.id = w.id
                    returning r.id
                ),
                opened as (
                    update public.messaging_campaigns g set status = 'sending', completed_at = null
                    where g.id = @id and exists (select 1 from queued)
                )
                select count(*)::int from queued
                """);
            again.Parameters.AddTyped("id", NpgsqlDbType.Uuid, offerId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, codes.ToArray())
                .AddTyped("a_day", NpgsqlDbType.Bigint, (long)aDay)
                .AddTyped("before", NpgsqlDbType.Bigint, (long)before);
            var people = (int)(await again.ExecuteScalarAsync(cancellationToken))!;
            await OfferDelivery.RefreshCountsAsync(connection, offerId, cancellationToken);
            return Results.Ok(new OfferSent(offerId, people));
        }, cancellationToken);
    }

    /// <summary>
    /// The group as <c>reached</c>, for a condition on <c>p</c> of <c>people</c>. <c>why</c> is null for who gets it. Who can't
    /// be reached at all is counted as that, whatever they said.
    /// </summary>
    private static string ReachedSql(string where) => $"""
        chosen as (
            select p.id, p.name, p.last_on, o.agreed, private.offers_number(p.phone, p.delivery_country) as number
            from people p
            left join offered o on o.customer_id = p.id
            where {where}
        ),
        reached as materialized (
            select c.*, case when c.number is null then 'no_number'
                             when c.agreed is null then 'not_asked'
                             when not c.agreed then 'said_no'
                             when row_number() over (partition by c.number, c.agreed order by c.last_on desc nulls last, lower(c.name), c.id) > 1 then 'same_number'
                        end as why
            from chosen c
        )
        """;

    /// <summary>
    /// When the person whose turn it is may get it: now, or a day later for everyone past the number Meta allows. A quarter of
    /// an hour more each day, because the day before also took a while to send.
    /// </summary>
    private static string NotBeforeSql(string turn) => $"""
        case when (@before + {turn} - 1) / @a_day > 0
             then now() + ((@before + {turn} - 1) / @a_day) * interval '24 hours 15 minutes' end
        """;

    private static async Task LockOffersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, "select pg_advisory_xact_lock(hashtextextended('offers:' || @org_id::text, 0))");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>How many people Meta lets the brand reach in 24 hours, and how many of those are used or already waiting.</summary>
    private static async Task<(int ADay, int Before)> ReadReachAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            select (select w.messaging_limit_tier from public.whatsapp_connections w where w.organization_id = @org_id),
                   ((select count(distinct r.resolved_address) from public.messaging_campaign_recipients r
                     where r.organization_id = @org_id and r.channel = 'whatsapp' and r.state in ('sent', 'delivered', 'read')
                       and r.sent_at > now() - interval '24 hours')
                  + (select count(*) from public.messaging_campaign_recipients r
                     where r.organization_id = @org_id and r.channel = 'whatsapp' and r.state in ('queued', 'sending')))::int
            """, connection, transaction);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (BrandedMessaging.ParseTierLimit(Text(reader, 0)), reader.GetInt32(1));
    }

    private sealed record WhatsAppNumber(string PhoneNumberId, string? AccountId, string Token);

    /// <summary>The brand's number with its key, or null when it isn't connected.</summary>
    private static async Task<WhatsAppNumber?> OpenWhatsAppAsync(
        NpgsqlDataSource dataSource, SecretBox secrets, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select phone_number_id, business_account_id, access_token_ciphertext from public.whatsapp_connections where organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        try
        {
            return new WhatsAppNumber(
                reader.GetString(0), Text(reader, 1), secrets.Open(reader.GetFieldValue<byte[]>(2), WhatsAppInbox.TokenContext(organizationId)));
        }
        catch (CryptographicException)
        {
            throw new WhatsAppApiException("The stored WhatsApp access token could not be read.", 190);
        }
    }

    /// <param name="Refusal">Why it can't be sent now, or null.</param>
    private sealed record SendableMessage(string Name, string Language, OfferMessageParts? Parts, IResult? Refusal)
    {
        public bool UsesName => Parts?.Text.Contains(WhatsAppOffers.FirstNameMark, StringComparison.Ordinal) == true;
    }

    private static async Task<SendableMessage?> ReadSendableAsync(
        NpgsqlDataSource dataSource,
        (NpgsqlConnection Connection, NpgsqlTransaction Transaction)? within,
        Guid organizationId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            select t.name, t.language, t.status, t.components_json::text, t.written_at is not null, upper(t.category) = 'MARKETING',
                   exists (select 1 from public.whatsapp_connections w where w.organization_id = t.organization_id)
            from public.whatsapp_templates t
            where t.id = @id and t.organization_id = @org_id
            """;
        await using var command = within is { } open ? EndpointHelpers.Sql(open.Connection, open.Transaction, sql) : dataSource.CreateCommand(sql);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, messageId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var parts = WhatsAppOffers.Read(reader.GetString(3), reader.GetBoolean(4));
        var refusal = !reader.GetBoolean(6) ? NotReady()
            : reader.GetString(2) != "approved" ? Refused("not_approved", "Not approved", "Meta hasn't approved this message.")
            : parts is not { CanSend: true } || reader.IsDBNull(5) || !reader.GetBoolean(5)
                ? Refused("cant_send", "Can't be sent from here", "This message has parts that can't be filled in here. Write a new one.")
            : null;
        return new SendableMessage(reader.GetString(0), reader.GetString(1), parts, refusal);
    }

    private static IResult? CheckAudience(CustomerFilters? typed, out CustomerFilters filters) =>
        CheckFilter(typed ?? new CustomerFilters(), out filters) is { } invalid ? invalid
        : filters.Group == "archived" ? EndpointHelpers.Invalid("group", "Archived customers don't get offers. Bring them back first.")
        : null;

    private static IResult NotReady() =>
        Refused("not_connected", "WhatsApp isn't connected", "Connect your WhatsApp number, with its business account ID, first.");

    private static IResult Refused(string code, string title, string detail) => Results.Problem(
        title: title, detail: detail, statusCode: StatusCodes.Status409Conflict, extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>What Meta's no is about, in a word our page knows. "unsure" when there was no answer.</summary>
    private static string ProblemOf(WhatsAppApiException exception) =>
        exception.ErrorCode is { } code ? WhatsAppOffers.ReasonOf(code.ToString(System.Globalization.CultureInfo.InvariantCulture))
        : exception.Status == System.Net.HttpStatusCode.Unauthorized ? "connection"
        : exception.Status is null ? "unsure" : "other";

    private static IResult MetaSaidNo(string title, WhatsAppApiException exception) => Results.Problem(
        title: title,
        detail: exception.Detail ?? exception.Message,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "meta_said_no", ["reason"] = ProblemOf(exception) });

    private const string MessageColumns =
        "t.id, t.status, t.components_json::text, t.written_at, t.rejected_reason, t.last_synced_at";

    private static OfferMessage ReadMessage(NpgsqlDataReader reader)
    {
        var parts = WhatsAppOffers.Read(reader.GetString(2), !reader.IsDBNull(3));
        return new OfferMessage(
            reader.GetGuid(0), reader.GetString(1), parts?.Text ?? string.Empty, parts?.Footer, parts?.ButtonText, parts?.ButtonUrl,
            parts?.CanSend == true, Text(reader, 4), reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
    }

    private const int OfferColumnCount = 13;

    private const string OfferColumns = $"""
        g.id, g.audience_name, g.message_text, g.status, g.started_at, {TeamNameSql}, g.total_recipients, g.sent_count, g.delivered_count,
        g.read_count, g.failed_count + g.skipped_count, g.template_id, t.written_at is not null
        """;

    private const string OfferFrom = """
        from public.messaging_campaigns g
        left join public.whatsapp_templates t on t.id = g.template_id
        left join auth.users u on u.id = g.created_by
        left join public.organization_memberships m on m.user_id = u.id and m.organization_id = g.organization_id
        """;

    private static SentOffer ReadSentOffer(NpgsqlDataReader reader)
    {
        var (people, sent, missed) = (reader.GetInt32(6), reader.GetInt32(7), reader.GetInt32(10));
        return new SentOffer(
            reader.GetGuid(0),
            reader.GetString(1),
            WhatsAppOffers.FromMeta(reader.GetString(2)),
            reader.GetString(3) switch { "cancelled" => "stopped", "sent" => "sent", _ => "sending" },
            reader.GetFieldValue<DateTimeOffset>(4),
            Text(reader, 5),
            people,
            sent,
            reader.GetInt32(8),
            reader.GetInt32(9),
            missed,
            Math.Max(people - sent - missed, 0),
            reader.IsDBNull(11) ? null : reader.GetGuid(11));
    }

    private static async Task<OffersPage> ReadOffersPageAsync(
        NpgsqlDataSource dataSource, Guid organizationId, string? problem, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select w.business_account_id is not null, w.display_phone, w.verified_name, w.messaging_checked_at
            from public.whatsapp_connections w where w.organization_id = @org_id;

            select {MessageColumns}
            from public.whatsapp_templates t
            where t.organization_id = @org_id and t.removed_at is null and upper(t.category) = 'MARKETING'
              and (t.status <> 'disabled' or t.written_at is not null)
            order by t.written_at desc nulls last, t.name, t.id
            limit {MaxOfferMessages};

            select {OfferColumns}
            {OfferFrom}
            where g.organization_id = @org_id and g.reaches = 'customers'
            order by g.started_at desc, g.id
            limit {MaxOffersListed}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var connected = await reader.ReadAsync(cancellationToken);
        var state = !connected ? "none" : reader.GetBoolean(0) ? "ready" : "no_account";
        var (number, name) = connected ? (Text(reader, 1), Text(reader, 2)) : (null, null);
        var checkedAt = connected && !reader.IsDBNull(3) ? reader.GetFieldValue<DateTimeOffset>(3) : (DateTimeOffset?)null;

        var messages = new List<OfferMessage>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (ReadMessage(reader) is { Text.Length: > 0 } message)
            {
                messages.Add(message);
            }
        }

        var offers = new List<SentOffer>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            offers.Add(ReadSentOffer(reader));
        }

        return new OffersPage(state, number, name, checkedAt, problem, messages, offers);
    }
}

/// <param name="WhatsApp">none, no_account when its business account ID isn't there, or ready.</param>
/// <param name="Problem">Why Meta couldn't be asked just now, as a reason like those of <see cref="OfferMiss"/>.</param>
public sealed record OffersPage(
    string WhatsApp,
    string? Number,
    string? Name,
    DateTimeOffset? CheckedAt,
    string? Problem,
    IReadOnlyList<OfferMessage> Messages,
    IReadOnlyList<SentOffer> Offers);

/// <param name="State">pending, approved, rejected, paused or disabled, as Meta says.</param>
/// <param name="Text">With {first name} where the customer's first name goes.</param>
/// <param name="CanSend">False when it was made in Meta's tool with parts that can't be filled in here.</param>
/// <param name="RejectedReason">Meta's short code for why it said no.</param>
/// <param name="WrittenAt">Null when it was made in Meta's tool.</param>
public sealed record OfferMessage(
    Guid Id,
    string State,
    string Text,
    string? Footer,
    string? ButtonText,
    string? ButtonUrl,
    bool CanSend,
    string? RejectedReason,
    DateTimeOffset? WrittenAt);

public sealed record WriteOfferMessageRequest(string? Text, string? ButtonText, string? ButtonUrl);

public sealed record ChangeOfferMessageRequest(bool Removed);

public sealed record CheckOfferRequest(CustomerFilters? Filters);

/// <param name="LeftOut">How many don't get it, by why: not_asked, said_no, no_number, or same_number as someone who does.</param>
/// <param name="Abroad">How many who get it have a number outside India, where Meta's price is another one.</param>
/// <param name="PriceEach">Meta's price for one delivered message to an Indian number, in rupees, before GST.</param>
/// <param name="Cost">For everyone with an Indian number, if it's delivered to all.</param>
/// <param name="ADay">How many people Meta lets the brand reach in 24 hours. Null when there's no limit.</param>
/// <param name="Days">How many days it takes, with today.</param>
public sealed record OfferCheck(
    int Gets, IReadOnlyDictionary<string, int> LeftOut, int Abroad, decimal PriceEach, decimal Cost, int? ADay, int Days);

public sealed record TestOfferRequest(Guid MessageId, string? Phone);

/// <param name="State">sent, delivered, read or failed.</param>
/// <param name="Reason">Why it failed, as in <see cref="OfferMiss"/>.</param>
public sealed record OfferTest(Guid Id, string State, string? Reason);

/// <param name="GroupName">What the group is called, so the results still say it when the group is gone.</param>
public sealed record SendOfferRequest(Guid MessageId, CustomerFilters? Filters, string? GroupName);

public sealed record OfferSent(Guid Id, int People);

public sealed record OfferStopped(int People, bool Stopped);

/// <param name="State">sending, sent or stopped.</param>
/// <param name="Delivered">Who read it is in here too.</param>
public sealed record SentOffer(
    Guid Id,
    string Group,
    string Text,
    string State,
    DateTimeOffset SentAt,
    string? SentBy,
    int People,
    int Sent,
    int Delivered,
    int Read,
    int NotDelivered,
    int Waiting,
    Guid? MessageId);

/// <param name="Reason">
/// not_on_whatsapp, said_no, held_back, payment, connection, account, message, test_number, unsure, archived, number_changed, stopped or other.
/// </param>
/// <param name="CanTryAgain">Sending again can help.</param>
public sealed record OfferMiss(string Reason, int People, bool CanTryAgain);

/// <param name="Cost">What Meta charges for the messages delivered to Indian numbers so far, before GST.</param>
/// <param name="NextAt">When the next ones go out, if the rest waits for another day.</param>
public sealed record OfferPage(
    SentOffer Offer,
    string? Footer,
    string? ButtonText,
    string? ButtonUrl,
    IReadOnlyDictionary<string, int> LeftOut,
    IReadOnlyList<OfferMiss> Misses,
    decimal Cost,
    DateTimeOffset? FinishedAt,
    DateTimeOffset? NextAt);

/// <param name="State">waiting, sent, delivered, read or not_delivered.</param>
public sealed record OfferPerson(Guid CustomerId, string Name, string? Phone, string State, string? Reason, DateTimeOffset? At);

public sealed record OfferPeople(IReadOnlyList<OfferPerson> Items, int Total);
