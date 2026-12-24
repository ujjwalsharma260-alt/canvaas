#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Canvaas;

// Debug-only self-benchmark. Run the Debug exe with:
//   Canvaas.exe --perf-bench C:\path\perf-log.txt
// It builds a heavy synthetic page and measures pan frames, selection-drag
// frames and PDF render times, writes the numbers and exits.
public partial class MainWindow
{
    private static string? GetPerfBenchOutPath()
    {
        var args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], "--perf-bench", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private static readonly string? s_perfBenchOutPath = GetPerfBenchOutPath();
    private static readonly bool s_perfBenchSoft = Array.Exists(
        Environment.GetCommandLineArgs(),
        a => string.Equals(a, "--perf-soft", StringComparison.OrdinalIgnoreCase));

    private const int PerfStrokeCount = 2000;
    private const int PerfImageCount = 6;
    private const int PerfTextCount = 4;
    private const int PerfFrames = 30;
    private const int PerfRasterFrames = 10;

    private async Task RunPerfBenchAsync(string outPath)
    {
        PerfDebug.SetDumpPath(outPath);
        PerfDebug.Reset();
        try
        {
            await Task.Delay(350);
            HideLibrary();

            string info = "Canvaas perf bench | " + Environment.OSVersion.VersionString +
                          " | cores=" + Environment.ProcessorCount +
                          " | Framework=" + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription +
                          " | Debug=" + true.ToString() + " | SoftRender=" + s_perfBenchSoft +
                          " | RenderTier=" + (RenderCapability.Tier >> 16);
            File.AppendAllText(outPath, info + Environment.NewLine, Encoding.UTF8);
            PerfDebug.Add("env-cores", Environment.ProcessorCount);

            MeasureStrokeOptimization();
            await MeasureImageMicroAsync();

            SetupPerfPage();
            SetPerfView(0, 0, 1.0);
            await NextFrameAsync();
            await NextFrameAsync();

            await MeasurePanFramesAsync();
            await MeasureSelectionDragFramesAsync();
            await MeasureLassoSelectionAsync();
            await MeasureAutosaveAsync(outPath);
            await MeasurePdfAsync(outPath);

            PerfDebug.Dump("BENCH");
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(outPath, "BENCH ERROR: " + ex + Environment.NewLine + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
        finally
        {
            try { Application.Current.Shutdown(0); } catch { Environment.Exit(0); }
        }
    }

    private void MeasureStrokeOptimization()
    {
        if (InkArea is null) return;
        var raw = new StylusPointCollection();
        for (int i = 0; i < 160; i++)
        {
            double t = i / 159.0;
            double x = 100 + t * 400;
            double y = 300 + 60 * Math.Sin(t * Math.PI * 4) + 15 * Math.Sin(t * Math.PI * 17);
            raw.Add(new StylusPoint((float)x, (float)y, 0.5f));
        }
        var da = new DrawingAttributes { Width = 2.5, Height = 2.5, FitToCurve = false };
        var stroke = new Stroke(raw, da);
        int oldCount = EstimateOldSmoothedPointCount(raw);
        _applyingHistory = true;
        InkArea.Strokes.Add(stroke);
        _applyingHistory = false;
        var sw = Stopwatch.StartNew();
        SmoothCompletedStroke(stroke);
        sw.Stop();
        int newCount = 0;
        foreach (var s in InkArea.Strokes)
            if (s.DrawingAttributes.Width == 2.5 && s.StylusPoints.Count > 0 && Math.Abs(s.StylusPoints[0].X - 100) < 1)
                newCount = s.StylusPoints.Count;
        PerfDebug.Add("stroke-raw-points", raw.Count);
        PerfDebug.Add("stroke-old-smoothed-points", oldCount);
        PerfDebug.Add("stroke-new-smoothed-points", newCount);
        PerfDebug.Add("stroke-smooth-ms", sw.Elapsed.TotalMilliseconds);
        _applyingHistory = true;
        InkArea.Strokes.Clear();
        _applyingHistory = false;
        _undo.Clear();
        _redo.Clear();

        // High-zoom check: a small on-screen circle drawn at 4000% must keep
        // enough points to stay a smooth curve rather than a polygon.
        double savedZoom = _viewZoom;
        _viewZoom = 40.0;
        var circleRaw = new StylusPointCollection();
        const int circleSamples = 64;
        const double cx = 900, cy = 900, radius = 5.0; // 400 screen px across at 40x
        for (int i = 0; i < circleSamples; i++)
        {
            double t = 2.0 * Math.PI * i / circleSamples;
            circleRaw.Add(new StylusPoint((float)(cx + radius * Math.Cos(t)), (float)(cy + radius * Math.Sin(t)), 0.5f));
        }
        var circleStroke = new Stroke(circleRaw, da);
        _applyingHistory = true;
        InkArea.Strokes.Add(circleStroke);
        _applyingHistory = false;
        var swHi = Stopwatch.StartNew();
        SmoothCompletedStroke(circleStroke);
        swHi.Stop();
        int circleNewCount = 0;
        foreach (var s in InkArea.Strokes)
            if (s.StylusPoints.Count > 0 && Math.Abs(s.StylusPoints[0].X - (cx + radius)) < 1)
                circleNewCount = s.StylusPoints.Count;
        _viewZoom = savedZoom;
        PerfDebug.Add("stroke-hizoom-points", circleNewCount);
        PerfDebug.Add("stroke-hizoom-ms", swHi.Elapsed.TotalMilliseconds);
        _applyingHistory = true;
        InkArea.Strokes.Clear();
        _applyingHistory = false;
        _undo.Clear();
        _redo.Clear();
    }

    // Same math as the old SmoothCompletedStroke densifier, only counting points.
    private static int EstimateOldSmoothedPointCount(StylusPointCollection pts)
    {
        int n = pts.Count;
        if (n < 3) return n;
        var rawX = new double[n]; var rawY = new double[n];
        for (int i = 0; i < n; i++) { rawX[i] = pts[i].X; rawY[i] = pts[i].Y; }
        var sx = new double[n]; var sy = new double[n];
        sx[0] = rawX[0]; sy[0] = rawY[0];
        sx[n - 1] = rawX[n - 1]; sy[n - 1] = rawY[n - 1];
        for (int i = 1; i < n - 1; i++)
        {
            sx[i] = (rawX[i - 1] + rawX[i] + rawX[i + 1]) / 3.0;
            sy[i] = (rawY[i - 1] + rawY[i] + rawY[i + 1]) / 3.0;
        }
        int count = 1;
        for (int i = 0; i < n - 1; i++)
        {
            double dx = sx[i + 1] - sx[i], dy = sy[i + 1] - sy[i];
            double segLen = Math.Sqrt(dx * dx + dy * dy);
            int subdiv = Math.Max(1, (int)Math.Ceiling(segLen / 1.2));
            if (subdiv > 500) subdiv = 500;
            count += subdiv;
            if (count >= 6000) { count = 6000; break; }
        }
        return count;
    }

    private async Task MeasureImageMicroAsync()
    {
        await Task.Yield();
        var big = CreatePerfBitmap(3000, 2000, 777);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(big));
        using var msOut = new MemoryStream();
        enc.Save(msOut);
        byte[] png = msOut.ToArray();
        PerfDebug.Add("image-png-kilobytes", png.Length / 1024.0);

        var sw = Stopwatch.StartNew();
        var full = new BitmapImage();
        full.BeginInit();
        full.CacheOption = BitmapCacheOption.OnLoad;
        full.StreamSource = new MemoryStream(png);
        full.EndInit();
        full.Freeze();
        sw.Stop();
        PerfDebug.Add("image-full-decode-ms", sw.Elapsed.TotalMilliseconds);

        int target = DisplayImageTargetFor(400, 400);
        int ow, oh;
        BitmapSource display;
        sw.Restart();
        using (var ms = new MemoryStream(png, writable: false))
            display = LoadImageFromStream(ms, target, out ow, out oh);
        sw.Stop();
        PerfDebug.Add("image-display-decode-ms", sw.Elapsed.TotalMilliseconds);
        PerfDebug.Add("image-full-width", full.PixelWidth);
        PerfDebug.Add("image-display-width", display.PixelWidth);
        PerfDebug.Add("image-full-megapixels", full.PixelWidth * full.PixelHeight / 1_000_000.0);
        PerfDebug.Add("image-display-megapixels", display.PixelWidth * display.PixelHeight / 1_000_000.0);

        PngCache.AddOrUpdate(display, png);
        var again = EncodePng(display);
        PerfDebug.Add("image-save-keeps-original", again.Length == png.Length ? 1 : 0);
    }

    private void SetPerfView(double panX, double panY, double zoom)
    {
        _viewZoom = zoom;
        _viewPanX = panX;
        _viewPanY = panY;
        if (ViewTransform is not null)
            ViewTransform.Matrix = new Matrix(_viewZoom, 0, 0, _viewZoom, _viewPanX, _viewPanY);
        SaveCurrentViewToPage();
        UpdatePageBackground();
    }

    private static Task NextFrameAsync()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? h = null;
        h = (s, e) =>
        {
            CompositionTarget.Rendering -= h;
            tcs.TrySetResult(true);
        };
        CompositionTarget.Rendering += h;
        return AwaitFrameWithTimeout(tcs.Task, h);
    }

