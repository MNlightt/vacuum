using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Vacuum.Core;

/// <summary>One scraped item. <see cref="Files"/> are paths in the download folder until a sink moves them.</summary>
public sealed record Document(
    string Id,
    string Url,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<string> Files,
    DateTimeOffset ScrapedAt)
{
    /// <summary>
    /// Hash of what the document says, not when it was fetched: <see cref="ScrapedAt"/> and local file
    /// paths are left out, field order does not matter, and attachments count by their bytes.
    /// Re-scraping an unchanged page therefore yields the same hash.
    /// </summary>
    public string ContentHash()
    {
        var canonical = JsonSerializer.Serialize(new
        {
            Id,
            Url,
            Fields = Fields.OrderBy(f => f.Key, StringComparer.Ordinal).ToArray(),
            Files = Files.Select(HashFile).ToArray(),
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

public enum WriteOutcome { New, Changed, Unchanged }

public interface IDocumentSink
{
    WriteOutcome Write(Document doc);
}

/// <summary>Remembers the last content hash written for each document id.</summary>
public interface IVersionStore
{
    string? GetHash(string docId);
    void SetHash(string docId, string hash);
}

public sealed class InMemoryVersionStore : IVersionStore
{
    private readonly ConcurrentDictionary<string, string> _hashes = new();
    public string? GetHash(string docId) => _hashes.GetValueOrDefault(docId);
    public void SetHash(string docId, string hash) => _hashes[docId] = hash;
}

/// <summary>
/// Writes each new or changed document as <c>{out}/{yyyyMMdd}/{key}.json</c> with its attachments in
/// <c>{key}_files/</c>. Unchanged documents are skipped and their fresh downloads deleted.
/// The hash is stored only after the files are on disk, so a failed write is retried next run.
/// </summary>
public sealed class JsonFileSink(string outputDir, IVersionStore versions) : IDocumentSink
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep non-ASCII readable
    };

    public WriteOutcome Write(Document doc)
    {
        var hash = doc.ContentHash();
        var previous = versions.GetHash(doc.Id);
        if (previous == hash)
        {
            foreach (var file in doc.Files) File.Delete(file);
            return WriteOutcome.Unchanged;
        }

        var dir = Path.Combine(outputDir, doc.ScrapedAt.ToString("yyyyMMdd"));
        var key = FileKey(doc.Id);
        Directory.CreateDirectory(dir);

        var fileNames = new List<string>();
        if (doc.Files.Count > 0)
        {
            var filesDir = Path.Combine(dir, key + "_files");
            Directory.CreateDirectory(filesDir);
            foreach (var file in doc.Files)
            {
                var name = Path.GetFileName(file);
                File.Move(file, Path.Combine(filesDir, name), overwrite: true);
                fileNames.Add(name);
            }
        }

        var json = JsonSerializer.Serialize(new
        {
            id = doc.Id,
            url = doc.Url,
            scraped_at = doc.ScrapedAt,
            content_hash = hash,
            fields = doc.Fields,
            files = fileNames,
        }, JsonOptions);
        File.WriteAllText(Path.Combine(dir, key + ".json"), json);

        versions.SetHash(doc.Id, hash);
        return previous is null ? WriteOutcome.New : WriteOutcome.Changed;
    }

    /// <summary>Ids are often URLs; a short hash keeps file names safe and fixed-length.</summary>
    public static string FileKey(string docId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(docId)))[..16].ToLowerInvariant();
}
