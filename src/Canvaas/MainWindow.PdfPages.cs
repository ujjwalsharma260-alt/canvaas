using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
// Lazy PDF pages.
//
// The PDF is embeddable once in the notebook and pages are rasterised only
// when they are shown. A small LRU cache keeps the pages around the reader
// decoded, so a 200 page PDF opens in milliseconds and page turns stay fast.
// =========================================================================
public partial class MainWindow
{
    private sealed class PdfPageSource
    {
        public string EntryName = "";
        public byte[]? Bytes;
        public PdfDocument? Doc;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    private readonly Dictionary<string, PdfPageSource> _pdfSources = new(StringComparer.Ordinal);

    private readonly Dictionary<string, BitmapSource> _pdfPageCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _pdfCacheOrder = new();
    private long _pdfCacheBytes;

    private const long PdfCacheBudgetBytes = 300L * 1024 * 1024;
    private const int PdfCacheMaxPages = 12;

    // Upper bound for an on-screen render, chosen in the Insert PDF dialog.
    private int _pdfMaxRenderWidth = 1600;

    private static readonly int[] PdfWidthBuckets = { 900, 1100, 1400, 1800, 2300, 2900, 3600 };

    // =====================================================================
    // Source bookkeeping
    // =====================================================================
    private void ResetPdfSources()
    {
        foreach (var src in _pdfSources.Values) src.Doc = null;
        _pdfSources.Clear();
        _pdfPageCache.Clear();
        _pdfCacheOrder.Clear();
        _pdfCacheBytes = 0;
    }

    private void RegisterPdfEntryFromZip(ZipArchive zip, string entryName)
    {
        if (_pdfSources.ContainsKey(entryName)) return;
        var entry = zip.GetEntry(entryName);
        if (entry is null) return;
        using var ms = new MemoryStream();
        using (var es = entry.Open()) es.CopyTo(ms);
        _pdfSources[entryName] = new PdfPageSource { EntryName = entryName, Bytes = ms.ToArray() };
    }

    private static async Task<PdfDocument?> LoadPdfDocAsync(PdfPageSource src)
    {
        if (src.Doc is not null) return src.Doc;
        var bytes = src.Bytes;
        if (bytes is null || bytes.Length == 0) return null;

        var ras = new InMemoryRandomAccessStream();
        var writer = new DataWriter(ras);
        try
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
        }
        finally
        {
            try { writer.DetachStream(); } catch { }
            writer.Dispose();
        }
        ras.Seek(0);
        src.Doc = await PdfDocument.LoadFromStreamAsync(ras);
        return src.Doc;
    }

    // =====================================================================
    // Render one page (background safe: call from Task.Run or await freely)
    // =====================================================================
    private static async Task<BitmapSource?> RenderPdfPageAsync(PdfPageSource src, int pageIndex, int width)
    {
        try
        {
            await src.Gate.WaitAsync();
            try
            {
                var doc = await LoadPdfDocAsync(src);
                if (doc is null || doc.PageCount == 0) return null;
                if (pageIndex < 0 || pageIndex >= doc.PageCount) return null;

                using var page = doc.GetPage((uint)pageIndex);
                using var stream = new InMemoryRandomAccessStream();
                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Clamp(width, 200, 4000),
                    BackgroundColor = global::Windows.UI.Color.FromArgb(255, 255, 255, 255)
                };
                await page.RenderToStreamAsync(stream, options);

                using var input = stream.GetInputStreamAt(0);
                using var reader = new DataReader(input);
                await reader.LoadAsync((uint)stream.Size);
                var bytes = new byte[stream.Size];
                reader.ReadBytes(bytes);

                // Decoded here, on the worker thread, so the UI never stalls.
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            finally
            {
                src.Gate.Release();
            }
        }
        catch
        {
            return null;
        }
    }

    // =====================================================================
    // LRU cache
    // =====================================================================
    private static long EstimateBitmapBytes(BitmapSource b)
    {
        try { return (long)b.PixelWidth * b.PixelHeight * 4L; }
        catch { return 4L * 1024 * 1024; }
    }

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
    // What resolution does the visible page need right now?
    // =====================================================================
    private int DesiredPdfRenderWidth(NotebookPage page)
    {
        double dpi = 1.0;
        try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }

        double imageWidth = page.PdfImage is { Width: > 0 } img ? img.Width : page.WorldWidth;
        double needed = imageWidth * Math.Max(1.0, _viewZoom) * dpi;

