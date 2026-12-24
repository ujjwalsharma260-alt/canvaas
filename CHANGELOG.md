# Changelog

## v0.5.9

### Fixed
- **Curves stay smooth at every zoom level.** Finished strokes no longer drop points that define curves and small handwriting. Before, points within 0.2 drawing units of a straight line were removed; at 4000% zoom that is 8 screen pixels, which flattened circles into pentagons/squares and made small letters lose shape or seem to vanish. New strokes keep the full smoothed curve (test stroke: 100 → 741 points; smoothing still ~5–8 ms).
- **Writing at high zoom keeps full detail.** Stroke smoothing now samples about every 1.2 screen pixels at the zoom where the stroke is drawn, instead of a fixed 1.2 drawing-unit step. Benchmark: a 400 screen-pixel circle drawn at 4000% keeps 1,072 points (`stroke-hizoom-points=1072`) and smooths in ~2.2 ms.

### Not changed
- Existing strokes already saved after v0.5.8 keep the points they already have; the fix applies to newly finished strokes.
- Maximum zoom remains 4000%.

## v0.5.8

### Changed
- **Smoother lasso dragging.** Dragging a large selected area now moves a single snapshot bitmap instead of redrawing every selected stroke and picture on each move. The move is recorded as one undo step. In the benchmark, drag input dropped from ~0.7–0.9 ms to ~0.13–0.16 ms, and undo entries from 7 to 1.
- **Lighter hand panning.** While panning, the page is cached as a bitmap and scaled at lower quality during movement; sharp quality returns ~200 ms after you stop. Real feel still needs a hand test on the laptop.
- **Lighter finished ink.** Completed strokes drop unnecessary points (test: 160 → 100 points) with the same appearance. Stroke smoothing takes ~6–8 ms on the test stroke.
- **Lighter large pictures.** Big inserted photos are shown at a smaller screen copy (test: 0.67 MP instead of 6 MP), while the original full-quality PNG is kept for saving and PDF export. Saved files keep original quality.
- **Faster lasso hit-testing.** Strokes are indexed in a spatial grid, so lasso selection only checks nearby strokes. Finding lasso candidates dropped from ~3.2 ms to ~0.2 ms for a small lasso; the overall lasso action is still mostly WPF's own selection work.

### Fixed
- **Much faster PDF page rendering.** PDF pages now use the PDFium engine instead of Windows' built-in PDF renderer. A 1700 px page went from ~184–200 ms to ~21–26 ms; warming 8 pages went from ~1.6–2.0 s to ~0.23–0.25 s.
- **Faster PDF opening and scrolling.** Unloaded pages show a quick 900 px preview first, then sharpen; only the current page ±1 stays attached in memory. Rendered pages are cached in `%TEMP%\Canvaas\pdfcache` instead of beside the notebook.

### Changed (autosave)
- **Autosave no longer competes with the pen.** It runs at background priority, waits until editing has been quiet for ~3 s, skips unchanged work, and writes/flushes on a dedicated low-priority worker. UI snapshot time on the heavy test page dropped from ~435 ms to ~23 ms; a saved test file re-opened with all 2000 strokes intact.

### Not included
- Startup precompilation (`ReadyToRun`/`TieredPGO`) was removed at the user's request.
- Static-layer caching was deliberately skipped to avoid risky changes to how ink and elements are stored.

## v0.5.7

