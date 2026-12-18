using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Canvaas;

public partial class MainWindow
{
    private static readonly TimeSpan AutosaveInterval = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan AutosaveQuietPeriod = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan AutosaveRetryDelay = TimeSpan.FromSeconds(2);

    // Bumped by MarkDirty on every edit; autosave skips unchanged work and
    // waits until input has been quiet for a moment (debounce).
    private long _editGeneration;
    private long _lastEditTicks;
    private long _lastAutosavedGeneration = -1;

    private static string AutosaveDir
        => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Canvaas");

    private static string AutosaveFilePath
        => System.IO.Path.Combine(AutosaveDir, "autosave.canvaas");

    private static string AutosaveTmpPath
        => AutosaveFilePath + ".tmp";

    private static string SessionMarkerPath
        => System.IO.Path.Combine(AutosaveDir, "session.lock");

    private static string AutosaveMetaPath
        => System.IO.Path.Combine(AutosaveDir, "autosave.meta.json");

    private DispatcherTimer? _autosaveTimer;
    private DispatcherTimer? _autosaveRetryTimer;
    private volatile bool _isAutosaving;
    private bool _previousSessionCrashed;

    private sealed class AutosaveMeta
    {
        public string? OriginalPath { get; set; }
        public string? SavedAtUtc { get; set; }
    }

    private void InitAutosave()
    {
        try { Directory.CreateDirectory(AutosaveDir); } catch { }

        // Background priority: WPF only runs this when no input or drawing
        // work is waiting, so the timer never competes with the pen.
        _autosaveTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = AutosaveInterval
        };
        _autosaveTimer.Tick += (s, e) => AutosaveTick();
        _autosaveTimer.Start();

