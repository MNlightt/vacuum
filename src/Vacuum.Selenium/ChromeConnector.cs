using Vacuum.Core;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;

namespace Vacuum.Selenium;

/// <summary>
/// Chrome via Selenium. Each instance owns its download folder, so concurrent runs never
/// mistake each other's files for their own.
/// </summary>
public sealed class ChromeConnector : IBrowserConnector, IDisposable
{
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ElementTimeout = TimeSpan.FromSeconds(10);

    private readonly ChromeDriver _driver;
    private readonly Stack<string> _tabs = new();

    public string DownloadDir { get; }

    public ChromeConnector(string downloadDir, bool headless = true)
    {
        DownloadDir = Path.GetFullPath(downloadDir);
        Directory.CreateDirectory(DownloadDir);

        var options = new ChromeOptions();
        if (headless) options.AddArgument("--headless=new");
        options.AddArguments("--no-sandbox", "--disable-gpu", "--window-size=1920,1080");
        options.AddUserProfilePreference("download.default_directory", DownloadDir);
        options.AddUserProfilePreference("download.prompt_for_download", false);
        options.AddUserProfilePreference("plugins.always_open_pdf_externally", true); // download PDFs, do not render them
        _driver = new ChromeDriver(options);
    }

    public string Url => _driver.Url;

    public void Navigate(string url)
    {
        _driver.Navigate().GoToUrl(url);
        WaitForPage();
    }

    public bool Click(string xpath)
    {
        // Wait for the element itself rather than sleeping: pages that render late still work,
        // and a target that never appears is reported instead of skipped.
        var element = WaitForElement(xpath);
        if (element is null) return false;
        _driver.ExecuteScript("arguments[0].click();", element); // JS click is not blocked by overlays
        WaitForPage();
        return true;
    }

    public bool Exists(string xpath) => Count(xpath) > 0;

    public int Count(string xpath) => _driver.FindElements(By.XPath(xpath)).Count;

    // ponytail: no wait here; fields are read after Navigate/Click already waited for the page.
    // Add a per-field wait if a target site renders fields long after load.
    public string? GetText(string xpath) =>
        _driver.FindElements(By.XPath(xpath)).FirstOrDefault()?.Text;

    public IReadOnlyList<string> GetLinks(string xpath) =>
        _driver.FindElements(By.XPath(xpath))
            .Select(e => e.GetDomProperty("href")) // the DOM property is already absolute
            .Where(href => !string.IsNullOrEmpty(href) && !href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            .ToList()!;

    public string? Download(string xpath, TimeSpan timeout)
    {
        var before = Directory.GetFiles(DownloadDir).ToHashSet();
        if (!Click(xpath)) return null;

        string? result = null;
        Poll.Until(() =>
        {
            var current = Directory.GetFiles(DownloadDir);
            if (current.Any(IsPartial)) return false; // still downloading
            result = current.FirstOrDefault(f => !before.Contains(f));
            return result is not null;
        }, timeout);
        return result;
    }

    public void Scroll(int times)
    {
        for (var i = 0; i < times; i++)
        {
            _driver.ExecuteScript("window.scrollTo(0, document.body.scrollHeight);");
            Thread.Sleep(TimeSpan.FromSeconds(1.5)); // infinite-scroll pages need time to fetch the next batch
        }
    }

    public void OpenTab(string url)
    {
        _tabs.Push(_driver.CurrentWindowHandle);
        _driver.SwitchTo().NewWindow(WindowType.Tab);
        Navigate(url);
    }

    public void CloseTab()
    {
        _driver.Close();
        _driver.SwitchTo().Window(_tabs.Pop());
    }

    public void Dispose() => _driver.Quit();

    private IWebElement? WaitForElement(string xpath)
    {
        var found = Poll.Until(() => Exists(xpath), ElementTimeout);
        return found ? _driver.FindElements(By.XPath(xpath)).FirstOrDefault() : null;
    }

    private void WaitForPage()
    {
        // Pages without jQuery count as idle; the old check waited for jQuery that never came.
        new WebDriverWait(_driver, PageTimeout).Until(d => (bool)((IJavaScriptExecutor)d).ExecuteScript(
            "return document.readyState === 'complete' && (!window.jQuery || window.jQuery.active === 0);")!);
    }

    private static bool IsPartial(string path) =>
        path.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
}
