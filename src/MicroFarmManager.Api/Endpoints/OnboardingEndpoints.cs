using System.Security.Claims;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Pre-tenant endpoints for turning an authenticated Supabase user into the
/// owner of a new organization. The database RPC is the atomic source of truth
/// for organization, roles, membership, facility skeleton, invite consumption,
/// trial provisioning, active-tenant selection, and retry safety.
/// </summary>
public static class OnboardingEndpoints
{
    private const int MaxOwnedOrganizations = 5;

    private const string HandleTakenMessage =
        "That farm handle is already taken. Go back to Farm Basics and choose another.";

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
    /// Whether a farm handle (organization slug) is free. The caller's own farm's handle counts
    /// as available so editing onboarding does not flag it.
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
        if (normalized.Length is < 3 or > 40 || !HandlePattern.IsMatch(normalized))
        {
            return Results.Ok(new HandleAvailabilityResponse(normalized, false, "invalid"));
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
        return Results.Ok(new HandleAvailabilityResponse(normalized, !taken, taken ? "taken" : null));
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

    private static IResult ToProblem(PostgresException exception)
    {
        var isRaise = exception.SqlState == PostgresErrorCodes.RaiseException;
        var authored = isRaise ? PostgresProblems.AuthoredMessage(exception.MessageText) : null;

        if (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            PostgresProblems.LogRejected(EndpointHelpers.Logger, exception);
            var constraint = exception.ConstraintName ?? string.Empty;
            return Results.Problem(
                title: "Onboarding conflict",
                detail: constraint.Contains("slug", StringComparison.OrdinalIgnoreCase)
                    ? HandleTakenMessage
                    : PostgresProblems.DescribeUnique(exception.ConstraintName),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (authored is not null
            && authored.StartsWith("Slug ", StringComparison.Ordinal)
            && authored.Contains("already taken", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Onboarding conflict",
                detail: HandleTakenMessage,
                statusCode: StatusCodes.Status409Conflict);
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

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        string email = "";
        string? rawMetadata = null;
        string? phone = null;
        bool emailConfirmed = false;

        await using (var userCmd = connection.CreateCommand())
        {
            userCmd.CommandText = "SELECT email, raw_user_meta_data::text, phone, email_confirmed_at IS NOT NULL FROM auth.users WHERE id = @id";
            userCmd.Parameters.AddWithValue("id", userId);
            await using var reader = await userCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                email = reader.IsDBNull(0) ? "" : reader.GetString(0);
                rawMetadata = reader.IsDBNull(1) ? null : reader.GetString(1);
                phone = reader.IsDBNull(2) ? null : reader.GetString(2);
                emailConfirmed = reader.GetBoolean(3);
            }
        }

        Guid? orgId = null;
        string farmName = "";
        string farmSlug = "";
        string timezone = "UTC";
        string units = "metric";
        string countryCode = "IN";
        string city = "";
        string? onboardingDetailsJson = null;

        await using (var orgCmd = connection.CreateCommand())
        {
            orgCmd.CommandText = """
                SELECT o.id, o.name, o.slug, o.timezone, o.measurement_system, o.onboarding_details::text,
                       f.city, f.country
                FROM public.organization_memberships m
                JOIN public.organizations o ON o.id = m.organization_id
                LEFT JOIN public.facilities f ON f.organization_id = o.id AND f.is_primary = true
                WHERE m.user_id = @id AND m.status = 'active'
                ORDER BY m.created_at ASC
                LIMIT 1;
                """;
            orgCmd.Parameters.AddWithValue("id", userId);
            await using var reader = await orgCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                orgId = reader.GetGuid(0);
                farmName = reader.GetString(1);
                farmSlug = reader.GetString(2);
                timezone = reader.GetString(3);
                units = reader.GetString(4);
                onboardingDetailsJson = reader.IsDBNull(5) ? null : reader.GetString(5);
                city = reader.IsDBNull(6) ? "" : reader.GetString(6);
                countryCode = reader.IsDBNull(7) ? "IN" : reader.GetString(7).Trim();
            }
        }

        var existingCrops = new List<(string name, string category)>();
        if (orgId.HasValue)
        {
            await using var cropsCmd = connection.CreateCommand();
            cropsCmd.CommandText = "SELECT name, crop_category::text FROM public.crops WHERE organization_id = @org_id AND is_active = true;";
            cropsCmd.Parameters.AddWithValue("org_id", orgId.Value);
            await using var reader = await cropsCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existingCrops.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        string fullName = "";
        string userRole = "owner";
        var cropTypes = new List<string>();
        var selectedCrops = new Dictionary<string, List<string>>
        {
            ["microgreens"] = new(),
            ["herbs"] = new(),
            ["flowers"] = new(),
            ["mushrooms"] = new()
        };
        var customCrops = new Dictionary<string, List<string>>
        {
            ["microgreens"] = new(),
            ["herbs"] = new(),
            ["flowers"] = new(),
            ["mushrooms"] = new()
        };
        string? farmSetup = null;
        var channels = new List<string>();
        string? referral = null;
        var weekly = new Dictionary<string, int>
        {
            ["microgreens"] = 25,
            ["herbs"] = 40,
            ["flowers"] = 15,
            ["mushrooms"] = 20
        };

        if (!string.IsNullOrWhiteSpace(rawMetadata))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(rawMetadata);
                var root = doc.RootElement;
                if (root.TryGetProperty("full_name", out var fn)) fullName = fn.GetString() ?? "";
                else if (root.TryGetProperty("name", out var n)) fullName = n.GetString() ?? "";
                if (root.TryGetProperty("role", out var r)) userRole = r.GetString() ?? "owner";
                if (root.TryGetProperty("phone", out var p) && string.IsNullOrEmpty(phone)) phone = p.GetString();
                if (root.TryGetProperty("farm_setup", out var fs)) farmSetup = fs.GetString();
                if (root.TryGetProperty("referral", out var refProp)) referral = refProp.GetString();
            }
            catch {}
        }

        foreach (var crop in existingCrops)
        {
            var key = crop.category == "edible_flowers" ? "flowers" : crop.category;
            if (selectedCrops.ContainsKey(key))
            {
                var slug = crop.name.ToLowerInvariant().Replace(" ", "-");
                if (!selectedCrops[key].Contains(slug)) selectedCrops[key].Add(slug);
                if (!cropTypes.Contains(key)) cropTypes.Add(key);
            }
        }

        if (!string.IsNullOrWhiteSpace(onboardingDetailsJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(onboardingDetailsJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("crops", out var cObj))
                {
                    if (cObj.TryGetProperty("types", out var ctArr))
                    {
                        foreach (var el in ctArr.EnumerateArray())
                        {
                            var t = el.GetString();
                            if (t != null && !cropTypes.Contains(t)) cropTypes.Add(t);
                        }
                    }
                    if (cObj.TryGetProperty("selected", out var selObj))
                    {
                        foreach (var prop in selObj.EnumerateObject())
                        {
                            if (selectedCrops.ContainsKey(prop.Name))
                            {
                                foreach (var el in prop.Value.EnumerateArray())
                                {
                                    var item = el.GetString();
                                    if (item != null && !selectedCrops[prop.Name].Contains(item))
                                        selectedCrops[prop.Name].Add(item);
                                }
                            }
                        }
                    }
                    if (cObj.TryGetProperty("custom", out var custObj))
                    {
                        foreach (var prop in custObj.EnumerateObject())
                        {
                            if (customCrops.ContainsKey(prop.Name))
                            {
                                foreach (var el in prop.Value.EnumerateArray())
                                {
                                    var item = el.GetString();
                                    if (item != null && !customCrops[prop.Name].Contains(item))
                                        customCrops[prop.Name].Add(item);
                                }
                            }
                        }
                    }
                }
                if (root.TryGetProperty("personalize", out var pObj))
                {
                    if (pObj.TryGetProperty("setup", out var s) && s.GetString() != null) farmSetup = s.GetString();
                    if (pObj.TryGetProperty("referral", out var refProp) && refProp.GetString() != null) referral = refProp.GetString();
                    if (pObj.TryGetProperty("channels", out var chArr))
                    {
                        channels.Clear();
                        foreach (var ch in chArr.EnumerateArray())
                        {
                            var v = ch.GetString();
                            if (v != null) channels.Add(v);
                        }
                    }
                    if (pObj.TryGetProperty("weekly", out var wObj))
                    {
                        foreach (var prop in wObj.EnumerateObject())
                        {
                            if (prop.Value.TryGetInt32(out var val)) weekly[prop.Name] = val;
                        }
                    }
                }
            }
            catch {}
        }

        var response = new OnboardingStateResponse(
            IsCompleted: orgId.HasValue,
            Profile: new OnboardingProfileDto(fullName, email, emailConfirmed, phone ?? "", userRole),
            Farm: new OnboardingFarmDto(farmName, farmSlug, timezone, countryCode, units, city),
            Crops: new OnboardingCropsDto(cropTypes, selectedCrops, customCrops),
            Personalize: new OnboardingPersonalizeDto(farmSetup, weekly, channels, referral, false),
            OrganizationId: orgId
        );

        return Results.Ok(response);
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
        var jobTitle = EndpointHelpers.TrimOrNull(request.Profile.JobTitle);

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

            // Farm-level settings belong to members who can manage the
            // organization. Anyone else completing onboarding only updates
            // their own profile.
            var canEditFarm = !orgId.HasValue
                || (await TeamAuthorization.GetCallerPermissionsAsync(
                        connection, transaction, orgId.Value, userId, cancellationToken))
                    .Contains("organization:manage");

            var farmName = string.IsNullOrWhiteSpace(request.Farm.Name) ? "My Micro Farm" : request.Farm.Name.Trim();
            var farmSlug = string.IsNullOrWhiteSpace(request.Farm.Handle) 
                ? "my-farm-" + Guid.NewGuid().ToString("N")[..6] 
                : request.Farm.Handle.Trim().ToLowerInvariant();
            var timezone = FarmCalendar.IsKnownTimeZone(request.Farm.Timezone) ? request.Farm.Timezone!.Trim() : "UTC";
            var units = request.Farm.Units?.Trim().ToLowerInvariant() == "imperial" ? "imperial" : "metric";
            var country = string.IsNullOrWhiteSpace(request.Farm.CountryCode) ? "IN" : request.Farm.CountryCode.Trim().ToUpperInvariant();
            if (country.Length > 2) country = country[..2];
            var city = request.Farm.City?.Trim() ?? "";

            var detailsJson = System.Text.Json.JsonSerializer.Serialize(request);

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
                rpcCmd.Parameters.AddWithValue("name", farmName);
                rpcCmd.Parameters.AddWithValue("slug", farmSlug);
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

            if (orgId.HasValue && !string.IsNullOrWhiteSpace(request.Profile.FullName))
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
                updateMemCmd.Parameters.AddWithValue("display_name", request.Profile.FullName.Trim());
                updateMemCmd.Parameters.AddWithValue("job_title", NpgsqlDbType.Varchar, (object?)jobTitle ?? DBNull.Value);
                updateMemCmd.Parameters.AddWithValue("org_id", orgId.Value);
                updateMemCmd.Parameters.AddWithValue("user_id", userId);
                await updateMemCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            if (orgId.HasValue && canEditFarm)
            {
                await using var updateOrgCmd = connection.CreateCommand();
                updateOrgCmd.Transaction = transaction;
                updateOrgCmd.CommandText = """
                    UPDATE public.organizations 
                    SET name = coalesce(@name, name), 
                        timezone = @timezone, 
                        measurement_system = @units, 
                        currency = coalesce(cast(@currency as character(3)), currency),
                        onboarding_details = @details::jsonb,
                        updated_at = now()
                    WHERE id = @org_id;
                    """;
                updateOrgCmd.Parameters.AddWithValue("currency", NpgsqlDbType.Text, (object?)currency ?? DBNull.Value);
                updateOrgCmd.Parameters.AddWithValue(
                    "name",
                    NpgsqlDbType.Varchar,
                    string.IsNullOrWhiteSpace(request.Farm.Name) ? DBNull.Value : farmName);
                updateOrgCmd.Parameters.AddWithValue("timezone", timezone);
                updateOrgCmd.Parameters.AddWithValue("units", units);
                updateOrgCmd.Parameters.AddWithValue("details", detailsJson);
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

                var cropsToInsert = new List<(string Name, string Category, string? Slug)>();
                if (request.Crops?.Selected != null)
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
                if (request.Crops?.Custom != null)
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

                // Each new crop gets a Standard variety and a default recipe, so
                // the catalog shows growing details and batches can be planned.
                foreach (var (cName, cCat, cSlug) in validCrops)
                {
                    var preset = CropPresets.For(cSlug, cCat);
                    await using var cropCmd = connection.CreateCommand();
                    cropCmd.Transaction = transaction;
                    cropCmd.CommandText = """
                        with inserted as (
                            insert into public.crops (organization_id, name, crop_category, is_active)
                            select @org_id, @name, @cat::public.crop_category, true
                            where not exists (
                                select 1 from public.crops
                                where organization_id = @org_id and lower(name) = lower(@name))
                            returning id
                        ),
                        variety as (
                            insert into public.crop_varieties (organization_id, crop_id, name, is_active)
                            select @org_id, id, 'Standard', true from inserted
                            returning id
                        )
                        insert into public.growing_recipes (
                            organization_id, crop_variety_id, name, recipe_type, tray_size, medium,
                            seed_density_grams, soak_hours, germination_days, light_days,
                            expected_yield_grams, light_hours_per_day, is_default, is_active)
                        select @org_id, id, @recipe_name, 'single_variety'::public.recipe_type,
                               @tray_size::public.tray_size, @medium::public.growing_medium,
                               @seed_density, @soak_hours, @germination_days, @light_days,
                               @expected_yield, @light_hours, true, true
                        from variety
                        returning id;
                        """;
                    cropCmd.Parameters.AddWithValue("org_id", orgId.Value);
                    cropCmd.Parameters.AddWithValue("name", cName);
                    cropCmd.Parameters.AddWithValue("cat", cCat);
                    var recipeName = $"{cName} {preset.RecipeSuffix}";
                    cropCmd.Parameters.AddWithValue("recipe_name", recipeName.Length <= 100 ? recipeName : cName);
                    cropCmd.Parameters.AddWithValue("tray_size", preset.TraySize);
                    cropCmd.Parameters.AddWithValue("medium", preset.Medium);
                    cropCmd.Parameters.AddWithValue("seed_density", preset.SeedDensityGrams);
                    cropCmd.Parameters.AddWithValue("soak_hours", preset.SoakHours);
                    cropCmd.Parameters.AddWithValue("germination_days", preset.GerminationDays);
                    cropCmd.Parameters.AddWithValue("light_days", preset.LightDays);
                    cropCmd.Parameters.AddWithValue("expected_yield", preset.ExpectedYieldGrams);
                    cropCmd.Parameters.AddWithValue("light_hours", preset.LightHoursPerDay);
                    var recipeId = await cropCmd.ExecuteScalarAsync(cancellationToken);

                    if (recipeId is Guid newRecipeId && preset.Stages is { Count: > 0 } stages)
                    {
                        short position = 1;
                        foreach (var stage in stages)
                        {
                            await using var stageCmd = connection.CreateCommand();
                            stageCmd.Transaction = transaction;
                            stageCmd.CommandText = """
                                insert into public.growing_recipe_stages
                                    (organization_id, growing_recipe_id, position, name, amount, unit, color)
                                values (@org_id, @recipe_id, @position, @name, @amount, @unit, @color);
                                """;
                            stageCmd.Parameters.AddWithValue("org_id", orgId.Value);
                            stageCmd.Parameters.AddWithValue("recipe_id", newRecipeId);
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

            var userMetaJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                full_name = request.Profile.FullName,
                name = request.Profile.FullName,
                phone = request.Profile.Phone,
                role = request.Profile.Role,
                farm_setup = request.Personalize?.Setup,
                referral = request.Personalize?.Referral,
                order_channels = request.Personalize?.Channels,
                crops = request.Crops
            });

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
public static class OnboardingCompletionRules
{
    public const string DefaultCurrency = "USD";

    public const int ProfileTextMaxLength = 100;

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
    OnboardingFarmDto Farm,
    OnboardingCropsDto Crops,
    OnboardingPersonalizeDto Personalize,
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

public sealed record OnboardingCropsDto(
    List<string> Types,
    Dictionary<string, List<string>> Selected,
    Dictionary<string, List<string>> Custom);

public sealed record OnboardingPersonalizeDto(
    string? Setup,
    Dictionary<string, int> Weekly,
    List<string> Channels,
    string? Referral,
    bool Skipped);

public sealed record SaveOnboardingRequest(
    OnboardingProfileDto Profile,
    OnboardingFarmDto Farm,
    OnboardingCropsDto Crops,
    OnboardingPersonalizeDto Personalize,
    string? Path = null,
    string? Currency = null,
    string? ReferralCode = null,
    string? ReferralSource = null);

/// <summary><c>Reason</c> is "invalid" or "taken" when the handle cannot be used.</summary>
public sealed record HandleAvailabilityResponse(string Handle, bool Available, string? Reason);

