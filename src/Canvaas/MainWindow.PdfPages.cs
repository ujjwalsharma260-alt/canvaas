using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Canvaas;

// =========================================================================
// PDF pages.
//
// The PDF is embedded once in the notebook and each page is rasterised a
// single time, then kept on disk (JPEG) next to the notebook. The visible
// page renders first; one low-priority worker then fills the rest outward
// from the reader. A tiny RAM cache keeps a handful of decoded pages, and
// every page that is not ready yet shows a white paper placeholder — never
// a black hole.
// =========================================================================
public partial class MainWindow
{
    private sealed class PdfPageSource
    {
        public string EntryName = "";
        public string Hash = "";
        public byte[]? Bytes;

        // Two independent documents: the background worker can never block
        // the page the reader is waiting for.
        public PdfDocument? Doc;
        public readonly SemaphoreSlim Gate = new(1, 1);
        public PdfDocument? WarmDoc;
        public readonly SemaphoreSlim WarmGate = new(1, 1);
    }

    private sealed class PdfWarmJob
    {
        public NotebookPage Page = null!;
        public PdfPageSource Source = null!;
        public int Width;
        public string Key = "";
    }

    private readonly Dictionary<string, PdfPageSource> _pdfSources = new(StringComparer.Ordinal);

    // ------------------------------------------------------------ RAM cache
    private readonly Dictionary<string, BitmapSource> _pdfPageCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _pdfCacheOrder = new();
    private long _pdfCacheBytes;

    private const long PdfCacheBudgetBytes = 220L * 1024 * 1024;
    private const int PdfCacheMaxPages = 6;

    // ------------------------------------------------------------ constants
    // ONE place that decides how sharp a normal page is. 1600-1800 px wide
    // is crisp at reading size on a typical laptop screen.
    private const int DefaultPdfRenderWidth = 1700;
    private const int PdfMaxRenderWidth = 3400;
    private static readonly int[] PdfWidthBuckets = { 1200, 1700, 2200, 2800, 3400 };

    // Shown wherever a page has not been rasterised yet: white paper, never
    // the black canvas behind it.
    private static readonly BitmapSource PdfPlaceholder = CreatePdfPlaceholder();

    // ----------------------------------------------------------- disk cache
    private const long PdfDiskCacheCapBytes = 512L * 1024 * 1024;
    private const int PdfJpegQuality = 88;
    private static readonly object s_pdfDiskLock = new();
    private int _pdfDiskWrites;

    // ------------------------------------------------------------- settings
    private int _pdfMaxRenderWidth = DefaultPdfRenderWidth;
    private string? _pdfCacheBasePath;

    // ----------------------------------------------------------- background
    private readonly object _pdfWarmLock = new();
    private Thread? _pdfWarmThread;
    private CancellationTokenSource? _pdfWarmCts;
    private readonly HashSet<string> _pdfWarmAttempted = new(StringComparer.Ordinal);
    private int _pdfWarmDone;
    private int _pdfWarmTotal;
    private int _pdfWarmGeneration;
    private bool _pdfWarmFinished;
    private long _pdfUserActiveUntilTicks;
    private int _pdfImmediateRenders;

    // =====================================================================
    // Small helpers
    // =====================================================================
    private static BitmapSource CreatePdfPlaceholder()
    {
        // 2x2 opaque white; stretched to the page area it reads as paper.
        var pixels = new byte[] { 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255 };
        var bmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
        bmp.Freeze();
        return bmp;
    }

    private static bool IsPdfPlaceholder(Image? img) => img is null || ReferenceEquals(img.Source, PdfPlaceholder);

    private static string ComputePdfHash(byte[] bytes)
    {
        try { return Convert.ToHexString(SHA256.HashData(bytes), 0, 8); }
        catch { return bytes.Length.ToString("X8"); }
    }

    // A PDF page keeps its identity from the PDF content + page + raster
    // width, so reopening a notebook reuses what was rendered before.
    private static string PdfCacheKey(PdfPageSource src, int pageIndex, int width)
        => (string.IsNullOrEmpty(src.Hash) ? "nohash" : src.Hash)
           + "_p" + pageIndex.ToString("D4") + "_w" + width;

