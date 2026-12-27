using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace StructaDoc.Adapters.Storage;

internal sealed record InventoryFile(string Path, string ETag, long Size, DateTime Modified)
{
    public bool Matches(string? tag, long? size, DateTime? modified) =>
        ETag == tag && Size == size && Modified == modified?.ToUniversalTime();
}

// Inventory must finish before the first mutation. Only current, immutable keys are considered.
internal sealed class VersionedBucket(IAmazonS3 client, string bucket, string root)
{
    private const long Maximum = 32 * 1024 * 1024;
    private string Key(string path) => root + path;

    public async Task<List<InventoryFile>> ListAsync(string[] directories, CancellationToken ct)
    {
        var items = new List<InventoryFile>();
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            var prefix = Key(directory);
            HashSet<string> cursors = new(StringComparer.Ordinal);
            string? token = null;
            do
            {
                var page = await client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = bucket,
                    Prefix = prefix,
                    MaxKeys = 500,
                    ContinuationToken = token
                }, ct);
                foreach (var obj in page.S3Objects ?? [])
                {
                    if (items.Count >= 100000 || !obj.Key.StartsWith(prefix, StringComparison.Ordinal)
                        || !keys.Add(obj.Key) || obj.LastModified is not { } modified || obj.Size is not { } size
                        || string.IsNullOrEmpty(obj.ETag)) throw new InvalidDataException("Invalid inventory.");
                    items.Add(new(obj.Key[root.Length..], obj.ETag, size, modified.ToUniversalTime()));
                }
                if (page.IsTruncated == false) break;
                token = page.NextContinuationToken;
                if (string.IsNullOrEmpty(token) || !cursors.Add(token)) throw new InvalidDataException("Invalid cursor.");
            } while (true);
        }
        return items;
    }

    private static void Validate(InventoryFile item)
    {
        if (item.Path.Length > 900 || item.Path.Split('/').Any(x => x is "" or "." or "..")
            || item.Path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_' or '.'))
            || item.Size is <= 0 or > Maximum || item.ETag.Length < 3
            || item.ETag[0] != '"' || item.ETag[^1] != '"'
            || item.ETag[1..^1].Any(c => !char.IsAsciiHexDigit(c) && c != '-'))
            throw new InvalidDataException("Unsupported object version.");
    }

    public async Task<(byte[] Bytes, string Media)> ReadAsync(InventoryFile item, CancellationToken ct)
    {
        Validate(item);
        using var read = await client.GetObjectAsync(new GetObjectRequest
        {
            BucketName = bucket,
            Key = Key(item.Path),
            EtagToMatch = item.ETag
        }, ct);
        if (!item.Matches(read.ETag, read.ContentLength, read.LastModified)) throw new IOException("Version changed.");
        var bytes = new byte[checked((int)item.Size)];
        await read.ResponseStream.ReadExactlyAsync(bytes, ct);
        return (bytes, read.Headers.ContentType ?? "application/octet-stream");
    }

    public async Task DeleteAsync(InventoryFile item, CancellationToken ct)
    {
        Validate(item);
        var head = await client.GetObjectMetadataAsync(bucket, Key(item.Path), ct);
        if (!item.Matches(head.ETag, head.ContentLength, head.LastModified)) throw new IOException("Version changed.");
        var result = await client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = bucket,
            Key = Key(item.Path),
            IfMatch = item.ETag
        }, ct);
        if (result.HttpStatusCode != HttpStatusCode.NoContent) throw new IOException("Unconfirmed delete.");
        try
        {
            await client.GetObjectMetadataAsync(bucket, Key(item.Path), ct);
            throw new IOException("Delete not visible.");
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound
            && e.ErrorCode is null or "" or "NotFound" or "NoSuchKey")
        { }
    }
}
