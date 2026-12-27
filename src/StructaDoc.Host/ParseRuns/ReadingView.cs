using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using StructaDoc.Application.ParseRuns;

namespace StructaDoc.Host.ParseRuns;

/// <summary>Version 1. All offsets refer to the original Markdown and canonical sequences.</summary>
public static partial class ReadingView
{
    public sealed record Decision(int Page, int Sequence, string Action, string Reason);
    public sealed record View(string Markdown, IReadOnlyList<Decision> Decisions);

    [GeneratedRegex(@"\A(?:(?:sample|document|exam) (?:id|no\.?)|文档编号|试卷编号|样本编号|准考证号)(?:[ \t]*[:：#][ \t]*|[ \t]+)[\p{L}\p{N}][\p{L}\p{N}./_-]{0,79}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    [GeneratedRegex(@"\A[\p{L}][\p{L}\p{N} ()（）、，:：%-]{1,79}\z")]
    private static partial Regex ShortLine();

    [GeneratedRegex(@"\A[\p{L}\p{N}-]{1,16}\z")]
    private static partial Regex PageLabel();

    public static async Task<View> ProjectAsync(
        string markdown, IReadOnlyList<BlockRecord> blocks, IReadOnlyList<PageRecord> pages,
        IReadOnlyList<AssetRecord> assets,
        Func<int, Guid, BoundingBoxRecord, BoundingBoxRecord, Task<bool>> verify)
    {
        var decisions = new List<Decision>();
        var notes = new List<string>();
        var labels = pages.ToDictionary(p => p.Number, p => p.Label);
        var edits = new List<(int Start, int End, string Text)>();
        var names = ExportAssetLinkRewriter.BuildAssetsByFileName(assets);
        var unique = blocks.Where(b => b.AssetId.HasValue).GroupBy(b => b.AssetId!.Value)
            .Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
        var anchors = FindAnchors(markdown, names);

        foreach (var group in blocks.Where(b => b.PageNumber > 0).GroupBy(b => b.PageNumber!.Value))
        {
            int page = group.Key;
            var body = group.Where(b => b.Type is not ("footer" or "header" or "page-number")).ToArray();
            var fields = new List<string>();
            foreach (var margin in group.Where(b => b.Type is "footer" or "header"))
            {
                if (margin.Content?.Trim() is not { Length: > 0 } value) continue;
                if (!Identifier().IsMatch(value))
                {
                    decisions.Add(new(page, margin.Sequence, "review", "unclassified-margin"));
                    continue;
                }
                if (fields.Contains(value) || body.Any(b => Contains(b.Content, value) ||
                    Contains(b.Caption, value) || Contains(b.Footnote, value))) continue;
                fields.Add(value);
                decisions.Add(new(page, margin.Sequence, "append", "margin-identifier"));
            }

            var label = labels.GetValueOrDefault(page);
            var suffix = label != null && PageLabel().IsMatch(label) ? $" ({label})" : "";
            if (fields.Count > 0 || suffix.Length > 0)
                notes.Add($"> **Page {page}{suffix}**" + string.Concat(fields.Select(v => $" · \x60{v}\x60")));

            if (body.Count(b => b.Type == "image") != 1) continue;
            for (int i = 1; i < body.Length; i++)
            {
                if (body[i] is not { Type: "image", Subtype: "chart", AssetId: Guid id, BoundingBox: { } chart } ||
                    body[i - 1] is not { Type: "text", Subtype: null, Content: { } title, BoundingBox: { } text } block ||
                    !ShortLine().IsMatch(title) || !Candidate(text, chart)) continue;
                if (!unique.Contains(id) || !anchors.TryGetValue(id, out var anchor) ||
                    anchor.Title != title || anchor.Copies != body.Take(i).Reverse()
                        .TakeWhile(b => b.Type == "text" && b.Content == title).Count())
                {
                    decisions.Add(new(page, block.Sequence, "review", "ambiguous-link"));
                    continue;
                }
                if (!await verify(page, id, text, chart))
                {
                    decisions.Add(new(page, block.Sequence, "review", "unverified-pixels"));
                    continue;
                }

                // Replace just the title paragraph and the empty alt, never another occurrence.
                edits.Add((anchor.Start, anchor.Alt, $"![{title}"));
                decisions.Add(new(page, block.Sequence, "image-alt", "verified-chart-title"));
            }
        }
        var output = new StringBuilder(markdown);
        foreach (var (start, end, replacement) in edits.OrderByDescending(e => e.Start))
            output.Remove(start, end - start).Insert(start, replacement);
        foreach (var note in notes) output.Append("\n\n").Append(note);
        return new(output.ToString(), decisions);
    }

    private static bool Contains(string? source, string field) =>
        source != null && Regex.IsMatch(source, @"(?<![\p{L}\p{N}_-])" + Regex.Escape(field) +
            @"(?![\p{L}\p{N}_-])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private sealed record Anchor(int Start, int Alt, string Title, int Copies);

    private static Dictionary<Guid, Anchor> FindAnchors(string markdown, IReadOnlyDictionary<string, AssetRecord> names)
    {
        var result = new Dictionary<Guid, Anchor>();
        var document = Markdown.Parse(markdown, new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build());
        var seen = new HashSet<Guid>();
        var indexes = document.Select((block, index) => (block, index)).ToDictionary(x => x.block, x => x.index);
        foreach (var link in document.Descendants<LinkInline>())
        {
            if (!link.IsImage || link.Url is not { } url ||
                !names.TryGetValue(Path.GetFileName(url), out var asset)) continue;
            if (!seen.Add(asset.Id))
            {
                result.Remove(asset.Id);
                continue;
            }
            if (url != "images/" + Path.GetFileName(asset.Name) ||
                link.Parent?.ParentBlock is not ParagraphBlock paragraph || paragraph.Parent != document ||
                paragraph.Inline?.FirstChild != link || link.Span.Start != paragraph.Span.Start ||
                !markdown.AsSpan(link.Span.Start).StartsWith("![](")) continue;
            int index = indexes[paragraph];
            if (index < 1 || document[index - 1] is not ParagraphBlock previous) continue;
            string title = markdown[previous.Span.Start..(previous.Span.End + 1)];
            if (!ShortLine().IsMatch(title) ||
                !markdown.AsSpan(previous.Span.End + 1, link.Span.Start - previous.Span.End - 1).Trim().IsEmpty) continue;
            int copies = 1;
            for (int j = index - 2; j >= 0 && document[j] is ParagraphBlock p &&
                markdown.AsSpan(p.Span.Start, p.Span.Length).SequenceEqual(title); j--) copies++;
            result.Add(asset.Id, new(previous.Span.Start, link.Span.Start + 2, title, copies));
        }
        return result;
    }

    public static bool Candidate(BoundingBoxRecord t, BoundingBoxRecord c)
    {
        static bool Valid(BoundingBoxRecord b) =>
            b.X0 >= 0 && b.Y0 >= 0 && b.X1 <= 1 && b.Y1 <= 1 && b.X1 > b.X0 && b.Y1 > b.Y0;
        if (!Valid(t) || !Valid(c) || t.X0 <= c.X0 || t.X1 >= c.X1) return false;
        var height = t.Y1 - t.Y0;
        var center = (t.Y1 + t.Y0) / 2;
        return center >= c.Y0 && center <= c.Y0 + (c.Y1 - c.Y0) * .16 &&
            height <= (c.Y1 - c.Y0) * .14 && (t.Y1 - Math.Max(c.Y0, t.Y0)) / height >= .75;
    }
}
