using System.Text.Json;

namespace Vacuum.Core.Tests;

public sealed class ScrapeTests : IDisposable
{
    private const string Site = "https://example.test/";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vacuum-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeBrowser _browser;
    private readonly InMemoryVersionStore _versions = new();
    private readonly List<string> _log = [];

    public ScrapeTests()
    {
        _browser = new FakeBrowser(Path.Combine(_root, "downloads"));
        _browser.Pages[Site + "list-1"] = ListPage(next: "list-2", "doc-1", "doc-2");
        _browser.Pages[Site + "list-2"] = ListPage(next: null, "doc-3");
        foreach (var n in new[] { 1, 2, 3 })
        {
            _browser.Pages[Site + $"doc-{n}"] = DocPage(n, $"Title {n}");
            _browser.Files[Site + $"files/std-{n}.txt"] = $"body {n}";
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Paginated_list_yields_every_document_with_its_attachment()
    {
        var result = await Run();

        Assert.Equal((3, 0, 0, 0), (result.New, result.Changed, result.Unchanged, result.Failed));
        var json = OutputJson().Single(j => j.GetProperty("id").GetString() == "STD-2");
        Assert.Equal("Title 2", json.GetProperty("fields").GetProperty("title").GetString());
        Assert.Equal("std-2.txt", json.GetProperty("files")[0].GetString());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "downloads"))); // all attachments moved out
    }

    [Fact]
    public async Task Rerun_skips_unchanged_documents_even_though_scrape_time_differs()
    {
        await Run();
        var second = await Run();

        Assert.Equal((0, 0, 3), (second.New, second.Changed, second.Unchanged));
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "downloads"))); // skipped downloads are cleaned up
    }

    [Fact]
    public async Task Changed_text_or_attachment_is_detected()
    {
        await Run();
        _browser.Pages[Site + "doc-1"] = DocPage(1, "Title 1 (revised)");
        _browser.Files[Site + "files/std-3.txt"] = "body 3, second edition";

        var second = await Run();

        Assert.Equal((0, 2, 1), (second.New, second.Changed, second.Unchanged));
    }

    [Fact]
    public async Task Missing_required_field_fails_only_that_document()
    {
        _browser.Pages[Site + "doc-2"] = DocPage(2, title: null);

        var result = await Run();

        Assert.Equal((2, 1), (result.New, result.Failed));
        Assert.Contains(_log, l => l.Contains("doc-2") && l.Contains("title"));
    }

    [Fact]
    public async Task Broken_link_fails_only_that_item()
    {
        _browser.Pages.Remove(Site + "doc-1");

        var result = await Run();

        Assert.Equal((2, 1), (result.New, result.Failed));
    }

    [Fact]
    public async Task Pagination_stops_when_next_does_not_change_the_page()
    {
        _browser.Pages[Site + "list-1"] = ListPage(next: "list-1", "doc-1"); // "next" points back to itself

        var result = await Run();

        Assert.Equal(1, result.New);
        Assert.Contains(_log, l => l.Contains("identical"));
    }

    [Fact]
    public void Project_json_round_trips_and_accepts_type_in_any_position()
    {
        var json = """
            { "name": "p", "actions": [
              { "url": "https://example.test/", "type": "browse",
                "children": [ { "xpath": "//a", "type": "click" } ] } ] }
            """;

        var project = Project.FromJson(Project.FromJson(json).ToJson());

        var browse = Assert.IsType<Browse>(Assert.Single(project.Actions));
        Assert.Equal("//a", Assert.IsType<Click>(Assert.Single(browse.Children)).XPath);
    }

    [Fact]
    public void Project_json_missing_a_required_setting_is_rejected()
    {
        Assert.Throws<JsonException>(() => Project.FromJson("""{ "name": "p", "actions": [ { "type": "click" } ] }"""));
    }

    private Task<RunResult> Run() => ProjectRunner.RunAsync(
        DemoProject(), _browser, new JsonFileSink(Path.Combine(_root, "out"), _versions), _log.Add);

    private IEnumerable<JsonElement> OutputJson() =>
        Directory.GetFiles(Path.Combine(_root, "out"), "*.json", SearchOption.AllDirectories)
            .Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement);

    private static Project DemoProject() => new()
    {
        Name = "test",
        Actions =
        [
            new Browse
            {
                Url = Site + "list-1",
                Children =
                [
                    new Paginate
                    {
                        NextXPath = "//a[@class='next']",
                        MarkerXPath = "//tr[1]/td[@class='no']",
                        ChangeTimeoutSeconds = 1,
                        Children =
                        [
                            new IterateLinks
                            {
                                XPath = "//td/a",
                                Children =
                                [
                                    new ExtractDocument
                                    {
                                        Fields =
                                        [
                                            new FieldSpec { Name = "doc_id", XPath = "//span[@id='doc-no']", Required = true },
                                            new FieldSpec { Name = "title", XPath = "//h1", Required = true },
                                            new FieldSpec { Name = "attachment", XPath = "//a[@class='attachment']", Kind = FieldKind.File },
                                        ],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        ],
    };

    private static string ListPage(string? next, params string[] docs) => $"""
        <table>{string.Concat(docs.Select(d => $"<tr><td class='no'>{d}</td><td><a href='{d}'>{d}</a></td></tr>"))}</table>
        {(next is null ? "" : $"<a class='next' href='{next}'>Next</a>")}
        """;

    private static string DocPage(int n, string? title) => $"""
        <span id='doc-no'>STD-{n}</span>
        {(title is null ? "" : $"<h1>{title}</h1>")}
        <a class='attachment' href='files/std-{n}.txt'>Download</a>
        """;
}
