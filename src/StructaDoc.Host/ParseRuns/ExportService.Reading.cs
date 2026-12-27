using StructaDoc.Adapters.Persistence.ParseRuns;
using StructaDoc.Application.Authentication;
using StructaDoc.Application.ParseRuns;

namespace StructaDoc.Host.ParseRuns;

public sealed partial class ExportService
{
    private async Task<string?> ReadViewAsync(
        Guid run, ResourceAccessContext access, bool clean, CancellationToken token)
    {
        var source = await ReadMarkdownAsync(run, access, token);
        if (!clean || source == null || source.Length > 4000000) return source;
        var blocks = await results.ListBlocksAsync(run, access, 10000, cancellationToken: token);
        if (blocks is not { NextSequence: null, Items.Count: > 0 }) return source;
        var pages = await results.ListPagesAsync(run, access, token);
        var assets = await results.ListAssetsAsync(run, access, token);
        if (pages == null || assets == null) return source;
        var eligible = SelectInlineableAssets(OrderAssets(assets)).Select(a => a.Id).ToHashSet();
        byte[]? pdf = null;
        int attempts = 0;
        async Task<bool> Verify(int page, Guid asset, BoundingBoxRecord text, BoundingBoxRecord chart)
        {
            if (!eligible.Contains(asset) || attempts++ >= 12) return false;
            try
            {
                pdf ??= await ReadBoundedAsync(await CreatePdfAsync(run, access, token), 32 * 1024 * 1024, token);
                if (pdf.Length == 0) return false;
                var image = await ReadBoundedAsync(await results.OpenAssetAsync(run, asset, access, token),
                    8 * 1024 * 1024, token);
                return image.Length > 0 && await ChartProof.ConfirmAsync(pdf, page, image, text, chart, token);
            }
            catch (Exception ex) when (ex is ResultContentUnavailableException or IOException)
            {
                return false;
            }
        }

        var view = await ReadingView.ProjectAsync(source, blocks.Items, pages, assets, Verify);
        foreach (var decision in view.Decisions)
            logger?.LogDebug("Reading v1 {RunId} page {Page} block {Sequence}: {Action} ({Reason})",
                run, decision.Page, decision.Sequence, decision.Action, decision.Reason);
        return view.Markdown;
    }

    private static async Task<byte[]> ReadBoundedAsync(ResultContent? item, int limit, CancellationToken token)
    {
        if (item == null) return [];
        await using var input = item.Content;
        if (item.SizeBytes < 1 || item.SizeBytes > limit) return [];
        byte[] buffer = new byte[(int)item.SizeBytes];
        await input.ReadExactlyAsync(buffer, token);
        return buffer;
    }
}
