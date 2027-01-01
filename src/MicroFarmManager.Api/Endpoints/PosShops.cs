using MicroFarmManager.Api.Orders;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>A counter with everything a sale there needs: the shop it's in, the brand, its GST and its next bill number.</summary>
internal sealed record PosShop
{
    public required Guid OrganizationId { get; init; }

    public required Guid CounterId { get; init; }

    public required string CounterName { get; init; }

    public required string Letter { get; init; }

    public required string BillPrefix { get; init; }

    /// <summary>The tax year of today, as 2627.</summary>
    public required string BillYear { get; init; }

    public required int NextBill { get; init; }

    public required Guid FacilityId { get; init; }

    public required string ShopName { get; init; }

    public string? Line1 { get; init; }

    public string? Line2 { get; init; }

    public string? City { get; init; }

    public string? State { get; init; }

    public string? PostalCode { get; init; }

    public string? Country { get; init; }

    public required string Brand { get; init; }

    /// <summary>The name on its GST certificate. Null when it has typed none.</summary>
    public string? LegalName { get; init; }

    public string? LogoUrl { get; init; }

    public required string Currency { get; init; }

    public string? TimeZone { get; init; }

    public string? GstType { get; init; }

    public string? TaxId { get; init; }

    public string? Fssai { get; init; }

    public string? UpiId { get; init; }

    /// <summary>The brand wants a Razorpay QR for each sale, and Razorpay is connected.</summary>
    public required bool UsesRazorpayQr { get; init; }

    public string? Phone { get; init; }

    public required decimal DefaultTaxRate { get; init; }

    public required decimal SellerDiscountPercent { get; init; }

    public required int LockAfterMinutes { get; init; }

    public required DateOnly Today { get; init; }

    public required int StaffCount { get; init; }

    /// <summary>Two letters, as addresses need. A shop whose country was typed out is in India.</summary>
    public string CountryCode => Country is { Length: 2 } ? Country.ToUpperInvariant() : "IN";

    public string NextBillNumber => new PosBillNumber(BillPrefix, BillYear, NextBill).Shown;

    /// <summary>The GST number that goes on a bill. A brand that isn't registered has none, whatever it typed.</summary>
    public string? BillGstin => GstType is GstTypes.Registered or GstTypes.Composition && Gstin.IsValid(TaxId) ? TaxId!.Trim() : null;

    /// <summary>What a bill can't be given without. Empty when the counter can sell.</summary>
    public IReadOnlyList<string> Missing => PosMissing.Of(GstType, TaxId, StaffCount, Line1, City, PostalCode);

