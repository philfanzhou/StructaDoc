using System.Net;
using System.Security.Cryptography;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace StructaDoc.Persistence.Tests;

/// <summary>
/// An in-memory S3 stub used by storage and deletion-inventory tests. It serves the same
/// observable contract as <see cref="Adapters.Storage.S3FileStorage"/> expects — conditional
/// writes, metadata-based idempotency, and object reads — without network access or listing.
/// </summary>
internal sealed class InMemoryS3Client : AmazonS3Client
{
    private readonly Dictionary<string, StoredObject> objects = new(StringComparer.Ordinal);

    public InMemoryS3Client()
        : base(
            new AnonymousAWSCredentials(),
            new AmazonS3Config
            {
                RegionEndpoint = RegionEndpoint.USEast1,
                ServiceURL = "http://127.0.0.1",
                ForcePathStyle = true,
            })
    {
    }

    /// <summary>
    /// Injects a specific S3 read failure before the in-memory lookup.
    /// </summary>
    public AmazonS3Exception? ReadFailure { get; set; }

    public int PutCount { get; private set; }

    public int ObjectCount => objects.Count;

    public Func<byte[], Stream> OpenResponse { get; init; } = bytes => new MemoryStream(bytes, writable: false);

    public byte[] Read(string key) => objects[key].Content;

    public bool Contains(string key) => objects.ContainsKey(key);

    public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(
        string bucketName,
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!objects.TryGetValue(key, out var stored))
        {
            throw new AmazonS3Exception("The object does not exist.")
            {
                StatusCode = HttpStatusCode.NotFound,
            };
        }

        var response = new GetObjectMetadataResponse
        {
            ETag = Tag(stored),
            LastModified = Modified,
            ContentLength = stored.Content.Length,
        };
        response.Metadata["sha256"] = stored.Sha256;
        return Task.FromResult(response);
    }

    public override Task<GetObjectResponse> GetObjectAsync(
        string bucketName,
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ReadFailure is { } failure)
        {
            throw failure;
        }

        if (!objects.TryGetValue(key, out var stored))
        {
            throw new AmazonS3Exception("The object does not exist.")
            {
                StatusCode = HttpStatusCode.NotFound,
            };
        }

        var response = new GetObjectResponse
        {
            ETag = Tag(stored),
            LastModified = Modified,
            ContentLength = stored.Content.Length,
            ResponseStream = OpenResponse(stored.Content),
        };
        return Task.FromResult(response);
    }

    public override async Task<PutObjectResponse> PutObjectAsync(
        PutObjectRequest request,
        CancellationToken cancellationToken = default)
    {
        PutCount++;
        Assert.Equal("*", request.IfNoneMatch);
        if (objects.ContainsKey(request.Key))
        {
            throw new AmazonS3Exception("The conditional write lost the race.")
            {
                StatusCode = HttpStatusCode.PreconditionFailed,
            };
        }

        using var content = new MemoryStream();
        await request.InputStream.CopyToAsync(content, cancellationToken);
        var bytes = content.ToArray();
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.Equal(sha256, request.Metadata["sha256"]);
        objects.Add(
            request.Key,
            new StoredObject(bytes, sha256));
        return new PutObjectResponse();
    }

    public override Task<DeleteObjectResponse> DeleteObjectAsync(
        string bucketName,
        string key,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        objects.Remove(key);
        return Task.FromResult(new DeleteObjectResponse());
    }

    public DateTime Modified { get; set; } = DateTime.UtcNow.AddDays(-10);
    private static string Tag(StoredObject obj) => "\"" + obj.Sha256 + "\"";

    public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request,
        CancellationToken cancellationToken = default) => Task.FromResult(new ListObjectsV2Response
        {
            IsTruncated = false,
            S3Objects = objects.Where(x => x.Key.StartsWith(request.Prefix, StringComparison.Ordinal))
                .Select(x => new S3Object
                {
                    Key = x.Key,
                    LastModified = Modified,
                    Size = x.Value.Content.Length,
                    ETag = Tag(x.Value)
                }).ToList()
        });

    public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
    {
        Assert.Equal(Tag(objects[request.Key]), request.EtagToMatch);
        return GetObjectAsync(request.BucketName, request.Key, cancellationToken);
    }

    public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request,
        CancellationToken cancellationToken = default)
    {
        Assert.Equal(Tag(objects[request.Key]), request.IfMatch);
        objects.Remove(request.Key);
        return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
    }

    private sealed record StoredObject(byte[] Content, string Sha256);
}
