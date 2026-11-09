using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Banners a branded customer app shows on its home screen. Anonymous: the
/// app knows its farm id and has no farm session.
/// </summary>
public static class BrandedBannerEndpoints
{
    public static IEndpointRouteBuilder MapBrandedBannerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/branded/{orgId:guid}/banners", ListAsync)
            .WithName("ListBrandedBanners")
            .AllowAnonymous()
            .Produces<IReadOnlyList<BrandedBannerDto>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        return app;
    }

    private static async Task<IResult> ListAsync(Guid orgId, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var status = new NpgsqlCommand(
            "select branded_app_status from public.organizations where id = @org_id", connection);
        status.Parameters.AddWithValue("org_id", orgId);
        if (await status.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not "active")
        {
            return Results.NotFound();
        }

        await using var command = new NpgsqlCommand("""
            select id, public_url, destination, product_id, category_id
            from public.storefront_banners
            where organization_id = @org_id and publish_branded
            order by sort_order
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);

        var banners = new List<BrandedBannerDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            banners.Add(new BrandedBannerDto(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4)));
        }

        return Results.Ok(banners);
    }
}

public sealed record BrandedBannerDto(
    Guid Id,
    string PublicUrl,
    string Destination,
    Guid? ProductId,
    Guid? CategoryId);
