using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;

namespace Vacuum.Core;

/// <summary>A scraping project: a named tree of actions, stored as JSON.</summary>
public sealed class Project
{
    public required string Name { get; init; }
    public required List<ScrapeAction> Actions { get; init; }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowOutOfOrderMetadataProperties = true, // "type" need not be the first key in hand-written JSON
        WriteIndented = true,
    };

    public static Project FromJson(string json) =>
        JsonSerializer.Deserialize<Project>(json, JsonOptions) ?? throw new JsonException("empty project");

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>What actions see while running: the browser, a way to emit documents, and failure bookkeeping.</summary>
public sealed class ScrapeContext(
    IBrowserConnector browser, Action<Document> emit, Action<string> log, CancellationToken cancellation)
{
    public IBrowserConnector Browser { get; } = browser;
    public CancellationToken Cancellation { get; } = cancellation;
    public int Failed { get; private set; }

    public void Emit(Document doc) => emit(doc);
    public void Log(string message) => log(message);

    public void RecordFailure(string item, Exception ex)
    {
        Failed++;
        log($"FAILED {item}: {ex.Message}");
    }
}

public sealed record RunResult(int New, int Changed, int Unchanged, int Failed, bool Canceled, TimeSpan Elapsed)
{
    public override string ToString() =>
        $"new {New}, changed {Changed}, unchanged {Unchanged}, failed {Failed}{(Canceled ? ", canceled" : "")} in {Elapsed:hh\\:mm\\:ss}";
}

public static class ProjectRunner
{
    /// <summary>
    /// Runs the action tree on a worker thread and writes documents on another, connected by a channel,
    /// so slow disk or DB writes never stall the browser. Documents already scraped are always written,
    /// even when the run is canceled or crashes; a crash is rethrown after that.
    /// </summary>
    public static async Task<RunResult> RunAsync(
        Project project, IBrowserConnector browser, IDocumentSink sink,
        Action<string>? log = null, CancellationToken ct = default)
    {
        log ??= _ => { };
        var stopwatch = Stopwatch.StartNew();
        // ponytail: unbounded; a page yields documents far slower than a disk writes them. Bound it if a sink gets slow.
        var channel = Channel.CreateUnbounded<Document>(new() { SingleReader = true, SingleWriter = true });
        var ctx = new ScrapeContext(browser, doc => channel.Writer.TryWrite(doc), log, ct);

        int created = 0, changed = 0, unchanged = 0, writeFailed = 0;
        var writer = Task.Run(async () =>
        {
            await foreach (var doc in channel.Reader.ReadAllAsync())
            {
                try
                {
                    switch (sink.Write(doc))
                    {
                        case WriteOutcome.New: created++; break;
                        case WriteOutcome.Changed: changed++; break;
                        default: unchanged++; break;
                    }
                }
                catch (Exception ex)
                {
                    writeFailed++;
                    log($"FAILED to write {doc.Id}: {ex.Message}");
                }
            }
        });

        var canceled = false;
        try
        {
            await Task.Run(() =>
            {
                foreach (var action in project.Actions)
                {
                    ct.ThrowIfCancellationRequested();
                    action.Run(ctx);
                }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            canceled = true;
            log("canceled");
        }
        finally
        {
            channel.Writer.Complete();
            await writer;
        }

        return new RunResult(created, changed, unchanged, ctx.Failed + writeFailed, canceled, stopwatch.Elapsed);
    }
}
