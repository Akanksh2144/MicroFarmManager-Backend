using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Pre-tenant endpoints for turning an authenticated Supabase user into the
/// owner of a new organization. The database RPC is the atomic source of truth
/// for organization, roles, membership, first location, invite consumption,
/// plan, active-tenant selection, and retry safety.
/// </summary>
public static class OnboardingEndpoints
{
    private const int MaxOwnedOrganizations = 5;

    private const string HandleTakenMessage = "That web address is already taken. Choose another.";

    /// <summary>Tells the panel to send the person back to the web address, not to show a general error.</summary>
    public const string HandleTakenCode = "web_address_taken";

    private static readonly System.Text.RegularExpressions.Regex HandlePattern =
        new("^[a-z0-9]+(-[a-z0-9]+)*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Serializes onboarding writes per user so concurrent submissions cannot each create an organization.
    /// </summary>
    private static async Task LockOnboardingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select pg_advisory_xact_lock(hashtextextended('onboarding:' || @user_id, 0))";
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static IEndpointRouteBuilder MapOnboardingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/onboarding/organization", CreateOrganizationAsync)
            .WithName("CreateOrganization")
            .RequireAuthorization()
            .Produces<CreateOrganizationResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapGet("/api/v1/onboarding", GetOnboardingAsync)
            .WithName("GetOnboarding")
            .RequireAuthorization();

        app.MapPost("/api/v1/onboarding/complete", CompleteOnboardingAsync)
            .WithName("CompleteOnboarding")
            .RequireAuthorization();

        app.MapGet("/api/v1/onboarding/handle-availability", GetHandleAvailabilityAsync)
            .WithName("GetHandleAvailability")
            .RequireAuthorization()
            .Produces<HandleAvailabilityResponse>();

        return app;
    }

    /// <summary>
    /// Whether a web address (organization slug) is free, with up to three free ones to pick from when
    /// it isn't. The caller's own brand's address counts as available, so trying again after a save
    /// that did go through doesn't flag it.
    /// </summary>
    private static async Task<IResult> GetHandleAvailabilityAsync(
        [FromQuery] string? handle,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem("Invalid identity", statusCode: StatusCodes.Status401Unauthorized);
        }

        var normalized = (handle ?? string.Empty).Trim().ToLowerInvariant();
        if (!IsValidHandle(normalized))
        {
            return Results.Ok(new HandleAvailabilityResponse(normalized, false, "invalid", []));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select exists (
                select 1 from public.organizations o
                where o.slug = @slug
                  and not exists (
                      select 1 from public.organization_memberships m
                      where m.organization_id = o.id and m.user_id = @user_id and m.status = 'active'))
            """;
        command.Parameters.AddWithValue("slug", NpgsqlDbType.Text, normalized);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        var taken = (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        return Results.Ok(taken
            ? new HandleAvailabilityResponse(normalized, false, "taken", await FreeHandlesLikeAsync(connection, normalized, cancellationToken).ConfigureAwait(false))
            : new HandleAvailabilityResponse(normalized, true, null, []));
    }

    public static bool IsValidHandle(string handle) => handle.Length is >= 3 and <= 40 && HandlePattern.IsMatch(handle);

    /// <summary>Addresses to offer when the one asked for is taken, best first.</summary>
    public static string[] HandlesLike(string handle) =>
        [.. new[] { "-shop", "-store", "-online", "-co", "-2", "-3", "-4", "-5" }
            .Select(ending => handle[..Math.Min(handle.Length, 40 - ending.Length)].TrimEnd('-') + ending)];

    private static async Task<List<string>> FreeHandlesLikeAsync(
        NpgsqlConnection connection,
        string handle,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select idea.slug
            from unnest(@ideas) with ordinality as idea(slug, place)
            where not exists (select 1 from public.organizations o where o.slug = idea.slug)
            order by idea.place
            limit 3
            """;
        command.Parameters.AddWithValue("ideas", NpgsqlDbType.Array | NpgsqlDbType.Text, HandlesLike(handle));

        var free = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            free.Add(reader.GetString(0));
        }