### Changed
- **Each PDF page is now rendered once, ever.** Rendered pages are saved as JPEG (quality 88) in a `<notebook>.pdfcache` folder next to the notebook, keyed by PDF hash + page + width. Reopening a notebook reuses them, so jumping back to a page you already read is a few milliseconds — no re-processing, no black flash.
- **Background pre-render, gentle on the laptop.** After a PDF is inserted the visible page is drawn first; then ONE worker thread at `BelowNormal` priority renders the remaining pages outward from where you are reading (nearest first). It pauses while you write, scroll, zoom or move the pen, and resumes about half a second after you stop.
- **"Preparing pages X/Y" indicator** appears in the bottom-left while the background pass runs. It is click-through and disappears when done.
- **White paper placeholder instead of black.** Any page that is not ready (or has been dropped from RAM) shows a white page, never the dark canvas.
- **Sharper pages by default.** The normal raster is now 1700 px wide (one constant, `DefaultPdfRenderWidth`) with high-quality scaling. Zooming in re-renders only the visible page at 2200/2800/3400 px after the gesture settles; zooming back out swaps it for the normal-sized bitmap.
- **RAM stays small.** Only 6 decoded pages are kept (220 MB cap), and only pages within ±2 of the reader stay attached to the page. Everything else is reloaded from disk instead of re-rendered.
- **The PDF page is locked in place.** It is no longer selectable, movable, resizable or deletable with the selection tool, lasso, Select All, Clear page or the Delete key. Pen and eraser strokes still work on top of it, and it stays locked after saving/reopening.
- **The disk cache is capped at 512 MB** and prunes the oldest pages first. `.pdfcache` folders are skipped by the rolling backup so they cannot bloat it.

### Fixed
- Going back to an early page no longer shows "still processing" and a black area.
- Old notebooks still open normally; PDF pages from older versions are stored as ordinary images and are untouched.

## v0.5.6

### Changed
- **PDF pages now load lazily** - importing no longer rasterises every page up front. The PDF is embedded once in the notebook and a page is rendered only when it is shown, so a 200-page textbook opens in about half a second instead of a minute, and memory stays around 100 MB instead of ~1.5 GB.
- **Page rendering happens off the UI thread** - WinRT rasterising, PNG decoding and `Freeze()` all run on the thread pool, so the app never freezes during import or page turns.
- **Pages render at the size actually on screen** (900–3600 px buckets, capped by the "Sharpness" choice) instead of a fixed 1200–3200 px; zooming in re-renders only the visible page at a sharper bucket after the gesture settles.
- **Neighbour pages are prefetched** (+1, +2, −1) and an LRU cache keeps the last 12 decoded pages; pages far from the reader drop their bitmap.
- **Notebook file stores the original PDF once** (`pdfs/<id>.pdf`, no compression) instead of one PNG per page, so saving is fast and the file stays close to the PDF's own size.

### Fixed
- **"Insert PDF" no longer silently degrades quality** - the old 1.6 GB memory cap that quietly lowered sharpness for long PDFs is gone.
- **PNG/PDF export renders any PDF page that has not been viewed yet** before drawing it.

## v0.5.5

### Fixed
- **"Add notebooks" vs "New notebook" behavior** - `LibraryNew_Click` ("+ New notebook") now properly opens the new notebook in the canvas and hides the library. `AddNotebooks_Click` properly stays in the library view after adding files.
- **Palette color customization persistence** - `ResetAllSettings_Click` no longer wipes your custom per-tool color palettes (Pen, Marker, Fountain pen). Custom colors now correctly persist after a settings reset.
- **Library index migration** - Added automatic migration of `library.json` from the old AppData location to the new Documents\Canvaas location, ensuring your notebooks appear in the library after the root folder move.

## v0.5.4

### Added
- **Reliable autosave into notebook file** - `DispatcherTimer` ~2 s after last change, plus repurposed 45 s timer to save the real file when `_currentPath != null`; `SaveToFile(path, bool announce)`; "Saving… / Saved ✓" indicator in top toolbar.
- **Library root moved to `Documents\Canvaas`** - one-time migration from `%APPDATA%\Canvaas\Library`; entries store relative `FileName`, so only the root changes; files visible in Explorer.
- **`+ Add notebooks…` button** - multi-select file picker + drag-and-drop (`AllowDrop` on `LibraryView`); copies `.canvaas` files into the library; originals in Downloads untouched; validates zip/manifest; generates thumbnails; reports skipped files.
- **New notebook from library creates real file immediately** - no phantom cards; `.canvaas` file created on disk right away.
- **Auto-save on Back, opening Settings, and closing the window** - silent save + toast notification; `Ctrl+S` forces a save.
- **Trash folder** - notebooks moved to `Documents\Canvaas\Trash`; restoreable; name collision handling.
- **Rolling backup on open** - keeps 3 previous versions of the library; backup taken at startup.
- **One-time tidy on library startup** - drops index entries with no file on disk; moves empty notebooks (0 strokes, manifest only) to Trash.
- **Right-click → Move to shelf stays** - full shelf-move context menu preserved.

