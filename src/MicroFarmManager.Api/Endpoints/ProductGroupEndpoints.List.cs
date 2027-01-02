using MicroFarmManager.Api.Security;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>What the product list is narrowed to and sorted by.</summary>
public static partial class ProductGroupEndpoints
{
    /// <summary>The same people who see what a product sold on its own page.</summary>
    private static readonly string[] SalesPermissions = ["analytics:financial_view", "analytics:view"];

    /// <summary>Shoppers can't buy it: someone switched it off, or it's counted and none are left. Stock and the shop say the same.</summary>
    private const string IsSoldOutSql = """
        (s.sold_out or s.id in (select n.product_id from private.stock_numbers(@org_id) n where n.to_sell <= 0))
        """;

    /// <summary>
    /// Nobody said what its GST is: it has no rate of its own, and the brand has no usual one. A loose product needs its
    /// own, because loose and packed food often have different rates.
    /// </summary>
    internal const string NeedsTaxRateSql = """
        (g.tax_rate_percent is null
         and (g.loose_unit is not null
              or exists (select 1 from public.organizations b where b.id = g.organization_id and b.default_tax_rate_percent = 0)))
        """;

    private const string NeedsHsnSql = "(nullif(btrim(g.hsn_sac_code), '') is null)";

    /// <summary>Only a brand registered for GST puts a rate and a code on its bills.</summary>
    private const string ChargesGstSql =
        "exists (select 1 from public.organizations b where b.id = @org_id and b.gst_type = 'registered')";

    /// <summary>
    /// Nobody said what's in it. Only for brands that sell food or never said what they sell, and when they may sell
    /// other things too, only for what's measured like food. A T-shirt never needs this.
    /// </summary>
    private const string NeedsFoodSql = """
        (g.loose_unit is null
         and not exists (
             select 1 from public.product_food_details f
             where f.group_id = g.id and f.organization_id = g.organization_id
               and (f.not_needed or f.veg_mark is not null or f.ingredients is not null or f.allergens is not null))
         and exists (
             select 1
             from public.organizations b
             cross join lateral (select nullif(b.onboarding_details -> 'sells', '[]') as sells) said
             where b.id = g.organization_id
               and (said.sells is null or said.sells ?| array['food', 'growing'])
               and (said.sells <@ '["food", "growing"]' or exists (
                    select 1 from public.products p
                    where p.group_id = g.id and p.organization_id = g.organization_id and p.is_active
                      and p.net_unit in ('g', 'kg', 'ml', 'l')))))
        """;

    private static readonly Dictionary<string, ListSort> Sorts = new()
    {
        ["newest"] = new("g.created_at", Descending: true),
        ["name"] = new("lower(g.name)"),
        ["name_desc"] = new("lower(g.name)", Descending: true),
        // What's listed is the lowest and highest price, so each way starts from the one it reads first.
        ["price"] = new("prices.lowest", PricesSql),
        ["price_desc"] = new("prices.highest", PricesSql, Descending: true),
        ["stock"] = new("left_over.units", LeftSql),
        ["stock_desc"] = new("left_over.units", LeftSql, Descending: true),
        ["sold"] = new("coalesce(sold.units, 0)", SoldJoinSql, NeedsSales: true),
        ["sold_desc"] = new("coalesce(sold.units, 0)", SoldJoinSql, NeedsSales: true, Descending: true),
    };

    private const string PricesSql = """
        left join (
            select p.group_id, min(today.price) as lowest, max(today.price) as highest
            from public.products p
            cross join lateral (select private.product_price_on(
                p.unit_price, p.sale_price, p.sale_starts_on, p.sale_ends_on, private.brand_today(@org_id)) as price) today
            where p.organization_id = @org_id and p.is_active
            group by p.group_id) prices on prices.group_id = g.id
        """;

    /// <summary>In kg and litres when it's loose, so 2 kg of rice comes beside 2 packs and not above 1,000. Not counted has none, and comes last.</summary>
    private const string LeftSql = """
        left join (
            select p.group_id, sum(greatest(n.to_sell, 0) / case when p.loose_unit is null then 1.0 else 1000.0 end) as units
            from private.stock_numbers(@org_id) n
            join public.products p on p.id = n.product_id and p.organization_id = @org_id and p.is_active
            group by p.group_id) left_over on left_over.group_id = g.id
        """;

    /// <summary>The same orders as the sales on a product's page.</summary>
    private const string SoldSql = """
        select mine.group_id, sum(l.quantity_ordered) as pieces,
               sum(l.quantity_ordered / case when mine.loose_unit is null then 1.0 else 1000.0 end) as units
        from public.sales_orders so
        join public.sales_order_lines l on l.sales_order_id = so.id and l.organization_id = so.organization_id
        join public.products mine on mine.id = l.product_id and mine.organization_id = l.organization_id
        where so.organization_id = @org_id
          and so.status in ('confirmed', 'in_preparation', 'packed', 'out_for_delivery', 'delivered')
          and so.order_date between private.brand_today(@org_id) - @sales_days + 1 and private.brand_today(@org_id)
          and l.line_kind = 'product'
          and (@facilities::uuid[] is null or so.facility_id = any(@facilities))
        group by mine.group_id
        """;

    private const string SoldJoinSql = $"left join ({SoldSql}) sold on sold.group_id = g.id";

    /// <param name="From">What has to be joined to know the key.</param>
    private sealed record ListSort(string Key, string From = "", bool NeedsSales = false, bool Descending = false);

    /// <summary>The list's address. The arrows on a product use the same one.</summary>
    /// <param name="Sort">newest, name, price, stock or sold, or the last four with _desc. By name without one.</param>
    private sealed record ListQuery(
        string? Search, string? Status, string? SoldIn, Guid? CategoryId, bool? NeedsPhoto, bool? SoldOut, bool? NeedsTaxRate,
        bool? NeedsHsn, bool? NeedsFood, string? Sort);

