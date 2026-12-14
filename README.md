# EPUB Lite Reader

A **free, lightweight EPUB reader for Windows**. Open a book and start reading
immediately — no library, no account, no distractions.

© 2026 Green Yoga Inc · Freeware, released under the [MIT License](LICENSE).

**Tagline:** Fast, clean EPUB reading for Windows. No library, no account, no distractions.

## Features

- **Three viewing modes**, toggleable from the toolbar or keyboard:
  - **Single** — one chapter pane at a time (`1`); `F11` for distraction-free full screen
  - **Facing** — two consecutive spine items side by side (`2`)
  - **Scroll** — continuous chapter scrolling (`3`)
- **Click to turn pages** — click the page to go forward, or its left quarter to
  go back. Scrolls within the chapter first, then moves to the next one; the
  keyboard (`Space`, `PgDn`/`PgUp`, `←`/`→`) does exactly the same thing.
- Chapter sidebar (`F4`) from the book’s built-in table of contents
- Font size, theme (light / sepia / dark), font family, line spacing, and margins
- Book search (`Ctrl+F`), bookmarks (`B`)
- Remembers last reading position and display settings per book (local JSON
  only, written crash-safely)
- Open via dialog (`Ctrl+O`), drag & drop, or double-click a `.epub` (file association)
- Print current chapter (`Ctrl+P`) via the system print UI
- Scripts from EPUB content are stripped and blocked by a Content-Security-Policy
  on every book document, and book content cannot make any network request —
  navigation and resource loads are locked to the book's local `epub.local` handler
- About window (⚙ → About) with version, license, and an optional
  **Contact support** form that sends your request directly to Green Yoga
  only when you choose Send — the reader itself stays fully offline
- Support includes your contact details, message, app version, Windows version,
  and language. Documents are never sent. Failed requests keep your draft for retry.

## Keyboard reference

| Key | Action |
|---|---|
| `Ctrl+O` | Open EPUB |
| `Ctrl+F` | Search book |
| `Ctrl+P` | Print current chapter |
| `F4` | Show / hide chapter sidebar |
| `1` / `2` / `3` | Single / Facing / Continuous mode |
| `F11` (`Esc` to exit) | Full screen |
| `Space` / `Shift`+`Space` | Next / previous page or chapter |
| `←` `→` / `PgUp` `PgDn` | Previous / next page or chapter |
| `Home` / `End` | Beginning / end of book |
| `Ctrl` `+` / `−` | Increase / decrease text size |
| `Ctrl+0` | Reset text settings |
| `B` | Add or remove bookmark |

## What's new in 1.0.9

- Fixed skipped chapters when pressing Left or Right Arrow once.

## What's new in 1.0.8

- **Book security**: the Content-Security-Policy that stops book content running
  script was not being applied, because books were served by a path that skipped
  it. Every book document now carries it, so script that gets past the sanitizer
  is blocked.
- **Embedded objects**: as a result of that policy, a figure a book embeds with
  `<object>` no longer displays. Images, fonts, SVG and audio are unaffected.
- **Chapter jumps**: jumping between chapters in continuous view no longer leaves
  the reader busy for 30 seconds.
- **Switching books**: continuous view no longer keeps showing the previous book.
- **First and last pages**: Next on the last page and Previous on the first stay
  where you are instead of reloading the chapter at its top.
- **Closing the window**: closing during a search no longer shows an error, and a
  late bookmark cannot overwrite your saved position.
- **Page box**: typing `B` or `Space` there no longer triggers a shortcut.
- **Tidier temp files**: a previous book's extracted files are removed promptly,
  and the error log restarts at 1 MiB instead of growing without limit.

## What's new in 1.0.7

- **Native support**: contact Green Yoga from a keyboard-friendly form inside the
  app, with translated labels, clear delivery status and a request reference.
- **Private by design**: only Send contacts support. Your book stays on your
  device; the form sends your message, contact details and visible app details.
- **Reliable retries**: failed requests retain your draft and reference, and
  duplicate clicks cannot submit twice.
- **Book compatibility**: chapters with a hash sign in their filename can open
  despite an upstream table-of-contents parsing issue. Unresolved table-of-contents
  entries are skipped for these books while their reading order is preserved.
