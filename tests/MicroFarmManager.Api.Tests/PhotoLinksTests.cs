using System.Net;
using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PhotoLinksTests
{
    private static readonly Uri Link = new("https://shop.example/honey.png");
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];

    [Theory]
    [InlineData("https://shop.example/honey.png?v=1", true)]
    [InlineData("  https://shop.example/honey.png ", true)]
    [InlineData("http://shop.example/honey.png", false)]
    [InlineData("https://shop.example:8443/honey.png", false)]
    [InlineData("https://me:secret@shop.example/honey.png", false)]
    [InlineData("data:image/png;base64,iVBORw0KGgo=", false)]
    [InlineData("honey.png", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyAPlainHttpsLinkIsOpened(string? text, bool isFine) => Assert.Equal(isFine, PhotoLinks.TryParse(text, out _));

    [Fact]
    public void AVeryLongLinkIsNotOpened() =>
        Assert.False(PhotoLinks.TryParse("https://shop.example/" + new string('a', PhotoLinks.MaxLinkLength), out _));

    [Fact]
    public async Task APhotoComesBackAsWhatItIsAndNotWhatTheSiteCallsIt()
    {
        var photo = await ReadAsync(HttpStatusCode.OK, new ByteArrayContent(Png) { Headers = { ContentType = new("text/html") } });

        Assert.NotNull(photo);
        Assert.Equal("image/png", photo.ContentType);
        Assert.Equal(Png, photo.Bytes);
    }

    [Fact]
    public async Task AnythingElseIsNotAPhoto()
    {
        Assert.Null(await ReadAsync(HttpStatusCode.NotFound, new ByteArrayContent(Png)));
        Assert.Null(await ReadAsync(HttpStatusCode.OK, new StringContent("<html>Sign in</html>")));
        Assert.Null(await ReadAsync(HttpStatusCode.OK, new StringContent("<svg onload='x()'/>") { Headers = { ContentType = new("image/svg+xml") } }));
        Assert.Null(await ReadAsync(HttpStatusCode.OK, new ByteArrayContent([])));
    }

    [Fact]
    public async Task APhotoThatIsTooLargeStopsEvenWhenTheSiteDoesNotSayHowLargeItIs()
    {
        var large = new byte[PhotoLinks.MaxBytes + 1];
        Png.CopyTo(large, 0);

        Assert.Null(await ReadAsync(HttpStatusCode.OK, new ByteArrayContent(large)));
        Assert.Null(await ReadAsync(HttpStatusCode.OK, new StreamContent(new Unsized(large))));
        Assert.NotNull(await ReadAsync(HttpStatusCode.OK, new StreamContent(new Unsized(large[..PhotoLinks.MaxBytes]))));
    }

    [Fact]
    public async Task ASiteThatFailsIsNoPhotoButAPersonWhoLeavesIsNotAnAnswer()
    {
        Assert.Null(await new PhotoLinks(new HttpClient(new Stub(_ => throw new HttpRequestException("down")))).ReadAsync(Link, CancellationToken.None));

        using var left = new CancellationTokenSource();
        await left.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAsync(HttpStatusCode.OK, new ByteArrayContent(Png), left.Token));
    }

    [Theory]
    [InlineData("https://127.0.0.1/a.png")]
    [InlineData("https://10.0.0.4/a.png")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::ffff:169.254.170.2]/v2/credentials")]
    public async Task AnAddressInsideOurOwnNetworkIsNeverReached(string link)
    {
        using var http = new HttpClient(PublicNetworkGuard.CreateHandler());

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(link));

        Assert.Contains("public internet address", refused.ToString(), StringComparison.Ordinal);
        Assert.Null(await new PhotoLinks(http).ReadAsync(new Uri(link), CancellationToken.None));
    }

    [Theory]
    [InlineData("image/jpeg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })]
    [InlineData("image/gif", new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 })]
    [InlineData("image/webp", new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50 })]
    [InlineData("image/avif", new byte[] { 0, 0, 0, 0x20, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66 })]
    [InlineData(null, new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x41, 0x56, 0x45 })]
    public void TheFirstBytesSayWhatKindOfPhotoItIs(string? kind, byte[] bytes) => Assert.Equal(kind, PhotoLinks.KindOf(bytes));

    private static Task<LinkedPhoto?> ReadAsync(HttpStatusCode status, HttpContent content, CancellationToken cancellationToken = default) =>
        new PhotoLinks(new HttpClient(new Stub(_ => new HttpResponseMessage(status) { Content = content }))).ReadAsync(Link, cancellationToken);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(answer(request));
        }
    }

    /// <summary>A body whose length nobody knows until it ends.</summary>
    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