    /// <summary>One counter, or every open one of the brand.</summary>
    /// <param name="at">The moment whose day, tax year and next bill number are wanted. Null for now.</param>
    public static async Task<List<PosShop>> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, Guid? counterId, CancellationToken cancellationToken, DateTimeOffset? at = null)
    {
        await using var command = new NpgsqlCommand("""
            select c.id, c.name, c.letter, c.bill_prefix, y.fiscal_year, coalesce(s.last_number, 0) + 1,
                   f.id, f.name, f.address_line1, f.address_line2, f.city, f.state_province, f.postal_code, btrim(f.country),
                   o.name, o.logo_url, btrim(o.currency), o.timezone, o.gst_type, o.tax_id, o.fssai, o.upi_id, o.contact_phone,
                   o.default_tax_rate_percent, coalesce(p.seller_discount_percent, 10), coalesce(p.lock_after_minutes, 5), y.today,
                   (select count(*) from public.pos_staff w where w.organization_id = o.id and w.archived_at is null)::int, o.legal_name,
                   -- A UPI QR is in rupees.
                   p.upi_by = 'razorpay' and btrim(o.currency) = 'INR' and exists (
                       select 1 from public.integration_connections g
                       where g.organization_id = o.id and g.provider = 'razorpay' and g.credential_type = 'razorpay_keys')
            from public.pos_counters c
            join public.organizations o on o.id = c.organization_id
            join public.facilities f on f.id = c.facility_id and f.organization_id = c.organization_id
            -- April is the first month of a tax year.
            cross join lateral (
                select d.today, to_char(d.today - interval '3 months', 'YY') || to_char(d.today + interval '9 months', 'YY') as fiscal_year
                from (select private.brand_day(c.organization_id, coalesce(@at, now())) as today) d
            ) y
            left join public.pos_bill_series s on s.counter_id = c.id and s.organization_id = c.organization_id and s.fiscal_year = y.fiscal_year
            left join public.pos_settings p on p.organization_id = c.organization_id
            where c.organization_id = @org_id and c.archived_at is null and (@counter_id::uuid is null or c.id = @counter_id)
            order by c.created_at, c.letter
            """, conn, tx);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId)
            .AddTyped("at", NpgsqlDbType.TimestampTz, at?.ToUniversalTime());
        var shops = new List<PosShop>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            string? Text(int i) => reader.IsDBNull(i) ? null : EndpointHelpers.TrimOrNull(reader.GetString(i));
            shops.Add(new PosShop
            {
                OrganizationId = organizationId,
                CounterId = reader.GetGuid(0),
                CounterName = reader.GetString(1).Trim(),
                Letter = reader.GetString(2),
                BillPrefix = reader.GetString(3),
                BillYear = reader.GetString(4),
                NextBill = reader.GetInt32(5),
                FacilityId = reader.GetGuid(6),
                ShopName = reader.GetString(7).Trim(),
                Line1 = Text(8),
                Line2 = Text(9),
                City = Text(10),
                State = Text(11),
                PostalCode = Text(12),
                Country = Text(13),
                Brand = reader.GetString(14).Trim(),
                LogoUrl = Text(15),
                Currency = reader.GetString(16),
                TimeZone = Text(17),
                GstType = Text(18),
                TaxId = Text(19),
                Fssai = Text(20),
                UpiId = Text(21),
                Phone = Text(22),
                DefaultTaxRate = reader.GetDecimal(23),
                SellerDiscountPercent = reader.GetDecimal(24),
                LockAfterMinutes = reader.GetInt16(25),
                Today = reader.GetFieldValue<DateOnly>(26),
                StaffCount = reader.GetInt32(27),
                LegalName = Text(28),
                UsesRazorpayQr = !reader.IsDBNull(29) && reader.GetBoolean(29),
            });
        }

        return shops;
    }
}

/// <summary>What's still to be filled in before a counter can give a bill.</summary>
internal static class PosMissing
{
    /// <summary>Whether the brand is registered for GST, on composition, or neither.</summary>
    public const string GstType = "gst_type";

    /// <summary>A GST number, which a brand that has GST must print.</summary>
    public const string Gstin = "gstin";

    /// <summary>The shop's address, which is on every bill.</summary>
    public const string ShopAddress = "shop_address";

    /// <summary>Someone with a PIN.</summary>
    public const string Staff = "staff";

    public static IReadOnlyList<string> Of(string? gstType, string? taxId, int staffCount, string? line1, string? city, string? postalCode)
    {
        var missing = new List<string>();
        if (gstType is null)
        {
            missing.Add(GstType);
        }
        else if (gstType != GstTypes.Unregistered && !Orders.Gstin.IsValid(taxId))
        {
            missing.Add(Gstin);
        }

        if (line1 is null || city is null || postalCode is null)
        {
            missing.Add(ShopAddress);
        }

        if (staffCount == 0)
        {
            missing.Add(Staff);
        }

        return missing;
    }
}

internal sealed record PosPerson(Guid Id, string Name, string Kind)
{
    public const string Seller = "seller";
    public const string Manager = "manager";

    public bool IsManager => Kind == Manager;
}

/// <summary>Checks a PIN. Five wrong ones in a row lock that person's name for five minutes, on every device.</summary>
internal static class PosPinCheck
{
    public static async Task<(PosPerson? Person, IResult? Refused)> CheckAsync(
        NpgsqlDataSource dataSource, PosPins pins, Guid organizationId, Guid staffId, string? pin, CancellationToken cancellationToken)
    {
        if (!PosPins.IsPin(pin))
        {
            return (null, EndpointHelpers.Invalid(nameof(pin), "Enter the four digits of the PIN."));
        }

        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);