        return free;
    }

    private static async Task<IResult> CreateOrganizationAsync(
        CreateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (IsAnonymousUser(user))
        {
            return AnonymousForbidden();
        }

        var validationErrors = OnboardingRequestValidator.Validate(request);
        if (validationErrors.Count != 0)
        {
            return Results.ValidationProblem(validationErrors);
        }

        if (!Guid.TryParse(idempotencyKeyHeader, out var idempotencyKey)
            || idempotencyKey == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["Idempotency-Key"] = ["A non-empty UUID Idempotency-Key header is required."],
            });
        }

        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem(
                title: "Invalid identity",
                detail: "The Supabase access token does not contain a valid subject.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var name = request.Name!.Trim();
        var slug = request.Slug!.Trim().ToLowerInvariant();
        var timezone = request.Timezone!.Trim();
        var currency = request.Currency!.Trim().ToUpperInvariant();
        var measurementSystem = request.MeasurementSystem!.Trim().ToLowerInvariant();
        var country = string.IsNullOrWhiteSpace(request.Country)
            ? null
            : request.Country.Trim().ToUpperInvariant();

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            // Supabase auth.uid() reads the request.jwt.claim.sub setting. The
            // API validates the JWT first, then forwards only its verified sub
            // into this transaction so the security-definer RPC derives
            // identity without accepting a user id from the request.
            await using (var identityCommand = connection.CreateCommand())
            {
                identityCommand.Transaction = transaction;
                identityCommand.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await LockOnboardingAsync(connection, transaction, userId, cancellationToken).ConfigureAwait(false);

            await using (var capCommand = connection.CreateCommand())
            {
                capCommand.Transaction = transaction;
                capCommand.CommandText = """
                    select
                        exists (
                            select 1 from public.organization_onboarding_requests
                            where user_id = @user_id and idempotency_key = @idempotency_key),
                        (select count(*)
                         from public.organization_memberships m
                         join public.membership_roles mr on mr.membership_id = m.id
                         join public.roles r on r.id = mr.role_id
                         where m.user_id = @user_id and m.status = 'active' and r.code = 'owner')
                    """;
                capCommand.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
                capCommand.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Uuid, idempotencyKey);
                await using var capReader = await capCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await capReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var isReplay = capReader.GetBoolean(0);
                var owned = capReader.GetInt64(1);
                if (!isReplay && owned >= MaxOwnedOrganizations)
                {
                    return Results.Problem(
                        title: "Organization limit reached",
                        detail: $"You can own at most {MaxOwnedOrganizations} organizations.",
                        statusCode: StatusCodes.Status409Conflict);
                }
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                with result as (
                    select public.create_organization(
                        p_name => @name,
                        p_slug => @slug,
                        p_timezone => @timezone,
                        p_currency => cast(@currency as character(3)),
                        p_measurement_system => @measurement_system,
                        p_country => cast(@country as character(2)),
                        p_idempotency_key => @idempotency_key,
                        p_invite_token => @invite_token,
                        p_referral_code => @referral_code,
                        p_referral_source => @referral_source
                    ) as payload
                )
                select
                    (payload ->> 'organization_id')::uuid,
                    (payload ->> 'membership_id')::uuid,
                    (payload ->> 'owner_role_id')::uuid,
                    nullif(payload ->> 'facility_id', '')::uuid,
                    nullif(payload ->> 'invite_id', '')::uuid,
                    payload -> 'referral' ->> 'status'
                from result;
                """;

            command.Parameters.AddWithValue("name", NpgsqlDbType.Text, name);
            command.Parameters.AddWithValue("slug", NpgsqlDbType.Text, slug);
            command.Parameters.AddWithValue("timezone", NpgsqlDbType.Text, timezone);
            command.Parameters.AddWithValue("currency", NpgsqlDbType.Text, currency);
            command.Parameters.AddWithValue("measurement_system", NpgsqlDbType.Text, measurementSystem);
            command.Parameters.AddWithValue("idempotency_key", NpgsqlDbType.Uuid, idempotencyKey);
            command.Parameters.Add(
                new NpgsqlParameter("country", NpgsqlDbType.Text)
                {
                    Value = country is null ? DBNull.Value : country,
                });
            command.Parameters.Add(
                new NpgsqlParameter("invite_token", NpgsqlDbType.Uuid)
                {
                    Value = request.InviteToken is null ? DBNull.Value : request.InviteToken.Value,
                });
            command.Parameters.AddTyped("referral_code", NpgsqlDbType.Text, ReferralCodes.Normalize(request.ReferralCode));
            command.Parameters.AddTyped("referral_source", NpgsqlDbType.Text, ReferralCodes.NormalizeSource(request.ReferralSource));

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("Organization onboarding returned no result.");
            }

            var response = new CreateOrganizationResponse(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                TokenRefreshRequired: true,
                ReferralStatus: reader.IsDBNull(5) ? null : reader.GetString(5));

            await reader.DisposeAsync().ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            // There is not yet a GET organization resource, so do not emit a
            // Location header that points to a nonexistent endpoint.
            return Results.Json(response, statusCode: StatusCodes.Status201Created);
        }
        catch (PostgresException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return ToProblem(exception);
        }
    }

    /// <summary>Supabase anonymous sign-ins carry <c>is_anonymous: true</c>; they may not create organizations.</summary>
    public static bool IsAnonymousUser(ClaimsPrincipal user) =>
        bool.TryParse(user.FindFirstValue("is_anonymous"), out var isAnonymous) && isAnonymous;

    private static IResult AnonymousForbidden() => Results.Problem(
        title: "Account required",
        detail: "Guest sessions cannot set up an organization. Sign up with an email address first.",
        statusCode: StatusCodes.Status403Forbidden);

    private static IResult HandleTaken() => Results.Problem(
        title: "Onboarding conflict",
        detail: HandleTakenMessage,
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = HandleTakenCode });

    private static IResult ToProblem(PostgresException exception)
    {
        var isRaise = exception.SqlState == PostgresErrorCodes.RaiseException;
        var authored = isRaise ? PostgresProblems.AuthoredMessage(exception.MessageText) : null;

        if (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            PostgresProblems.LogRejected(EndpointHelpers.Logger, exception);
            var constraint = exception.ConstraintName ?? string.Empty;
            return constraint.Contains("slug", StringComparison.OrdinalIgnoreCase)
                ? HandleTaken()
                : Results.Problem(
                    title: "Onboarding conflict",
                    detail: PostgresProblems.DescribeUnique(exception.ConstraintName),
                    statusCode: StatusCodes.Status409Conflict);
        }

        if (authored is not null
            && authored.StartsWith("Slug ", StringComparison.Ordinal)
            && authored.Contains("already taken", StringComparison.OrdinalIgnoreCase))
        {
            return HandleTaken();
        }

        if (authored is not null
            && (authored.Contains("already taken", StringComparison.OrdinalIgnoreCase)
                || authored.Contains("Idempotency key", StringComparison.OrdinalIgnoreCase)))
        {
            return Results.Problem(
                title: "Onboarding conflict",
                detail: authored,
                statusCode: StatusCodes.Status409Conflict);
        }

        if (authored is not null
            && (authored.Contains("invite", StringComparison.OrdinalIgnoreCase)
                || authored.Contains("invitation", StringComparison.OrdinalIgnoreCase)
                || authored.Contains("signups", StringComparison.OrdinalIgnoreCase)))
        {
            return Results.Problem(
                title: "Signup not permitted",
                detail: authored,
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (authored is not null)
        {
            return Results.Problem(
                title: "Invalid onboarding request",
                detail: authored,
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (exception.SqlState == PostgresErrorCodes.CheckViolation)
        {
            PostgresProblems.LogRejected(EndpointHelpers.Logger, exception);
            return Results.Problem(
                title: "Invalid onboarding request",
                detail: PostgresProblems.CheckMessage,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return EndpointHelpers.DatabaseProblem(exception);
    }

    private static async Task<IResult> GetOnboardingAsync(
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem("Invalid identity", statusCode: StatusCodes.Status401Unauthorized);
        }

        await using var command = dataSource.CreateCommand("""
            select coalesce(u.email, ''),
                   coalesce(nullif(btrim(u.raw_user_meta_data ->> 'full_name'), ''), nullif(btrim(u.raw_user_meta_data ->> 'name'), ''), ''),
                   coalesce(nullif(u.phone, ''), u.raw_user_meta_data ->> 'phone', ''),
                   u.email_confirmed_at is not null,
                   coalesce(u.raw_user_meta_data ->> 'role', 'owner'),
                   (select m.organization_id from public.organization_memberships m
                    where m.user_id = u.id and m.status = 'active'
                    order by m.created_at limit 1)
            from auth.users u
            where u.id = @id
            """);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return Results.Problem("Invalid identity", statusCode: StatusCodes.Status401Unauthorized);
        }

        Guid? organizationId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
        return Results.Ok(new OnboardingStateResponse(
            IsCompleted: organizationId.HasValue,
            Profile: new OnboardingProfileDto(reader.GetString(1), reader.GetString(0), reader.GetBoolean(3), reader.GetString(2), reader.GetString(4)),
            OrganizationId: organizationId));
    }

    private static async Task<IResult> CompleteOnboardingAsync(
        SaveOnboardingRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem("Invalid identity", statusCode: StatusCodes.Status401Unauthorized);
        }

        if (IsAnonymousUser(user))
        {
            return AnonymousForbidden();
        }

        var completionErrors = OnboardingCompletionRules.Validate(request);
        if (completionErrors.Count != 0)
        {
            return Results.ValidationProblem(completionErrors);
        }

        var currency = OnboardingCompletionRules.NormalizeCurrency(request.Currency);
        var fullName = EndpointHelpers.TrimOrNull(request.Profile?.FullName);
        var jobTitle = EndpointHelpers.TrimOrNull(request.Profile?.JobTitle);
        var brandName = EndpointHelpers.TrimOrNull(request.Farm?.Name);
        var handle = EndpointHelpers.TrimOrNull(request.Farm?.Handle)?.ToLowerInvariant();
        var whatsappNumber = OnboardingCompletionRules.NormalizeWhatsappNumber(request.WhatsappNumber);
        var grows = OnboardingCompletionRules.Grows(request);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            await using (var identityCmd = connection.CreateCommand())
            {
                identityCmd.Transaction = transaction;
                identityCmd.CommandText = "select set_config('request.jwt.claim.sub', @user_id, true)";
                identityCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Text, userId.ToString());
                await identityCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await LockOnboardingAsync(connection, transaction, userId, cancellationToken);

            Guid? orgId = null;
            await using (var checkCmd = connection.CreateCommand())
            {
                checkCmd.Transaction = transaction;
                checkCmd.CommandText = """
                    SELECT organization_id FROM public.organization_memberships
                    WHERE user_id = @id AND status = 'active'
                    ORDER BY (organization_id = @tenant_id) DESC, created_at
                    LIMIT 1;
                    """;
                checkCmd.Parameters.AddWithValue("id", userId);
                checkCmd.Parameters.AddWithValue("tenant_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
                var val = await checkCmd.ExecuteScalarAsync(cancellationToken);
                if (val is Guid g) orgId = g;
            }

            // Brand-level settings belong to members who can manage the
            // organization. Anyone else completing onboarding only updates
            // their own profile.
            var canEditBrand = !orgId.HasValue
                || (await TeamAuthorization.GetCallerPermissionsAsync(
                        connection, transaction, orgId.Value, userId, cancellationToken))
                    .Contains("organization:manage");

            var timezone = FarmCalendar.IsKnownTimeZone(request.Farm?.Timezone) ? request.Farm!.Timezone.Trim() : "UTC";
            var units = request.Farm?.Units?.Trim().ToLowerInvariant() == "imperial" ? "imperial" : "metric";
            var country = EndpointHelpers.TrimOrNull(request.Farm?.CountryCode)?.ToUpperInvariant() ?? "IN";
            if (country.Length > 2) country = country[..2];
            var city = request.Farm?.City?.Trim() ?? "";

            if (!orgId.HasValue && OnboardingCompletionRules.IsJoinPath(request.Path))
            {
                await transaction.RollbackAsync(cancellationToken);
                return Results.Problem(
                    title: "No organization to join",
                    detail: "You are not a member of any organization yet. Accept the invitation link you were sent, then finish onboarding.",
                    statusCode: StatusCodes.Status409Conflict);
            }

            string? referralStatus = null;
            if (!orgId.HasValue)
            {
                if (brandName is null)
                {
                    return EndpointHelpers.Invalid("Farm.Name", "Enter your brand's name.");
                }

                if (handle is null || !IsValidHandle(handle))
                {
                    return EndpointHelpers.Invalid("Farm.Handle", "Use 3 to 40 lowercase letters, numbers and single hyphens.");
                }

                await using var rpcCmd = connection.CreateCommand();
                rpcCmd.Transaction = transaction;
                rpcCmd.CommandText = """
                    with result as (
                        select public.create_organization(
                            p_name => @name,
                            p_slug => @slug,
                            p_timezone => @timezone,
                            p_currency => cast(@currency as character(3)),
                            p_measurement_system => @measurement_system,
                            p_country => cast(@country as character(2)),
                            p_idempotency_key => @idempotency_key,
                            p_invite_token => null::uuid,
                            p_referral_code => @referral_code,
                            p_referral_source => @referral_source
                        ) as payload
                    )
                    select (payload ->> 'organization_id')::uuid, payload -> 'referral' ->> 'status'
                    from result;
                    """;
                rpcCmd.Parameters.AddWithValue("currency", NpgsqlDbType.Text, currency ?? OnboardingCompletionRules.DefaultCurrency);
                rpcCmd.Parameters.AddWithValue("name", brandName);
                rpcCmd.Parameters.AddWithValue("slug", handle);
                rpcCmd.Parameters.AddWithValue("timezone", timezone);
                rpcCmd.Parameters.AddWithValue("measurement_system", units);
                rpcCmd.Parameters.AddWithValue("country", country);
                rpcCmd.Parameters.AddWithValue("idempotency_key", Guid.NewGuid());
                rpcCmd.Parameters.AddTyped("referral_code", NpgsqlDbType.Text, ReferralCodes.Normalize(request.ReferralCode));
                rpcCmd.Parameters.AddTyped("referral_source", NpgsqlDbType.Text, ReferralCodes.NormalizeSource(request.ReferralSource));
                await using var rpcReader = await rpcCmd.ExecuteReaderAsync(cancellationToken);
                if (await rpcReader.ReadAsync(cancellationToken))
                {
                    orgId = rpcReader.GetGuid(0);
                    referralStatus = rpcReader.IsDBNull(1) ? null : rpcReader.GetString(1);
                }
            }

            if (orgId.HasValue && fullName is not null)
            {
                await using var updateMemCmd = connection.CreateCommand();
                updateMemCmd.Transaction = transaction;
                updateMemCmd.CommandText = """
                    UPDATE public.organization_memberships 
                    SET display_name = @display_name,
                        job_title = coalesce(@job_title, job_title),
                        updated_at = now()
                    WHERE organization_id = @org_id AND user_id = @user_id;
                    """;
                updateMemCmd.Parameters.AddWithValue("display_name", fullName);
                updateMemCmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)jobTitle ?? DBNull.Value);
                updateMemCmd.Parameters.AddWithValue("org_id", orgId.Value);
                updateMemCmd.Parameters.AddWithValue("user_id", userId);
                await updateMemCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (orgId.HasValue && canEditBrand)
            {
                await using var updateOrgCmd = connection.CreateCommand();
                updateOrgCmd.Transaction = transaction;
                updateOrgCmd.CommandText = """
                    UPDATE public.organizations 
                    SET name = coalesce(@name, name), 
                        timezone = @timezone, 
                        measurement_system = @units, 
                        currency = coalesce(cast(@currency as character(3)), currency),
                        contact_phone = coalesce(@contact_phone, contact_phone),
                        onboarding_details = @details::jsonb,
                        updated_at = now()
                    WHERE id = @org_id;
                    """;
                updateOrgCmd.Parameters.AddWithValue("currency", NpgsqlDbType.Text, (object?)currency ?? DBNull.Value);
                updateOrgCmd.Parameters.AddTyped("name", NpgsqlDbType.Text, brandName);
                updateOrgCmd.Parameters.AddTyped("contact_phone", NpgsqlDbType.Text, whatsappNumber);
                updateOrgCmd.Parameters.AddWithValue("timezone", timezone);
                updateOrgCmd.Parameters.AddWithValue("units", units);
                updateOrgCmd.Parameters.AddWithValue("details", JsonSerializer.Serialize(
                    new
                    {
                        sells = request.Sells?.Distinct(),
                        sellsOn = request.SellsOn?.Distinct(),
                        crops = grows ? request.Crops : null,
                    },
                    JsonSerializerOptions.Web));
                updateOrgCmd.Parameters.AddWithValue("org_id", orgId.Value);
                await updateOrgCmd.ExecuteNonQueryAsync(cancellationToken);

                await using var updateFacCmd = connection.CreateCommand();
                updateFacCmd.Transaction = transaction;
                updateFacCmd.CommandText = """
                    UPDATE public.facilities 
                    SET city = @city, 
                        country = cast(@country as character(2)), 
                        timezone = @timezone, 
                        updated_at = now()
                    WHERE organization_id = @org_id AND is_primary = true;
                    """;
                updateFacCmd.Parameters.AddWithValue("city", city);
                updateFacCmd.Parameters.AddWithValue("country", country);
                updateFacCmd.Parameters.AddWithValue("timezone", timezone);
                updateFacCmd.Parameters.AddWithValue("org_id", orgId.Value);
                await updateFacCmd.ExecuteNonQueryAsync(cancellationToken);

                // Switching farming on also adds the brand's first growing space, in the database.
                if (grows)
                {
                    await using var moduleCmd = EndpointHelpers.Sql(connection, transaction, """
                        insert into public.organization_modules (organization_id, module_code, is_enabled, updated_by_user_id)
                        values (@org_id, 'farm', true, @user_id)
                        on conflict (organization_id, module_code) do update
                            set is_enabled = true, updated_by_user_id = excluded.updated_by_user_id
                        """);
                    moduleCmd.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, orgId.Value);
                    moduleCmd.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
                    await moduleCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                var cropsToInsert = new List<(string Name, string Category, string? Slug)>();
                if (grows && request.Crops?.Selected != null)
                {
                    foreach (var (cat, items) in request.Crops.Selected)
                    {
                        var dbCat = cat == "flowers" ? "edible_flowers" : cat;
                        foreach (var item in items)
                        {
                            var formattedName = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(item.Replace("-", " "));
                            cropsToInsert.Add((formattedName, dbCat, item));
                        }
                    }
                }
                if (grows && request.Crops?.Custom != null)
                {
                    foreach (var (cat, items) in request.Crops.Custom)
                    {
                        var dbCat = cat == "flowers" ? "edible_flowers" : cat;
                        foreach (var item in items)
                        {
                            var formattedName = item.Trim();
                            cropsToInsert.Add((formattedName, dbCat, null));
                        }
                    }
                }

                var validCrops = cropsToInsert
                    .Where(c => !string.IsNullOrWhiteSpace(c.Name) && c.Name.Length <= 100
                        && PgEnum.TryParse<MicroFarmManager.Infrastructure.Persistence.CropCategory>(c.Category, out _))
                    .DistinctBy(c => c.Name.ToLowerInvariant())
                    .Take(200);

                // Each new crop carries grow params so batches can be planned immediately.
                foreach (var (cName, cCat, cSlug) in validCrops)
                {
                    var preset = CropPresets.For(cSlug, cCat);
                    await using var cropCmd = connection.CreateCommand();
                    cropCmd.Transaction = transaction;
                    cropCmd.CommandText = """
                        insert into public.crops (
                            organization_id, name, crop_category, is_active, crop_kind,
                            tray_size, medium, seed_density_grams, soak_hours, germination_days, light_days,
                            expected_yield_grams, light_hours_per_day)
                        select @org_id, @name, @cat::public.crop_category, true, 'single'::public.crop_kind,
                               @tray_size::public.tray_size, @medium::public.growing_medium,
                               @seed_density, @soak_hours, @germination_days, @light_days,
                               @expected_yield, @light_hours
                        where not exists (
                            select 1 from public.crops
                            where organization_id = @org_id and lower(name) = lower(@name))
                        returning id;
                        """;
                    cropCmd.Parameters.AddWithValue("org_id", orgId.Value);
                    cropCmd.Parameters.AddWithValue("name", cName);
                    cropCmd.Parameters.AddWithValue("cat", cCat);
                    cropCmd.Parameters.AddWithValue("tray_size", preset.TraySize);
                    cropCmd.Parameters.AddWithValue("medium", preset.Medium);
                    cropCmd.Parameters.AddWithValue("seed_density", preset.SeedDensityGrams);
                    cropCmd.Parameters.AddWithValue("soak_hours", preset.SoakHours);
                    cropCmd.Parameters.AddWithValue("germination_days", preset.GerminationDays);
                    cropCmd.Parameters.AddWithValue("light_days", preset.LightDays);
                    cropCmd.Parameters.AddWithValue("expected_yield", preset.ExpectedYieldGrams);
                    cropCmd.Parameters.AddWithValue("light_hours", preset.LightHoursPerDay);
                    var cropId = await cropCmd.ExecuteScalarAsync(cancellationToken);

                    if (cropId is Guid newCropId && preset.Stages is { Count: > 0 } stages)
                    {
                        short position = 1;
                        foreach (var stage in stages)
                        {
                            await using var stageCmd = connection.CreateCommand();
                            stageCmd.Transaction = transaction;
                            stageCmd.CommandText = """
                                insert into public.crop_grow_stages
                                    (organization_id, crop_id, position, name, amount, unit, color)
                                values (@org_id, @crop_id, @position, @name, @amount, @unit, @color);
                                """;
                            stageCmd.Parameters.AddWithValue("org_id", orgId.Value);
                            stageCmd.Parameters.AddWithValue("crop_id", newCropId);
                            stageCmd.Parameters.AddWithValue("position", position);
                            stageCmd.Parameters.AddWithValue("name", stage.Name.Trim());
                            stageCmd.Parameters.AddWithValue("amount", Math.Round(stage.Amount, 1));
                            stageCmd.Parameters.AddWithValue("unit", stage.Unit.Trim().ToLowerInvariant());
                            stageCmd.Parameters.AddWithValue("color", stage.Color.Trim().ToLowerInvariant());
                            await stageCmd.ExecuteNonQueryAsync(cancellationToken);
                            position++;
                        }
                    }
                }
            }

            // Only what was sent, so finishing sign-up never blanks what the person already saved.
            var userMetaJson = JsonSerializer.Serialize(
                new Dictionary<string, string?>
                {
                    ["full_name"] = fullName,
                    ["name"] = fullName,
                    ["phone"] = EndpointHelpers.TrimOrNull(request.Profile?.Phone),
                    ["role"] = EndpointHelpers.TrimOrNull(request.Profile?.Role),
                }.Where(entry => entry.Value is not null).ToDictionary());

            await using (var updateMetaCmd = connection.CreateCommand())
            {
                updateMetaCmd.Transaction = transaction;
                updateMetaCmd.CommandText = "select private.merge_user_metadata(@user_id, @meta::jsonb)";
                updateMetaCmd.Parameters.AddWithValue("meta", userMetaJson);
                updateMetaCmd.Parameters.AddWithValue("user_id", userId);
                await updateMetaCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            return Results.Ok(new { success = true, organizationId = orgId, referralStatus });
        }
        catch (PostgresException ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ToProblem(ex);
        }
    }
}

public static class OnboardingRequestValidator
{
    public static Dictionary<string, string[]> Validate(CreateOrganizationRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors[nameof(request.Name)] = ["Organization name is required."];
        }

        if (string.IsNullOrWhiteSpace(request.Slug)
            || !System.Text.RegularExpressions.Regex.IsMatch(
                request.Slug.Trim(),
                "^[a-z0-9]+(-[a-z0-9]+)*$"))
        {
            errors[nameof(request.Slug)] =
                ["Use lowercase letters, numbers, and single hyphens."];
        }

        if (!FarmCalendar.IsKnownTimeZone(request.Timezone))
        {
            errors[nameof(request.Timezone)] = ["A valid IANA timezone such as Asia/Kolkata is required."];
        }

        if (string.IsNullOrWhiteSpace(request.Currency)
            || request.Currency.Trim().Length != 3)
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        var measurementSystem = request.MeasurementSystem?.Trim().ToLowerInvariant();
        if (measurementSystem is not ("metric" or "imperial"))
        {
            errors[nameof(request.MeasurementSystem)] = ["Measurement system must be metric or imperial."];
        }

        if (!string.IsNullOrWhiteSpace(request.Country) && request.Country.Trim().Length != 2)
        {
            errors[nameof(request.Country)] = ["Country must be a 2-letter ISO code."];
        }

        return errors;
    }
}

/// <summary>Rules for POST /onboarding/complete that do not need the database.</summary>
public static partial class OnboardingCompletionRules
{
    public const string DefaultCurrency = "USD";

    public const int ProfileTextMaxLength = 100;

    public const int BrandNameMaxLength = 100;

    /// <summary>The answer that switches the farm module on.</summary>
    public const string Growing = "growing";

    /// <summary>Answers to "What do you sell?". The panel's cards use the same codes.</summary>
    public static readonly string[] SellsCodes = ["food", "beauty", "fashion", "home", "other", Growing];

    /// <summary>Answers to "Where do you sell today?".</summary>
    public static readonly string[] SellsOnCodes =
        ["website", "whatsapp", "instagram", "own_shop", "marketplaces", "other_shops", "not_yet"];

    public static bool Grows(SaveOnboardingRequest request) => request.Sells?.Contains(Growing) == true;

    /// <summary>
    /// "+919876543210" from any usual way of typing it (spaces, a leading 0 or +91), or null when it
    /// isn't a phone number. Another country's number needs its + and code, so an Indian number with
    /// a digit missing isn't taken for one.
    /// </summary>
    public static string? NormalizeWhatsappNumber(string? number) =>
        TatsoiWhatsApp.NormalizePhone(number) is { } phone
        && (IndianMobile().IsMatch(phone)
            || (number!.TrimStart().StartsWith('+') && !phone.StartsWith("+91", StringComparison.Ordinal)))
            ? phone
            : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"^\+91[6-9][0-9]{9}$")]
    private static partial System.Text.RegularExpressions.Regex IndianMobile();

    public static bool IsJoinPath(string? path) =>
        string.Equals(path?.Trim(), "join", StringComparison.OrdinalIgnoreCase);

    /// <summary>Upper-cased ISO code, or null when none was sent.</summary>
    public static string? NormalizeCurrency(string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();

    public static Dictionary<string, string[]> Validate(SaveOnboardingRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (NormalizeCurrency(request.Currency) is { } currency
            && !System.Text.RegularExpressions.Regex.IsMatch(currency, "^[A-Z]{3}$"))
        {
            errors[nameof(request.Currency)] = ["Currency must be a 3-letter ISO code."];
        }

        if (request.Path is { } path
            && !string.IsNullOrWhiteSpace(path)
            && path.Trim().ToLowerInvariant() is not ("create" or "join"))
        {
            errors[nameof(request.Path)] = ["Path must be create or join."];
        }

        if (!string.IsNullOrWhiteSpace(request.Farm?.Timezone) && !FarmClock.IsValidZone(request.Farm.Timezone))
        {
            errors["Farm.Timezone"] = ["Timezone must be a valid IANA time zone such as Asia/Kolkata."];
        }

        if (request.Profile?.FullName is { } fullName && fullName.Trim().Length > ProfileTextMaxLength)
        {
            errors["Profile.FullName"] = [$"Full name must be at most {ProfileTextMaxLength} characters."];
        }

        if (request.Profile?.JobTitle is { } jobTitle && jobTitle.Trim().Length > ProfileTextMaxLength)
        {
            errors["Profile.JobTitle"] = [$"Job title must be at most {ProfileTextMaxLength} characters."];
        }

        if (request.Farm?.Name is { } brandName && brandName.Trim().Length > BrandNameMaxLength)
        {
            errors["Farm.Name"] = [$"Your brand's name must be at most {BrandNameMaxLength} characters."];
        }

        if (request.Sells is { Count: 0 })
        {
            errors[nameof(request.Sells)] = ["Pick at least one."];
        }
        else if (request.Sells?.Except(SellsCodes).Any() == true)
        {
            errors[nameof(request.Sells)] = [$"Choose from {string.Join(", ", SellsCodes)}."];
        }

        if (request.SellsOn?.Except(SellsOnCodes).Any() == true)
        {
            errors[nameof(request.SellsOn)] = [$"Choose from {string.Join(", ", SellsOnCodes)}."];
        }

        if (!string.IsNullOrWhiteSpace(request.WhatsappNumber) && NormalizeWhatsappNumber(request.WhatsappNumber) is null)
        {
            errors[nameof(request.WhatsappNumber)] = ["Enter a WhatsApp number like 98765 43210."];
        }

        return errors;
    }
}

public sealed record CreateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Slug { get; init; }

    public string? Timezone { get; init; } = "UTC";

    public string? Currency { get; init; } = "USD";

    public string? MeasurementSystem { get; init; } = "metric";

    public string? Country { get; init; }

    public Guid? InviteToken { get; init; }

    /// <summary>Another farm's referral code. A bad or self-referral code never blocks onboarding.</summary>
    public string? ReferralCode { get; init; }

    /// <summary>link (opened a /r/ share link) or code (typed it in).</summary>
    public string? ReferralSource { get; init; }
}

/// <param name="ReferralStatus">applied, invalid, self, duplicate or disabled; null when no code was sent.</param>
public sealed record CreateOrganizationResponse(
    Guid OrganizationId,
    Guid MembershipId,
    Guid OwnerRoleId,
    Guid? FacilityId,
    Guid? InviteId,
    bool TokenRefreshRequired,
    string? ReferralStatus = null);

public sealed record OnboardingStateResponse(
    bool IsCompleted,
    OnboardingProfileDto Profile,
    Guid? OrganizationId);

public sealed record OnboardingProfileDto(
    string FullName,
    string Email,
    bool EmailConfirmed,
    string Phone,
    string Role,
    string? JobTitle = null);

public sealed record OnboardingFarmDto(
    string Name,
    string Handle,
    string Timezone,
    string CountryCode,
    string Units,
    string City);

/// <summary>Crops picked during sign-up, by type: microgreens, herbs, flowers or mushrooms.</summary>
public sealed record OnboardingCropsDto(
    Dictionary<string, List<string>>? Selected,
    Dictionary<string, List<string>>? Custom);

/// <param name="Farm">The brand's name, web address, city, country, time zone and units.</param>
/// <param name="Crops">Saved only when <paramref name="Sells"/> includes growing.</param>
/// <param name="Sells">What the brand sells, from <see cref="OnboardingCompletionRules.SellsCodes"/>.</param>
/// <param name="SellsOn">Where it sells today, from <see cref="OnboardingCompletionRules.SellsOnCodes"/>.</param>
/// <param name="WhatsappNumber">Saved as the brand's contact phone.</param>
public sealed record SaveOnboardingRequest(
    OnboardingProfileDto? Profile,
    OnboardingFarmDto? Farm,
    OnboardingCropsDto? Crops = null,
    string? Path = null,
    string? Currency = null,
    string? ReferralCode = null,
    string? ReferralSource = null,
    List<string>? Sells = null,
    List<string>? SellsOn = null,
    string? WhatsappNumber = null);

/// <summary><c>Reason</c> is "invalid" or "taken" when the address can't be used. <c>Suggestions</c> are free ones like it.</summary>
public sealed record HandleAvailabilityResponse(string Handle, bool Available, string? Reason, IReadOnlyList<string> Suggestions);
