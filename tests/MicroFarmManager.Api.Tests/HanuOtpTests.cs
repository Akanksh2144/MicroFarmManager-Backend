using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public class HanuOtpTests
{
    [Theory]
    [InlineData("+919876543210", "9876543210")]
    [InlineData("919876543210", "9876543210")]
    [InlineData("9876543210", "9876543210")]
    [InlineData("+91 98765 43210", "9876543210")]
    public void NormalizeIndianMobileAcceptsValidNumbers(string input, string expected)
    {
        Assert.Equal(expected, HanuOtpClient.NormalizeIndianMobile(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("+14155552671")]
    [InlineData("+910987654321")]
    public void NormalizeIndianMobileRejectsInvalidNumbers(string? input)
    {
        Assert.Null(HanuOtpClient.NormalizeIndianMobile(input));
    }

    [Theory]
    [InlineData("v1,whsec_abc", "whsec_abc")]
    [InlineData("V1,whsec_abc", "whsec_abc")]
    [InlineData("whsec_abc", "whsec_abc")]
    [InlineData("  v1,whsec_abc  ", "whsec_abc")]
    public void NormalizeHookSecretStripsSupabasePrefix(string input, string expected)
    {
        Assert.Equal(expected, HanuOtpClient.NormalizeHookSecret(input));
    }

    [Fact]
    public void LooksSuccessfulTreatsEmptyAndSuccessTrueAsOk()
    {
        Assert.True(HanuOtpClient.LooksSuccessful(""));
        Assert.True(HanuOtpClient.LooksSuccessful("""{"success":true}"""));
        Assert.True(HanuOtpClient.LooksSuccessful("""{"status":"ok"}"""));
        Assert.False(HanuOtpClient.LooksSuccessful("""{"success":false}"""));
        Assert.False(HanuOtpClient.LooksSuccessful("""{"status":"error"}"""));
        Assert.False(HanuOtpClient.LooksSuccessful("""{"error":"nope"}"""));
    }

    [Fact]
    public void MaskPhoneKeepsLastFourDigits()
    {
        Assert.Equal("***3210", SupabaseSendSmsHookEndpoints.MaskPhone("+919876543210"));
        Assert.Equal("(none)", SupabaseSendSmsHookEndpoints.MaskPhone(null));
        Assert.Equal("****", SupabaseSendSmsHookEndpoints.MaskPhone("12"));
    }

    [Fact]
    public void SendSmsHookSecretVerifiesWithStandardWebhooksAfterNormalize()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var secret = "v1,whsec_" + Convert.ToBase64String(key);
        var id = "msg_sms_1";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = """{"user":{"phone":"+919876543210"},"sms":{"otp":"123456"}}"""u8.ToArray();
        var message = Encoding.UTF8.GetBytes($"{id}.{timestamp}.").Concat(body).ToArray();
        var signature = "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, message));

        Assert.True(DodoWebhook.IsValidSignature(
            body,
            id,
            timestamp,
            signature,
            HanuOtpClient.NormalizeHookSecret(secret)));
    }
}
