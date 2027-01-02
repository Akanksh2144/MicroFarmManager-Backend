using System.Net.Mail;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Who we are on our bills to brands, and where they send the money. Every save is kept, with who made it.</summary>
public static partial class PlatformDetailsEndpoints
{
    private const string DefaultPrefix = "MFM";
    private const string DefaultServiceCode = "998315";
    private const decimal DefaultGstRate = 18m;

    public static IEndpointRouteBuilder MapPlatformDetailsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/our-details").RequirePlatformTeam();
        group.MapGet("/", GetAsync).WithName("GetOurDetails").Produces<OurDetailsResponse>();
        group.MapPut("/", SaveAsync).WithName("SaveOurDetails").Produces<OurDetailsResponse>().ProducesValidationProblem();
        return app;
    }

    private static Task<IResult> GetAsync(ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), (conn, tx) =>
            LoadAsync(conn, tx, cancellationToken), cancellationToken);

    /// <summary>The new ones are on the next bill, and where to pay changes at once on every bill that isn't paid.</summary>
    private static Task<IResult> SaveAsync(
        OurDetailsRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var details = Tidy(request);
        if (Check(details) is { Count: > 0 } errors)
        {
            return Task.FromResult(Results.ValidationProblem(errors));
        }

        var userId = OrganizationAuthorization.CallerId(user);
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            await using var save = EndpointHelpers.Sql(conn, tx, """
                insert into public.platform_details (
                    legal_name, address_line1, address_line2, city, state, postal_code, email, phone, gst_number, pan, service_code, gst_rate_percent,
                    bill_prefix, upi_id, bank_account_name, bank_account_number, bank_ifsc, bank_name, saved_by)
                values (@name, @line1, @line2, @city, @state, @pin, @email, @phone, @gst, @pan, @code, @rate, @prefix, @upi, @holder, @account, @ifsc, @bank, @user_id)
                """);
            save.Parameters
                .AddTyped("name", NpgsqlDbType.Text, details.LegalName)
                .AddTyped("line1", NpgsqlDbType.Text, details.Line1)
                .AddTyped("line2", NpgsqlDbType.Text, details.Line2)
                .AddTyped("city", NpgsqlDbType.Text, details.City)
                .AddTyped("state", NpgsqlDbType.Text, details.State)
                .AddTyped("pin", NpgsqlDbType.Text, details.PostalCode)
                .AddTyped("email", NpgsqlDbType.Text, details.Email)
                .AddTyped("phone", NpgsqlDbType.Text, details.Phone)
                .AddTyped("gst", NpgsqlDbType.Text, details.GstNumber)
                .AddTyped("pan", NpgsqlDbType.Text, details.Pan)
                .AddTyped("code", NpgsqlDbType.Text, details.ServiceCode)
                .AddTyped("rate", NpgsqlDbType.Numeric, details.GstRatePercent)
                .AddTyped("prefix", NpgsqlDbType.Text, details.BillPrefix)
                .AddTyped("upi", NpgsqlDbType.Text, details.UpiId)
                .AddTyped("holder", NpgsqlDbType.Text, details.BankAccountName)
                .AddTyped("account", NpgsqlDbType.Text, details.BankAccountNumber)
                .AddTyped("ifsc", NpgsqlDbType.Text, details.BankIfsc)
                .AddTyped("bank", NpgsqlDbType.Text, details.BankName)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await save.ExecuteNonQueryAsync(cancellationToken);
            return await LoadAsync(conn, tx, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>The way each of them is written, whatever somebody typed.</summary>
    private static OurDetailsRequest Tidy(OurDetailsRequest request)
    {
        static string? Joined(string? value) => EndpointHelpers.TrimOrNull(value) is { } text ? Spaces().Replace(text, string.Empty).ToUpperInvariant() : null;
        var gst = Joined(request.GstNumber);
        var (state, pin) = (EndpointHelpers.TrimOrNull(request.State), EndpointHelpers.TrimOrNull(request.PostalCode));
        return new()
        {
            LegalName = EndpointHelpers.TrimOrNull(request.LegalName),
            Line1 = EndpointHelpers.TrimOrNull(request.Line1),
            Line2 = EndpointHelpers.TrimOrNull(request.Line2),
            City = EndpointHelpers.TrimOrNull(request.City),
            State = IndianStates.Of(state, pin) ?? state,
            PostalCode = pin is null ? null : Spaces().Replace(pin, string.Empty),
            Email = EndpointHelpers.TrimOrNull(request.Email),
            Phone = EndpointHelpers.TrimOrNull(request.Phone),
            GstNumber = gst,
            // A GST number has the PAN inside it.
            Pan = Joined(request.Pan) ?? (Gstin.IsValid(gst) ? gst![2..12] : null),
            ServiceCode = Joined(request.ServiceCode) ?? DefaultServiceCode,
            GstRatePercent = request.GstRatePercent ?? DefaultGstRate,
            BillPrefix = Joined(request.BillPrefix) ?? DefaultPrefix,
            UpiId = EndpointHelpers.TrimOrNull(request.UpiId),
            BankAccountName = EndpointHelpers.TrimOrNull(request.BankAccountName),
            BankAccountNumber = Joined(request.BankAccountNumber),
            BankIfsc = Joined(request.BankIfsc),
            BankName = EndpointHelpers.TrimOrNull(request.BankName),
        };
    }

    private static Dictionary<string, string[]> Check(OurDetailsRequest d)
    {
        var errors = new Dictionary<string, string[]>();
        void Need(string field, string? value, int most, string message)
        {
            if (value is null || value.Length > most)
            {
                errors[field] = [value is null ? message : $"Keep this to {most} letters."];
            }
        }

        void Right(string field, bool isRight, string message)
        {
            if (!isRight)
            {
                errors.TryAdd(field, [message]);
            }
        }

        Need(nameof(d.LegalName), d.LegalName, 200, "Type the name on your bank account or registration.");
        Need(nameof(d.Line1), d.Line1, 255, "Type the address.");
        Need(nameof(d.Line2), d.Line2 ?? string.Empty, 255, string.Empty);
        Need(nameof(d.City), d.City, 100, "Type the city.");
        Need(nameof(d.State), d.State, 100, "Pick the state.");
        Right(nameof(d.PostalCode), d.PostalCode is not null && Pin().IsMatch(d.PostalCode), "Type a PIN code with 6 digits.");
        Right(nameof(d.Email), d.Email is null || (d.Email.Length <= 254 && MailAddress.TryCreate(d.Email, out _)), "Check this email address.");
        Right(nameof(d.Phone), d.Phone is null || d.Phone.Length <= 30, "Check this phone number.");

        if (d.GstNumber is { } gst)
        {
            Right(nameof(d.GstNumber), Gstin.IsValid(gst) && IndianStates.OfCode(Gstin.StateCode(gst)) is not null,
                "A GST number has 15 letters and numbers, like 27AAPFU0939F1ZV.");
            Right(nameof(d.GstNumber), !Gstin.IsValid(gst) || Gstin.HasRightLastLetter(gst),
                "One letter or number is wrong. Check it against your GST certificate.");
        }

        Right(nameof(d.Pan), d.Pan is null || PanPattern().IsMatch(d.Pan), "A PAN has 10 letters and numbers, like AAPFU0939F.");
        Right(nameof(d.Pan), d.Pan is null || !Gstin.IsValid(d.GstNumber) || d.GstNumber![2..12] == d.Pan, "This isn't the PAN inside your GST number.");
        Right(nameof(d.ServiceCode), Service().IsMatch(d.ServiceCode!), "A service code has 4 to 6 digits and starts with 99.");
        Right(nameof(d.GstRatePercent), d.GstRatePercent is >= 0m and <= 100m && d.GstRatePercent == Math.Round(d.GstRatePercent.Value, 2), "Enter a GST rate from 0 to 100.");
        Right(nameof(d.BillPrefix), Prefix().IsMatch(d.BillPrefix!), "Use 2 to 5 letters or numbers, starting with a letter.");

        Right(nameof(d.UpiId), d.UpiId is null || Upi().IsMatch(d.UpiId), "A UPI ID looks like name@bank.");
        var hasBank = d.BankAccountName is not null || d.BankAccountNumber is not null || d.BankIfsc is not null || d.BankName is not null;
        if (hasBank)
        {
            Need(nameof(d.BankAccountName), d.BankAccountName, 200, "Type the name on the account.");
            Right(nameof(d.BankAccountNumber), d.BankAccountNumber is not null && Account().IsMatch(d.BankAccountNumber), "Type the account number, 6 to 18 digits.");
            Right(nameof(d.BankIfsc), d.BankIfsc is not null && Ifsc().IsMatch(d.BankIfsc), "An IFSC has 11 letters and numbers, like SBIN0001234.");
            Need(nameof(d.BankName), d.BankName ?? string.Empty, 100, string.Empty);
        }

        Right(nameof(d.UpiId), d.UpiId is not null || hasBank, "Add a UPI ID or a bank account, so brands can pay.");
        return errors;
    }

    private static async Task<IResult> LoadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken cancellationToken)
    {
        var ours = await PlatformBills.DetailsAsync(conn, tx, cancellationToken);
        var saves = new List<OurDetailsSave>();
        await using (var load = EndpointHelpers.Sql(conn, tx, """
            select d.saved_at, coalesce(nullif(btrim(u.email), ''), nullif(btrim(u.phone), '')),
                   d.id <> first.id and (d.upi_id, d.bank_account_name, d.bank_account_number, d.bank_ifsc)
                       is distinct from (before.upi_id, before.bank_account_name, before.bank_account_number, before.bank_ifsc)
            from public.platform_details d
            cross join (select min(id) as id from public.platform_details) first
            left join lateral (select * from public.platform_details b where b.id < d.id order by b.id desc limit 1) before on true
            left join auth.users u on u.id = d.saved_by
            order by d.id desc limit 20
            """))
        {
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                saves.Add(new(reader.GetFieldValue<DateTimeOffset>(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        return Results.Ok(new OurDetailsResponse(
            ours is null ? null : new()
            {
                LegalName = ours.Us.Name,
                Line1 = ours.Us.Line1,
                Line2 = ours.Us.Line2,
                City = ours.Us.City,
                State = ours.Us.State,
                PostalCode = ours.Us.PostalCode,
                Email = ours.Us.Email,
                Phone = ours.Us.Phone,
                GstNumber = ours.Us.GstNumber,
                Pan = ours.Us.Pan,
                ServiceCode = ours.Us.ServiceCode,
                GstRatePercent = ours.GstRatePercent,
                BillPrefix = ours.BillPrefix,
                UpiId = ours.UpiId,
                BankAccountName = ours.BankAccountName,
                BankAccountNumber = ours.BankAccountNumber,
                BankIfsc = ours.BankIfsc,
                BankName = ours.BankName,
            },
            saves));
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex("^[1-9][0-9]{5}$")]
    private static partial Regex Pin();

    [GeneratedRegex("^[A-Z]{5}[0-9]{4}[A-Z]$")]
    private static partial Regex PanPattern();

    [GeneratedRegex("^99[0-9]{2,4}$")]
    private static partial Regex Service();

    [GeneratedRegex("^[A-Z][A-Z0-9]{1,4}$")]
    private static partial Regex Prefix();

    [GeneratedRegex("^[A-Za-z0-9._-]{2,64}@[A-Za-z][A-Za-z0-9.-]{1,63}$")]
    private static partial Regex Upi();

    [GeneratedRegex("^[0-9]{6,18}$")]
    private static partial Regex Account();

    [GeneratedRegex("^[A-Z]{4}0[A-Z0-9]{6}$")]
    private static partial Regex Ifsc();
}

/// <summary>Our details as they're typed, and as they come back.</summary>
public sealed record OurDetailsRequest
{
    public string? LegalName { get; init; }

    public string? Line1 { get; init; }

    public string? Line2 { get; init; }

    public string? City { get; init; }

    public string? State { get; init; }

    public string? PostalCode { get; init; }

    public string? Email { get; init; }

    public string? Phone { get; init; }

    /// <summary>Without one, our bills have no GST.</summary>
    public string? GstNumber { get; init; }

    public string? Pan { get; init; }

    public string? ServiceCode { get; init; }

    public decimal? GstRatePercent { get; init; }

    /// <summary>What our bill numbers start with.</summary>
    public string? BillPrefix { get; init; }

    public string? UpiId { get; init; }

    public string? BankAccountName { get; init; }

    public string? BankAccountNumber { get; init; }

    public string? BankIfsc { get; init; }

    public string? BankName { get; init; }
}

/// <param name="Details">Null until somebody saves them.</param>
/// <param name="Saves">The last 20 times they were saved, newest first.</param>
public sealed record OurDetailsResponse(OurDetailsRequest? Details, IReadOnlyList<OurDetailsSave> Saves);

/// <param name="MovedMoney">Where brands send the money changed.</param>
public sealed record OurDetailsSave(DateTimeOffset At, string? By, bool MovedMoney);
