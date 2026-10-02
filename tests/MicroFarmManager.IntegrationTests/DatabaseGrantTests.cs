using MicroFarmManager.IntegrationTests.Infrastructure;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class DatabaseGrantTests
{
    [IntegrationFact]
    public async Task OnlyEdgeFunctionsCanReadTheResendKey()
    {
        Assert.False(await IntegrationDatabase.ScalarAsync<bool>(
            "select has_function_privilege('mfm_api', 'public.get_resend_api_key()', 'execute')", Guid.NewGuid()));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select has_function_privilege('service_role', 'public.get_resend_api_key()', 'execute')", Guid.NewGuid()));
    }
}
