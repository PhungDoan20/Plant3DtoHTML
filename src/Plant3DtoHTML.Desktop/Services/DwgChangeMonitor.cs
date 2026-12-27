using System.IO;
using System.Text;
using Plant3DtoHTML.Core.Links;

namespace Plant3DtoHTML.Desktop.Services;

/// <summary>
/// Lightweight passive background monitor for an open model session:
/// 1) Watches the open .p3dview / .html / .p3dweb file via FileSystemWatcher + 4s SMB/UNC stat fallback timer
///    and raises <see cref="DiskModelUpdated"/> without auto-reloading.
/// 2) Passively polls OS metadata (LastWriteTimeUtc + FileSize) of linked master .dwg, XREF .dwg, and
///    appended .p3dweb source .dwg files every 3s via <see cref="DwgLinkTracker.CheckLinkStatus"/> without
///    ever opening or locking any .dwg file, raising <see cref="SourceDwgStatusChanged"/> on changes.
/// Supports reference-counted <see cref="Suspend"/> / <see cref="Resume"/> around self-Save and self-Refresh.
/// </summary>
public sealed class DwgChangeMonitor : IDisposable
{
    private readonly DesktopSessionHost _sessionHost;
    private readonly int _diskPollIntervalMs;
    private readonly int _dwgPollIntervalMs;
    private readonly int _fswDebounceMs;
    private readonly object _stateLock = new();

    private FileSystemWatcher? _watcher;
    private Timer? _fswDebounceTimer;
    private Timer? _diskPollTimer;
    private Timer? _dwgPollTimer;

    private string? _watchedFilePath;
    private string? _watchedFileName;
    private DateTime _lastObservedTargetWriteUtc;
    private long _lastObservedTargetLength = -1;
    private string? _lastDiskNotificationKey;
    private string? _lastDwgFingerprint;

    private int _suspendCount;
    private int _diskCheckInProgress;
    private int _dwgCheckInProgress;
    private bool _started;
    private bool _disposed;

    public event Action<bool, string>? DiskModelUpdated;
    public event Action<DwgChangeCheckResult>? SourceDwgStatusChanged;

    public DwgChangeMonitor(
        DesktopSessionHost sessionHost,
        int diskPollIntervalMs = 4000,
        int dwgPollIntervalMs = 3000,
        int fswDebounceMs = 300)
    {
        _sessionHost = sessionHost ?? throw new ArgumentNullException(nameof(sessionHost));
        _diskPollIntervalMs = Math.Max(250, diskPollIntervalMs);
        _dwgPollIntervalMs = Math.Max(250, dwgPollIntervalMs);
        _fswDebounceMs = Math.Max(50, fswDebounceMs);
    }

    public bool IsSuspended
    {
        get
        {
            lock (_stateLock)
                return _suspendCount > 0;
        }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (_disposed || _started)
                return;

            _started = true;
            _watchedFilePath = _sessionHost.CurrentFilePath;
            _watchedFileName = string.IsNullOrWhiteSpace(_watchedFilePath) ? null : Path.GetFileName(_watchedFilePath);

            CaptureTargetFileBaselineLocked();

            _fswDebounceTimer = new Timer(OnFswDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
            TryCreateWatcherLocked();

            _diskPollTimer = new Timer(OnDiskPollTick, null, _diskPollIntervalMs, _diskPollIntervalMs);
            _dwgPollTimer = new Timer(OnDwgPollTick, null, 100, _dwgPollIntervalMs);
        }
    }

    public void Suspend()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            _suspendCount++;
            _fswDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void Resume(bool refreshBaseline = true)
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            if (_suspendCount > 0)
                _suspendCount--;

