namespace MicroFarmManager.Api.Integrations;

public static class WhatsAppNumbers
{
    /// <summary>A WhatsApp number in E.164 form, assuming India for ten-digit mobiles.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 10 && digits[0] is >= '6' and <= '9')
        {
            digits = "91" + digits;
        }
        else if (digits.Length == 11 && digits[0] == '0')
        {
            digits = "91" + digits[1..];
        }

        return digits.Length is >= 8 and <= 15 ? "+" + digits : null;
    }
}
