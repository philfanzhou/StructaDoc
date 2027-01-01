using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using StructaDoc.Application.Authentication;
using StructaDoc.Contracts.Orientation;
using static StructaDoc.Host.Tests.LayoutDetectEndpointTests;

namespace StructaDoc.Host.Tests;

public sealed class OrientationTests
{
    private const string Route = "/api/v1/image/orient";
    private const string Origin = "https://objects.example.test";

    private static string Url(string key) =>
        $"{Origin}/pages/{key}?X-Amz-Algorithm=AWS4-HMAC-SHA256&X-Amz-Credential=test" +
        $"&X-Amz-Signature={new string('a', 64)}&X-Amz-SignedHeaders=host&X-Amz-Expires=300" +
        $"&X-Amz-Date={DateTime.UtcNow:yyyyMMddTHHmmssZ}";

    private sealed class Storage(byte[] bytes) : HttpMessageHandler
    {
        public byte[]? Destination { get; private set; }
        public int Reads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Null(request.Headers.Authorization);
            if (request.Method == HttpMethod.Get)
            {
                Reads++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            if (Destination != null) return new HttpResponseMessage(HttpStatusCode.PreconditionFailed);
            Destination = await request.Content!.ReadAsByteArrayAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static byte[] Page(bool jpeg, bool blank = false)
    {
        using var page = new SKBitmap(125, 167);
        page.Erase(SKColors.White);
        if (!blank)
        {
            using var canvas = new SKCanvas(page);
            using var ink = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(0, 0, 42, 70, ink);
        }
        using var data = page.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, 98);
        return data.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rotates_once_preserves_format_and_checks_hash_before_writing(bool jpeg)
    {
        var token = TestContext.Current.CancellationToken;
        var raw = Page(jpeg);
        var storage = new Storage(raw);
        using var app = new HostWebApplicationFactory();
        using var host = app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Orientation:S3Origin", Origin);
            b.ConfigureServices(s => s.AddHttpClient("orientation-s3").ConfigurePrimaryHttpMessageHandler(() => storage));
        });
        using var http = host.CreateClient();
        var key = await CreateApiClientAsync(host, AuthenticationScopes.ImageOrient);
        http.DefaultRequestHeaders.Add("Authorization", $"ApiKey {key.Credential}");
        var request = new OrientImageRequest("rotate", Url("input"), Convert.ToHexString(SHA256.HashData(raw)), Url("output"), 90);
        using var denied = await http.PostAsJsonAsync(Route, request with { SourceUrl = Url("input").Replace(Origin, "https://other.test") }, token);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        using var same = await http.PostAsJsonAsync(Route, request with { DestinationUrl = Url("input") }, token);
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
        Assert.Equal(0, storage.Reads);
        using var stale = await http.PostAsJsonAsync(Route, request with { SourceSha256 = new string('0', 64) }, token);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Null(storage.Destination);
        using var detect = await http.PostAsJsonAsync(Route, request with { Mode = "detect", Degrees = null, DestinationUrl = null }, token);
        Assert.Equal(HttpStatusCode.OK, detect.StatusCode);
        Assert.Null(storage.Destination);
        using var response = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<OrientImageResponse>(token);
        Assert.Equal("rotated", result!.Decision);
        Assert.Equal(jpeg ? "jpeg-q92-444" : "png", result.Output!.Encoding);
        Assert.Equal(jpeg ? "image/jpeg" : "image/png", result.Output!.MediaType);
        Assert.NotNull(storage.Destination);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(storage.Destination)), result.Output.Sha256);
        using var page = SKBitmap.Decode(storage.Destination);
        Assert.Equal(167, page.Width);
        Assert.Equal(125, page.Height);
        Assert.True(page.GetPixel(155, 10).Red < 16);
        Assert.True(page.GetPixel(10, 10).Red > 240);
        using var replay = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
    }

    [Fact]
    public async Task Large_odd_sized_jpeg_preserves_every_edge_without_a_perfect_transform()
    {
        var token = TestContext.Current.CancellationToken;
        using var bitmap = new SKBitmap(751, 1001, isOpaque: true);
        var noise = new byte[bitmap.ByteCount];
        new Random(42).NextBytes(noise);
        System.Runtime.InteropServices.Marshal.Copy(noise, 0, bitmap.GetPixels(), noise.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        byte[] raw = data.ToArray();
        Assert.True(raw.Length > 65536);
        var storage = new Storage(raw);
        using var app = new HostWebApplicationFactory();
        using var host = app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Orientation:S3Origin", Origin);
            b.ConfigureServices(s => s.AddHttpClient("orientation-s3").ConfigurePrimaryHttpMessageHandler(() => storage));
        });
        using var http = host.CreateClient();
        var key = await CreateApiClientAsync(host, AuthenticationScopes.ImageOrient);
        http.DefaultRequestHeaders.Add("Authorization", $"ApiKey {key.Credential}");
        var request = new OrientImageRequest("rotate", Url("input"), Convert.ToHexString(SHA256.HashData(raw)), Url("output"), 270);
        using var response = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<OrientImageResponse>(token);
        Assert.Equal("jpeg-q92-444", result!.Output!.Encoding);
        Assert.Equal(1001, result.Output.Width);
        Assert.Equal(751, result.Output.Height);
    }

    [Fact]
    public async Task Auto_abstains_on_blank_pages_and_requires_a_dedicated_scope()
    {
        var token = TestContext.Current.CancellationToken;
        var raw = Page(false, blank: true);
        var storage = new Storage(raw);
        using var app = new HostWebApplicationFactory();
        using var host = app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Orientation:S3Origin", Origin);
            b.ConfigureServices(s => s.AddHttpClient("orientation-s3").ConfigurePrimaryHttpMessageHandler(() => storage));
        });
        using var http = host.CreateClient();
        var request = new OrientImageRequest("auto", Url("page"), Convert.ToHexString(SHA256.HashData(raw)), Url("out"));
        using var anonymous = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var other = await CreateApiClientAsync(host, AuthenticationScopes.ImageRecognize);
        http.DefaultRequestHeaders.Add("Authorization", $"ApiKey {other.Credential}");
        using var denied = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0, storage.Reads);
        http.DefaultRequestHeaders.Clear();
        var key = await CreateApiClientAsync(host, AuthenticationScopes.ImageOrient);
        http.DefaultRequestHeaders.Add("Authorization", $"ApiKey {key.Credential}");
        using var response = await http.PostAsJsonAsync(Route, request, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<OrientImageResponse>(token);
        Assert.Equal("uncertain", result!.Decision);
        Assert.Null(result.Degrees);
        Assert.Null(storage.Destination);
    }
}
