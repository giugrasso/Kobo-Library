using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using KoboLibrary.Services.Metadata;
using Xunit;

namespace KoboLibrary.Tests;

public class CoverDownloaderTests
{
    /// <summary>Handler qui renvoie une réponse figée, sans réseau.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response;

        public StubHandler(HttpResponseMessage response) => _response = response;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_response);
    }

    private static HttpResponseMessage ImageResponse(byte[] data, string? contentType = "image/jpeg",
        long? contentLength = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(data)
        };
        if (contentType is not null)
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        if (contentLength is not null)
            response.Content.Headers.ContentLength = contentLength;
        return response;
    }

    [Fact]
    public async Task FetchAsync_ReturnsImageBytesAndContentType()
    {
        var data = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 };
        var downloader = new CoverDownloader(new StubHandler(ImageResponse(data)));

        var cover = await downloader.FetchAsync("https://covers.openlibrary.org/b/id/42-M.jpg");

        Assert.Equal(data, cover.Data);
        Assert.Equal("image/jpeg", cover.ContentType);
    }

    [Fact]
    public async Task FetchAsync_AllowNullContentType()
    {
        // Certains serveurs n'annoncent pas de Content-Type : l'image passe.
        var data = new byte[] { 1, 2, 3 };
        var downloader = new CoverDownloader(new StubHandler(ImageResponse(data, contentType: null)));

        var cover = await downloader.FetchAsync("https://example.org/cover.jpg");

        Assert.Equal(data, cover.Data);
        Assert.Null(cover.ContentType);
    }

    [Theory]
    [InlineData("pas une url")]
    [InlineData("")]
    [InlineData("ftp://example.org/cover.jpg")]
    public async Task FetchAsync_RejectsInvalidUrl(string url)
    {
        // Le handler n'est jamais appelé : si la validation échouait, le test échouerait aussi.
        var downloader = new CoverDownloader(new StubHandler(ImageResponse([1])));

        await Assert.ThrowsAsync<ArgumentException>(() => downloader.FetchAsync(url));
    }

    [Fact]
    public async Task FetchAsync_RejectsHttpError()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new ByteArrayContent([])
        };
        var downloader = new CoverDownloader(new StubHandler(response));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => downloader.FetchAsync("https://example.org/cover.jpg"));

        Assert.Contains("404", error.Message);
    }

    [Fact]
    public async Task FetchAsync_RejectsNonImageContent()
    {
        var response = ImageResponse("<html>404</html>"u8.ToArray(), contentType: "text/html");
        var downloader = new CoverDownloader(new StubHandler(response));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => downloader.FetchAsync("https://example.org/cover.jpg"));

        Assert.Contains("text/html", error.Message);
    }

    [Fact]
    public async Task FetchAsync_RejectsEmptyBody()
    {
        var downloader = new CoverDownloader(new StubHandler(ImageResponse([])));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => downloader.FetchAsync("https://example.org/cover.jpg"));

        Assert.Contains("vide", error.Message);
    }

    [Fact]
    public async Task FetchAsync_RejectsTooLargeImage()
    {
        // Content-Length annoncé au-dessus du plafond : refus avant lecture.
        var response = ImageResponse([1, 2, 3], contentLength: CoverDownloader.MaxImageBytes + 1);
        var downloader = new CoverDownloader(new StubHandler(response));

        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => downloader.FetchAsync("https://example.org/cover.jpg"));

        Assert.Contains("volumineuse", error.Message);
    }
}