    private static async Task AwaitFrameWithTimeout(Task frameTask, EventHandler h)
    {
        var delay = Task.Delay(1500);
        var done = await Task.WhenAny(frameTask, delay);
        if (done != frameTask)
        {
            CompositionTarget.Rendering -= h;
        }
    }

    private static BitmapSource CreatePerfBitmap(int w, int h, int seed)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var rnd = new Random(seed);
            var bg = new LinearGradientBrush(
                Color.FromRgb((byte)rnd.Next(80, 240), (byte)rnd.Next(80, 240), (byte)rnd.Next(80, 240)),
                Color.FromRgb((byte)rnd.Next(80, 240), (byte)rnd.Next(80, 240), (byte)rnd.Next(80, 240)), 35);
            dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
            for (int i = 0; i < 40; i++)
            {
                var c = Color.FromArgb((byte)rnd.Next(90, 220), (byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256));
                dc.DrawEllipse(new SolidColorBrush(c), null,
                    new Point(rnd.Next(w), rnd.Next(h)), rnd.Next(20, 120), rnd.Next(20, 120));
            }
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private void SetupPerfPage()
    {
        if (InkArea is null) return;

        _applyingHistory = true;
        try
        {
            InkArea.Strokes.Clear();
            InkArea.Children.Clear();
            CurrentPage.Elements.Clear();
            _collapsedGroups.Clear();
            _selectedElements.Clear();

            CurrentPage.WorldWidth = 1400;
            CurrentPage.WorldHeight = 900;
            CurrentPage.Template = PageTemplate.Blank;
            CurrentPage.Paper = PaperStyle.White;
            CurrentPage.BackgroundColor = Colors.White;
            CurrentPage.PdfEntry = null;
            CurrentPage.PdfImage = null;

            var rnd = new Random(12345);
            var allStrokes = new StrokeCollection();
            for (int s = 0; s < PerfStrokeCount; s++)
            {
                var pts = new StylusPointCollection();
                double cx = rnd.NextDouble() * 1320 + 20;
                double cy = rnd.NextDouble() * 820 + 20;
                double angle = rnd.NextDouble() * Math.PI * 2;
                int count = 18 + rnd.Next(8);
                for (int k = 0; k < count; k++)
                {
                    angle += (rnd.NextDouble() - 0.5) * 1.1;
                    cx += Math.Cos(angle) * 3.0;
                    cy += Math.Sin(angle) * 3.0;
                    pts.Add(new StylusPoint((float)cx, (float)cy, (float)(0.55 + rnd.NextDouble() * 0.45)));
                }
                var da = new DrawingAttributes
                {
                    Color = Color.FromRgb((byte)rnd.Next(10, 80), (byte)rnd.Next(10, 80), (byte)rnd.Next(10, 80)),
                    Width = 2.5, Height = 2.5, FitToCurve = false, IgnorePressure = false
                };
                allStrokes.Add(new Stroke(pts, da));
            }
            InkArea.Strokes.Add(allStrokes);

            for (int i = 0; i < PerfImageCount; i++)
            {
                var bmp = CreatePerfBitmap(1200, 800, 100 + i);
                var img = new Image
                {
                    Source = bmp, Width = 240, Height = 160, Stretch = Stretch.Uniform
                };
                InkCanvas.SetLeft(img, 30 + i * 190);
                InkCanvas.SetTop(img, 540 + (i % 2) * 120);
                InkArea.Children.Add(img);
                CurrentPage.Elements.Add(img);
            }

            for (int i = 0; i < PerfTextCount; i++)
            {
                var tb = new TextBox
                {
                    Text = "Benchmark note " + (i + 1) + ": the quick brown fox jumps over the lazy dog.",
                    AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                    FontSize = 18, Width = 260, MinHeight = 32,
                    Padding = new Thickness(4, 2, 4, 2),
                    Background = Brushes.Transparent,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(80, 26, 115, 232)),
                    BorderThickness = new Thickness(1)
                };
                InkCanvas.SetLeft(tb, 30 + i * 300);
                InkCanvas.SetTop(tb, 20 + (i % 2) * 70);
                InkArea.Children.Add(tb);
                CurrentPage.Elements.Add(tb);
            }
        }
        finally
        {
            _applyingHistory = false;
        }