        int max = Math.Max(900, _pdfMaxRenderWidth);
        int result = max;
        foreach (var bucket in PdfWidthBuckets)
        {
            int candidate = Math.Min(bucket, max);
            if (candidate >= needed) { result = candidate; break; }
        }
        return Math.Max(600, result);
    }

    // =====================================================================
    // Public-to-the-rest-of-the-app entry points
    // =====================================================================
    private void EnsurePdfPageRendered(NotebookPage page)
    {
        if (page.PdfEntry is null || page.PdfImage is null) return;
        if (!_pdfSources.TryGetValue(page.PdfEntry, out var src)) return;

        int width = DesiredPdfRenderWidth(page);
        if (page.PdfRenderedWidth >= width && page.PdfImage.Source is not null) return;

        string key = page.PdfEntry + "#" + page.PdfPageIndex + "#" + width;
        var cached = CacheGet(key);
        if (cached is not null)
        {
            page.PdfImage.Source = cached;
            page.PdfRenderedWidth = width;
            return;
        }

        int token = ++page.PdfRenderToken;
        _ = RenderAndApplyAsync(page, src, width, key, token);
    }

    private async Task RenderAndApplyAsync(NotebookPage page, PdfPageSource src, int width, string key, int token)
    {
        // Task.Run keeps every await (render + decode + freeze) on the pool,
        // so the UI thread is never blocked by a PDF page.
        var bmp = await Task.Run(() => RenderPdfPageAsync(src, page.PdfPageIndex, width));
        if (bmp is null || page.PdfRenderToken != token) return;
        // Notebook may have been closed/reopened while this was rendering.
        if (page.PdfEntry is null || !_pdfSources.TryGetValue(page.PdfEntry, out var live) || !ReferenceEquals(live, src)) return;
        CachePut(key, bmp);
        if (page.PdfImage is not null)
        {
            page.PdfImage.Source = bmp;
            page.PdfRenderedWidth = width;
        }
    }

    // Zooming re-rasterises the visible page at a sharper resolution, but only
    // once the gesture has settled — pinch-zoom must not queue a render per tick.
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
                if (_pages.Count > 0) EnsurePdfPageRendered(CurrentPage);
            };
        }
        _pdfZoomTimer.Stop();
        _pdfZoomTimer.Start();
    }

    // Only pages near the reader keep a decoded bitmap in their Image element.
    // Everything else is dropped; the LRU cache still holds the pixels, so
    // going back is an instant cache hit and a 200 page PDF stays ~100 MB.
    private void TrimPdfElementSources()
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (Math.Abs(i - _currentPageIndex) <= 2) continue;
            var p = _pages[i];
            if (p.PdfImage is null) continue;
            if (p.PdfImage.Source is not null) p.PdfImage.Source = null;
            p.PdfRenderedWidth = 0;
        }
    }

    private void PrefetchPdfNeighbors()
    {
        if (_pages.Count == 0) return;
        foreach (int delta in s_neighborDeltas)
        {
            int i = _currentPageIndex + delta;
            if (i < 0 || i >= _pages.Count) continue;
            var p = _pages[i];
            if (p.PdfEntry is null || p.PdfImage is null) continue;
            if (p.PdfImage.Source is not null) continue;
            if (!_pdfSources.TryGetValue(p.PdfEntry, out var src)) continue;

            int width = DesiredPdfRenderWidth(p);
            string key = p.PdfEntry + "#" + p.PdfPageIndex + "#" + width;
            var cached = CacheGet(key);
            if (cached is not null)
            {
                p.PdfImage.Source = cached;
                p.PdfRenderedWidth = width;
                continue;
            }
            int token = ++p.PdfRenderToken;
            _ = RenderAndApplyAsync(p, src, width, key, token);
        }
    }

    private static readonly int[] s_neighborDeltas = { 1, 2, -1 };

    // Blocking render used only while exporting PNG/PDF. Runs on the thread
    // pool so it can never deadlock against the UI dispatcher.
    private void EnsurePdfPageForExport(NotebookPage page, int width = 1500)
    {
        if (page.PdfEntry is null || page.PdfImage is null) return;
        if (!_pdfSources.TryGetValue(page.PdfEntry, out var src)) return;
        if (page.PdfImage.Source is BitmapSource current && current.PixelWidth * 10 >= width * 9) return;

        string key = page.PdfEntry + "#" + page.PdfPageIndex + "#" + width;
        var bmp = CacheGet(key);
        if (bmp is null)
        {
            bmp = Task.Run(() => RenderPdfPageAsync(src, page.PdfPageIndex, width)).GetAwaiter().GetResult();
            if (bmp is not null) CachePut(key, bmp);
        }
        if (bmp is not null)
        {
            page.PdfImage.Source = bmp;
            page.PdfRenderedWidth = width;
        }
    }
}
