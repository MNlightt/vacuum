namespace Vacuum.Core;

/// <summary>
/// The only surface actions use to talk to a browser. All selectors are XPath.
/// Implementations: Selenium (real runs), an HtmlAgilityPack fake (tests).
/// </summary>
public interface IBrowserConnector
{
    string Url { get; }

    /// <summary>Loads <paramref name="url"/> in the current tab and waits until the page is ready.</summary>
    void Navigate(string url);

    /// <summary>Clicks the first match. Returns false when no element matched; never fails silently.</summary>
    bool Click(string xpath);

    bool Exists(string xpath);

    /// <summary>Text of the first match, or null when nothing matched.</summary>
    string? GetText(string xpath);

    /// <summary>Absolute URLs of every matching link (href resolved against the page).</summary>
    IReadOnlyList<string> GetLinks(string xpath);

    int Count(string xpath);

    /// <summary>Clicks the element and waits for the resulting download. Returns the file path, or null on timeout.</summary>
    string? Download(string xpath, TimeSpan timeout);

    void Scroll(int times);

    /// <summary>
    /// Opens <paramref name="url"/> in a new tab and makes it current; the previous tab keeps its state.
    /// The tab must stay open even if loading the page throws, so the caller's <see cref="CloseTab"/> stays paired.
    /// </summary>
    void OpenTab(string url);

    /// <summary>Closes the current tab and returns to the tab that opened it.</summary>
    void CloseTab();
}