        // The try is counted before it's checked, so sending many at once gives no more tries than one after another.
        PosPerson person;
        string stored;
        int tries;
        DateTimeOffset? lockedUntil;
        await using (var count = new NpgsqlCommand("""
            update public.pos_staff s
            set wrong_tries = t.tries, locked_until = case when t.tries >= @allowed then now() + @locked_for end
            from (
                select id, case when locked_until is null then wrong_tries else 0 end + 1 as tries
                from public.pos_staff
                where id = @id and organization_id = @org_id and archived_at is null and (locked_until is null or locked_until <= now())
                for update
            ) t
            where s.id = t.id and s.organization_id = @org_id
            returning s.id, s.name, s.kind, s.pin_hash, s.wrong_tries::int, s.locked_until
            """, conn))
        {
            count.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, staffId)
                .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
                .AddTyped("allowed", NpgsqlDbType.Integer, PosPins.WrongTriesAllowed)
                .AddTyped("locked_for", NpgsqlDbType.Interval, PosPins.LockedFor);
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                await reader.DisposeAsync();
                return (null, await LockedOrGoneAsync(conn, organizationId, staffId, cancellationToken));
            }

            person = new PosPerson(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2));
            stored = reader.GetString(3);
            tries = reader.GetInt32(4);
            lockedUntil = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5);
        }

        if (!pins.Matches(pin!, stored))
        {
            return (null, lockedUntil is { } until ? Locked(until) : PosProblems.Refused(
                "wrong_pin",
                "Wrong PIN",
                (PosPins.WrongTriesAllowed - tries) switch
                {
                    1 => "That PIN isn't right. 1 try left.",
                    var left => $"That PIN isn't right. {left} tries left.",
                },
                ("triesLeft", PosPins.WrongTriesAllowed - tries)));
        }

        await using var clear = new NpgsqlCommand(
            "update public.pos_staff set wrong_tries = 0, locked_until = null where id = @id and organization_id = @org_id", conn);
        clear.Parameters.AddTyped("id", NpgsqlDbType.Uuid, staffId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await clear.ExecuteNonQueryAsync(cancellationToken);
        return (person, null);
    }

    private static async Task<IResult> LockedOrGoneAsync(
        NpgsqlConnection conn, Guid organizationId, Guid staffId, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand(
            "select locked_until from public.pos_staff where id = @id and organization_id = @org_id and archived_at is null", conn);
        find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, staffId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0)
            ? Locked(reader.GetFieldValue<DateTimeOffset>(0))
            : EndpointHelpers.NotFound("That person isn't on the list any more.");
    }

    private static IResult Locked(DateTimeOffset until) => PosProblems.Refused(
        "pin_locked",
        "Too many wrong PINs",
        "Too many wrong PINs. Wait five minutes, or ask the owner to set a new one.",
        ("lockedUntil", until));
}

internal static class PosProblems
{
    /// <summary>
    /// A no the POS can act on by its <c>code</c>. It's 403, because 401 means the device itself isn't set up any more.
    /// </summary>
    public static IResult Refused(string code, string title, string detail, params (string Key, object? Value)[] more) =>
        Problem(StatusCodes.Status403Forbidden, code, title, detail, more);

    public static IResult Conflict(string code, string title, string detail, params (string Key, object? Value)[] more) =>
        Problem(StatusCodes.Status409Conflict, code, title, detail, more);

    /// <summary>It can't be done right now. The POS can try the same thing again.</summary>
    public static IResult NotNow(string code, string title, string detail) =>
        Problem(StatusCodes.Status503ServiceUnavailable, code, title, detail, []);

    private static IResult Problem(int status, string code, string title, string detail, (string Key, object? Value)[] more)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        foreach (var (key, value) in more)
        {
            extensions[key] = value;
        }

        return Results.Problem(title: title, detail: detail, statusCode: status, extensions: extensions);
    }
}