        _undo.Clear();
        _redo.Clear();
        _dirty = false;
        UpdateTitle();
        ClearElementSelection();
        InkArea.Select(new StrokeCollection());
        ApplyWorldSizeToCanvas();
        UpdatePageBackground();
        UpdateLayout();
    }

    private double RasterizeHostMs()
    {
        if (CanvasHostBorder is null) return 0;
        int w = Math.Max(1, (int)Math.Ceiling(CanvasHostBorder.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(CanvasHostBorder.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var sw = Stopwatch.StartNew();
        rtb.Render(CanvasHostBorder);
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds;
    }

    private async Task MeasurePanFramesAsync()
    {
        if (CanvasHostBorder is null || InkArea is null) return;
        _tool = ToolMode.Hand;
        ClearElementSelection();
        InkArea.Select(new StrokeCollection());
        SetPerfView(0, 0, 1.0);
        await NextFrameAsync();
        await NextFrameAsync();

        var swStart = Stopwatch.StartNew();
        BeginPanAt(new Point(600, 400));
        if (_panning) { } // starts panning without capture (bench only)
        PerfDebug.Add("pan-start", swStart.Elapsed.TotalMilliseconds);

        var total = Stopwatch.StartNew();
        double prev = total.Elapsed.TotalMilliseconds;
        for (int i = 1; i <= PerfFrames; i++)
        {
            double x = 600 + 90 * Math.Sin(i * 0.35);
            double y = 400 + 55 * Math.Cos(i * 0.35);
            var step = Stopwatch.StartNew();
            PanTo(new Point(x, y));
            step.Stop();
            PerfDebug.Add("pan-input", step.Elapsed.TotalMilliseconds);

            await NextFrameAsync();
            double now = total.Elapsed.TotalMilliseconds;
            PerfDebug.Add("pan-frame-interval", now - prev);
            prev = now;
        }

        for (int i = 1; i <= PerfRasterFrames; i++)
        {
            double x = 600 + 90 * Math.Sin((i + PerfFrames) * 0.35);
            double y = 400 + 55 * Math.Cos((i + PerfFrames) * 0.35);
            PanTo(new Point(x, y));
            PerfDebug.Add("pan-raster-fullframe", RasterizeHostMs());
            await NextFrameAsync();
        }

        var swEnd = Stopwatch.StartNew();
        EndPan();
        PerfDebug.Add("pan-end", swEnd.Elapsed.TotalMilliseconds);
        SetPerfView(0, 0, 1.0);
        await NextFrameAsync();
    }

    private async Task MeasureSelectionDragFramesAsync()
    {
        if (InkArea is null || CanvasHost is null) return;

        _tool = ToolMode.Lasso;
        InkArea.EditingMode = InkCanvasEditingMode.None;
        ClearElementSelection();
        await NextFrameAsync();

        // Select a large subset: 400 strokes spread over the page + 4 images + 2 text boxes.
        var subset = new StrokeCollection();
        int taken = 0;
        foreach (var s in InkArea.Strokes)
        {
            if (taken >= 400) break;
            if (taken % 1 == 0) subset.Add(s);
            taken++;
        }
        InkArea.Select(subset);
        _selectedElements.Clear();
        var images = InkArea.Children.OfType<Image>().Take(4).Cast<UIElement>().ToList();
        var boxes = InkArea.Children.OfType<TextBox>().Take(2).Cast<UIElement>().ToList();
        foreach (var el in images) _selectedElements.Add(el);
        foreach (var el in boxes) _selectedElements.Add(el);
        UpdateElementSelectionVisuals();
        RebuildResizeHandles();
        await NextFrameAsync();

        int strokesBeforeDrag = InkArea.Strokes.Count;
        var allBoundsBefore = InkArea.Strokes.GetBounds();
        var start = Stopwatch.StartNew();
        StartSelectionDrag(new Point(100, 100));
        PerfDebug.Add("drag-start", start.Elapsed.TotalMilliseconds);
        await NextFrameAsync();
        PerfDebug.Add("drag-bitmap-present", _strokeDragImage is not null ? 1 : 0);
        PerfDebug.Add("drag-hidden-elements", _selectedElements.Count(e => e is UIElement u && u.Visibility != Visibility.Visible));
        PerfDebug.Add("drag-strokes-in-inkarea", InkArea.Strokes.Count);

        var beforePos = _selectedElements.ToDictionary(e => e, e => (InkCanvas.GetLeft((FrameworkElement)e), InkCanvas.GetTop((FrameworkElement)e)));

        var total = Stopwatch.StartNew();
        double prev = total.Elapsed.TotalMilliseconds;
        for (int i = 1; i <= PerfFrames; i++)
        {
            double dx = 55 * Math.Sin(i * 0.33);
            double dy = 35 * Math.Sin(i * 0.27);
            var step = Stopwatch.StartNew();
            UpdateSelectionDrag(dx, dy);
            step.Stop();
            PerfDebug.Add("drag-input", step.Elapsed.TotalMilliseconds);

            await NextFrameAsync();
            double now = total.Elapsed.TotalMilliseconds;
            PerfDebug.Add("drag-frame-interval", now - prev);
            prev = now;
        }

        for (int i = 1; i <= PerfRasterFrames; i++)
        {
            double dx = 55 * Math.Sin((i + PerfFrames) * 0.33);
            double dy = 35 * Math.Sin((i + PerfFrames) * 0.27);
            UpdateSelectionDrag(dx, dy);
            PerfDebug.Add("drag-raster-fullframe", RasterizeHostMs());
            await NextFrameAsync();
        }

        var endSw = Stopwatch.StartNew();
        int undoBefore = _undo.Count;
        EndSelectionDrag();
        PerfDebug.Add("drag-end", endSw.Elapsed.TotalMilliseconds);

        // Behaviour checks: real elements moved, history recorded, undo/redo restores.
        int moved = 0;
        foreach (var kv in beforePos)
        {
            var fe = (FrameworkElement)kv.Key;
            if (Math.Abs(InkCanvas.GetLeft(fe) - kv.Value.Item1) > 0.5 || Math.Abs(InkCanvas.GetTop(fe) - kv.Value.Item2) > 0.5)
                moved++;
        }
        PerfDebug.Add("drag-moved-elements", moved);
        PerfDebug.Add("drag-undo-added", _undo.Count - undoBefore);
        PerfDebug.Add("drag-bitmap-removed", _strokeDragImage is null ? 1 : 0);
        int visibleHidden = _selectedElements.Count(e => e is UIElement u && u.Visibility != Visibility.Visible);
        PerfDebug.Add("drag-still-hidden-elements", visibleHidden);
        PerfDebug.Add("drag-strokes-restored", InkArea.Strokes.Count == strokesBeforeDrag ? 1 : 0);

        if (_undo.Count > 0)
        {
            var change = _undo.Pop();
            ReverseChange(change);
            _redo.Push(change);
            bool restored = true;
            foreach (var kv in beforePos)
            {
                var fe = (FrameworkElement)kv.Key;
                if (Math.Abs(InkCanvas.GetLeft(fe) - kv.Value.Item1) > 0.5 || Math.Abs(InkCanvas.GetTop(fe) - kv.Value.Item2) > 0.5)
                    restored = false;
            }
            PerfDebug.Add("undo-restored-elements", restored ? 1 : 0);
            var allBoundsAfterUndo = InkArea.Strokes.GetBounds();
            bool strokesRestored = Math.Abs(allBoundsAfterUndo.Left - allBoundsBefore.Left) < 0.5 &&
                                   Math.Abs(allBoundsAfterUndo.Top - allBoundsBefore.Top) < 0.5 &&
                                   Math.Abs(allBoundsAfterUndo.Right - allBoundsBefore.Right) < 0.5 &&
                                   Math.Abs(allBoundsAfterUndo.Bottom - allBoundsBefore.Bottom) < 0.5;
            PerfDebug.Add("undo-restored-strokes", strokesRestored ? 1 : 0);

            var redone = _redo.Pop();
            ForwardChange(redone);
            _undo.Push(redone);
            PerfDebug.Add("redo-strokes-restored", InkArea.Strokes.Count == strokesBeforeDrag ? 1 : 0);
        }

        ClearElementSelection();
        InkArea.Select(new StrokeCollection());
        await NextFrameAsync();
    }

    private async Task MeasureLassoSelectionAsync()
    {
        if (InkArea is null) return;
        SetPerfView(0, 0, 1.0);
        _tool = ToolMode.Lasso;
        InkArea.EditingMode = InkCanvasEditingMode.None;
        ClearElementSelection();
        InkArea.Select(new StrokeCollection());
        await NextFrameAsync();

        var poly = new List<Point>
        {
            new(60, 60), new(760, 90), new(880, 420),
            new(700, 820), new(300, 760), new(80, 520)
        };
        var geometry = new StreamGeometry();
        using (var gc = geometry.Open())
        {
            gc.BeginFigure(poly[0], true, true);
            for (int i = 1; i < poly.Count; i++) gc.LineTo(poly[i], true, false);
        }
        geometry.Freeze();

        // Old brute-force scan (what EndLasso used to do): every stroke's
        // bounds centre tested against the lasso polygon.
        int oldSelected = 0;
        for (int run = 0; run < 5; run++)
        {
            var sw = Stopwatch.StartNew();
            int count = 0;
            foreach (var s in InkArea.Strokes)
            {
                var b = s.GetBounds();
                var center = new Point(b.X + b.Width / 2.0, b.Y + b.Height / 2.0);
                if (geometry.FillContains(center)) count++;
            }
            sw.Stop();
            PerfDebug.Add("lasso-old-scan-ms", sw.Elapsed.TotalMilliseconds);
            if (run == 0) oldSelected = count;
        }

        // Time the grid query + hit test alone (same work as old scan above).
        var polyBounds = Rect.Empty;
        foreach (var p in poly) polyBounds.Union(p);
        RebuildStrokeGrid();
        int indexedCount = 0;
        for (int run = 0; run < 5; run++)
        {
            var sw = Stopwatch.StartNew();
            int count = 0;
            foreach (var s in GetStrokeCandidates(polyBounds))
            {
                if (_strokeGridIndex.TryGetValue(s, out var entry) && geometry.FillContains(entry.Center))
                    count++;
            }
            sw.Stop();
            PerfDebug.Add("lasso-indexed-hit-ms", sw.Elapsed.TotalMilliseconds);
            if (run == 0) indexedCount = count;
        }
        PerfDebug.Add("lasso-indexed-hit-same", indexedCount == oldSelected ? 1 : 0);

        // Typical small lasso around a few words: the grid should win clearly.
        var smallPoly = new List<Point>
        {
            new(220, 220), new(360, 230), new(380, 340), new(260, 360), new(210, 300)
        };
        var smallGeo = new StreamGeometry();
        using (var gc = smallGeo.Open())
        {
            gc.BeginFigure(smallPoly[0], true, true);
            for (int i = 1; i < smallPoly.Count; i++) gc.LineTo(smallPoly[i], true, false);
        }
        smallGeo.Freeze();
        var smallBounds = Rect.Empty;
        foreach (var p in smallPoly) smallBounds.Union(p);
        int smallOld = 0;
        for (int run = 0; run < 5; run++)
        {
            var sw = Stopwatch.StartNew();
            int count = 0;
            foreach (var s in InkArea.Strokes)
            {
                var b = s.GetBounds();
                var center = new Point(b.X + b.Width / 2.0, b.Y + b.Height / 2.0);
                if (smallGeo.FillContains(center)) count++;
            }
            sw.Stop();
            PerfDebug.Add("lasso-small-old-scan-ms", sw.Elapsed.TotalMilliseconds);
            if (run == 0) smallOld = count;
        }
        int smallIndexed = 0;
        for (int run = 0; run < 5; run++)
        {
            var sw = Stopwatch.StartNew();
            int count = 0;
            foreach (var s in GetStrokeCandidates(smallBounds))
            {
                if (_strokeGridIndex.TryGetValue(s, out var entry) && smallGeo.FillContains(entry.Center))
                    count++;
            }
            sw.Stop();
            PerfDebug.Add("lasso-small-indexed-hit-ms", sw.Elapsed.TotalMilliseconds);
            if (run == 0) smallIndexed = count;
        }
        PerfDebug.Add("lasso-small-old-selected", smallOld);
        PerfDebug.Add("lasso-small-new-selected", smallIndexed);
        PerfDebug.Add("lasso-small-same-result", smallOld == smallIndexed ? 1 : 0);

        // Warm up the grid index once, then time the real EndLasso path.
        RunPerfLasso(poly);
        ClearElementSelection();
        InkArea.Select(new StrokeCollection());
        await NextFrameAsync();
        int newSelected = 0;
        for (int run = 0; run < 5; run++)
        {
            var sw = Stopwatch.StartNew();
            RunPerfLasso(poly);
            sw.Stop();
            PerfDebug.Add("lasso-indexed-end-ms", sw.Elapsed.TotalMilliseconds);
            if (run == 0) newSelected = InkArea.GetSelectedStrokes().Count;
            ClearElementSelection();
            InkArea.Select(new StrokeCollection());
        }
        PerfDebug.Add("lasso-old-selected", oldSelected);
        PerfDebug.Add("lasso-new-selected", newSelected);
        PerfDebug.Add("lasso-same-result", oldSelected == newSelected ? 1 : 0);
        await NextFrameAsync();
    }

    private void RunPerfLasso(List<Point> screenPoints)
    {
        if (CanvasHost is null) return;
        _lassoActive = true;
        _lassoPointsScreen.Clear();
        _lassoPointsScreen.AddRange(screenPoints);
        EndLasso();
    }

    private async Task MeasureAutosaveAsync(string outPath)
    {
        await NextFrameAsync();
        string dir = Path.GetDirectoryName(outPath) ?? Path.GetTempPath();
        string target = Path.Combine(dir, "bench-autosave.canvaas");
        string tempPath = target + ".tmp";

        // New autosave path: snapshot on the UI thread, zip+flush on a worker.
        var sw = Stopwatch.StartNew();
        var snapshot = BuildSaveSnapshot();
        sw.Stop();
        double snapshotMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        try
        {
            await Task.Run(() =>
            {
                WriteSaveSnapshot(snapshot, tempPath);
                ForceFlushToDisk(tempPath);
                File.Move(tempPath, target, true);
            });
        }
        catch { }
        sw.Stop();
        double writeMs = sw.Elapsed.TotalMilliseconds;

        bool ok = false;
        int entries = 0;
        int inkStrokes = -1;
        try
        {
            using var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read);
            entries = zip.Entries.Count;
            ok = zip.GetEntry("manifest.json") is not null;
            var inkEntry = zip.GetEntry(string.Format(PageEntryFormat, 0));
            if (inkEntry is not null)
            {
                using var inkStream = inkEntry.Open();
                using var inkBuffer = new MemoryStream();
                inkStream.CopyTo(inkBuffer);
                inkBuffer.Position = 0;
                inkStrokes = new StrokeCollection(inkBuffer).Count;
            }
        }
        catch { }

        PerfDebug.Add("autosave-snapshot-ui-ms", snapshotMs);
        PerfDebug.Add("autosave-write-bg-ms", writeMs);
        PerfDebug.Add("autosave-total-ms", snapshotMs + writeMs);
        PerfDebug.Add("autosave-ui-blocking-ms", snapshotMs);
        PerfDebug.Add("autosave-zip-ok", ok ? 1 : 0);
        PerfDebug.Add("autosave-zip-entries", entries);
        PerfDebug.Add("autosave-ink-strokes", inkStrokes);
        PerfDebug.Add("autosave-ink-ok", inkStrokes == PerfStrokeCount ? 1 : 0);
        try { File.Delete(target); } catch { }
        await NextFrameAsync();
    }

    private async Task MeasurePdfAsync(string outPath)
    {
        int pageCount = 12;
        byte[] pdfBytes = BuildTestPdfBytes(pageCount);
        var src = new PdfPageSource
        {
            EntryName = "bench.pdf",
            Bytes = pdfBytes,
            Hash = ComputePdfHash(pdfBytes)
        };

        var sw = Stopwatch.StartNew();
        var sizes = await Task.Run(() => GetPdfPageSizes(src));
        PerfDebug.Add("pdf-load-document", sw.Elapsed.TotalMilliseconds);
        if (sizes is null || sizes.Count == 0)
        {
            File.AppendAllText(outPath, "PDF load failed\n");
            return;
        }
        PerfDebug.Add("pdf-page-count", sizes.Count);

        foreach (int width in new[] { 900, 1200, 1700, 2200 })
        {
            for (int p = 0; p < 3; p++)
            {
                int page = p;
                var w = Stopwatch.StartNew();
                var bmp = await Task.Run(() => RenderPdfPage(src, page, width, CancellationToken.None));
                w.Stop();
                PerfDebug.Add("pdf-render-w" + width, w.Elapsed.TotalMilliseconds);
                if (bmp is null) File.AppendAllText(outPath, $"PDF render null width={width} page={page}\n");
                if (width == 1700 && page == 0 && bmp is not null)
                {
                    // Colour sanity check: the test page has a light blue
                    // rectangle (237, 245, 255) inside the white margin.
                    var px = new byte[4];
                    int sx = (int)(bmp.PixelWidth * 0.25), sy = (int)(bmp.PixelHeight * 0.25);
                    bmp.CopyPixels(new Int32Rect(sx, sy, 1, 1), px, 4, 0);
                    PerfDebug.Add("pdf-pixel-b", px[0]);
                    PerfDebug.Add("pdf-pixel-g", px[1]);
                    PerfDebug.Add("pdf-pixel-r", px[2]);
                    PerfDebug.Add("pdf-pixel-a", px[3]);
                    PerfDebug.Add("pdf-color-ok", (px[2] >= 230 && px[2] <= 242 && px[1] >= 240 && px[1] <= 250 && px[0] >= 250) ? 1 : 0);
                }
            }
        }

        // Low-res preview + sharp pass, the path a newly opened page takes.
        {
            var w = Stopwatch.StartNew();
            var preview = await Task.Run(() => RenderPdfPage(src, 1, PdfPreviewWidth, CancellationToken.None));
            w.Stop();
            PerfDebug.Add("pdf-preview-first-pass", w.Elapsed.TotalMilliseconds);
            var w2 = Stopwatch.StartNew();
            var sharp = await Task.Run(() => RenderPdfPage(src, 1, 1700, CancellationToken.None));
            w2.Stop();
            PerfDebug.Add("pdf-preview-sharp-pass", w2.Elapsed.TotalMilliseconds);
            if (preview is null || sharp is null) File.AppendAllText(outPath, "PDF preview path failed\n");
        }

        // Disk cache write/read timing (same code the app uses).
        string cacheDir = Path.Combine(Path.GetDirectoryName(outPath) ?? Path.GetTempPath(), "bench.pdfcache");
        try { Directory.CreateDirectory(cacheDir); } catch { }
        for (int p = 0; p < 4; p++)
        {
            var bmp = await Task.Run(() => RenderPdfPage(src, p, 1700, CancellationToken.None));
            if (bmp is null) continue;
            string path = Path.Combine(cacheDir, $"bench_p{p}_w1700.jpg");
            var w = Stopwatch.StartNew();
            WritePdfDiskCache(path, bmp);
            w.Stop();
            PerfDebug.Add("pdf-disk-write", w.Elapsed.TotalMilliseconds);
            w.Restart();
            var back = TryReadPdfDiskCache(path);
            w.Stop();
            PerfDebug.Add("pdf-disk-read", w.Elapsed.TotalMilliseconds);
            if (back is null) File.AppendAllText(outPath, "PDF disk cache read failed\n");
        }

        // Sequential warm pass over 8 pages (what the background worker does).
        var warm = Stopwatch.StartNew();
        for (int p = 0; p < 8; p++)
        {
            var b = await Task.Run(() => RenderPdfPage(src, p, 1700, CancellationToken.None));
            if (b is null) break;
        }
        warm.Stop();
        PerfDebug.Add("pdf-warm-8pages-total", warm.Elapsed.TotalMilliseconds);
    }

    // Minimal valid multi-page PDF (vector shapes + text) used only by the bench.
    private static byte[] BuildTestPdfBytes(int pageCount)
    {
        int objCount = 3 + pageCount * 2;
        string[] bodies = new string[objCount + 1];
        string kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => (4 + i * 2) + " 0 R"));
        bodies[1] = "<< /Type /Catalog /Pages 2 0 R >>";
        bodies[2] = $"<< /Type /Pages /Count {pageCount} /Kids [ {kids} ] >>";
        bodies[3] = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

        for (int i = 0; i < pageCount; i++)
        {
            int pageObj = 4 + i * 2;
            int contentObj = pageObj + 1;
            var content = new StringBuilder();
            content.Append("q\n");
            content.Append("0.93 0.96 1 rg 35 35 525 772 re f\n");
            content.Append("0 0 0 RG 1 w\n");
            for (int line = 0; line < 34; line++)
            {
                int x1 = 50 + ((line * 37 + i * 13) % 120);
                int y = 70 + line * 21;
                int x2 = 520 - ((line * 19 + i * 7) % 100);
                content.Append(x1 + " " + y + " m " + x2 + " " + (y + 6) + " l S\n");
            }
            content.Append("BT /F1 26 Tf 55 785 Td (Canvaas benchmark page " + (i + 1) + ") Tj ET\n");
            content.Append("BT /F1 12 Tf 55 760 Td (The quick brown fox jumps over the lazy dog 0123456789.) Tj ET\n");
            content.Append("Q\n");
            string stream = content.ToString();
            bodies[pageObj] =
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] " +
                "/Resources << /Font << /F1 3 0 R >> >> /Contents " + contentObj + " 0 R >>";
            bodies[contentObj] = "<< /Length " + Encoding.Latin1.GetByteCount(stream) + " >>\nstream\n" + stream + "\nendstream";
        }

        using var ms = new MemoryStream();
        void W(string s)
        {
            var b = Encoding.Latin1.GetBytes(s);
            ms.Write(b, 0, b.Length);
        }
        W("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        int[] offsets = new int[objCount + 1];
        for (int n = 1; n <= objCount; n++)
        {
            offsets[n] = (int)ms.Length;
            W(n + " 0 obj\n" + bodies[n] + "\nendobj\n");
        }
        int xref = (int)ms.Length;
        W("xref\n0 " + (objCount + 1) + "\n0000000000 65535 f \n");
        for (int n = 1; n <= objCount; n++)
            W(offsets[n].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        W("trailer\n<< /Size " + (objCount + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
        return ms.ToArray();
    }
}
#endif
