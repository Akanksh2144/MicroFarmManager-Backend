using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>A brand's connected Shopify or WooCommerce shop, for tests that hand its orders straight to the importer.</summary>
internal static class StorefrontConnection
{
    public static async Task<StorefrontConnectionTarget> AddAsync(TestFarm brand, string provider, bool autoConfirm = true)
    {
        var shop = Guid.NewGuid().ToString("N")[..12];
        var facilityId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.facilities where organization_id = @id order by created_at limit 1", brand.OrganizationId);
        var id = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.integration_connections (
                organization_id, provider, shop_domain, facility_id, auto_confirm, credential_type, access_token_ciphertext, api_secret_ciphertext)
            values (@org, @provider, @domain, @facility, @auto_confirm, @credentials, '\x00', '\x00')
            returning id
            """,
            ("org", brand.OrganizationId), ("provider", provider), ("facility", facilityId), ("auto_confirm", autoConfirm),
            ("domain", provider == StorefrontProviders.Shopify ? $"{shop}.myshopify.com" : $"{shop}.example.com"),
            ("credentials", provider == StorefrontProviders.Shopify ? "custom_app_token" : "woocommerce_keys"));
        return new(id, brand.OrganizationId, facilityId, autoConfirm, provider);
    }
}
