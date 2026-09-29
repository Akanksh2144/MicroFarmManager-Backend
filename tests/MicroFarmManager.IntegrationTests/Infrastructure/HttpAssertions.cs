using System.Net;
using Xunit.Sdk;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

public static class HttpAssertions
{
    /// <summary>
    /// Fails with the response body included, so a CI failure shows the
    /// problem details (constraint names, SQL errors) without a rerun.
    /// </summary>
    public static async Task AssertStatusAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync();
        throw new XunitException(
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} " +
            $"returned {(int)response.StatusCode} {response.StatusCode}, expected {(int)expected} {expected}.{Environment.NewLine}{body}");
    }
}
