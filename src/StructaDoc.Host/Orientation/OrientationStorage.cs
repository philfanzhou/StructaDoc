using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.WebUtilities;

namespace StructaDoc.Host.Orientation;

internal sealed class OrientationFailure(int status, string code) : Exception(code)
{
    public int Status { get; } = status;

    public static OrientationFailure InvalidImage() => new(415, "orientation-image-invalid");
    public static OrientationFailure TooLarge() => new(413, "orientation-image-too-large");
    public static OrientationFailure InvalidRequest() => new(400, "orientation-request-invalid");
}

// Never send the document store's credentials. Only the caller's pre-signed request
// goes to the deployment-pinned authority. S3 validates the signature and method.
internal sealed class OrientationStorage(IHttpClientFactory clients, OrientationOptions options)
{
    internal const int MaxBytes = 15 * 1024 * 1024;
    internal const string Client = "orientation-s3";

    public Uri Validate(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 } ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || value.Contains('\\') ||
            !string.Equals(uri.GetLeftPart(UriPartial.Authority),
                new Uri(options.S3Origin!).GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            uri.Segments.Length < 3 || uri.AbsolutePath.EndsWith('/') ||
            uri.AbsolutePath.Contains("%2f", StringComparison.OrdinalIgnoreCase))
        {
            throw OrientationFailure.InvalidRequest();
        }

        var query = QueryHelpers.ParseQuery(uri.Query);
        if (query.Any(kv => kv.Value.Count != 1) ||
            query.Keys.Any(k => k is not ("X-Amz-Algorithm" or "X-Amz-Credential" or "X-Amz-Date"
                or "X-Amz-Expires" or "X-Amz-SignedHeaders" or "X-Amz-Signature" or "X-Amz-Security-Token"
                or "x-id" or "X-Amz-Content-Sha256")) ||
            query.GetValueOrDefault("X-Amz-Algorithm") != "AWS4-HMAC-SHA256" ||
            string.IsNullOrEmpty(query.GetValueOrDefault("X-Amz-Credential")) ||
            !query.GetValueOrDefault("X-Amz-SignedHeaders").ToString().Split(';').Contains("host") ||
            query.GetValueOrDefault("X-Amz-Signature").ToString() is not { Length: 64 } signature ||
            !signature.All(char.IsAsciiHexDigit) ||
            !int.TryParse(query.GetValueOrDefault("X-Amz-Expires"), CultureInfo.InvariantCulture, out int seconds) ||
            seconds is < 1 or > 900 ||
            !DateTimeOffset.TryParseExact(query.GetValueOrDefault("X-Amz-Date"), "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var issued) ||
            issued > DateTimeOffset.UtcNow.AddMinutes(1) || issued <= DateTimeOffset.UtcNow.AddSeconds(-seconds))
        {
            throw OrientationFailure.InvalidRequest();
        }
        return uri;
    }

    public async Task<byte[]> ReadAsync(Uri uri, CancellationToken token)
    {
        using var client = clients.CreateClient(Client);
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new OrientationFailure(502, "orientation-read-failed");
        }
        if (response.Content.Headers.ContentLength > MaxBytes)
        {
            throw OrientationFailure.TooLarge();
        }
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > MaxBytes)
            {
                throw OrientationFailure.TooLarge();
            }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public async Task WriteAsync(Uri uri, byte[] bytes, string mediaType, CancellationToken token)
    {
        using var client = clients.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Put, uri) { Content = new ByteArrayContent(bytes) };
        request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
        {
            throw new OrientationFailure(409, "orientation-output-exists");
        }
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))
        {
            throw new OrientationFailure(502, "orientation-write-failed");
        }
    }
}
