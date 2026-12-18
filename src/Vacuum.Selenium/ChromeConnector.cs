using Vacuum.Core;
using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Remote;
using OpenQA.Selenium.Support.UI;

namespace Vacuum.Selenium;

/// <summary>
/// Chrome via Selenium, either launched locally or as a session on a remote Selenium Grid
/// (e.g. the selenium/standalone-chrome container). Each instance owns its local download folder,
/// so concurrent runs never mistake each other's files for their own.
/// </summary>
public sealed class ChromeConnector : IBrowserConnector, IDisposable
{
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ElementTimeout = TimeSpan.FromSeconds(10);

    private readonly WebDriver _driver;
    private readonly IHasDownloads? _grid; // set for remote sessions: files live on the grid node
    private readonly Stack<string> _tabs = new();

    public string DownloadDir { get; }

    /// <param name="remote">Selenium Grid URL such as http://localhost:4444; null launches Chrome locally.
    /// The grid must allow managed downloads (SE_NODE_ENABLE_MANAGED_DOWNLOADS=true) for file fields.</param>
    public ChromeConnector(string downloadDir, bool headless = true, Uri? remote = null)
    {
        DownloadDir = Path.GetFullPath(downloadDir);
        Directory.CreateDirectory(DownloadDir);

        var options = new ChromeOptions();
        if (headless) options.AddArgument("--headless=new");
        options.AddArguments("--no-sandbox", "--disable-gpu", "--window-size=1920,1080");
        options.AddUserProfilePreference("download.prompt_for_download", false);
        options.AddUserProfilePreference("plugins.always_open_pdf_externally", true); // download PDFs, do not render them

        if (remote is null)
        {
            options.AddUserProfilePreference("download.default_directory", DownloadDir);
            _driver = new ChromeDriver(options);
        }
        else
        {
            // The browser saves files on the grid node; the grid hands them back over its API.
            options.EnableDownloads = true;
            var driver = new RemoteWebDriver(remote, options);
            _driver = driver;
            _grid = driver;
        }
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

    public string? Download(string xpath, TimeSpan timeout) =>
        _grid is null ? DownloadLocal(xpath, timeout) : DownloadRemote(_grid, xpath, timeout);

    private string? DownloadLocal(string xpath, TimeSpan timeout)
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

    private string? DownloadRemote(IHasDownloads grid, string xpath, TimeSpan timeout)
    {
        grid.DeleteDownloadableFiles(); // the session's folder on the node now holds only this download
        if (!Click(xpath)) return null;

        string? name = null;
        Poll.Until(() =>
        {
            var files = grid.GetDownloadableFiles();
            if (files.Any(IsPartial)) return false;
            name = files.FirstOrDefault();
            return name is not null;
        }, timeout);
        if (name is null) return null;

        // A folder per download: two documents' attachments with the same name must not overwrite each other
        // before the sink has moved the first one away.
        var target = Directory.CreateDirectory(Path.Combine(DownloadDir, Guid.NewGuid().ToString("N"))).FullName;
        grid.DownloadFile(name, target);
        grid.DeleteDownloadableFiles();
        return Path.Combine(target, name);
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