            if (_suspendCount == 0 && refreshBaseline)
            {
                CaptureTargetFileBaselineLocked();
                _lastDiskNotificationKey = null;
                _fswDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    /// <summary>
    /// Refreshes the target file's last-observed OS timestamp after an explicit Sync or Save
    /// so subsequent external edits trigger cleanly.
    /// </summary>
    public void ResetDiskBaseline()
    {
        lock (_stateLock)
        {
            if (_disposed)
                return;

            CaptureTargetFileBaselineLocked();
            _lastDiskNotificationKey = null;
        }
    }

    /// <summary>
    /// Runs an immediate passive OS-stat check of all linked source .dwg / XREF / appended source files.
    /// Never opens or locks any .dwg file.
    /// </summary>
    public DwgChangeCheckResult? CheckDwgSourcesNow(bool forceNotify = false)
    {
        if (IsDisposedOrSuspended())
            return null;

        try
        {
            DwgSourceLinkMetadata? link = _sessionHost.SourceLink;
            List<DwgFileStamp> appendedStamps = _sessionHost.GetAppendedSourceStamps();

            if (link is null && appendedStamps.Count == 0)
            {
                bool changed = false;
                lock (_stateLock)
                {
                    if (_lastDwgFingerprint is not null && !string.Equals(_lastDwgFingerprint, "NONE", StringComparison.Ordinal))
                        changed = true;
                    _lastDwgFingerprint = "NONE";
                }

                DwgChangeCheckResult emptyResult = DwgLinkTracker.CheckLinkStatus(null, null);
                if (changed || forceNotify)
                    InvokeSourceDwgStatusChanged(emptyResult);
                return emptyResult;
            }

            DwgChangeCheckResult result = DwgLinkTracker.CheckLinkStatus(link, appendedStamps);
            string fingerprint = BuildDwgFingerprint(result);

            bool shouldNotify;
            lock (_stateLock)
            {
                shouldNotify = forceNotify || !string.Equals(fingerprint, _lastDwgFingerprint, StringComparison.Ordinal);
                _lastDwgFingerprint = fingerprint;
            }

            if (shouldNotify)
                InvokeSourceDwgStatusChanged(result);

            return result;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        FileSystemWatcher? watcher;
        Timer? debounceTimer;
        Timer? diskTimer;
        Timer? dwgTimer;

        lock (_stateLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            watcher = _watcher;
            _watcher = null;
            debounceTimer = _fswDebounceTimer;
            _fswDebounceTimer = null;
            diskTimer = _diskPollTimer;
            _diskPollTimer = null;
            dwgTimer = _dwgPollTimer;
            _dwgPollTimer = null;
        }

        if (watcher is not null)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnWatcherFileChanged;
                watcher.Created -= OnWatcherFileChanged;
                watcher.Renamed -= OnWatcherFileRenamed;
                watcher.Error -= OnWatcherError;
                watcher.Dispose();
            }
            catch
            {
                // Ignore watcher teardown exceptions
            }
        }

        try { debounceTimer?.Dispose(); } catch { /* ignore */ }
        try { diskTimer?.Dispose(); } catch { /* ignore */ }
        try { dwgTimer?.Dispose(); } catch { /* ignore */ }
    }

    private void TryCreateWatcherLocked()
    {
        if (string.IsNullOrWhiteSpace(_watchedFilePath) || string.IsNullOrWhiteSpace(_watchedFileName))
            return;

        try
        {
            string? dir = Path.GetDirectoryName(_watchedFilePath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            var watcher = new FileSystemWatcher(dir, _watchedFileName)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
            };

            watcher.Changed += OnWatcherFileChanged;
            watcher.Created += OnWatcherFileChanged;
            watcher.Renamed += OnWatcherFileRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
        }
        catch
        {
            // Fallback SMB/UNC stat timer still monitors the file even if FileSystemWatcher cannot attach
        }
    }

    private void OnWatcherFileChanged(object sender, FileSystemEventArgs e)
    {
        ScheduleDebouncedDiskCheck(e.FullPath);
    }

