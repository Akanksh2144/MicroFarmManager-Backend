using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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

        throw await FailureAsync(response, $"{(int)expected} {expected}");
    }

    /// <summary>
    /// For requests the API must refuse: a 4xx is correct, a 5xx means the
    /// refusal leaked out as an unhandled database error.
    /// </summary>
    public static async Task AssertClientErrorAsync(this HttpResponseMessage response)
    {
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            return;
        }

        throw await FailureAsync(response, "a 4xx client error");
    }

    public static async Task AssertSuccessAsync(this HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        throw await FailureAsync(response, "a 2xx success");
    }

    public static async Task<JsonElement> SendExpectingAsync(
        this HttpClient client,
        HttpMethod method,
        string url,
        object? body,
        HttpStatusCode expected)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = body is null ? null : JsonContent.Create(body),
        };
        using var response = await client.SendAsync(request);
        await response.AssertStatusAsync(expected);

        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static Task<JsonElement> PostExpectingAsync(this HttpClient client, string url, object body, HttpStatusCode expected) =>
        client.SendExpectingAsync(HttpMethod.Post, url, body, expected);

    public static Task<JsonElement> GetExpectingOkAsync(this HttpClient client, string url) =>
        client.SendExpectingAsync(HttpMethod.Get, url, null, HttpStatusCode.OK);

    public static Guid Id(this JsonElement element) => element.GetProperty("id").GetGuid();

    public static string Text(this JsonElement element, string property) => element.GetProperty(property).ToString();

    private static async Task<XunitException> FailureAsync(HttpResponseMessage response, string expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        return new XunitException(
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} " +
            $"returned {(int)response.StatusCode} {response.StatusCode}, expected {expected}.{Environment.NewLine}{body}");
    }
}
