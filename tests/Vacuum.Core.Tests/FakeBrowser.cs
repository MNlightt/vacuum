using Vacuum.Core;
using HtmlAgilityPack;

namespace Vacuum.Core.Tests;

/// <summary>
/// An in-memory "web site" behind <see cref="IBrowserConnector"/>: pages and files are dictionaries
/// keyed by absolute URL, XPath runs on HtmlAgilityPack. Lets the whole action tree run without Chrome.
/// </summary>
public sealed class FakeBrowser(string downloadDir) : IBrowserConnector
{
    public Dictionary<string, string> Pages { get; } = new();
    public Dictionary<string, string> Files { get; } = new();

    private readonly Stack<string> _tabs = new();
    private HtmlDocument _page = new();

    public string Url { get; private set; } = "about:blank";

    public void Navigate(string url)
    {
        if (!Pages.TryGetValue(url, out var html)) throw new InvalidOperationException($"404 {url}");
        Url = url;
        _page = new HtmlDocument();
        _page.LoadHtml(html);
    }

    public bool Click(string xpath)
    {
        var node = Node(xpath);
        if (node is null) return false;
        var href = node.GetAttributeValue("href", null);
        if (href is not null) Navigate(Resolve(href));
        return true;
    }

    public bool Exists(string xpath) => Node(xpath) is not null;
    public int Count(string xpath) => _page.DocumentNode.SelectNodes(xpath)?.Count ?? 0;
    public string? GetText(string xpath) => Node(xpath) is { } n ? HtmlEntity.DeEntitize(n.InnerText) : null;

    public IReadOnlyList<string> GetLinks(string xpath) =>
        _page.DocumentNode.SelectNodes(xpath)?
            .Select(n => n.GetAttributeValue("href", null))
            .Where(h => h is not null)
            .Select(h => Resolve(h!))
            .ToList() ?? [];

    public string? Download(string xpath, TimeSpan timeout)
    {
        var href = Node(xpath)?.GetAttributeValue("href", null);
        if (href is null || !Files.TryGetValue(Resolve(href), out var content)) return null; // behaves like a timeout
        Directory.CreateDirectory(downloadDir);
        var path = Path.Combine(downloadDir, Path.GetFileName(new Uri(Resolve(href)).LocalPath));
        File.WriteAllText(path, content);
        return path;
    }

    public void Scroll(int times) { }

    public void OpenTab(string url)
    {
        _tabs.Push(Url);
        Navigate(url);
    }

    public void CloseTab() => Navigate(_tabs.Pop());

    private HtmlNode? Node(string xpath) => _page.DocumentNode.SelectSingleNode(xpath);
    private string Resolve(string href) => new Uri(new Uri(Url), href).AbsoluteUri;
}