    private string PdfCacheDirectory()
    {
        string? notebook = _pdfCacheBasePath ?? _currentPath;
        try
        {
            if (!string.IsNullOrEmpty(notebook))
            {
                string? dir = Path.GetDirectoryName(notebook);
                if (!string.IsNullOrEmpty(dir))
                    return Path.Combine(dir, Path.GetFileNameWithoutExtension(notebook) + ".pdfcache");
            }
        }
        catch { }
        return Path.Combine(Path.GetTempPath(), "Canvaas", "pdfcache");
    }

    private string PdfCacheFilePath(string key)
    {
        try { return Path.Combine(PdfCacheDirectory(), key + ".jpg"); }
        catch { return ""; }
    }

    private bool IsLockedPdfElement(UIElement el)
        => CurrentPage.PdfImage is not null && ReferenceEquals(el, CurrentPage.PdfImage);

    // Keeps the PDF page visually identical after reopening and prevents any
    // selection or pointer interaction.
    private static void StylePdfImage(Image img)
    {
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        img.IsHitTestVisible = false;
        img.Focusable = false;
        img.SnapsToDevicePixels = true;
    }

    // =====================================================================
    // Source bookkeeping
    // =====================================================================
    private void ResetPdfSources()
    {
        StopPdfWarmWorker();
        Interlocked.Increment(ref _pdfWarmGeneration);
        _pdfWarmFinished = false;
        _pdfWarmTotal = 0;
        _pdfWarmDone = 0;
        _pdfWarmAttempted.Clear();
        _pdfCacheBasePath = null;

        foreach (var src in _pdfSources.Values)
        {
            src.Doc = null;
            src.WarmDoc = null;
        }
        _pdfSources.Clear();
        _pdfPageCache.Clear();
        _pdfCacheOrder.Clear();
        _pdfCacheBytes = 0;
        HidePdfWarmProgress();
    }

    private void RegisterPdfEntryFromZip(ZipArchive zip, string entryName)
    {
        if (_pdfSources.ContainsKey(entryName)) return;
        var entry = zip.GetEntry(entryName);
        if (entry is null) return;
        using var ms = new MemoryStream();
        using (var es = entry.Open()) es.CopyTo(ms);
        var bytes = ms.ToArray();
        _pdfSources[entryName] = new PdfPageSource
        {
            EntryName = entryName,
            Bytes = bytes,
            Hash = ComputePdfHash(bytes)
        };
        _pdfWarmFinished = false;
    }

    private static async Task<PdfDocument?> LoadPdfDocAsync(PdfPageSource src, bool warm)
    {
        var existing = warm ? src.WarmDoc : src.Doc;
        if (existing is not null) return existing;
        var bytes = src.Bytes;
        if (bytes is null || bytes.Length == 0) return null;

        var ras = new InMemoryRandomAccessStream();
        var writer = new DataWriter(ras);
        try
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            await writer.FlushAsync().AsTask().ConfigureAwait(false);
        }
        finally
        {
            try { writer.DetachStream(); } catch { }
            writer.Dispose();
        }
        ras.Seek(0);
        var doc = await PdfDocument.LoadFromStreamAsync(ras).AsTask().ConfigureAwait(false);
        if (warm) src.WarmDoc = doc;
        else src.Doc = doc;
        return doc;
    }

    // =====================================================================
    // Render one page (always call from a worker / Task.Run)
    // =====================================================================
    private static async Task<BitmapSource?> RenderPdfPageAsync(
        PdfPageSource src, int pageIndex, int width, bool warm, CancellationToken ct)
    {
        var gate = warm ? src.WarmGate : src.Gate;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested) return null;
                var doc = await LoadPdfDocAsync(src, warm).ConfigureAwait(false);
                if (doc is null || doc.PageCount == 0) return null;
                if (pageIndex < 0 || pageIndex >= doc.PageCount) return null;

                using var page = doc.GetPage((uint)pageIndex);
                using var stream = new InMemoryRandomAccessStream();
                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Clamp(width, 200, 4000),
                    BackgroundColor = global::Windows.UI.Color.FromArgb(255, 255, 255, 255)
                };
#if DEBUG
                var perfRender = System.Diagnostics.Stopwatch.StartNew();
#endif
                await page.RenderToStreamAsync(stream, options).AsTask().ConfigureAwait(false);
#if DEBUG
                perfRender.Stop();
                PerfDebug.Add("pdf-winrt-render-w" + width, perfRender.Elapsed.TotalMilliseconds);
