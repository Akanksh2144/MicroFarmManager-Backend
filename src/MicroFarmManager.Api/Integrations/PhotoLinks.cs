using System.Diagnostics.CodeAnalysis;

namespace MicroFarmManager.Api.Integrations;

public sealed record LinkedPhoto(byte[] Bytes, string ContentType);

public interface IPhotoLinks
{
    /// <summary>The photo at a link. Null when there isn't one we can use.</summary>
    Task<LinkedPhoto?> ReadAsync(Uri link, CancellationToken cancellationToken);
}

/// <summary>
/// Reads the photo behind a link in a brand's product sheet, because most sites don't let a browser
/// read theirs. The link is whatever someone typed, so register it with <see cref="PublicNetworkGuard"/>,
/// and only the bytes of a real photo ever go back.
/// </summary>
public sealed class PhotoLinks(HttpClient http) : IPhotoLinks
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxLinkLength = 2000;
    private const int AtOnce = 8;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    /// <summary>For the whole server, so a burst of large photos can't use up its memory.</summary>
    private static readonly SemaphoreSlim Room = new(AtOnce);

    public static bool TryParse(string? text, [NotNullWhen(true)] out Uri? link) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out link)
        && link.Scheme == Uri.UriSchemeHttps
        && link.IsDefaultPort
        && link.UserInfo.Length == 0
        && link.OriginalString.Length <= MaxLinkLength;

    public async Task<LinkedPhoto?> ReadAsync(Uri link, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Wait);
        var hasRoom = false;
        try
        {
            await Room.WaitAsync(limit.Token);
            hasRoom = true;
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; PhotoCopy/1.0)");
            request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/webp, image/*;q=0.8");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes)
            {
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
            using var kept = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, limit.Token)) > 0)
            {
                // What a site says about the size can be wrong or missing, so it's counted too.
                if (kept.Length + read > MaxBytes)
                {
                    return null;
                }

                kept.Write(chunk, 0, read);
            }

            var bytes = kept.ToArray();
            return KindOf(bytes) is { } kind ? new LinkedPhoto(bytes, kind) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
        finally
        {
            if (hasRoom)
            {
                Room.Release();
            }
        }
    }

    /// <summary>
    /// Told from the first bytes, never from what the site says. An SVG can hold code, so it isn't one of them.
    /// </summary>
    internal static string? KindOf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return "image/jpeg";
        }

        if (bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return "image/png";
        }

        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8))
        {
            return "image/webp";
        }

        return bytes.Length >= 12 && bytes[4..].StartsWith("ftypavif"u8) ? "image/avif" : null;
    }
}