- **Resource paths**: literal and encoded dot segments are rejected before URL
  normalization, with existing extraction boundaries preserved.

## What's new in 1.0.6

- **Scripts stripped from every page-capable file**: sanitization is now decided
  by how a file is actually served (its extension, plus a content sniff), not by
  the book's own declared media type — so SVG images and mislabeled HTML/XML
  resources are cleaned too, not only chapters. The sanitizer also removes
  namespace-prefixed script elements (`<svg:script>`), event handlers written
  without a preceding space (`<img src="x"onerror=…>`), and XSLT stylesheet
  instructions, and its passes can no longer splice fragments back into a live
  tag.
- **Hostile books can't hang opening**: the sanitizer's regexes run in linear
  time, so crafted content can no longer pin the CPU for minutes or hours, and
  the 64 MB per-resource extraction cap now applies to chapters and other text
  resources too.
- **Reliability**: a corrupted saved-state file (`"display": null`, etc.) no
  longer stops a book from opening or the app from starting, and a failed open
  never deletes the files of the book that is already on screen.
- **About window**: closing it while the Contact support page is still loading
  no longer leaks a background WebView2 process.
- Code review report: `docs/code-review/code-review-2026-09-24-release-1.0.6.md`.

## What's new in 1.0.5

- **Build coverage**: The `EpubSmoke` tool is now included in the solution file,
  so `dotnet build EpubLiteReader.slnx` catches API-breaking changes in the
  smoke-test tool automatically.
- **Stronger test assertions**: `BookStateStore` round-trip test now verifies
  `BookId` and `FilePath` survive serialization.
- Full codebase review report added (`docs/code-review/`).

## What's new in 1.0.4

See [packaging/submission-1.0.4/store-listing.md](packaging/submission-1.0.4/store-listing.md)
for the full 1.0.4 release notes.

## Requirements

- Windows 10 version 19041 or later
- [.NET 10](https://dotnet.microsoft.com/download) (for building) or the self-contained publish
- [WebView2 Evergreen Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) (usually already installed with Edge)

## Building

```powershell
dotnet build -c Release
dotnet run --project src\EpubLiteReader
```

## Tests

```powershell
dotnet test EpubLiteReader.slnx -c Release
```

The window suite opens the real reader and WebView2, including file dialogs and
message boxes. It is skipped unless `ELR_UI` is set, and it needs an interactive
desktop, the WebView2 runtime, and nobody using the keyboard while it runs. It
writes reading state to a temporary `--datadir`, not the user profile.

To run both suites and report coverage of the shipped app:

```powershell
pwsh tools/Measure-Coverage.ps1 -MinLine 100
```

Each test project records its own coverage file. App coverage is the union of
those reports: for each line, keep the higher hit count. Add `-Headless` to skip
the window suite. The script counts C# only, so the JavaScript injected into the
reader is exercised by the window suite but not measured.

The generator scripts in `tools/` have their own tests, run from WSL or Linux:

```sh
coverage run -m pytest && coverage report
```

There is also a headless EPUB pipeline smoke check:

```powershell
dotnet run --project tools\EpubSmoke\EpubSmoke.csproj -c Release -- tools\fixtures\sample.epub
```

## Distribution

See [packaging/README.md](packaging/README.md) for Microsoft Store (MSIX) and
sideloading notes.

## Tech

WPF (.NET 10) + [VersOne.Epub](https://github.com/vers-one/EpubReader) for EPUB 2/3
parsing + [WebView2](https://learn.microsoft.com/en-us/microsoft-edge/webview2/) for
XHTML/CSS rendering. Extracted book content is served through a locked-down local
handler (`epub.local`). Reading position, bookmarks, and display settings are
stored under `%LocalAppData%\GreenYogaInc\EpubLiteReader\`.

Companion to [PDF Lite Viewer](https://github.com/greenyogainc/pdf-lite-viewer).

### Native support transport checks

```sh
dotnet run --project tools/SupportTransportChecks/SupportTransportChecks.csproj
```

Native form UI checks use an injected HTTP handler and never send a real support request.
Set `ELR_UI=1` and run the `NativeSupportTests` test filter to exercise validation,
draft preservation, success, retry, duplicate-send prevention, and close cancellation.
