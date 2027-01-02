using System.Text.Json;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Orders;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Writes a whole product in one transaction: the product, its sizes, photos, categories and
/// food details. Triggers copy what is shared onto every size, and keep each price.
/// </summary>
internal static class ProductGroupWriter
{
    private sealed record ExistingSize(
        Guid Id, string? Option1, string? Option2, string? Option3, string Sku, string? Barcode, bool IsActive, bool IncludesTax)
    {
        public string Key => SizeDraft.KeyOf(Option1, Option2, Option3);
    }

    /// <summary>Returns null when the product was saved, otherwise the problem to answer with.</summary>
    public static async Task<(Guid Id, IResult? Problem)> SaveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid? id,
        ProductGroupWrite request,
        ProductDraft draft,
        CancellationToken cancellationToken)
    {
        var groupId = id ?? Guid.NewGuid();
        string? productType = null;
        Guid? cropId = null;
        string? looseUnit = null;
        if (id is not null)
        {
            var version = await LockAsync(connection, transaction, orgId, groupId, cancellationToken);
            if (version is null)
            {
                return (groupId, EndpointHelpers.NotFound("Product not found."));
            }

            if (string.IsNullOrWhiteSpace(request.Version))
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.Version), "Send the version you read."));
            }

            if (version != request.Version)
            {
                return (groupId, PostgresProblems.Concurrency());
            }

            (productType, cropId, looseUnit) = await KindAsync(connection, transaction, orgId, groupId, cancellationToken);
            if (draft.ProductType is not null && productType is not null && draft.ProductType != productType)
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.ProductType), "This can't change once a product is saved. Add a new product instead."));
            }
        }

        if (productType is null)
        {
            productType = draft.ProductType
                ?? (request.BlendItems is { Count: > 0 } ? "blend_mix_cut" : request.CropId is not null ? "single_variety_cut" : "other");
            cropId = productType == "blend_mix_cut" ? null : request.CropId;
            if (productType == "single_variety_cut" && cropId is null)
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.CropId), "Choose the crop it's made from."));
            }

            if (productType == "blend_mix_cut" && request.BlendItems is not { Count: > 0 })
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.BlendItems), "Choose the crops in this mix."));
            }
        }

        if (request.BlendItems is { Count: > 0 } && productType != "blend_mix_cut")
        {
            return (groupId, EndpointHelpers.Invalid(nameof(request.BlendItems), "Only a mix has several crops."));
        }

        looseUnit = draft.LooseUnit == ProductGroupRules.InPacks ? null : draft.LooseUnit ?? looseUnit;
        if (looseUnit is not null)
        {
            if (productType != "other")
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.LooseUnit), "Something you grow is sold in packs."));
            }

            // Loose and packed food often have different rates, so the brand's usual one could be wrong.
            if (request.TaxRatePercent is null
                && await GstTypes.OfAsync(connection, transaction, orgId, cancellationToken) == GstTypes.Registered)
            {
                return (groupId, EndpointHelpers.Invalid(nameof(request.TaxRatePercent), "Choose its GST rate."));
            }

            draft.SellLoose();
            // Only the counter has a scale.
            request = request with { PublishShiso = false, PublishBranded = false };
        }

        if (request.PublishBranded == true && !await ProductEndpoints.BrandedAppActiveAsync(connection, transaction, orgId, cancellationToken))
        {
            return (groupId, EndpointHelpers.Invalid(nameof(request.PublishBranded), "Your own app isn't on yet."));
        }

        if (await NameTakenAsync(connection, transaction, orgId, groupId, draft.Name, cancellationToken))
        {
            return (groupId, EndpointHelpers.Invalid(nameof(request.Name), $"You already have a product called {draft.Name}."));
        }

        var existing = id is null ? [] : await ReadSizesAsync(connection, transaction, orgId, groupId, cancellationToken);
        if (Match(draft, existing) is { } unknown)
        {
            return (groupId, EndpointHelpers.Invalid($"Sizes[{unknown}].Id", "This size was removed. Close the product and open it again."));
        }

        await FreeRemovedCodesAsync(connection, transaction, orgId, groupId, draft, cancellationToken);
        if (await CodesTakenAsync(connection, transaction, orgId, groupId, draft, cancellationToken) is { } taken)
        {
            return (groupId, taken);
        }

        if (draft.Extras?.GoesOnSaleAt is { } goesOnSale && await HasPassedAsync(connection, transaction, orgId, goesOnSale, cancellationToken))
        {
            return (groupId, EndpointHelpers.Invalid(ExtrasField(nameof(ProductExtrasWrite.GoesOnSaleAt)), "That time has passed. Pick a later one."));
        }

        await SaveGroupAsync(connection, transaction, orgId, groupId, id is null, request, draft, looseUnit, cancellationToken);
        await SaveSizesAsync(connection, transaction, orgId, groupId, request, draft, existing, productType, cropId, cancellationToken);

        if (request.Images is not null)
        {
            await SaveImagesAsync(connection, transaction, orgId, groupId, KeepKnownOptions(request.Images, draft), cancellationToken);
        }

        if (request.Facts is not null)
        {
            await SaveFactsAsync(connection, transaction, orgId, groupId, request.Facts, cancellationToken);
        }

        if (request.DetailSections is not null)
        {
            await SaveSectionsAsync(connection, transaction, orgId, groupId, request.DetailSections, cancellationToken);
        }

        if (draft.CategoryIds is not null
            && !await SaveCategoriesAsync(connection, transaction, orgId, groupId, draft.CategoryIds, cancellationToken))
        {
            return (groupId, EndpointHelpers.Invalid(nameof(request.CategoryIds), "One of those categories was deleted. Pick again."));
        }

        if (draft.Food is not null)
        {
            await SaveFoodAsync(connection, transaction, orgId, groupId, draft.Food, cancellationToken);
        }

        if (draft.Extras is { } extras)
        {
            if (!await SaveGoesWithAsync(connection, transaction, orgId, groupId, extras.GoesWith ?? [], cancellationToken))
            {
                return (groupId, EndpointHelpers.Invalid(ExtrasField(nameof(extras.GoesWith)), "One of those products was deleted. Pick again."));
            }

            if (extras.WebAddress is { } address
                && await SaveAddressAsync(connection, transaction, orgId, groupId, draft.Name, address, cancellationToken) is { } wrong)
            {
                return (groupId, EndpointHelpers.Invalid(ExtrasField(nameof(extras.WebAddress)), wrong));
            }
        }

        return await NeedsPhotoAsync(connection, transaction, orgId, groupId, cancellationToken)
            ? (groupId, EndpointHelpers.Invalid(nameof(request.Images), "Shiso needs at least one photo."))
            : (groupId, null);
    }

    /// <summary>
    /// Locks a product and its sizes, and returns a version that changes whenever either does.
    /// Null when there is no such product.
    /// </summary>
    public static async Task<string?> LockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using (var group = EndpointHelpers.Sql(connection, transaction,
            "select 1 from public.product_groups where id = @id and organization_id = @org_id and removed_at is null for update"))
        {
            group.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await group.ExecuteScalarAsync(cancellationToken) is null)
            {
                return null;
            }
        }

        await using (var sizes = EndpointHelpers.Sql(connection, transaction,
            "select 1 from public.products where group_id = @id and organization_id = @org_id order by id for update"))
        {
            sizes.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await sizes.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var version = EndpointHelpers.Sql(connection, transaction,
            $"select {VersionSql} from public.product_groups g where g.id = @id and g.organization_id = @org_id");
        version.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return (string?)await version.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>For a product aliased as g.</summary>
    public const string VersionSql = """
        md5(extract(epoch from g.updated_at)::text || coalesce((
            select string_agg(v.id::text || extract(epoch from v.updated_at)::text, ',' order by v.id)
            from public.products v
            where v.group_id = g.id and v.organization_id = g.organization_id), ''))
        """;

    /// <summary>Whether a product that is for sale on Shiso, or will be by itself, has no photo.</summary>
    public static async Task<bool> NeedsPhotoAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select exists(
                select 1 from public.product_groups g
                where g.id = @id and g.organization_id = @org_id
                  and g.removed_at is null and (g.status = 'on_sale' or g.goes_on_sale_at is not null) and g.publish_shiso
                  and not exists (
                      select 1 from public.product_group_images i
                      where i.group_id = g.id and i.organization_id = g.organization_id))
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<(string? Type, Guid? CropId, string? LooseUnit)> KindAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select product_type::text, crop_id, loose_unit from public.products
            where group_id = @id and organization_id = @org_id
            order by is_active desc, size_order, id
            limit 1
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), Text(reader, 2))
            : (null, null, null);
    }

    private static async Task<bool> NameTakenAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, string name, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select exists(
                select 1 from public.product_groups
                where organization_id = @org_id and lower(name) = lower(@name) and removed_at is null and id <> @id)
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("name", NpgsqlDbType.Text, name);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<List<ExistingSize>> ReadSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select id, option1, option2, option3, sku, barcode, is_active, price_includes_tax
            from public.products
            where group_id = @id and organization_id = @org_id
            order by is_active desc, size_order, id
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var sizes = new List<ExistingSize>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sizes.Add(new ExistingSize(
                reader.GetGuid(0), Text(reader, 1), Text(reader, 2), Text(reader, 3), reader.GetString(4), Text(reader, 5), reader.GetBoolean(6), reader.GetBoolean(7)));
        }

        return sizes;
    }

    /// <summary>
    /// Gives every size its ID. One sent without an ID takes the row that already has its
    /// options, so a size that was removed and added again is the same size as before.
    /// Returns the position of a size whose ID isn't part of this product.
    /// </summary>
    private static int? Match(ProductDraft draft, List<ExistingSize> existing)
    {
        var known = existing.ToDictionary(s => s.Id);
        for (var i = 0; i < draft.Sizes.Count; i++)
        {
            if (draft.Sizes[i].Id is { } id && !known.ContainsKey(id))
            {
                return i;
            }
        }

        var free = existing
            .Where(s => draft.Sizes.All(d => d.Id != s.Id))
            .GroupBy(s => s.Key)
            .ToDictionary(g => g.Key, g => g.First().Id);
        for (var i = 0; i < draft.Sizes.Count; i++)
        {
            if (draft.Sizes[i].Id is null && free.Remove(draft.Sizes[i].Key, out var id))
            {
                draft.Sizes[i] = draft.Sizes[i] with { Id = id };
            }
        }

        return null;
    }

    /// <summary>A removed product or size keeps its orders, but not its SKUs and barcodes, so they can be used again.</summary>
    private static Task FreeRemovedCodesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, ProductDraft draft, CancellationToken cancellationToken) =>
        FreeRemovedCodesAsync(
            connection, transaction, orgId, groupId,
            [.. draft.Sizes.Where(s => s.Sku is not null).Select(s => s.Sku!)],
            [.. draft.Sizes.Where(s => s.Barcode is not null).Select(s => s.Barcode!)],
            [.. draft.Sizes.Where(s => s.Id is not null).Select(s => s.Id!.Value)],
            cancellationToken);

    private static async Task FreeRemovedCodesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId,
        string[] skus, string[] barcodes, Guid[] kept, CancellationToken cancellationToken)
    {
        if (skus.Length == 0 && barcodes.Length == 0)
        {
            return;
        }

        await using var command = EndpointHelpers.Sql(connection, transaction, """
            update public.products p
            set sku = case when p.sku = any(@skus) then left(p.sku, 41) || '-' || left(p.id::text, 8) else p.sku end,
                barcode = case when p.barcode = any(@barcodes) then null else p.barcode end
            from public.product_groups g
            where g.id = p.group_id and g.organization_id = p.organization_id
              and p.organization_id = @org_id
              and (p.sku = any(@skus) or p.barcode = any(@barcodes))
              and (g.removed_at is not null or not p.is_active and (g.id = @group_id or exists (
                  select 1 from public.products other
                  where other.group_id = g.id and other.organization_id = g.organization_id and other.is_active)))
              and p.id <> all(@kept)
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("skus", NpgsqlDbType.Array | NpgsqlDbType.Text, skus)
            .AddTyped("barcodes", NpgsqlDbType.Array | NpgsqlDbType.Text, barcodes)
            .AddTyped("kept", NpgsqlDbType.Array | NpgsqlDbType.Uuid, kept);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Gives one size a barcode that was scanned. <paramref name="replaces"/> is the one the person saw on it, so a
    /// barcode they didn't know about is never lost.
    /// </summary>
    public static async Task<IResult?> SetBarcodeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid sizeId, string barcode, string? replaces, Guid? actorId,
        CancellationToken cancellationToken)
    {
        Guid groupId;
        await using (var find = EndpointHelpers.Sql(connection, transaction,
            "select group_id from public.products where id = @id and organization_id = @org_id and is_active"))
        {
            find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, sizeId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            if (await find.ExecuteScalarAsync(cancellationToken) is not Guid found)
            {
                return EndpointHelpers.NotFound("This product was removed.");
            }

            groupId = found;
        }

        if (await LockAsync(connection, transaction, orgId, groupId, cancellationToken) is null)
        {
            return EndpointHelpers.NotFound("This product was removed.");
        }

        string name;
        string? current;
        bool isLoose;
        await using (var read = EndpointHelpers.Sql(connection, transaction,
            "select name, barcode, loose_unit is not null from public.products where id = @id and organization_id = @org_id and is_active"))
        {
            read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, sizeId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return EndpointHelpers.NotFound("This product was removed.");
            }

            (name, current, isLoose) = (reader.GetString(0), Text(reader, 1), reader.GetBoolean(2));
        }

        if (isLoose)
        {
            return EndpointHelpers.Invalid("Barcode", $"{name} is sold loose, so it has no barcode.");
        }

        if (current == barcode)
        {
            return null;
        }

        if (current != replaces)
        {
            return Results.Problem(
                title: "The barcode changed",
                detail: current is null ? $"{name} has no barcode now. Choose it again." : $"{name} has the barcode {current} now. Choose it again.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "barcode_changed" });
        }

        await FreeRemovedCodesAsync(connection, transaction, orgId, groupId, [], [barcode], [sizeId], cancellationToken);
        await using (var taken = EndpointHelpers.Sql(connection, transaction,
            "select name from public.products where organization_id = @org_id and barcode = @barcode limit 1"))
        {
            taken.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("barcode", NpgsqlDbType.Text, barcode);
            if (await taken.ExecuteScalarAsync(cancellationToken) is string owner)
            {
                return EndpointHelpers.Invalid("Barcode", $"{owner} already has this barcode.");
            }
        }

        var before = await ProductHistory.ReadAsync(connection, transaction, orgId, [groupId], cancellationToken);
        await using var save = EndpointHelpers.Sql(connection, transaction,
            "update public.products set barcode = @barcode where id = @id and organization_id = @org_id");
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, sizeId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("barcode", NpgsqlDbType.Text, barcode);
        await save.ExecuteNonQueryAsync(cancellationToken);
        await ProductHistory.AddAsync(connection, transaction, orgId, [groupId], before, ProductChangeSources.Scan, actorId, cancellationToken);
        return null;
    }

    /// <summary>Says which product already has a SKU or barcode, beside the size that wants it.</summary>
    private static async Task<IResult?> CodesTakenAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, ProductDraft draft, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select sku, barcode, name from public.products
            where organization_id = @org_id and group_id <> @group_id and (sku = any(@skus) or barcode = any(@barcodes))
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("skus", NpgsqlDbType.Array | NpgsqlDbType.Text, draft.Sizes.Where(s => s.Sku is not null).Select(s => s.Sku!).ToArray())
            .AddTyped("barcodes", NpgsqlDbType.Array | NpgsqlDbType.Text, draft.Sizes.Where(s => s.Barcode is not null).Select(s => s.Barcode!).ToArray());
        var errors = new Dictionary<string, string[]>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (sku, barcode, owner) = (reader.GetString(0), Text(reader, 1), reader.GetString(2));
            for (var i = 0; i < draft.Sizes.Count; i++)
            {
                if (draft.Sizes[i].Sku == sku)
                {
                    errors[$"Sizes[{i}].Sku"] = [$"{owner} already has this SKU."];
                }

                if (barcode is not null && draft.Sizes[i].Barcode == barcode)
                {
                    errors[$"Sizes[{i}].Barcode"] = [$"{owner} already has this barcode."];
                }
            }
        }

        return errors.Count > 0 ? Results.ValidationProblem(errors) : null;
    }

    private static async Task SaveGroupAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, bool isNew,
        ProductGroupWrite request, ProductDraft draft, string? looseUnit, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, isNew
            ? """
              insert into public.product_groups (
                  id, organization_id, name, description, description_body, status, option_names, publish_shiso, publish_branded,
                  tax_rate_percent, hsn_sac_code, origin_country, maker_name, maker_address, loose_unit,
                  goes_on_sale_at, max_per_order, listing_title, listing_text)
              values (
                  @id, @org_id, @name, @description, @description_body, coalesce(@status, 'on_sale'), @options, coalesce(@shiso, false),
                  coalesce(@branded, false), @tax, @hsn, @origin, @maker_name, @maker_address, @loose_unit,
                  private.brand_moment(@org_id, @goes_on_sale), case when @loose_unit is null then @max_per_order end, @listing_title, @listing_text)
              """
            : """
              update public.product_groups
              set name = @name, description = @description,
                  description_body = case
                      when @description_body is not null then @description_body
                      when description is not distinct from @description then description_body
                  end,
                  status = coalesce(@status, status), option_names = @options,
                  publish_shiso = coalesce(@shiso, publish_shiso),
                  publish_branded = coalesce(@branded, publish_branded), tax_rate_percent = @tax, hsn_sac_code = @hsn,
                  origin_country = @origin, maker_name = @maker_name, maker_address = @maker_address, loose_unit = @loose_unit,
                  goes_on_sale_at = case when @set_extras then private.brand_moment(@org_id, @goes_on_sale) else goes_on_sale_at end,
                  max_per_order = case when @loose_unit is not null then null when @set_extras then @max_per_order else max_per_order end,
                  listing_title = case when @set_extras then @listing_title else listing_title end,
                  listing_text = case when @set_extras then @listing_text else listing_text end
              where id = @id and organization_id = @org_id
              """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("name", NpgsqlDbType.Text, draft.Name)
            .AddTyped("description", NpgsqlDbType.Text, draft.Description)
            .AddTyped("description_body", NpgsqlDbType.Jsonb, draft.DescriptionBody)
            .AddTyped("status", NpgsqlDbType.Text, draft.Status)
            .AddTyped("options", NpgsqlDbType.Array | NpgsqlDbType.Text, draft.OptionNames)
            .AddTyped("shiso", NpgsqlDbType.Boolean, request.PublishShiso)
            .AddTyped("branded", NpgsqlDbType.Boolean, request.PublishBranded)
            .AddTyped("tax", NpgsqlDbType.Numeric, request.TaxRatePercent)
            .AddTyped("hsn", NpgsqlDbType.Text, draft.HsnSacCode)
            .AddTyped("origin", NpgsqlDbType.Text, draft.OriginCountry)
            .AddTyped("maker_name", NpgsqlDbType.Text, draft.MakerName)
            .AddTyped("maker_address", NpgsqlDbType.Text, draft.MakerAddress)
            .AddTyped("loose_unit", NpgsqlDbType.Text, looseUnit)
            .AddTyped("set_extras", NpgsqlDbType.Boolean, draft.Extras is not null)
            .AddTyped("goes_on_sale", NpgsqlDbType.Timestamp, draft.Extras?.GoesOnSaleAt)
            .AddTyped("max_per_order", NpgsqlDbType.Smallint, (short?)draft.Extras?.MaxPerOrder)
            .AddTyped("listing_title", NpgsqlDbType.Text, draft.Extras?.ListingTitle)
            .AddTyped("listing_text", NpgsqlDbType.Text, draft.Extras?.ListingText);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ExtrasField(string field) => $"{nameof(ProductGroupWrite.Extras)}.{field}";

    private static async Task<bool> HasPassedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, DateTime clock, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, "select private.brand_moment(@org_id, @clock) <= now()");
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("clock", NpgsqlDbType.Timestamp, clock);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Puts exactly these beside the product, in this order. False when one isn't there any more.</summary>
    private static async Task<bool> SaveGoesWithAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, IReadOnlyList<Guid> others, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(ClearCommand("product_goes_with", orgId, groupId));
        var insert = new NpgsqlBatchCommand("""
            insert into public.product_goes_with (organization_id, group_id, with_group_id, position)
            select @org_id, @id, g.id, row_number() over (order by chosen.place)
            from unnest(@others) with ordinality as chosen(id, place)
            join public.product_groups g on g.id = chosen.id and g.organization_id = @org_id and g.removed_at is null and g.id <> @id
            """);
        insert.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("others", NpgsqlDbType.Array | NpgsqlDbType.Uuid, others.ToArray());
        batch.BatchCommands.Add(insert);
        await batch.ExecuteNonQueryAsync(cancellationToken);
        return insert.RecordsAffected == others.Count;
    }

    /// <summary>Gives the product this address, or one from its name when it's empty. Returns what's wrong with it.</summary>
    private static async Task<string?> SaveAddressAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, string name, string typed, CancellationToken cancellationToken)
    {
        if (typed.Length == 0)
        {
            await using var again = EndpointHelpers.Sql(connection, transaction, "select private.name_product_address(@org_id, @id, @name)");
            again.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("name", NpgsqlDbType.Text, name);
            await again.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }

        await using var use = EndpointHelpers.Sql(connection, transaction, """
            select case when t.address = '' then null else private.use_product_address(@org_id, @id, t.address, true) end
            from (select private.address_from(left(@typed, 300)) as address) t
            """);
        use.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("typed", NpgsqlDbType.Text, typed);
        return await use.ExecuteScalarAsync(cancellationToken) switch
        {
            true => null,
            false => "Another product has this address. Type a different one.",
            _ => "Use English letters, numbers and hyphens.",
        };
    }

    private static async Task SaveSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId,
        ProductGroupWrite request, ProductDraft draft, List<ExistingSize> existing, string productType, Guid? cropId,
        CancellationToken cancellationToken)
    {
        var kept = draft.Sizes.Where(s => s.Id is not null).Select(s => s.Id!.Value).ToHashSet();
        var recipe = productType == "blend_mix_cut" && request.BlendItems is not { Count: > 0 }
            ? await ReadBlendAsync(connection, transaction, orgId, groupId, cancellationToken)
            : request.BlendItems ?? [];

        var removed = existing.Where(s => s.IsActive && !kept.Contains(s.Id)).Select(s => s.Id).ToArray();
        await RemoveSizesAsync(connection, transaction, orgId, removed, cancellationToken);
        await FreeRemovedCodesAsync(connection, transaction, orgId, groupId, draft, cancellationToken);
        await MakeWayAsync(connection, transaction, orgId, draft, existing, kept, cancellationToken);
        var skus = await MakeSkusAsync(connection, transaction, orgId, draft, existing, cancellationToken);
        var newIncludesTax = request.PriceIncludesTax ?? existing.FirstOrDefault()?.IncludesTax ?? true;

        await using var batch = new NpgsqlBatch(connection, transaction);
        var added = new List<Guid>();
        for (var i = 0; i < draft.Sizes.Count; i++)
        {
            var size = draft.Sizes[i];
            var isNew = size.Id is null;
            var sizeId = size.Id ?? Guid.NewGuid();
            if (isNew)
            {
                added.Add(sizeId);
            }

            var command = new NpgsqlBatchCommand(isNew
                ? """
                  insert into public.products (
                      id, organization_id, group_id, name, sku, barcode, product_type, crop_id, option1, option2, option3, size_order,
                      unit_price, currency, mrp, price_includes_tax, sale_price, sale_starts_on, sale_ends_on, sold_out, back_on,
                      net_amount, net_unit, pack_count, parcel_weight_grams, expected_shelf_life_days)
                  select @id, @org_id, @group_id, @name, @sku, @barcode, @product_type::public.product_type, @crop_id, @option1, @option2, @option3, @order,
                         @price, o.currency, @mrp, @includes_tax, @sale_price,
                         case when @sale_price is not null then coalesce(@starts, (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date) end,
                         @ends, @sold_out, @back_on, @amount, @unit, @packs, @parcel,
                         coalesce(@shelf_life, case when @product_type <> 'other' then 10 end)
                  from public.organizations o where o.id = @org_id
                  """
                : """
                  update public.products p
                  set option1 = @option1, option2 = @option2, option3 = @option3, size_order = @order,
                      sku = coalesce(@sku, p.sku), barcode = @barcode, unit_price = @price, mrp = @mrp,
                      price_includes_tax = coalesce(@includes_tax, p.price_includes_tax), sale_price = @sale_price,
                      -- An offer with no start begins today, so its 30-day price has a day to count from.
                      sale_starts_on = case when @sale_price is not null
                          then coalesce(@starts, (now() at time zone coalesce(nullif(o.timezone, ''), 'UTC'))::date) end,
                      sale_ends_on = @ends, sold_out = @sold_out, back_on = @back_on,
                      net_amount = @amount, net_unit = @unit, pack_count = @packs, parcel_weight_grams = @parcel,
                      expected_shelf_life_days = coalesce(
                          @shelf_life, case when p.product_type <> 'other' then coalesce(p.expected_shelf_life_days, 10) end),
                      is_active = true
                  from public.organizations o
                  where p.id = @id and p.organization_id = @org_id and p.group_id = @group_id and o.id = p.organization_id
                  """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, sizeId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("name", NpgsqlDbType.Text, draft.Name)
                .AddTyped("sku", NpgsqlDbType.Text, size.Sku ?? skus.GetValueOrDefault(i))
                .AddTyped("barcode", NpgsqlDbType.Text, size.Barcode)
                .AddTyped("product_type", NpgsqlDbType.Text, productType)
                .AddTyped("crop_id", NpgsqlDbType.Uuid, cropId)
                .AddTyped("option1", NpgsqlDbType.Text, size.Option1)
                .AddTyped("option2", NpgsqlDbType.Text, size.Option2)
                .AddTyped("option3", NpgsqlDbType.Text, size.Option3)
                .AddTyped("order", NpgsqlDbType.Smallint, (short)(i + 1))
                .AddTyped("price", NpgsqlDbType.Numeric, size.UnitPrice)
                .AddTyped("mrp", NpgsqlDbType.Numeric, size.Mrp)
                .AddTyped("includes_tax", NpgsqlDbType.Boolean, isNew ? newIncludesTax : request.PriceIncludesTax)
                .AddTyped("sale_price", NpgsqlDbType.Numeric, size.SalePrice)
                .AddTyped("starts", NpgsqlDbType.Date, size.SaleStartsOn)
                .AddTyped("ends", NpgsqlDbType.Date, size.SaleEndsOn)
                .AddTyped("sold_out", NpgsqlDbType.Boolean, size.SoldOut)
                .AddTyped("back_on", NpgsqlDbType.Date, size.BackOn)
                .AddTyped("amount", NpgsqlDbType.Numeric, size.NetAmount)
                .AddTyped("unit", NpgsqlDbType.Text, size.NetUnit)
                .AddTyped("packs", NpgsqlDbType.Smallint, size.PackCount)
                .AddTyped("parcel", NpgsqlDbType.Integer, size.ParcelWeightGrams)
                .AddTyped("shelf_life", NpgsqlDbType.Smallint, request.ShelfLifeDays is { } days ? (short)days : null);
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);

        if (productType == "blend_mix_cut" && recipe.Count > 0)
        {
            foreach (var sizeId in request.BlendItems is { Count: > 0 } ? kept.Concat(added) : added)
            {
                await ProductEndpoints.SaveBlendAsync(connection, transaction, orgId, sizeId, recipe, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Which of these sizes a repeat order or a connected store still points at. Deleting one would
    /// quietly take it out of a customer's repeat order, so it's switched off instead.
    /// </summary>
    public static async Task<HashSet<Guid>> InUseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] sizeIds, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select p.id from public.products p
            where p.organization_id = @org_id and p.id = any(@ids)
              and (exists (select 1 from public.customer_standing_order_lines l where l.product_id = p.id and l.organization_id = p.organization_id)
                or exists (select 1 from public.integration_product_mappings m where m.product_id = p.id)
                or exists (select 1 from public.integration_shop_items i where i.product_id = p.id and i.organization_id = p.organization_id))
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sizeIds);
        var used = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            used.Add(reader.GetGuid(0));
        }

        return used;
    }

    public static async Task<Guid[]> SizeIdsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken) =>
        [.. (await ReadSizesAsync(connection, transaction, orgId, groupId, cancellationToken)).Select(s => s.Id)];

    /// <summary>Deletes sizes nothing has used. The rest are switched off, so their orders keep them.</summary>
    private static async Task RemoveSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] sizeIds, CancellationToken cancellationToken)
    {
        if (sizeIds.Length == 0)
        {
            return;
        }

        var used = await InUseAsync(connection, transaction, orgId, sizeIds, cancellationToken);
        var free = sizeIds.Where(id => !used.Contains(id)).ToArray();
        if (free.Length > 0 && !await TryDeleteSizesAsync(connection, transaction, orgId, free, cancellationToken))
        {
            foreach (var sizeId in free)
            {
                if (free.Length == 1 || !await TryDeleteSizesAsync(connection, transaction, orgId, [sizeId], cancellationToken))
                {
                    used.Add(sizeId);
                }
            }
        }

        if (used.Count == 0)
        {
            return;
        }

        await using var hide = EndpointHelpers.Sql(connection, transaction,
            "update public.products set is_active = false where organization_id = @org_id and id = any(@ids)");
        hide.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, used.ToArray());
        await hide.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> TryDeleteSizesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] sizeIds, CancellationToken cancellationToken)
    {
        await transaction.SaveAsync("remove_sizes", cancellationToken);
        try
        {
            await using var delete = EndpointHelpers.Sql(connection, transaction, """
                delete from public.product_recipe_items where organization_id = @org_id and product_id = any(@ids);
                delete from public.products where organization_id = @org_id and id = any(@ids);
                """);
            delete.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, sizeIds);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            await transaction.ReleaseAsync("remove_sizes", cancellationToken);
            return true;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            await transaction.RollbackAsync("remove_sizes", cancellationToken);
            return false;
        }
    }

    /// <summary>
    /// Two sizes can swap names or SKUs, and a new one can take the name of a removed or renamed one.
    /// Each row has to be unique at every moment, so the ones in the way step aside first.
    /// </summary>
    private static async Task MakeWayAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, ProductDraft draft,
        List<ExistingSize> existing, HashSet<Guid> kept, CancellationToken cancellationToken)
    {
        var wanted = draft.Sizes.ToDictionary(s => s.Key, s => s.Id);
        var removedInTheWay = existing.Where(s => !kept.Contains(s.Id) && wanted.ContainsKey(s.Key)).Select(s => s.Id).ToArray();
        if (removedInTheWay.Length > 0)
        {
            await using var rename = EndpointHelpers.Sql(connection, transaction, """
                update public.products
                set option1 = btrim(left(coalesce(option1, ''), 26) || ' (old ' || left(id::text, 6) || ')')
                where organization_id = @org_id and id = any(@ids)
                """);
            rename.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, removedInTheWay);
            await rename.ExecuteNonQueryAsync(cancellationToken);
        }

        var before = existing.Where(s => kept.Contains(s.Id)).ToDictionary(s => s.Id);
        var moving = draft.Sizes.Where(s => s.Id is not null).Select(s => (New: s, Old: before[s.Id!.Value])).ToList();
        if (moving.Any(m => m.New.Key != m.Old.Key && draft.Sizes.Any(o => o.Id != m.Old.Id && o.Key == m.Old.Key)))
        {
            await using var aside = EndpointHelpers.Sql(connection, transaction,
                "update public.products set option1 = id::text where organization_id = @org_id and id = any(@ids) and option1 is not null");
            aside.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, moving.Where(m => m.New.Key != m.Old.Key).Select(m => m.Old.Id).ToArray());
            await aside.ExecuteNonQueryAsync(cancellationToken);
        }

        // A size lets go of its SKU or barcode only when another one wants it.
        var skus = moving.Where(m => m.New.Sku != m.Old.Sku && draft.Sizes.Any(o => o.Id != m.Old.Id && o.Sku == m.Old.Sku)).Select(m => m.Old.Id).ToArray();
        var barcodes = moving
            .Where(m => m.Old.Barcode is not null && m.New.Barcode != m.Old.Barcode && draft.Sizes.Any(o => o.Id != m.Old.Id && o.Barcode == m.Old.Barcode))
            .Select(m => m.Old.Id)
            .ToArray();
        if (skus.Length > 0 || barcodes.Length > 0)
        {
            await using var aside = EndpointHelpers.Sql(connection, transaction, """
                update public.products
                set sku = case when id = any(@skus) then id::text else sku end,
                    barcode = case when id = any(@barcodes) then null else barcode end
                where organization_id = @org_id and (id = any(@skus) or id = any(@barcodes))
                """);
            aside.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("skus", NpgsqlDbType.Array | NpgsqlDbType.Uuid, skus)
                .AddTyped("barcodes", NpgsqlDbType.Array | NpgsqlDbType.Uuid, barcodes);
            await aside.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Makes a SKU for each new size that has none: its name and options, with a number if that is taken.
    /// So does a size whose SKU was emptied and given to another one.
    /// </summary>
    private static async Task<Dictionary<int, string>> MakeSkusAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, ProductDraft draft, List<ExistingSize> existing, CancellationToken cancellationToken)
    {
        var before = existing.ToDictionary(s => s.Id, s => s.Sku);
        var bases = new Dictionary<int, string>();
        for (var i = 0; i < draft.Sizes.Count; i++)
        {
            var size = draft.Sizes[i];
            if (size.Sku is null && (size.Id is not { } id || draft.Sizes.Any(o => o.Id != id && o.Sku == before[id])))
            {
                bases[i] = SkuFor(draft.Name, size.Option1, size.Option2, size.Option3);
            }
        }

        if (bases.Count == 0)
        {
            return bases;
        }

        var used = draft.Sizes.Where(s => s.Sku is not null).Select(s => s.Sku!).ToHashSet(StringComparer.Ordinal);
        await using (var command = EndpointHelpers.Sql(connection, transaction, """
            select p.sku from public.products p
            where p.organization_id = @org_id
              and exists (select 1 from unnest(@bases) as b(sku) where left(p.sku, char_length(b.sku)) = b.sku)
            """))
        {
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("bases", NpgsqlDbType.Array | NpgsqlDbType.Text, bases.Values.Distinct().ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                used.Add(reader.GetString(0));
            }
        }

        var made = new Dictionary<int, string>();
        foreach (var (index, start) in bases)
        {
            var sku = start;
            for (var n = 2; !used.Add(sku); n++)
            {
                sku = $"{start}-{n}";
            }

            made[index] = sku;
        }

        return made;
    }

    /// <summary>
    /// "Forest honey" and "500 g" make forest-honey-500-g. A name with no Latin letters, such as
    /// one in Telugu, gets a short random code instead. Leaves room for a number at the end.
    /// </summary>
    internal static string SkuFor(string name, params string?[] options)
    {
        const int longest = 45;
        var size = string.Join('-', options.Where(o => o is not null).Select(o => EndpointHelpers.ToCode(o!)).Where(c => c.Length > 0));
        size = size.Length > 24 ? size[..24].Trim('-') : size;
        var start = EndpointHelpers.ToCode(name);
        if (start.Count(char.IsAsciiLetterOrDigit) < 2)
        {
            start = $"p-{Guid.NewGuid():N}"[..8];
        }

        var room = longest - (size.Length == 0 ? 0 : size.Length + 1);
        start = start.Length > room ? start[..room].TrimEnd('-') : start;
        return size.Length == 0 ? start : $"{start}-{size}";
    }

    private static async Task<List<ProductBlendItem>> ReadBlendAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select i.crop_id, i.percentage, i.notes
            from public.product_recipe_items i
            where i.organization_id = @org_id and i.product_id = (
                select p.id from public.products p
                where p.group_id = @id and p.organization_id = @org_id
                  and exists (select 1 from public.product_recipe_items r where r.product_id = p.id)
                order by p.is_active desc, p.size_order, p.id
                limit 1)
            order by i.percentage desc
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var items = new List<ProductBlendItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new ProductBlendItem(reader.GetGuid(0), reader.GetDecimal(1), Text(reader, 2)));
        }

        return items;
    }

    /// <summary>A photo forgets a colour that was removed. With none left, it's a photo of the whole product again.</summary>
    private static List<ProductGroupImageWrite> KeepKnownOptions(IReadOnlyList<ProductGroupImageWrite> images, ProductDraft draft) =>
        images.Select(image =>
        {
            var known = image.OptionPosition switch
            {
                1 => draft.Sizes.Select(s => s.Option1),
                2 => draft.Sizes.Select(s => s.Option2),
                3 => draft.Sizes.Select(s => s.Option3),
                _ => [],
            };
            var asked = image.Shows().Select(EndpointHelpers.TrimOrNull).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var shows = known.OfType<string>().Where(asked.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return image with { OptionPosition = shows.Count == 0 ? null : image.OptionPosition, OptionValue = null, OptionValues = shows };
        }).ToList();

    /// <summary>Makes the photos exactly these, in this order. Ones that stay keep their ID.</summary>
    public static async Task SaveImagesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId,
        IReadOnlyList<ProductGroupImageWrite> images, CancellationToken cancellationToken)
    {
        var existing = new Dictionary<Guid, string>();
        await using (var read = EndpointHelpers.Sql(connection, transaction,
            "select id, public_url from public.product_group_images where group_id = @id and organization_id = @org_id order by sort_order"))
        {
            read.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existing[reader.GetGuid(0)] = reader.GetString(1);
            }
        }

        var claimed = new HashSet<Guid>();
        var ids = images.Select(image =>
        {
            if (image.Id is { } id && existing.ContainsKey(id) && claimed.Add(id))
            {
                return id;
            }

            // Older screens send no IDs, so the same picture is the same photo.
            foreach (var (known, url) in existing)
            {
                if (image.Id is null && url == image.PublicUrl.Trim() && images.All(other => other.Id != known) && claimed.Add(known))
                {
                    return known;
                }
            }

            return Guid.NewGuid();
        }).ToList();

        await using var batch = new NpgsqlBatch(connection, transaction);
        var delete = new NpgsqlBatchCommand(
            "delete from public.product_group_images where group_id = @id and organization_id = @org_id and id <> all(@keep)");
        delete.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("keep", NpgsqlDbType.Array | NpgsqlDbType.Uuid, claimed.ToArray());
        batch.BatchCommands.Add(delete);
        for (var i = 0; i < images.Count; i++)
        {
            var command = new NpgsqlBatchCommand("""
                insert into public.product_group_images (
                    id, organization_id, group_id, storage_path, public_url, alt_text, sort_order, option_position, option_values)
                values (@id, @org_id, @group_id, @path, @url, @alt, @order, @position, @shows)
                on conflict (id) do update
                set storage_path = excluded.storage_path, public_url = excluded.public_url, alt_text = excluded.alt_text,
                    sort_order = excluded.sort_order, option_position = excluded.option_position, option_values = excluded.option_values
                """);
            command.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, ids[i])
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("group_id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("path", NpgsqlDbType.Text, images[i].StoragePath.Trim())
                .AddTyped("url", NpgsqlDbType.Text, images[i].PublicUrl.Trim())
                .AddTyped("alt", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(images[i].AltText))
                .AddTyped("order", NpgsqlDbType.Smallint, (short)(i + 1))
                .AddTyped("position", NpgsqlDbType.Smallint, images[i].OptionPosition)
                .AddTyped("shows", NpgsqlDbType.Array | NpgsqlDbType.Text, images[i].Shows().ToArray());
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task SaveFactsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId,
        IReadOnlyList<ProductFactInput> facts, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(ClearCommand("product_group_facts", orgId, groupId));
        for (var i = 0; i < facts.Count; i++)
        {
            var command = new NpgsqlBatchCommand("""
                insert into public.product_group_facts (organization_id, group_id, position, label, value)
                values (@org_id, @id, @position, @label, @value)
                """);
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("position", NpgsqlDbType.Smallint, (short)(i + 1))
                .AddTyped("label", NpgsqlDbType.Text, facts[i].Label.Trim())
                .AddTyped("value", NpgsqlDbType.Text, facts[i].Value.Trim());
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task SaveSectionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId,
        IReadOnlyList<ProductDetailSectionInput> sections, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(ClearCommand("product_group_sections", orgId, groupId));
        for (var i = 0; i < sections.Count; i++)
        {
            var command = new NpgsqlBatchCommand("""
                insert into public.product_group_sections (organization_id, group_id, sort_order, title, format, note, body)
                values (@org_id, @id, @order, @title, @format, @note, @body)
                """);
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("order", NpgsqlDbType.Smallint, (short)(i + 1))
                .AddTyped("title", NpgsqlDbType.Text, sections[i].Title.Trim())
                .AddTyped("format", NpgsqlDbType.Text, sections[i].Format.Trim().ToLowerInvariant())
                .AddTyped("note", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(sections[i].Note))
                .AddTyped("body", NpgsqlDbType.Jsonb, sections[i].Body.GetRawText());
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NpgsqlBatchCommand ClearCommand(string table, Guid orgId, Guid groupId)
    {
        var command = new NpgsqlBatchCommand($"delete from public.{table} where group_id = @id and organization_id = @org_id");
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return command;
    }

    /// <summary>Puts the product in exactly these categories, last in any it joins. False when one doesn't exist.</summary>
    private static async Task<bool> SaveCategoriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, Guid[] categoryIds, CancellationToken cancellationToken)
    {
        await using (var delete = EndpointHelpers.Sql(connection, transaction, """
            delete from public.product_group_categories
            where group_id = @id and organization_id = @org_id and category_id <> all(@categories)
            """))
        {
            delete.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, groupId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("categories", NpgsqlDbType.Array | NpgsqlDbType.Uuid, categoryIds);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var categoryId in categoryIds)
        {
            if (!await AddToCategoryAsync(connection, transaction, orgId, [groupId], categoryId, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Adds products to the end of a category. False when the category doesn't exist.</summary>
    public static async Task<bool> AddToCategoryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] groupIds, Guid categoryId, CancellationToken cancellationToken)
    {
        if (!await CategoryExistsAsync(connection, transaction, orgId, categoryId, cancellationToken))
        {
            return false;
        }

        await using var insert = EndpointHelpers.Sql(connection, transaction, """
            insert into public.product_group_categories (category_id, organization_id, group_id, sort_order)
            select @category_id, @org_id, chosen.id,
                   (select coalesce(max(c.sort_order), 0) from public.product_group_categories c where c.category_id = @category_id)
                       + chosen.place
            from unnest(@ids) with ordinality as chosen(id, place)
            on conflict (category_id, group_id) do nothing
            """);
        insert.Parameters
            .AddTyped("category_id", NpgsqlDbType.Uuid, categoryId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groupIds);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    /// <summary>Whether products can be put in it. One that fills itself doesn't count.</summary>
    public static async Task<bool> CategoryExistsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid categoryId, CancellationToken cancellationToken)
    {
        await using var category = EndpointHelpers.Sql(connection, transaction,
            "select 1 from public.storefront_categories where id = @id and organization_id = @org_id and rule is null for share");
        category.Parameters.AddTyped("id", NpgsqlDbType.Uuid, categoryId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await category.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task SaveFoodAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid groupId, ProductFoodDetails food, CancellationToken cancellationToken)
    {
        if (food.IsEmpty())
        {
            await using var delete = EndpointHelpers.Sql(connection, transaction,
                "delete from public.product_food_details where group_id = @id and organization_id = @org_id");
            delete.Parameters.AddTyped("id", NpgsqlDbType.Uuid, groupId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        await using var save = EndpointHelpers.Sql(connection, transaction, """
            insert into public.product_food_details (
                group_id, organization_id, not_needed, veg_mark, ingredients, allergens, may_contain, nutrition_basis,
                energy_kcal, protein_g, carbohydrate_g, total_sugars_g, added_sugars_g, total_fat_g, saturated_fat_g, trans_fat_g,
                cholesterol_mg, sodium_mg, serving_size, storage_note)
            values (
                @id, @org_id, @not_needed, @veg, @ingredients, @allergens, @may_contain, @basis,
                @energy, @protein, @carbohydrate, @sugars, @added_sugars, @fat, @saturated, @trans,
                @cholesterol, @sodium, @serving, @storage)
            on conflict (group_id) do update
            set not_needed = excluded.not_needed, veg_mark = excluded.veg_mark, ingredients = excluded.ingredients,
                allergens = excluded.allergens, may_contain = excluded.may_contain, nutrition_basis = excluded.nutrition_basis,
                energy_kcal = excluded.energy_kcal, protein_g = excluded.protein_g, carbohydrate_g = excluded.carbohydrate_g,
                total_sugars_g = excluded.total_sugars_g, added_sugars_g = excluded.added_sugars_g, total_fat_g = excluded.total_fat_g,
                saturated_fat_g = excluded.saturated_fat_g, trans_fat_g = excluded.trans_fat_g, cholesterol_mg = excluded.cholesterol_mg,
                sodium_mg = excluded.sodium_mg, serving_size = excluded.serving_size, storage_note = excluded.storage_note
            """);
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, groupId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("not_needed", NpgsqlDbType.Boolean, food.NotNeeded)
            .AddTyped("veg", NpgsqlDbType.Text, food.VegMark)
            .AddTyped("ingredients", NpgsqlDbType.Text, food.Ingredients)
            .AddTyped("allergens", NpgsqlDbType.Array | NpgsqlDbType.Text, food.Allergens)
            .AddTyped("may_contain", NpgsqlDbType.Array | NpgsqlDbType.Text, food.MayContain)
            .AddTyped("basis", NpgsqlDbType.Text, food.HasNutrition() ? food.NutritionBasis : null)
            .AddTyped("energy", NpgsqlDbType.Numeric, food.EnergyKcal)
            .AddTyped("protein", NpgsqlDbType.Numeric, food.ProteinG)
            .AddTyped("carbohydrate", NpgsqlDbType.Numeric, food.CarbohydrateG)
            .AddTyped("sugars", NpgsqlDbType.Numeric, food.TotalSugarsG)
            .AddTyped("added_sugars", NpgsqlDbType.Numeric, food.AddedSugarsG)
            .AddTyped("fat", NpgsqlDbType.Numeric, food.TotalFatG)
            .AddTyped("saturated", NpgsqlDbType.Numeric, food.SaturatedFatG)
            .AddTyped("trans", NpgsqlDbType.Numeric, food.TransFatG)
            .AddTyped("cholesterol", NpgsqlDbType.Numeric, food.CholesterolMg)
            .AddTyped("sodium", NpgsqlDbType.Numeric, food.SodiumMg)
            .AddTyped("serving", NpgsqlDbType.Numeric, food.ServingSize)
            .AddTyped("storage", NpgsqlDbType.Text, food.StorageNote);
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? Text(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
}