### Changed
- `BackToLibrary_Click` always saves when `_currentPath != null`; does **not** null `_currentPath` on save failure; regenerates thumbnail; toasts "Saved".
- `Window_Closing` saves current notebook silently on close; no longer cleans up autosave recovery copy.
- `ConfirmDiscardChanges` auto-saves current notebook before discarding (silent).
- Library index now includes `Trash` folder path; `_trashRoot` field added.
- `_libraryRoot` moved from `%APPDATA%\Canvaas\Library` to `Documents\Canvaas`.

### Fixed
- **Data loss prevention**: autosave now writes directly to the notebook file instead of hiding work in a recovery copy; `BackToLibrary_Click` no longer silently discards work; `Window_Closing` saves on close.
- Library view now has `VerticalScrollBarVisibility="Auto"` for many notebooks.
- New notebook from library no longer auto-opens the canvas.

## v0.5.3

### Added
- **Your own colour palette for each ink tool** - Pen, Marker and Fountain pen each have an independent colour list. Click a swatch to use it, **right-click a swatch** to reveal Change… / Remove, and **"+ Add colour…"** opens the RGB picker. Up to 24 colours per tool, minimum 4; the add button greys out at 24 and Remove greys out at 4.
- **Tool colours survive a restart** - each tool reopens with the ink it was last using.

### Changed
- Popup titles renamed: "Highlighter" → **Marker**, "Calligraphy pen" → **Fountain pen** (tooltips and status messages too).
- "Reset all settings" restores the 24 default colours for all three tools.

### Unchanged
- The tool popups open, close and position exactly as before.
- The floating quick-colour square is untouched.

## v0.5.2

### Fixed
- **Preset colour palettes actually removed** - the fixed swatch rows in Settings are gone. Canvas colours and quick-palette colours are now plain lists you own: click a colour to use it, right-click a colour to delete it, and "+ Add colour…" opens the RGB picker to add a new one. Any number of colours is allowed (one minimum).
- **Quick colour square follows your palette** - the floating square on the canvas now shows exactly the colours in your palette list (any count), instead of four hard-coded ones. Right-clicking a square still stores the current pen colour in that slot.
- **Theme switching no longer overwrites your palette** - switching between light and dark pages used to replace your quick colours with built-in sets. It no longer touches them.
- **Version label** - the library sidebar now shows the running version (e.g. `v0.5.2`) so it is obvious which build is open.

### Changed
- Removed the duplicate "Background colour" swatch row; "Canvas colour" is the single place to manage page background colours.
- `Reset all settings` restores a single white canvas colour and the four default palette colours.

## v0.5.1

### Fixed
- **Menu flyout (☰) from library**: Added AppMenuButton in the library header; clicking it or the ☰ now opens Settings. Improved PositionMainMenuFlyout to handle library mode (fixed-position menu).
- **New notebook from library**: Creating a new notebook no longer automatically opens the canvas; the library view stays active and the new notebook appears in the selected shelf.
- **Auto-save consistency**: Auto-save now occurs when opening Settings (OpenSettingsPanel), returning to library (BackToLibrary_Click), and on window close (ConfirmDiscardChanges / SaveSettings).
- **Shelf scrolling**: Added VerticalScrollBarVisibility="Auto" to the library notebook grid; shelves now support scrolling when there are many notebooks.

