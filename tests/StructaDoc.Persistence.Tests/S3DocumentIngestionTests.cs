using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using StructaDoc.Adapters.Documents;
using StructaDoc.Adapters.Persistence;
using StructaDoc.Adapters.Storage;
using StructaDoc.Application.Documents;

namespace StructaDoc.Persistence.Tests;

public sealed class S3DocumentIngestionTests
{
    [Theory]
    [InlineData("pdf")]
    [InlineData("docx")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("changed")]
    public async Task Forward_only_reads_must_match_the_upload_before_metadata_is_committed(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        using var client = new InMemoryS3Client
        {
            OpenResponse = bytes => new ForwardOnlyStream(scenario switch
            {
                "short" => bytes[..^1],
                "long" => [.. bytes, 0],
                "changed" => [.. bytes[..^1], 0],
                _ => bytes,
            }),
        };
        var options = new DbContextOptionsBuilder<StructaDocDbContext>().UseSqlite("Data Source=:memory:").Options;
        await using var db = new StructaDocDbContext(options);
        await db.Database.OpenConnectionAsync(token);
        await db.Database.EnsureCreatedAsync(token);
        var service = new EfCoreDocumentIngestionService(
            db,
            new S3FileStorage(client, new FileStorageOptions { Bucket = "test" }),
            new SignatureDocumentTypeDetector(),
            new DocumentUploadLimits(1024),
            TimeProvider.System,
            NullLogger<EfCoreDocumentIngestionService>.Instance);
        await using var upload = new MemoryStream();
        if (scenario == "docx")
        {
            using var zip = new ZipArchive(upload, ZipArchiveMode.Create, leaveOpen: true);
            zip.CreateEntry("[Content_Types].xml");
            zip.CreateEntry("word/document.xml");
        }
        else
        {
            upload.Write("%PDF-1.7\n%%EOF"u8);
        }

        upload.Position = 0;
        var request = new DocumentIngestionRequest($"upload.{scenario}", upload);
        if (scenario is "pdf" or "docx")
        {
            var result = await service.IngestAsync(request, token);
            Assert.Equal("." + scenario, result.Extension);
            Assert.Equal(result.Id, (await db.Documents.SingleAsync(token)).Id);
            Assert.Equal(1, client.ObjectCount);
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => service.IngestAsync(request, token));
            Assert.False(await db.Documents.AnyAsync(token));
            Assert.Equal(0, client.ObjectCount);
        }
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override bool CanSeek => false;
    }
}
