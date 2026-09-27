using System.Security.Claims;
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

        return app;
    }

    private static async Task<IResult> CreateOrganizationAsync(
        CreateOrganizationRequest request,
        ClaimsPrincipal user,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKeyHeader,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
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
                        p_invite_token => @invite_token
                    ) as payload
                )
                select
                    (payload ->> 'organization_id')::uuid,
                    (payload ->> 'membership_id')::uuid,
                    (payload ->> 'owner_role_id')::uuid,
                    nullif(payload ->> 'facility_id', '')::uuid,
                    nullif(payload ->> 'invite_id', '')::uuid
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
                TokenRefreshRequired: true);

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

    private static IResult ToProblem(PostgresException exception)
    {
        var detail = exception.MessageText;

        if (exception.SqlState == PostgresErrorCodes.UniqueViolation
            || detail.Contains("already taken", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Idempotency key", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Onboarding conflict",
                detail: detail,
                statusCode: StatusCodes.Status409Conflict);
        }

        if (detail.Contains("invite", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("invitation", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("signups", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(
                title: "Signup not permitted",
                detail: detail,
                statusCode: StatusCodes.Status403Forbidden);
        }

        if (exception.SqlState == PostgresErrorCodes.RaiseException
            || exception.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return Results.Problem(
                title: "Invalid onboarding request",
                detail: detail,
                statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Problem(
            title: "Organization onboarding failed",
            detail: detail,
            statusCode: StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// A stable per-user key makes retries of the completion flow idempotent:
    /// the RPC recognizes the replay instead of creating a second organization.
    /// </summary>
    private static Guid DeriveIdempotencyKey(Guid userId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes($"mfm-onboarding:{userId:N}"));
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50); // version 5
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(guidBytes);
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
                email = reader.GetString(0);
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
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.FindFirstValue("sub"), out var userId) || userId == Guid.Empty)
        {
            return Results.Problem("Invalid identity", statusCode: StatusCodes.Status401Unauthorized);
        }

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

            Guid? orgId = null;
            await using (var checkCmd = connection.CreateCommand())
            {
                checkCmd.Transaction = transaction;
                checkCmd.CommandText = "SELECT organization_id FROM public.organization_memberships WHERE user_id = @id AND status = 'active' LIMIT 1";
                checkCmd.Parameters.AddWithValue("id", userId);
                var val = await checkCmd.ExecuteScalarAsync(cancellationToken);
                if (val is Guid g) orgId = g;
            }

            if (orgId.HasValue)
            {
                // Rewriting organization settings is an owner/manager action. The
                // app_roles claim can be stale before a token refresh, so fall
                // back to the roles table inside this transaction.
                var isAdmin = OrganizationEndpoints.HasOrgAdminRole(user);
                if (!isAdmin)
                {
                    await using var roleCmd = connection.CreateCommand();
                    roleCmd.Transaction = transaction;
                    roleCmd.CommandText = """
                        select 1
                        from public.organization_memberships m
                        join public.membership_roles mr on mr.membership_id = m.id
                        join public.roles r on r.id = mr.role_id
                        where m.organization_id = @org_id
                          and m.user_id = @user_id
                          and m.status = 'active'
                          and r.code in ('owner', 'manager')
                        limit 1;
                        """;
                    roleCmd.Parameters.AddWithValue("org_id", orgId.Value);
                    roleCmd.Parameters.AddWithValue("user_id", userId);
                    isAdmin = await roleCmd.ExecuteScalarAsync(cancellationToken) is not null;
                }

                if (!isAdmin)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return Results.Problem(
                        title: "Insufficient role",
                        detail: "Only owners and managers can update organization onboarding details.",
                        statusCode: StatusCodes.Status403Forbidden);
                }
            }

            var farmName = string.IsNullOrWhiteSpace(request.Farm.Name) ? "My Micro Farm" : request.Farm.Name.Trim();
            var farmSlug = string.IsNullOrWhiteSpace(request.Farm.Handle) 
                ? "my-farm-" + Guid.NewGuid().ToString("N")[..6] 
                : request.Farm.Handle.Trim().ToLowerInvariant();
            var timezone = string.IsNullOrWhiteSpace(request.Farm.Timezone) ? "UTC" : request.Farm.Timezone.Trim();
            var units = request.Farm.Units?.Trim().ToLowerInvariant() == "imperial" ? "imperial" : "metric";
            var country = string.IsNullOrWhiteSpace(request.Farm.CountryCode) ? "IN" : request.Farm.CountryCode.Trim().ToUpperInvariant();
            if (country.Length > 2) country = country[..2];
            var city = request.Farm.City?.Trim() ?? "";

            var detailsJson = System.Text.Json.JsonSerializer.Serialize(request);

            if (!orgId.HasValue)
            {
                await using var rpcCmd = connection.CreateCommand();
                rpcCmd.Transaction = transaction;
                rpcCmd.CommandText = """
                    select (public.create_organization(
                        p_name => @name,
                        p_slug => @slug,
                        p_timezone => @timezone,
                        p_currency => 'USD'::char(3),
                        p_measurement_system => @measurement_system,
                        p_country => cast(@country as character(2)),
                        p_idempotency_key => @idempotency_key
                    ) ->> 'organization_id')::uuid;
                    """;
                rpcCmd.Parameters.AddWithValue("name", farmName);
                rpcCmd.Parameters.AddWithValue("slug", farmSlug);
                rpcCmd.Parameters.AddWithValue("timezone", timezone);
                rpcCmd.Parameters.AddWithValue("measurement_system", units);
                rpcCmd.Parameters.AddWithValue("country", country);
                rpcCmd.Parameters.AddWithValue("idempotency_key", DeriveIdempotencyKey(userId));
                var createdId = await rpcCmd.ExecuteScalarAsync(cancellationToken);
                if (createdId is Guid cGuid) orgId = cGuid;
            }

            if (orgId.HasValue)
            {
                await using var updateOrgCmd = connection.CreateCommand();
                updateOrgCmd.Transaction = transaction;
                updateOrgCmd.CommandText = """
                    UPDATE public.organizations 
                    SET name = @name, 
                        timezone = @timezone, 
                        measurement_system = @units, 
                        onboarding_details = @details::jsonb,
                        updated_at = now()
                    WHERE id = @org_id;
                    """;
                updateOrgCmd.Parameters.AddWithValue("name", farmName);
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

                if (!string.IsNullOrWhiteSpace(request.Profile.FullName))
                {
                    await using var updateMemCmd = connection.CreateCommand();
                    updateMemCmd.Transaction = transaction;
                    updateMemCmd.CommandText = """
                        UPDATE public.organization_memberships 
                        SET display_name = @display_name,
                            job_title = @job_title,
                            updated_at = now()
                        WHERE organization_id = @org_id AND user_id = @user_id;
                        """;
                    updateMemCmd.Parameters.AddWithValue("display_name", request.Profile.FullName.Trim());
                    updateMemCmd.Parameters.AddWithValue("job_title", request.Profile.Role ?? "Owner");
                    updateMemCmd.Parameters.AddWithValue("org_id", orgId.Value);
                    updateMemCmd.Parameters.AddWithValue("user_id", userId);
                    await updateMemCmd.ExecuteNonQueryAsync(cancellationToken);
                }

                var cropsToInsert = new List<(string name, string cat)>();
                if (request.Crops?.Selected != null)
                {
                    foreach (var (cat, items) in request.Crops.Selected)
                    {
                        var dbCat = cat == "flowers" ? "edible_flowers" : cat;
                        foreach (var item in items)
                        {
                            var formattedName = System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(item.Replace("-", " "));
                            cropsToInsert.Add((formattedName, dbCat));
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
                            cropsToInsert.Add((formattedName, dbCat));
                        }
                    }
                }

                foreach (var (cName, cCat) in cropsToInsert)
                {
                    await using var cropCmd = connection.CreateCommand();
                    cropCmd.Transaction = transaction;
                    cropCmd.CommandText = """
                        DO $$
                        DECLARE
                            v_crop_id uuid;
                        BEGIN
                            SELECT id INTO v_crop_id 
                            FROM public.crops 
                            WHERE organization_id = @org_id AND lower(name) = lower(@name);

                            IF v_crop_id IS NULL THEN
                                INSERT INTO public.crops (organization_id, name, crop_category, is_active)
                                VALUES (@org_id, @name, @cat::public.crop_category, true)
                                RETURNING id INTO v_crop_id;

                                INSERT INTO public.crop_varieties (organization_id, crop_id, name, is_active)
                                VALUES (@org_id, v_crop_id, 'Standard', true);
                            END IF;
                        END $$;
                        """;
                    cropCmd.Parameters.AddWithValue("org_id", orgId.Value);
                    cropCmd.Parameters.AddWithValue("name", cName);
                    cropCmd.Parameters.AddWithValue("cat", cCat);
                    await cropCmd.ExecuteNonQueryAsync(cancellationToken);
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
                updateMetaCmd.CommandText = """
                    UPDATE auth.users 
                    SET raw_user_meta_data = coalesce(raw_user_meta_data, '{}'::jsonb) || @meta::jsonb,
                        phone = coalesce(nullif(@phone, ''), phone)
                    WHERE id = @user_id;
                    """;
                updateMetaCmd.Parameters.AddWithValue("meta", userMetaJson);
                updateMetaCmd.Parameters.AddWithValue("phone", request.Profile.Phone ?? "");
                updateMetaCmd.Parameters.AddWithValue("user_id", userId);
                await updateMetaCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);

            return Results.Ok(new { success = true, organizationId = orgId });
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

        if (string.IsNullOrWhiteSpace(request.Timezone))
        {
            errors[nameof(request.Timezone)] = ["An IANA timezone is required."];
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

public sealed record CreateOrganizationRequest
{
    public string? Name { get; init; }

    public string? Slug { get; init; }

    public string? Timezone { get; init; } = "UTC";

    public string? Currency { get; init; } = "USD";

    public string? MeasurementSystem { get; init; } = "metric";

    public string? Country { get; init; }

    public Guid? InviteToken { get; init; }
}

public sealed record CreateOrganizationResponse(
    Guid OrganizationId,
    Guid MembershipId,
    Guid OwnerRoleId,
    Guid? FacilityId,
    Guid? InviteId,
    bool TokenRefreshRequired);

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
    string Role);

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
    OnboardingPersonalizeDto Personalize);