### Changed
- Library header now shows: AppMenuButton (☰), + New notebook, Background colour button, Settings (⚙), and "My notebooks" title.
- LibraryNew_Click no longer navigates to the canvas; it refreshes the library view.
- OpenSettingsPanel auto-saves the current notebook before showing the overlay.
- Window_Closing keep the existing save-prompt behaviour; BackToLibrary_Click and OpenSettingsPanel now auto-save silently.

## v0.5.0

### Added
- **RGB colour picker** - "Pick colour (RGB)…" buttons in Settings for canvas background and quick palette colour, with live RGB sliders and hex input.
- **Shelves (categories)** - Left sidebar in the library: create, rename, delete shelves (e.g. Chemistry, Biology).
- **Notebook thumbnails** - Cards show a preview of the first page; refreshed when you press Back to library.
- **PDF badge** - Notebook cards show "PDF" if the notebook contains imported PDF pages.
- **Library background colour** - Colour button in the library header changes the bookshelf background (persisted).

## v0.4.0

### Added
- **In-app notebook library ("bookshelf")** - Canvaas now opens to a library of your notebooks. Create, open, rename (right-click) and delete notebooks without touching files. Notebooks are stored inside the app's folder (%APPDATA%\\Canvaas\\Library).
- **Auto-save on return** - The "Back to my notebooks" button saves the current notebook and returns to the library.
- **New notebook button** in the library creates and opens a fresh notebook.

### Changed
- Version bumped to 0.4.0.

## v0.3.4

### Added
- **User-selectable canvas background colour** - 7 preset options (White, Paper Cream, Light Grey, Sage, Sky Blue, Navy, Dark Green) via the Settings overlay. Colours persist between sessions using `AppSettings.CanvasBackgroundColor`.

- **User-selectable quick color palette** - 4 preset colors (Black, Red, Blue, Green) plus "None" option via the Settings overlay. Colours persist between sessions using `AppSettings.QuickColorHex` array.

- **Canvas colour persistence** - Saved to and loaded from `%APPDATA%\Canvaas\settings.json` on every app startup.

### Added
- **Custom colour hex input** - Users can now type custom hex colour values (e.g. #FF0000) in the Settings overlay for both canvas background and quick colour palette, giving full control over colours beyond the preset options.
- **Canvas colour custom TextBox** - In Settings → Canvas colour, type any hex value to set custom canvas background colour.
- **Quick colour custom TextBox** - In Settings → Quick colour palette, type a hex value to set the first custom colour (index 0) in the palette.

### Changed
- Updated `AppSettings` class with `CanvasBackgroundColor` and `QuickColorHex` fields.
- Updated `LoadSettings()` and `SaveSettingsCore()` to persist new color settings.
- Updated `NewStyledPage()` to apply saved canvas background colour to new pages.
- Updated `CaptureStyle()` to save current canvas background colour.
- Updated `SyncSettingsUI()` to sync colour control states on startup.
- Updated `CanvasColorSwatch_Click` and `QuickColorSwatch_Click` event handlers to use preset colors only.
- Updated `ResetAllSettings_Click` to reset new colour settings to defaults.
- **Removed "Background colour" section from Settings overlay** - The canvas colour section now handles all canvas colour changes, simplifying the UI.
- XAML: Added "Canvas colour" section with 7 colour options in Settings overlay.

### Fixed
- Resolved build errors from incompatible `System.Windows.Forms` package version.
- Fixed XAML name references in `SyncSettingsUI()` to match actual XAML `x:Name` attributes.
- Removed `ColorDialog`/`ColorTranslator` custom color picker code that required the deleted package.
- Removed stale `Click="CanvasColorCustom_Click"` and `Click="QuickColorCustom_Click"` event handler references from XAML.

### Added
- **Add page before current page** - Users can now add a new page before the currently selected page via the context menu (Shift+P or Context Menu → "Add page before current page").
- **Merge notes feature** (planned) - Ability to combine pages from multiple .canvaas files into one notebook.

### Changed
- Added "Add page before current page" menu item in the Add Page context menu.

### Fixed
- Initial color palette implementation with preset options.