    private void OnWatcherFileRenamed(object sender, RenamedEventArgs e)
    {
        ScheduleDebouncedDiskCheck(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        // Network share disconnect or buffer overflow: swallow cleanly and rely on 4s stat fallback timer
    }

    private void ScheduleDebouncedDiskCheck(string? eventPath)
    {
        lock (_stateLock)
        {
            if (_disposed || _suspendCount > 0 || string.IsNullOrWhiteSpace(_watchedFileName))
                return;

            if (!string.IsNullOrWhiteSpace(eventPath))
            {
                string eventName = Path.GetFileName(eventPath);
                if (!string.Equals(eventName, _watchedFileName, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            _fswDebounceTimer?.Change(_fswDebounceMs, Timeout.Infinite);
        }
    }

    private void OnFswDebounceElapsed(object? state)
    {
        if (IsDisposedOrSuspended())
            return;

        if (Interlocked.CompareExchange(ref _diskCheckInProgress, 1, 0) != 0)
            return;

        try
        {
            if (IsDisposedOrSuspended())
                return;

            string? targetPath;
            lock (_stateLock)
            {
                targetPath = _watchedFilePath;
            }

            if (string.IsNullOrWhiteSpace(targetPath))
                return;

            if (!TryReadFileStat(targetPath, out DateTime writeUtc, out long length))
                return;

            lock (_stateLock)
            {
                _lastObservedTargetWriteUtc = writeUtc;
                _lastObservedTargetLength = length;
            }

            EvaluateDiskModelChanged(writeUtc, length);
        }
        catch
        {
            // Swallow transient I/O errors
        }
        finally
        {
            Interlocked.Exchange(ref _diskCheckInProgress, 0);
        }
    }

    private void OnDiskPollTick(object? state)
    {
        if (IsDisposedOrSuspended())
            return;

        if (Interlocked.CompareExchange(ref _diskCheckInProgress, 1, 0) != 0)
            return;

        try
        {
            if (IsDisposedOrSuspended())
                return;

            string? targetPath;
            DateTime prevWriteUtc;
            long prevLength;
            lock (_stateLock)
            {
                targetPath = _watchedFilePath;
                prevWriteUtc = _lastObservedTargetWriteUtc;
                prevLength = _lastObservedTargetLength;
            }

            if (string.IsNullOrWhiteSpace(targetPath))
                return;

            if (!TryReadFileStat(targetPath, out DateTime writeUtc, out long length))
                return;

            if (writeUtc == prevWriteUtc && length == prevLength)
                return;

            lock (_stateLock)
            {
                _lastObservedTargetWriteUtc = writeUtc;
                _lastObservedTargetLength = length;
            }

            EvaluateDiskModelChanged(writeUtc, length);
        }
        catch
        {
            // Swallow transient SMB/network share errors
        }
        finally
        {
            Interlocked.Exchange(ref _diskCheckInProgress, 0);
        }
    }

    private void EvaluateDiskModelChanged(DateTime writeUtc, long length)
    {
        if (IsDisposedOrSuspended())
            return;

        var (hasUpdate, isNewModel, summary) = _sessionHost.CheckDiskModelChanged();
        if (IsDisposedOrSuspended())
            return;

        if (!hasUpdate)
        {
            lock (_stateLock)
            {
                _lastDiskNotificationKey = null;
            }
            return;
        }

        string key = $"{isNewModel}|{writeUtc.Ticks}|{length}|{summary}";
        bool shouldNotify;
        lock (_stateLock)
        {
            shouldNotify = !string.Equals(key, _lastDiskNotificationKey, StringComparison.Ordinal);
            _lastDiskNotificationKey = key;
        }

        if (shouldNotify)
        {
            try
            {
                DiskModelUpdated?.Invoke(isNewModel, summary);
            }
            catch
            {
                // Ignore listener errors
            }
        }
    }

    private void OnDwgPollTick(object? state)
    {
        if (IsDisposedOrSuspended())
            return;

        if (Interlocked.CompareExchange(ref _dwgCheckInProgress, 1, 0) != 0)
            return;

        try
        {
            _ = CheckDwgSourcesNow(forceNotify: false);
        }
        finally
        {
            Interlocked.Exchange(ref _dwgCheckInProgress, 0);
        }
    }

    private void CaptureTargetFileBaselineLocked()
    {
        if (string.IsNullOrWhiteSpace(_watchedFilePath))
        {
            _lastObservedTargetWriteUtc = default;
            _lastObservedTargetLength = -1;
            return;
        }

        if (TryReadFileStat(_watchedFilePath, out DateTime writeUtc, out long length))
        {
            _lastObservedTargetWriteUtc = writeUtc;
            _lastObservedTargetLength = length;
        }
    }

    private bool IsDisposedOrSuspended()
    {
        lock (_stateLock)
            return _disposed || _suspendCount > 0;
    }

    private void InvokeSourceDwgStatusChanged(DwgChangeCheckResult result)
    {
        try
        {
            SourceDwgStatusChanged?.Invoke(result);
        }
        catch
        {
            // Ignore listener errors
        }
    }

    private static bool TryReadFileStat(string path, out DateTime lastWriteUtc, out long length)
    {
        lastWriteUtc = default;
        length = -1;
        try
        {
            if (!File.Exists(path))
                return false;

            var fi = new FileInfo(path);
            lastWriteUtc = fi.LastWriteTimeUtc;
            length = fi.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildDwgFingerprint(DwgChangeCheckResult result)
    {
        var sb = new StringBuilder(256);
        sb.Append((int)result.OverallStatus)
          .Append('|')
          .Append(result.HasAnyAccessibleSource ? '1' : '0')
          .Append('|')
          .Append(result.AllFiles.Count);

        foreach (DwgFileChangeDetail file in result.AllFiles)
        {
            sb.Append(';');
            sb.Append(file.Name)
              .Append('|')
              .Append(file.Path)
              .Append('|')
              .Append((int)file.Status)
              .Append('|')
              .Append(file.CurrentLastWriteUtc?.Ticks ?? 0L)
              .Append('|')
              .Append(file.CurrentFileSizeBytes ?? -1L);
        }

        return sb.ToString();
    }
}
