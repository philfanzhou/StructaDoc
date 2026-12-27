using StructaDoc.Application.ParseRuns;
using StructaDoc.Host.ParseRuns;

namespace StructaDoc.Host.Tests;

public sealed class ReadingViewTests
{
    private static readonly Guid Image = Guid.NewGuid();
    private static readonly AssetRecord Asset = new(Image, "plot.jpg", "image/jpeg", 12, "", null, null);
    private static readonly BoundingBoxRecord Chart = new(.074, .341, .92, .711);
    private static readonly BoundingBoxRecord Inside = new(.112, .336, .376, .363);
    private static readonly BoundingBoxRecord Outside = new(.07, .263, .367, .291);
    private const string Title = "Depth in centimetres";
    private const string Figure = "![](images/plot.jpg)  \nFigure 1. Observation";

    private static BlockRecord Block(int sequence, string type, string content, BoundingBoxRecord? box = null) =>
        new(Guid.NewGuid(), sequence, 1, type, type == "image" ? "chart" : null, content, "plain",
            box, null, type == "image" ? Image : null);

    [Theory]
    [InlineData(null, true, "header")] // A
    [InlineData(null, true, "footer")] // B1
    [InlineData(Title, false, "footer")] // B2
    [InlineData(null, false, "footnote")] // B3
    [InlineData("River monitoring results", true, "footer")] // B4
    [InlineData(Title, true, "footer")] // B5
    [InlineData(null, true, "footnote")] // B6
    [InlineData(null, true, "text")] // C
    public async Task Preserve_authored_titles_and_one_identifier(string? external, bool embedded, string position)
    {
        const string id = "Sample ID RL-001";
        var blocks = new List<BlockRecord>();
        var source = "";
        if (external != null)
        {
            blocks.Add(Block(0, "text", external, Outside));
            source += external + "\n\n";
        }
        if (embedded)
        {
            blocks.Add(Block(1, "text", Title, Inside));
            source += Title + "\n\n";
        }
        blocks.Add(Block(2, "image", "", Chart) with
        {
            Caption = "Figure 1. Observation",
            Footnote = position == "footnote" ? id : null
        });
        source += Figure;
        if (position != "footnote") blocks.Add(Block(3, position, id));
        if (position is "text" or "footnote") source += "\n\n" + id;
        blocks.Add(Block(4, "header", "Annual Report"));
        var view = await ReadingView.ProjectAsync(source, blocks, [new(1, null, null, null, "211")], [Asset],
            (_, _, _, _) => Task.FromResult(true));
        Assert.Equal(external == null ? 0 : 1, view.Markdown.Split("\n\n").Count(x => x == external));
        Assert.Equal(embedded, view.Markdown.Contains($"![{Title}]"));
        Assert.Equal(2, view.Markdown.Split(id).Length);
        Assert.Contains("Figure 1. Observation", view.Markdown);
        Assert.Contains("Page 1 (211)", view.Markdown);
        Assert.DoesNotContain("Annual Report", view.Markdown);
    }

    [Theory]
    [InlineData("clipped")]
    [InlineData("code")]
    [InlineData("ambiguous")]
    [InlineData("multiple")]
    [InlineData("no-proof")]
    [InlineData("missing")]
    public async Task Uncertain_title_stays_visible(string kind)
    {
        var source = Title + "\n\n" + Figure;
        if (kind == "code") source = "\x60\x60\x60\n" + source + "\n\x60\x60\x60";
        if (kind == "ambiguous") source += "\n\n" + Figure;
        var blocks = new List<BlockRecord>
        {
            Block(0, "text", Title, kind == "clipped" ? Inside with { Y0 = .32 } : Inside),
            Block(1, "image", "", Chart)
        };
        if (kind == "multiple") blocks.Add(Block(2, "image", "", Chart) with { AssetId = Guid.NewGuid() });
        var result = await ReadingView.ProjectAsync(source, blocks, [], kind == "missing" ? [] : [Asset],
            (_, _, _, _) => Task.FromResult(kind != "no-proof"));
        Assert.Equal(source, result.Markdown);
    }

    [Fact]
    public async Task Identifiers_are_page_scoped_and_preserve_leading_zeros()
    {
        var result = await ReadingView.ProjectAsync("试卷编号：0010",
            [Block(0, "text", "试卷编号：0010"), Block(1, "footer", "试卷编号：001"),
             Block(2, "header", "试卷编号：001") with { PageNumber = 2 }],
            [], [], (_, _, _, _) => Task.FromResult(false));
        Assert.Equal(3, result.Markdown.Split("\x60试卷编号：001\x60").Length);
    }
}
