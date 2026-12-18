using System.Text.Json.Serialization;

namespace Vacuum.Core;

/// <summary>
/// A node in the scraping tree. A node does its own step, then runs its children
/// against whatever page that step left the browser on.
/// The "type" discriminator maps JSON to the concrete action; register new actions here.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Browse), "browse")]
[JsonDerivedType(typeof(Click), "click")]
[JsonDerivedType(typeof(Scroll), "scroll")]
[JsonDerivedType(typeof(IterateLinks), "iterate_links")]
[JsonDerivedType(typeof(Paginate), "paginate")]
[JsonDerivedType(typeof(ExtractDocument), "extract_document")]
public abstract class ScrapeAction
{
    [JsonPropertyOrder(100)]
    public List<ScrapeAction> Children { get; init; } = [];

    public abstract void Run(ScrapeContext ctx);

    protected void RunChildren(ScrapeContext ctx)
    {
        foreach (var child in Children)
        {
            ctx.Cancellation.ThrowIfCancellationRequested();
            child.Run(ctx);
        }
    }
}

/// <summary>Raised when a step cannot do what the project says; the nearest item boundary records it and moves on.</summary>
public sealed class ScrapeException(string message) : Exception(message);

public sealed class Browse : ScrapeAction
{
    public required string Url { get; init; }

    public override void Run(ScrapeContext ctx)
    {
        ctx.Browser.Navigate(Url);
        RunChildren(ctx);
    }
}

public sealed class Click : ScrapeAction
{
    [JsonPropertyName("xpath")]
    public required string XPath { get; init; }

    public override void Run(ScrapeContext ctx)
    {
        if (!ctx.Browser.Click(XPath))
            throw new ScrapeException($"click target not found: {XPath}");
        RunChildren(ctx);
    }
}

public sealed class Scroll : ScrapeAction
{
    public int Times { get; init; } = 1;

    public override void Run(ScrapeContext ctx)
    {
        ctx.Browser.Scroll(Times);
        RunChildren(ctx);
    }
}

/// <summary>
/// Collects every link URL on the current page first, then visits each one in its own tab.
/// The list page is never navigated away from, so there is no "go back N times" to get wrong,
/// and one broken item does not stop the rest.
/// </summary>
public sealed class IterateLinks : ScrapeAction
{
    [JsonPropertyName("xpath")]
    public required string XPath { get; init; }

    /// <summary>Maximum links per page; -1 for all.</summary>
    public int Limit { get; init; } = -1;

    public override void Run(ScrapeContext ctx)
    {
        var links = ctx.Browser.GetLinks(XPath).Distinct();
        if (Limit >= 0) links = links.Take(Limit);

        foreach (var url in links.ToList())
        {
            ctx.Cancellation.ThrowIfCancellationRequested();
            try
            {
                ctx.Browser.OpenTab(url);
                RunChildren(ctx);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ctx.RecordFailure(url, ex);
            }
            finally
            {
                ctx.Browser.CloseTab();
            }
        }
    }
}

/// <summary>
/// Runs its children on every page, clicking <see cref="NextXPath"/> between pages.
/// Stops when the next button is gone, the page cap is hit, or the page did not actually change
/// (judged by <see cref="MarkerXPath"/>, e.g. the first row's id, not the whole page source,
/// which ads and clocks keep changing).
/// </summary>
public sealed class Paginate : ScrapeAction
{
    [JsonPropertyName("next_xpath")]
    public required string NextXPath { get; init; }
    [JsonPropertyName("marker_xpath")]
    public required string MarkerXPath { get; init; }

    /// <summary>Maximum pages; -1 for no cap.</summary>
    public int MaxPages { get; init; } = -1;
    public int ChangeTimeoutSeconds { get; init; } = 10;

    public override void Run(ScrapeContext ctx)
    {
        for (var page = 1; ; page++)
        {
            RunChildren(ctx);
            if (MaxPages > 0 && page >= MaxPages) return;

            var marker = ctx.Browser.GetText(MarkerXPath);
            if (!ctx.Browser.Click(NextXPath)) return; // last page

            var changed = Poll.Until(() => ctx.Browser.GetText(MarkerXPath) != marker,
                TimeSpan.FromSeconds(ChangeTimeoutSeconds), ctx.Cancellation);
            if (!changed)
            {
                ctx.Log($"page {page + 1} looks identical to page {page}; stopping pagination");
                return;
            }
        }
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<FieldKind>))]
public enum FieldKind { Text, File }

public sealed class FieldSpec
{
    public required string Name { get; init; }
    [JsonPropertyName("xpath")]
    public required string XPath { get; init; }
    public FieldKind Kind { get; init; } = FieldKind.Text;

    /// <summary>When true, a missing value fails the document instead of saving it half-empty.</summary>
    public bool Required { get; init; }
}

/// <summary>
/// Turns the current page into one <see cref="Document"/>. The id comes from the field named
/// <see cref="IdField"/>, falling back to the page URL.
/// A failure here is recorded against this one document and the run continues.
/// </summary>
public sealed class ExtractDocument : ScrapeAction
{
    public required List<FieldSpec> Fields { get; init; }
    public string IdField { get; init; } = "doc_id";
    public int DownloadTimeoutSeconds { get; init; } = 60;

    public override void Run(ScrapeContext ctx)
    {
        var url = ctx.Browser.Url;
        var values = new Dictionary<string, string>();
        var files = new List<string>();
        try
        {
            foreach (var field in Fields)
            {
                if (field.Kind == FieldKind.File) DownloadAll(ctx, field, files);
                else ReadText(ctx, field, values);
            }
        }
        catch (ScrapeException ex)
        {
            files.ForEach(File.Delete); // do not leave orphans in the download folder
            ctx.RecordFailure(url, ex);
            return;
        }

        var id = values.GetValueOrDefault(IdField) ?? url;
        ctx.Emit(new Document(id, url, values, files, DateTimeOffset.Now));
        RunChildren(ctx);
    }

    private static void ReadText(ScrapeContext ctx, FieldSpec field, Dictionary<string, string> values)
    {
        var text = ctx.Browser.GetText(field.XPath)?.Trim();
        if (!string.IsNullOrEmpty(text)) values[field.Name] = text;
        else if (field.Required) throw new ScrapeException($"required field '{field.Name}' is missing");
    }

    private void DownloadAll(ScrapeContext ctx, FieldSpec field, List<string> files)
    {
        var count = ctx.Browser.Count(field.XPath);
        if (count == 0 && field.Required) throw new ScrapeException($"required file '{field.Name}' is missing");

        var timeout = TimeSpan.FromSeconds(DownloadTimeoutSeconds);
        for (var i = 1; i <= count; i++)
        {
            var path = ctx.Browser.Download($"({field.XPath})[{i}]", timeout)
                ?? throw new ScrapeException($"download of '{field.Name}' #{i} timed out");
            files.Add(path);
        }
    }
}

public static class Poll
{
    public static bool Until(Func<bool> condition, TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (condition()) return true;
            if (DateTime.UtcNow >= deadline) return false;
            ct.ThrowIfCancellationRequested();
            Thread.Sleep(200);
        }
    }
}
