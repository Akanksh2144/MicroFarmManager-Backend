using System.Text.Json;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The code restaurants and shops scan or type in the Tatsoi buyer app to ask to buy
/// from a farm. Anyone who can see customers can read and share it; replacing a leaked
/// code needs customers:manage. The lookup is public so the /f/CODE page and the app can
/// show which farm a code belongs to before the buyer signs in.
/// </summary>
public static class BuyerConnectEndpoints
{
    public static IEndpointRouteBuilder MapBuyerConnectEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/buyer-connect").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", GetCodeAsync)
            .WithName("GetBuyerConnectCode")
            .RequirePermission("customers:view", "customers:manage")
            .Produces<BuyerConnectCodeResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPost("/rotate", RotateAsync)
            .WithName("RotateBuyerConnectCode")
            .RequirePermission("customers:manage")
            .Produces<BuyerConnectCodeResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/buyer-connect/lookup/{code}", LookupAsync)
            .WithName("LookupBuyerConnectCode")
            .AllowAnonymous()
            .Produces<BuyerConnectFarmResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    public static string ShareUrl(IConfiguration configuration, string code) =>
        $"{(configuration["App:PublicUrl"] is { Length: > 0 } url ? url.TrimEnd('/') : ReferralEndpoints.DefaultAppUrl)}/f/{code}";

    /// <summary>XXXX-XXXX, easier to read out over the phone.</summary>
    public static string Display(string code) => code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

    private static Task<IResult> GetCodeAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken) =>
        RunAsync("select public.get_or_create_buyer_connect_code(@org_id)", dataSource, tenant, configuration, cancellationToken);

    private static Task<IResult> RotateAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken) =>
        RunAsync("select public.rotate_buyer_connect_code(@org_id)", dataSource, tenant, configuration, cancellationToken);

    private static async Task<IResult> RunAsync(
        string sql,
        NpgsqlDataSource dataSource,
        ITenantContext tenant,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var code = (string)(await command.ExecuteScalarAsync(cancellationToken))!;
        return Results.Ok(new BuyerConnectCodeResponse(code, Display(code), ShareUrl(configuration, code)));
    }

    private static async Task<IResult> LookupAsync(
        string code,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (ReferralCodes.Normalize(code) is not { Length: 8 } normalized)
        {
            return EndpointHelpers.NotFound("Farm code not found.");
        }

        await using var command = dataSource.CreateCommand("select public.get_farm_by_connect_code(@code)::text");
        command.Parameters.AddWithValue("code", NpgsqlDbType.Text, normalized);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string json)
        {
            return EndpointHelpers.NotFound("Farm code not found.");
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var found = root.GetProperty("code").GetString()!;
        return Results.Ok(new BuyerConnectFarmResponse(
            found,
            Display(found),
            root.GetProperty("farm_name").GetString()!,
            root.TryGetProperty("logo_url", out var logo) && logo.ValueKind == JsonValueKind.String ? logo.GetString() : null));
    }
}

/// <param name="Code">Eight characters, no separators; what the QR and link carry.</param>
/// <param name="DisplayCode">The same code as XXXX-XXXX for people to read and type.</param>
public sealed record BuyerConnectCodeResponse(string Code, string DisplayCode, string ShareUrl);

public sealed record BuyerConnectFarmResponse(string Code, string DisplayCode, string FarmName, string? LogoUrl);