        // Capture whether a previous session crashed BEFORE we overwrite the marker.
        _previousSessionCrashed = File.Exists(SessionMarkerPath);
        try { File.WriteAllText(SessionMarkerPath, DateTime.UtcNow.ToString("o")); } catch { }
    }

    private bool IsUserActivelyEditing()
    {
        if (_panning || _draggingSelection || _lassoActive) return true;
        if (CanvasHostBorder is { IsMouseCaptured: true }) return true;
        if (InkArea is { IsMouseCaptured: true }) return true;
        if (Mouse.LeftButton == MouseButtonState.Pressed ||
            Mouse.RightButton == MouseButtonState.Pressed ||
            Mouse.MiddleButton == MouseButtonState.Pressed) return true;
        return false;
    }

    private void ScheduleAutosaveRetry()
    {
        if (_autosaveRetryTimer is null)
        {
            _autosaveRetryTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = AutosaveRetryDelay
            };
            _autosaveRetryTimer.Tick += (s, e) =>
            {
                _autosaveRetryTimer!.Stop();
                AutosaveTick();
            };
        }
        _autosaveRetryTimer.Stop();
        _autosaveRetryTimer.Start();
    }

    private void AutosaveTick()
    {
        if (!_dirty) return;
        if (_isAutosaving) return;
        if (InkArea is null) return;
        if (_collapsedGroups.Count > 0) return;

        // Incremental: nothing changed since the last successful autosave.
        long generation = Interlocked.Read(ref _editGeneration);
        if (generation == Interlocked.Read(ref _lastAutosavedGeneration)) return;

        // Debounce: let the pen/keyboard settle before touching the disk.
        long lastEdit = Interlocked.Read(ref _lastEditTicks);
        if (lastEdit != 0 && DateTime.UtcNow.Ticks - lastEdit < AutosaveQuietPeriod.Ticks)
        {
            ScheduleAutosaveRetry();
            return;
        }
        if (IsUserActivelyEditing())
        {
            ScheduleAutosaveRetry();
            return;
        }

        AutosaveNow();
    }

    private void AutosaveNow()
    {
        if (_isAutosaving) return;
        _isAutosaving = true;
        try
        {
            long snapshotGeneration = Interlocked.Read(ref _editGeneration);
            string? originalPath = _currentPath;
            string savedAtUtc = DateTime.UtcNow.ToString("o");

            // In-memory snapshot only; no file I/O on the UI thread.
            var snapshot = BuildSaveSnapshot();

            _ = System.Threading.Tasks.Task.Factory.StartNew(() =>
            {
                // Dedicated low-priority worker: slow zip/flush work never
                // competes with drawing for the UI thread or normal CPU time.
                try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
                string tempPath = AutosaveTmpPath;
                try
                {
                    WriteSaveSnapshot(snapshot, tempPath);
                    ForceFlushToDisk(tempPath);
                    File.Move(tempPath, AutosaveFilePath, overwrite: true);
                    var meta = new AutosaveMeta
                    {
                        OriginalPath = originalPath,
                        SavedAtUtc = savedAtUtc
                    };
                    File.WriteAllText(AutosaveMetaPath, JsonSerializer.Serialize(meta, JsonOptions));
                    Interlocked.Exchange(ref _lastAutosavedGeneration, snapshotGeneration);
                }
                catch
                {
                    TryDeleteFile(tempPath);
                }
                finally
                {
                    _isAutosaving = false;
                }
            }, System.Threading.CancellationToken.None,
               System.Threading.Tasks.TaskCreationOptions.LongRunning,
               System.Threading.Tasks.TaskScheduler.Default);
        }
        catch
        {
            _isAutosaving = false;
        }
    }

    private void CleanupAutosave()
    {
        try { _autosaveTimer?.Stop(); } catch { }
        try { _autosaveRetryTimer?.Stop(); } catch { }
        TryDeleteFile(SessionMarkerPath);
        TryDeleteFile(AutosaveFilePath);
        TryDeleteFile(AutosaveTmpPath);
        TryDeleteFile(AutosaveMetaPath);
    }

    private void CheckForCrashRecovery()
    {
        try
        {
            if (!_previousSessionCrashed) return;

            bool mainExists = File.Exists(AutosaveFilePath);
            bool tmpExists = File.Exists(AutosaveTmpPath);
            if (!mainExists && !tmpExists) return;

            // Prefer the main autosave if its ZIP is intact; otherwise fall back to the .tmp.
            string? usable = null;
            if (mainExists && IsReadableZip(AutosaveFilePath)) usable = AutosaveFilePath;
            else if (tmpExists && IsReadableZip(AutosaveTmpPath)) usable = AutosaveTmpPath;
            else if (mainExists) usable = AutosaveFilePath;
            else usable = AutosaveTmpPath;

            string when = "earlier";
            string? original = null;
            try
            {
                if (File.Exists(AutosaveMetaPath))
                {
                    var meta = JsonSerializer.Deserialize<AutosaveMeta>(
                        File.ReadAllText(AutosaveMetaPath), JsonOptions);
                    if (meta is not null)
                    {
                        original = meta.OriginalPath;
                        if (DateTime.TryParse(meta.SavedAtUtc, out var dt))
                            when = dt.ToLocalTime().ToString("MMMM d, yyyy 'at' h:mm tt");
                    }
                }
            }
            catch { }

            string fileLabel = string.IsNullOrEmpty(original)
                ? "an unsaved notebook"
                : System.IO.Path.GetFileName(original);

            var ans = MessageBox.Show(this,
                "Canvaas found unsaved work from a session that ended unexpectedly.\n\n" +
                "File: " + fileLabel + "\n" +
                "Autosaved: " + when + "\n\n" +
                "Do you want to recover it?",
                "Recover unsaved work",
                MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (ans == MessageBoxResult.Yes && usable is not null)
            {
                bool ok = OpenFromFile(usable);
                if (ok)
                {
                    _currentPath = original;
                    _dirty = true;
                    UpdateTitle();
                    StatusText.Text = "Recovered autosave. Press Ctrl+S to save it to a file.";
                    // Only clean up after a successful recovery.
                    TryDeleteFile(AutosaveFilePath);
                    TryDeleteFile(AutosaveTmpPath);
                    TryDeleteFile(AutosaveMetaPath);
                }
                else
                {
                    // Keep the files so the user can try to salvage them manually.
                    StatusText.Text = "Recovery failed. Autosave files kept for manual recovery.";
                    MessageBox.Show(this,
                        "The autosave file could not be opened. It has been kept at:\n\n" +
                        AutosaveDir + "\n\n" +
                        "You can try renaming autosave.canvaas.tmp to autosave.canvaas and opening it manually.",
                        "Recovery failed",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else if (ans == MessageBoxResult.No)
            {
                TryDeleteFile(AutosaveFilePath);
                TryDeleteFile(AutosaveTmpPath);
                TryDeleteFile(AutosaveMetaPath);
            }
        }
        catch { }
    }

    private static bool IsReadableZip(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            return zip.Entries.Count > 0;
        }
        catch { return false; }
    }

    internal static void ForceFlushToDisk(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            fs.Flush(true);
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}