# Vacuum

A configuration-driven web scraping engine in .NET. A scraping job is a **JSON tree of actions**
(browse, paginate, visit each link, extract a document); the engine runs the tree in a real browser
and writes each new or changed document once.

This is a cleaned-up, self-contained rewrite of the engine at the core of a scraping platform
built by a team, which also had a point-and-click Windows designer and a web dashboard.
I developed most of that platform except its browser-side JavaScript (the designer's element
picker). This repository keeps only the engine, newly written, and redesigns the parts
that a later code review showed to be fragile. See [Design notes](#design-notes).

## Quick start

Requires the .NET 10 SDK and Google Chrome (Selenium downloads a matching driver on first run).

```sh
dotnet test                                                    # 8 tests, no browser needed
dotnet run --project src/Vacuum.Cli -- run samples/demo-project.json
```

The demo scrapes a two-page catalogue in `samples/demo-site/` and writes three JSON documents to
`output/`. Run it again: all three are reported **unchanged** and nothing is rewritten.

```
running 'demo-standards'
new 3, changed 0, unchanged 0, failed 0 in 00:00:10
running 'demo-standards'
new 0, changed 0, unchanged 3, failed 0 in 00:00:10
```

### With Docker

No .NET or Chrome needed on the host, only Docker:

```sh
docker compose up --build --abort-on-container-exit
```

Three containers start: a Selenium Grid with Chrome (`browser`), the demo site served by nginx
(`site`), and the scraper (`vacuum`), which drives the browser remotely. This variant also downloads
each document's attachment; results land in `./data/output`. Open http://localhost:7900
(password `secret`) to watch the remote browser while it runs.

### Against any Selenium Grid

```sh
dotnet run --project src/Vacuum.Cli -- run my-project.json --remote http://localhost:4444
```

Downloads on a remote browser use Grid's managed downloads, so the node needs
`SE_NODE_ENABLE_MANAGED_DOWNLOADS=true` (already set in `docker-compose.yml`).

## A project

```jsonc
{
  "name": "demo-standards",
  "actions": [
    { "type": "browse", "url": "https://example.com/catalogue", "children": [
      { "type": "paginate",
        "next_xpath":   "//nav[@class='pager']/a[@class='next']",
        "marker_xpath": "//table[@id='catalogue']//tr[1]/td[@class='no']",
        "children": [
        { "type": "iterate_links", "xpath": "//table[@id='catalogue']//td/a", "children": [
          { "type": "extract_document", "fields": [
            { "name": "doc_id", "xpath": "//span[@id='doc-no']", "required": true },
            { "name": "title",  "xpath": "//h1[@id='title']",    "required": true },
            { "name": "pdf",    "xpath": "//a[@class='attachment']", "kind": "file" }
          ]}
        ]}
      ]}
    ]}
  ]
}
```

| Action | What it does |
|---|---|
| `browse` | Opens a URL, then runs its children there |
| `click` | Clicks an element; fails loudly if it is not there |
| `scroll` | Scrolls to the bottom N times (infinite-scroll lists) |
| `paginate` | Runs its children on each page, clicking *next* between pages |
| `iterate_links` | Collects every matching link, opens each in its own tab, runs its children |
| `extract_document` | Turns the current page into one document (text fields + downloaded files) |

## Architecture

```mermaid
flowchart LR
    P[project.json] --> R[ProjectRunner]
    subgraph scrape thread
        R --> T[action tree] --> B[IBrowserConnector]
    end
    T -- Document --> C[(Channel)]
    subgraph write thread
        C --> S[JsonFileSink] --> V[IVersionStore]
    end
    S --> O[output/yyyyMMdd/*.json]
    B -.-> SC[ChromeConnector · Selenium]
    B -.-> FB[FakeBrowser · tests]
```

| Project | Contents |
|---|---|
| `Vacuum.Core` | Action tree, runner, document hashing, JSON sink. No third-party dependencies. |
| `Vacuum.Selenium` | `ChromeConnector`: local Chrome, or a session on a remote Selenium Grid |
| `Vacuum.Cli` | `vacuum run` and a SQLite-backed version store |
| `Vacuum.Core.Tests` | End-to-end tests of the action tree on an in-memory site (HtmlAgilityPack) |

## Design notes

Each point below is a weakness found by reviewing the earlier version's code, and how this version
avoids it.

**Change detection ignores scrape time.** A document's hash covers its id, URL, fields (in sorted
order) and the bytes of its attachments, but not the time it was fetched. The earlier version hashed
the whole output record, timestamp included, so every re-run looked like a change.

**Documents are keyed by a named id field, not by column position.** `extract_document` takes the
id from `doc_id` (configurable) and falls back to the URL. Keying by "the first column" could
silently merge unrelated documents if the column order shifted.

**The version is recorded only after the write succeeds.** If writing fails, the next run retries
the document instead of skipping it as unchanged. Unchanged documents are detected *before*
attachments are moved, and their fresh downloads are deleted.

**Links are visited in tabs, not by clicking and going back.** `iterate_links` collects URLs first
and opens each in a new tab, so the list page and its pagination state are never lost. The earlier
"click, then go back N times" approach loses its place as soon as one click fails or opens a new tab.

**Pagination stops on a marker, not on page source.** `paginate` compares one element (e.g. the
first row's id) before and after clicking *next*. Comparing the whole page source may never match
on pages with ads or clocks, so the loop might not end.

**Failures are visible and contained.** A missing required field, a failed download or a broken
link fails *that one document*; it is logged and counted, and the run continues. Clicks report
"not found" instead of doing nothing.

**Scraping and writing are decoupled by a channel.** The browser thread produces documents, a
writer thread consumes them via `System.Threading.Channels`. This replaced a shared table polled
every 500 ms with a hand-rolled stop flag, which was open to races and could leave the writer spinning forever
after a crash. Documents already scraped are written even when a run is canceled (Ctrl+C) or
crashes.

**Waits target elements, not fixed sleeps.** The page-ready check treats pages without jQuery as
idle (the earlier one waited for jQuery forever on such pages), and clicks wait for their target
element to appear.

**Each run gets its own download folder,** with a timeout per download, so concurrent runs never
claim each other's files and a click that starts no download cannot hang the run.

**The browser can live elsewhere.** The same connector drives a local Chrome or a session on a
Selenium Grid. With a remote browser the files are saved on the grid node, so the connector pulls
each one back through Grid's download API into a folder of its own; two attachments with the same
name never overwrite each other before they are written out.

**One place registers action types.** Polymorphic JSON uses `[JsonDerivedType]` attributes on the
base class instead of a custom resolver plus a custom converter that had to be kept in sync.

## Limits

- One browser per run; actions run sequentially.
- The local demo (`demo-project.json`) skips attachments, because Chrome opens `file://` links
  instead of downloading them. The Docker demo serves the same site over HTTP and downloads them.
- Text fields are read once the page reports ready. A site that renders fields much later would
  need a per-field wait.

## License

[MIT](LICENSE)