#endif
                if (ct.IsCancellationRequested) return null;

                using var input = stream.GetInputStreamAt(0);
                using var reader = new DataReader(input);
                await reader.LoadAsync((uint)stream.Size).AsTask().ConfigureAwait(false);
                var bytes = new byte[stream.Size];
                reader.ReadBytes(bytes);

                // Decode + freeze away from the UI thread.
#if DEBUG
                var perfDecode = System.Diagnostics.Stopwatch.StartNew();
#endif
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
#if DEBUG
                perfDecode.Stop();
                PerfDebug.Add("pdf-decode", perfDecode.Elapsed.TotalMilliseconds);
#endif
                return bmp;
            }
            finally
            {
                gate.Release();
            }
        }
        catch
        {
            return null;
        }
    }

    // =====================================================================
    // Disk cache (JPEG, keyed by hash + page + width)
    // =====================================================================
    private static BitmapSource? TryReadPdfDiskCache(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            using var fs = File.OpenRead(path);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void WritePdfDiskCache(string path, BitmapSource bmp)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            // Unique temp name: the foreground and the worker may race here.
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var enc = new JpegBitmapEncoder { QualityLevel = PdfJpegQuality };
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                enc.Save(fs);
            File.Move(tmp, path, true);

            if (Interlocked.Increment(ref _pdfDiskWrites) % 16 == 0) PrunePdfDiskCache();
        }
        catch { }
    }

    // Deletes the oldest pages first when the cache folder grows too big.
    private void PrunePdfDiskCache()
    {
        lock (s_pdfDiskLock)
        {
            try
            {
                string dir = PdfCacheDirectory();
                if (!Directory.Exists(dir)) return;
                var files = new DirectoryInfo(dir).GetFiles("*.jpg");
                long total = 0;
                foreach (var f in files) total += f.Length;
                if (total <= PdfDiskCacheCapBytes) return;

                Array.Sort(files, (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
                foreach (var f in files)
                {
                    if (total <= PdfDiskCacheCapBytes) break;
                    try { total -= f.Length; f.Delete(); } catch { }
                }
            }
            catch { }
        }
    }

    // =====================================================================
    // RAM cache
    // =====================================================================
    private static long EstimateBitmapBytes(BitmapSource b)
    {
        try { return (long)b.PixelWidth * b.PixelHeight * 4L; }
        catch { return 4L * 1024 * 1024; }
    }

    private bool CacheContains(string key) => _pdfPageCache.ContainsKey(key);

    private BitmapSource? CacheGet(string key)
    {
        if (!_pdfPageCache.TryGetValue(key, out var bmp)) return null;
        _pdfCacheOrder.Remove(key);
        _pdfCacheOrder.AddFirst(key);
        return bmp;
    }

    private void CachePut(string key, BitmapSource bmp)
    {
        if (!_pdfPageCache.TryAdd(key, bmp)) return;
        _pdfCacheOrder.AddFirst(key);
        _pdfCacheBytes += EstimateBitmapBytes(bmp);

        while (_pdfCacheOrder.Count > 1 &&
               (_pdfCacheBytes > PdfCacheBudgetBytes || _pdfCacheOrder.Count > PdfCacheMaxPages))
        {
            var last = _pdfCacheOrder.Last!.Value;
            _pdfCacheOrder.RemoveLast();
            if (_pdfPageCache.Remove(last, out var old)) _pdfCacheBytes -= EstimateBitmapBytes(old);
        }
    }

    // =====================================================================
    // What resolution does the page need right now?
    // =====================================================================
    private int PdfWarmWidth()
        => Math.Clamp(_pdfMaxRenderWidth, 1200, PdfMaxRenderWidth);

    private int DesiredPdfRenderWidth(NotebookPage page)
    {
        double dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }

        double imageWidth = page.PdfImage is { Width: > 0 } img ? img.Width : page.WorldWidth;
        double needed = imageWidth * Math.Max(1.0, _viewZoom) * dpi;

        int target = Math.Max(PdfWarmWidth(), (int)Math.Ceiling(needed));
        foreach (int bucket in PdfWidthBuckets)
            if (bucket >= target) return bucket;
        return PdfMaxRenderWidth;
    }

    // =====================================================================
    // Foreground entry points
    // =====================================================================
    private void EnsurePdfPageRendered(NotebookPage page)
    {
        if (page.PdfEntry is null || page.PdfImage is null) return;
        if (!_pdfSources.TryGetValue(page.PdfEntry, out var src)) return;

        int width = DesiredPdfRenderWidth(page);
        if (page.PdfRenderedWidth >= width && !IsPdfPlaceholder(page.PdfImage)) return;

        // Something is already on its way at least this sharp.
        if (page.PdfRenderPendingWidth >= width) return;

        // Never leave a hole: white paper until the bitmap arrives.
        if (page.PdfImage.Source is null) page.PdfImage.Source = PdfPlaceholder;

        string key = PdfCacheKey(src, page.PdfPageIndex, width);
        var cached = CacheGet(key);
        if (cached is not null)
        {
            ApplyPdfBitmap(page, key, cached, width, true);
            return;
        }

        page.PdfRenderPendingWidth = width;
        int token = ++page.PdfRenderToken;
        Interlocked.Increment(ref _pdfImmediateRenders);
        _ = LoadOrRenderPdfAsync(page, src, width, key, token);
    }

    private async Task LoadOrRenderPdfAsync(NotebookPage page, PdfPageSource src, int width, string key, int token)
    {
        try
        {
            string path = PdfCacheFilePath(key);

            // Cache hit: a few milliseconds instead of re-processing.
            var bmp = await Task.Run(() => TryReadPdfDiskCache(path));
            if (bmp is null)
            {
                bmp = await Task.Run(() => RenderPdfPageAsync(src, page.PdfPageIndex, width, false, CancellationToken.None));
                if (bmp is not null) await Task.Run(() => WritePdfDiskCache(path, bmp));
            }
            if (bmp is null) return;
            if (page.PdfRenderToken != token) return;
            if (page.PdfEntry is null || !_pdfSources.TryGetValue(page.PdfEntry, out var live) || !ReferenceEquals(live, src)) return;

            ApplyPdfBitmap(page, key, bmp, width, true);
        }
        finally
        {
            Interlocked.Decrement(ref _pdfImmediateRenders);
            if (page.PdfRenderPendingWidth == width) page.PdfRenderPendingWidth = 0;
        }
    }

    private void ApplyPdfBitmap(NotebookPage page, string key, BitmapSource bmp, int width, bool toElement)
    {
        // Only pages the reader is near stay decoded in RAM; the rest live on
        // disk so the background pass cannot evict the visible page.
        if (toElement) CachePut(key, bmp);

        if (!toElement || page.PdfImage is null) return;
        if (!IsPdfPlaceholder(page.PdfImage) && width < page.PdfRenderedWidth) return;

        page.PdfImage.Source = bmp;
        page.PdfRenderedWidth = width;
        page.PdfRenderPendingWidth = 0;
    }

    private bool IsPdfPageNearCurrent(NotebookPage page)
    {
        int i = _pages.IndexOf(page);
        return i >= 0 && Math.Abs(i - _currentPageIndex) <= 2;
    }

    // Zooming re-rasterises only the visible page, once the gesture settles.
    private System.Windows.Threading.DispatcherTimer? _pdfZoomTimer;

    private void SchedulePdfSharpening()
    {
        if (_pages.Count == 0) return;
        if (CurrentPage.PdfEntry is null) return;
        if (_pdfZoomTimer is null)
        {
            _pdfZoomTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(220)
            };
            _pdfZoomTimer.Tick += (s, e) =>
            {
                _pdfZoomTimer!.Stop();
                if (_pages.Count == 0) return;
                ReleasePdfHighResWhenZoomedOut();
                EnsurePdfPageRendered(CurrentPage);
            };
        }
        _pdfZoomTimer.Stop();
        _pdfZoomTimer.Start();
    }

    // When the reader zooms back out, drop the huge in-memory raster and go
    // back to the normal screen-sized bitmap (which is already on disk).
    private void ReleasePdfHighResWhenZoomedOut()
    {
        var page = CurrentPage;
        if (page.PdfEntry is null || page.PdfImage is null) return;
        if (!_pdfSources.TryGetValue(page.PdfEntry, out var src)) return;

        int desired = DesiredPdfRenderWidth(page);
        if (page.PdfRenderedWidth <= desired) return;
        if (desired > PdfWarmWidth()) return; // still zoomed in

        string key = PdfCacheKey(src, page.PdfPageIndex, desired);
        var bmp = CacheGet(key);
        if (bmp is null) return;
        page.PdfImage.Source = bmp;
        page.PdfRenderedWidth = desired;
    }

    // Keep bitmaps only around the reader; everything else falls back to the
    // white placeholder and is reloaded from disk the moment it is shown.
    private void TrimPdfElementSources()
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (Math.Abs(i - _currentPageIndex) <= 2) continue;
            var p = _pages[i];
            if (p.PdfImage is null) continue;
            if (!IsPdfPlaceholder(p.PdfImage)) p.PdfImage.Source = PdfPlaceholder;
            p.PdfRenderedWidth = 0;
            p.PdfRenderPendingWidth = 0;
            p.PdfRenderToken++;
        }
    }

    // =====================================================================
    // Background pre-renderer: one below-normal thread, nearest pages first
    // =====================================================================
    private void MarkPdfUserActivity()
        => Interlocked.Exchange(ref _pdfUserActiveUntilTicks,
            DateTime.UtcNow.Ticks + TimeSpan.FromMilliseconds(650).Ticks);

    private bool PdfUserIsActive()
        => DateTime.UtcNow.Ticks < Interlocked.Read(ref _pdfUserActiveUntilTicks)
           || Volatile.Read(ref _pdfImmediateRenders) > 0;

    private void StartPdfWarmWorker()
    {
        lock (_pdfWarmLock)
        {
            if (_pdfWarmThread is { IsAlive: true }) return;
            if (_pdfWarmFinished) return;

            if (CountPdfPagesNeedingWarm() == 0)
            {
                _pdfWarmFinished = true;
                HidePdfWarmProgress();
                return;
            }

            _pdfWarmAttempted.Clear();
            _pdfWarmTotal = 0;
            _pdfWarmDone = 0;
            int gen = ++_pdfWarmGeneration;
            var cts = new CancellationTokenSource();
            _pdfWarmCts = cts;

            var th = new Thread(() => PdfWarmLoop(gen, cts.Token))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "Canvaas PDF pre-render"
            };
            _pdfWarmThread = th;
            th.Start();
        }
    }

    private void StopPdfWarmWorker()
    {
        CancellationTokenSource? cts;
        lock (_pdfWarmLock)
        {
            cts = _pdfWarmCts;
            _pdfWarmCts = null;
            _pdfWarmThread = null;
        }
        try { cts?.Cancel(); } catch { }
    }

    private int CountPdfPagesNeedingWarm()
    {
        int width = PdfWarmWidth();
        int n = 0;
        foreach (var p in _pages)
            if (PdfPageNeedsWarm(p, width)) n++;
        return n;
    }

    private bool PdfPageNeedsWarm(NotebookPage p, int width)
    {
        if (p.PdfEntry is null || p.PdfImage is null) return false;
        if (!_pdfSources.TryGetValue(p.PdfEntry, out var src)) return false;
        if (!IsPdfPlaceholder(p.PdfImage) && p.PdfRenderedWidth >= width) return false;

        string key = PdfCacheKey(src, p.PdfPageIndex, width);
        if (_pdfWarmAttempted.Contains(key)) return false;
        try { return !File.Exists(PdfCacheFilePath(key)); }
        catch { return false; }
    }

    private PdfWarmJob? PickNextPdfWarmJob()
    {
        int n = _pages.Count;
        if (n == 0) return null;
        int width = PdfWarmWidth();

        if (_pdfWarmTotal == 0)
        {
            int pending = 0;
            for (int i = 0; i < n; i++)
                if (PdfPageNeedsWarm(_pages[i], width)) pending++;
            _pdfWarmTotal = pending;
            _pdfWarmDone = 0;
        }

        int cur = Math.Clamp(_currentPageIndex, 0, n - 1);
        for (int delta = 1; delta < n; delta++)
        {
            var job = MakeWarmJob(cur + delta, width) ?? MakeWarmJob(cur - delta, width);
            if (job is not null) return job;
        }
        return null;
    }

    private PdfWarmJob? MakeWarmJob(int index, int width)
    {
        if (index < 0 || index >= _pages.Count) return null;
        var p = _pages[index];
        if (p.PdfEntry is null || p.PdfImage is null) return null;
        if (!_pdfSources.TryGetValue(p.PdfEntry, out var src)) return null;
        if (!IsPdfPlaceholder(p.PdfImage) && p.PdfRenderedWidth >= width) return null;

        string key = PdfCacheKey(src, p.PdfPageIndex, width);
        if (_pdfWarmAttempted.Contains(key)) return null;
        if (CacheContains(key)) return null;
        try { if (File.Exists(PdfCacheFilePath(key))) return null; }
        catch { return null; }

        _pdfWarmAttempted.Add(key);
        return new PdfWarmJob { Page = p, Source = src, Width = width, Key = key };
    }

    private void PdfWarmLoop(int gen, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && gen == Volatile.Read(ref _pdfWarmGeneration))
            {
                // Step aside while the pen, mouse wheel or zoom is busy.
                if (PdfUserIsActive()) { Thread.Sleep(120); continue; }

                PdfWarmJob? job = null;
                int done = 0, total = 0;
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (gen != _pdfWarmGeneration) return;
                        job = PickNextPdfWarmJob();
                        done = _pdfWarmDone;
                        total = _pdfWarmTotal;
                    });
                }
                catch { return; }

                if (job is null)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (gen != _pdfWarmGeneration) return;
                            _pdfWarmFinished = true;
                            HidePdfWarmProgress();
                        }));
                    }
                    catch { }
                    return;
                }

                PdfWarmJob j = job;
                int shownDone = done;
                int shownTotal = Math.Max(total, done + 1);
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen == _pdfWarmGeneration) ShowPdfWarmProgress(shownDone, shownTotal);
                    }));
                }
                catch { }

                string cachePath = PdfCacheFilePath(j.Key);
                var bmp = RenderPdfPageAsync(j.Source, j.Page.PdfPageIndex, j.Width, true, ct)
                    .GetAwaiter().GetResult();
                if (bmp is null) continue;
                if (ct.IsCancellationRequested) return;
                WritePdfDiskCache(cachePath, bmp);

                BitmapSource frame = bmp;
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen != _pdfWarmGeneration) return;
                        if (j.Page.PdfEntry is null) return;
                        if (!_pdfSources.TryGetValue(j.Page.PdfEntry, out var live) || !ReferenceEquals(live, j.Source)) return;

                        _pdfWarmDone++;
                        ApplyPdfBitmap(j.Page, j.Key, frame, j.Width, IsPdfPageNearCurrent(j.Page));
                        ShowPdfWarmProgress(_pdfWarmDone, Math.Max(_pdfWarmTotal, _pdfWarmDone));
                    }));
                }
                catch { }
            }
        }
        catch { }
    }

    private void ShowPdfWarmProgress(int done, int total)
    {
        if (PdfWarmBorder is null || PdfWarmText is null) return;
        if (total <= 0) { HidePdfWarmProgress(); return; }
        PdfWarmText.Text = "Preparing pages " + Math.Clamp(done + 1, 1, total) + "/" + total;
        PdfWarmBorder.Visibility = Visibility.Visible;
    }

    private void HidePdfWarmProgress()
    {
        if (PdfWarmBorder is not null) PdfWarmBorder.Visibility = Visibility.Collapsed;
    }

    // =====================================================================
    // Export: make sure an unviewed page exists before drawing it
    // =====================================================================
    private void EnsurePdfPageForExport(NotebookPage page, int width = 1700)
    {
        if (page.PdfEntry is null || page.PdfImage is null) return;
        if (!_pdfSources.TryGetValue(page.PdfEntry, out var src)) return;
        if (!IsPdfPlaceholder(page.PdfImage) && page.PdfImage.Source is BitmapSource current && current.PixelWidth >= width) return;

        string key = PdfCacheKey(src, page.PdfPageIndex, width);
        var bmp = CacheGet(key);
        if (bmp is null)
        {
            string path = PdfCacheFilePath(key);
            bmp = TryReadPdfDiskCache(path);
            if (bmp is null)
            {
                bmp = Task.Run(() => RenderPdfPageAsync(src, page.PdfPageIndex, width, false, CancellationToken.None))
                    .GetAwaiter().GetResult();
                if (bmp is not null) WritePdfDiskCache(path, bmp);
            }
        }
        if (bmp is not null) ApplyPdfBitmap(page, key, bmp, width, true);
    }
}