    /// <summary>What the list was narrowed to. The arrows on a product use it too, so the two always agree.</summary>
    private sealed record ListFilter(Guid OrgId, ListQuery Query, ListSort Sort, Guid[]? Facilities)
    {
        public const string Sql = $"""
            g.organization_id = @org_id and g.removed_at is null
            and (@status::text is null or g.status = @status)
            and (@sold_in::text is null
                 or case @sold_in when 'shiso' then g.publish_shiso else g.publish_branded end)
            and (@category_id::uuid is null or exists (
                 select 1 from public.product_group_categories c
                 where c.group_id = g.id and c.organization_id = g.organization_id and c.category_id = @category_id))
            and (not @needs_photo or g.loose_unit is null and not exists (
                 select 1 from public.product_group_images i
                 where i.group_id = g.id and i.organization_id = g.organization_id))
            and (not @sold_out or exists (
                 select 1 from public.products s
                 where s.group_id = g.id and s.organization_id = g.organization_id and s.is_active and {IsSoldOutSql}))
            and (not @needs_tax_rate or {NeedsTaxRateSql})
            and (not @needs_hsn or {NeedsHsnSql})
            and (not @needs_food or {NeedsFoodSql})
            and (@search::text is null or g.name ilike @search or exists (
                 select 1 from public.products s
                 where s.group_id = g.id and s.organization_id = g.organization_id and s.is_active
                   and (s.name ilike @search or s.sku ilike @search or s.sku ilike @code or s.barcode ilike @search)))
            """;

        /// <summary>Goes in the select as <c>sort_key</c>, with <see cref="SortFromSql"/> in the from.</summary>
        public string SortKeySql => Sort.Key;

        public string SortFromSql => Sort.From;

        /// <summary>Of rows with <c>sort_key</c>, <c>name</c> and <c>id</c>, called g. Ends on what's different for each, so no product is on two pages.</summary>
        public string OrderSql => $"g.sort_key {(Sort.Descending ? "desc" : "asc")} nulls last, lower(g.name), g.id";

        public static async Task<(ListFilter Filter, IResult? Problem)> ReadAsync(
            Guid orgId, ListQuery query, bool seesSales, HttpContext http, CancellationToken cancellationToken)
        {
            query = query with
            {
                Status = EndpointHelpers.TrimOrNull(query.Status)?.ToLowerInvariant(),
                SoldIn = EndpointHelpers.TrimOrNull(query.SoldIn)?.ToLowerInvariant(),
            };
            var sort = Sorts.GetValueOrDefault(EndpointHelpers.TrimOrNull(query.Sort)?.ToLowerInvariant() ?? "name", Sorts["name"]);
            var scope = seesSales ? await FacilityAccess.GetScopeAsync(http, cancellationToken) : null;
            var filter = new ListFilter(orgId, query, sort, scope is { AllFacilities: false } ? scope.FacilityIds : null);
            if (query.Status is not (null or "on_sale" or "hidden"))
            {
                return (filter, EndpointHelpers.Invalid("status", "Choose on_sale or hidden."));
            }

            if (query.SoldIn is not (null or "shiso" or "branded"))
            {
                return (filter, EndpointHelpers.Invalid("soldIn", "Choose shiso or branded."));
            }

            return (filter, sort.NeedsSales && !seesSales ? PermissionAuthorizationExtensions.PermissionDenied(SalesPermissions) : null);
        }

        public void AddTo(NpgsqlParameterCollection parameters)
        {
            var code = EndpointHelpers.ToCode(Query.Search ?? string.Empty);
            parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, OrgId)
                .AddTyped("status", NpgsqlDbType.Text, Query.Status)
                .AddTyped("sold_in", NpgsqlDbType.Text, Query.SoldIn)
                .AddTyped("category_id", NpgsqlDbType.Uuid, Query.CategoryId)
                .AddTyped("needs_photo", NpgsqlDbType.Boolean, Query.NeedsPhoto == true)
                .AddTyped("sold_out", NpgsqlDbType.Boolean, Query.SoldOut == true)
                .AddTyped("needs_tax_rate", NpgsqlDbType.Boolean, Query.NeedsTaxRate == true)
                .AddTyped("needs_hsn", NpgsqlDbType.Boolean, Query.NeedsHsn == true)
                .AddTyped("needs_food", NpgsqlDbType.Boolean, Query.NeedsFood == true)
                .AddTyped("search", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(Query.Search))
                .AddTyped("code", NpgsqlDbType.Text, EndpointHelpers.ContainsPattern(code.Length > 1 ? code : null));
            AddSalesTo(parameters);
        }

        public void AddSalesTo(NpgsqlParameterCollection parameters) => parameters
            .AddTyped("sales_days", NpgsqlDbType.Integer, SalesDays)
            .AddTyped("facilities", NpgsqlDbType.Array | NpgsqlDbType.Uuid, Facilities);
    }

    /// <summary>How many of each sold in the last 30 days, in grams or millilitres when it's loose. Products that sold nothing aren't in it.</summary>
    private static async Task<Dictionary<Guid, int>> ReadSoldAsync(
        NpgsqlConnection connection, ListFilter filter, IReadOnlyList<Guid> ids, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"select s.group_id, s.pieces::int from ({SoldSql}) s where s.group_id = any(@ids)", connection);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, filter.OrgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, ids.ToArray());
        filter.AddSalesTo(command.Parameters);
        var sold = new Dictionary<Guid, int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            sold[reader.GetGuid(0)] = reader.GetInt32(1);
        }

        return sold;
    }
}
