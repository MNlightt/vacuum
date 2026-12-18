using Vacuum.Cli;
using Vacuum.Core;
using Vacuum.Selenium;

const string Usage = """
    usage: vacuum run <project.json> [--out <dir>] [--db <file>] [--headed]

      --out     output folder for documents        (default: ./output)
      --db      SQLite file with content hashes    (default: ./vacuum.db)
      --headed  show the browser window

    "{project_dir}" in the project file is replaced with the project folder as a file:// URL.
    """;

if (args.Length < 2 || args[0] != "run")
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var projectPath = Path.GetFullPath(args[1]);
var outDir = Option("--out") ?? "output";
var dbPath = Option("--db") ?? "vacuum.db";
var headed = args.Contains("--headed");

var projectDir = new Uri(Path.GetDirectoryName(projectPath)!).AbsoluteUri;
var project = Project.FromJson(File.ReadAllText(projectPath).Replace("{project_dir}", projectDir));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); }; // Ctrl+C: stop, but write what was scraped

// A fresh download folder per run: leftovers from a crashed run never get attached to new documents.
var downloadDir = Path.Combine(Path.GetTempPath(), "vacuum-downloads", Guid.NewGuid().ToString("N"));
try
{
    using var versions = new SqliteVersionStore(dbPath);
    using var browser = new ChromeConnector(downloadDir, headless: !headed);
    var sink = new JsonFileSink(outDir, versions);

    Console.WriteLine($"running '{project.Name}'");
    var result = await ProjectRunner.RunAsync(project, browser, sink,
        log: message => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {message}"), ct: cts.Token);
    Console.WriteLine(result);
    return result.Failed > 0 ? 1 : 0;
}
finally
{
    if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, recursive: true);
}

string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
