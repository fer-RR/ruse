using System.Diagnostics;
using System.Windows.Threading;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private const int ApplicationProcessWatchIntervalMs = 200;
    private const int ApplicationProcessWatchWindowMs = 30_000;

    private AppSessionWatcher? _appSessionWatcher;
    private readonly object _appProcessWatchGate = new();
    private readonly Dictionary<string, long> _appProcessWatchUntil =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _appProcessWatchExhausted =
        new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _appProcessWatchTimer;
    private int _appProcessWatchScanning;
    private readonly Dictionary<string, ApplicationProcessMonitor> _appProcessMonitors =
        new(StringComparer.Ordinal);

    private sealed record ApplicationProcessMonitor(
        uint ProcessId,
        Process Process,
        EventHandler ExitedHandler);

    /// <summary>
    /// Starts the event-driven audio-session fast path. A new session is usually
    /// the first moment a restarted application is visible, so this retargets an
    /// existing app source immediately instead of waiting for the catalog scan.
    /// </summary>
    private void StartAppSessionWatcher()
    {
        if (_appSessionWatcher != null || _disposed)
        {
            return;
        }

        try
        {
            var watcher = new AppSessionWatcher();
            watcher.SessionCreated += OnAppSessionCreatedFromWatcher;
            watcher.Start();
            _appSessionWatcher = watcher;
        }
        catch (Exception ex)
        {
            AppLog.Warning("Audio session watch is unavailable: " + ex.Message);
        }
    }

    private void OnAppSessionCreatedFromWatcher(uint processId)
    {
        if (_disposed)
        {
            return;
        }

        string? processName = ApplicationProcessResolver.GetProcessName(processId);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        try
        {
            _window.Dispatcher.BeginInvoke(new Action(() =>
                OnAppSessionCreated(processName, processId)));
        }
        catch
        {
            // The window can close between the callback and the dispatcher post.
        }
    }

    private void OnAppSessionCreated(string processName, uint processId)
    {
        if (_disposed)
        {
            return;
        }

        if (TryRetargetApplicationSource(processName, processId, "audio session"))
        {
            StopApplicationProcessWatch(processName);
        }
    }

    /// <summary>
    /// Moves matching app sources to a replacement process. The current process
    /// wins while it is still alive so two apps with the same executable name
    /// cannot steal each other's source.
    /// </summary>
    private bool TryRetargetApplicationSource(string processName, uint processId, string reason)
    {
        if (_disposed || string.IsNullOrWhiteSpace(processName) || processId == 0)
        {
            return false;
        }

        bool changed = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Source is not { Kind: SourceKind.Application } source ||
                !string.Equals(source.ProcessName, processName, StringComparison.OrdinalIgnoreCase) ||
                !ApplicationProcessResolver.CanRetarget(
                    source.ProcessId, processId, ApplicationProcessResolver.IsAlive))
            {
                continue;
            }

            RemoveApplicationProcessMonitor(entry.Id);
            try
            {
                source.RetargetApplication(processId, processName);
                _graph.EnsureRunning(source);
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not retarget '{entry.Title}' to process {processId}: {ex.Message}");
                continue;
            }

            TrackApplicationProcess(entry, processId);
            UpdateSourceEndpoint(entry);
            AppLog.Info($"Reattached '{entry.Title}' to process {processId} ({reason}).");
            SetStatus($"{entry.Title}: reconnected to the playing app.");
            changed = true;
        }

        if (changed)
        {
            PublishGraph();
        }

        return changed;
    }

    /// <summary>
    /// Starts a short, scoped process-name watch for app sources whose PID has
    /// gone away. This is intentionally not a permanent poll: the steady-state
    /// path is <see cref="AppSessionWatcher"/> plus Process.Exited.
    /// </summary>
    private void EnsureApplicationProcessWatch()
    {
        if (_disposed)
        {
            return;
        }

        long deadline = Environment.TickCount64 + ApplicationProcessWatchWindowMs;
        bool added = false;
        bool watching = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Source is not { Kind: SourceKind.Application } source ||
                string.IsNullOrWhiteSpace(source.ProcessName))
            {
                continue;
            }

            if (source.ProcessId is uint pid && ApplicationProcessResolver.IsAlive(pid))
            {
                continue;
            }

            lock (_appProcessWatchGate)
            {
                if (_appProcessWatchExhausted.Contains(source.ProcessName))
                {
                    continue;
                }

                if (!_appProcessWatchUntil.ContainsKey(source.ProcessName))
                {
                    // Do not extend an existing window on every catalog tick.
                    // One bounded watch starts when the process exits or the
                    // source is added; the session fast path covers later starts.
                    _appProcessWatchUntil[source.ProcessName] = deadline;
                    added = true;
                }

                watching = true;
            }
        }

        if (added)
        {
            AppLog.Info("Waiting for a restarted application process.");
        }

        if (watching)
        {
            StartApplicationProcessWatchTimer();
        }
    }

    private void StartApplicationProcessWatchTimer()
    {
        if (_appProcessWatchTimer != null || _disposed)
        {
            return;
        }

        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(ApplicationProcessWatchIntervalMs),
        };
        timer.Tick += (_, _) => ScanApplicationProcessWatch();
        _appProcessWatchTimer = timer;
        timer.Start();
    }

    private void StopApplicationProcessWatchTimer()
    {
        DispatcherTimer? timer = _appProcessWatchTimer;
        _appProcessWatchTimer = null;
        timer?.Stop();
    }

    private void StopApplicationProcessWatch(string processName)
    {
        bool empty;
        lock (_appProcessWatchGate)
        {
            _appProcessWatchUntil.Remove(processName);
            _appProcessWatchExhausted.Remove(processName);
            empty = _appProcessWatchUntil.Count == 0;
        }

        if (empty)
        {
            StopApplicationProcessWatchTimer();
        }
    }

    private void RestartApplicationProcessWatch(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        lock (_appProcessWatchGate)
        {
            _appProcessWatchExhausted.Remove(processName);
            _appProcessWatchUntil.Remove(processName);
        }

        EnsureApplicationProcessWatch();
    }

    private void ScanApplicationProcessWatch()
    {
        if (_disposed || Interlocked.Exchange(ref _appProcessWatchScanning, 1) != 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        HashSet<string> names;
        lock (_appProcessWatchGate)
        {
            foreach (string expired in _appProcessWatchUntil
                         .Where(pair => pair.Value <= now)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _appProcessWatchUntil.Remove(expired);
                _appProcessWatchExhausted.Add(expired);
            }

            if (_appProcessWatchUntil.Count == 0)
            {
                Interlocked.Exchange(ref _appProcessWatchScanning, 0);
                StopApplicationProcessWatchTimer();
                return;
            }

            names = new HashSet<string>(_appProcessWatchUntil.Keys, StringComparer.OrdinalIgnoreCase);
        }

        _ = Task.Run(() =>
        {
            var found = new List<(string Name, uint ProcessId)>();
            try
            {
                var processes = Process.GetProcesses();
                try
                {
                    foreach (var process in processes)
                    {
                        try
                        {
                            if (!process.HasExited && names.Contains(process.ProcessName))
                            {
                                found.Add((process.ProcessName, (uint)process.Id));
                            }
                        }
                        catch
                        {
                            // A protected process can disappear or deny its name.
                        }
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning("Application process watch failed: " + ex.Message);
            }

            try
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        foreach (var (name, processId) in found)
                        {
                            if (TryRetargetApplicationSource(name, processId, "process watch"))
                            {
                                StopApplicationProcessWatch(name);
                            }
                            else if (!HasDeadApplicationSource(name))
                            {
                                StopApplicationProcessWatch(name);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning("Application process retarget failed: " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _appProcessWatchScanning, 0);
                    }
                }));
            }
            catch
            {
                Interlocked.Exchange(ref _appProcessWatchScanning, 0);
            }
        });
    }

    private bool HasDeadApplicationSource(string processName)
    {
        foreach (var entry in _nodes.Values)
        {
            if (entry.Source is not { Kind: SourceKind.Application } source ||
                !string.Equals(source.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (source.ProcessId is not uint pid || !ApplicationProcessResolver.IsAlive(pid))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Keeps one Process.Exited subscription per application source. The exit
    /// callback is what starts the fast replacement watch before the next app
    /// instance has opened an audio session.
    /// </summary>
    private void RefreshApplicationProcessMonitors()
    {
        if (_disposed)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _nodes.Values)
        {
            if (entry.Source is not { Kind: SourceKind.Application } source ||
                source.ProcessId is not uint processId)
            {
                continue;
            }

            seen.Add(entry.Id);
            if (string.IsNullOrWhiteSpace(source.ProcessName))
            {
                string? resolved = ApplicationProcessResolver.GetProcessName(processId);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    source.RetargetApplication(processId, resolved);
                }
            }

            if (_appProcessMonitors.TryGetValue(entry.Id, out var existing) &&
                existing.ProcessId == processId)
            {
                continue;
            }

            RemoveApplicationProcessMonitor(entry.Id);
            TrackApplicationProcess(entry, processId);
        }

        foreach (string stale in _appProcessMonitors.Keys
                     .Where(id => !seen.Contains(id))
                     .ToList())
        {
            RemoveApplicationProcessMonitor(stale);
        }
    }

    private void TrackApplicationProcess(NodeEntry entry, uint processId)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById((int)processId);
            if (process.HasExited)
            {
                process.Dispose();
                EnsureApplicationProcessWatch();
                return;
            }

            EventHandler handler = (_, _) => OnApplicationProcessExited(entry.Id, processId);
            process.Exited += handler;
            process.EnableRaisingEvents = true;
            _appProcessMonitors[entry.Id] = new ApplicationProcessMonitor(
                processId, process, handler);
        }
        catch
        {
            // The process may have exited between the resolver and the handle.
            try { process?.Dispose(); } catch { }
            EnsureApplicationProcessWatch();
        }
    }

    private void OnApplicationProcessExited(string entryId, uint processId)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }

                if (_appProcessMonitors.TryGetValue(entryId, out var monitor) &&
                    monitor.ProcessId == processId)
                {
                    RemoveApplicationProcessMonitor(entryId);
                }

                if (_nodes.TryGetValue(entryId, out var entry) &&
                    entry.Source is { Kind: SourceKind.Application } source &&
                    source.ProcessId == processId)
                {
                    AppLog.Info(
                        $"Application process {processId} exited; waiting for '{source.ProcessName}'.");
                    RestartApplicationProcessWatch(source.ProcessName!);
                }
            }));
        }
        catch
        {
            // The window is closing.
        }
    }

    private void OnApplicationSourceRegistered(NodeEntry entry)
    {
        if (entry.Source is not { Kind: SourceKind.Application } source)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(source.ProcessName))
        {
            RestartApplicationProcessWatch(source.ProcessName);
        }

        RefreshApplicationProcessMonitors();
    }

    private void RemoveApplicationProcessMonitor(string entryId)
    {
        if (!_appProcessMonitors.Remove(entryId, out var monitor))
        {
            return;
        }

        try { monitor.Process.Exited -= monitor.ExitedHandler; } catch { }
        try { monitor.Process.Dispose(); } catch { }
    }

    private void ClearApplicationProcessMonitors()
    {
        foreach (string id in _appProcessMonitors.Keys.ToList())
        {
            RemoveApplicationProcessMonitor(id);
        }
    }

    private void ClearApplicationProcessTracking()
    {
        StopApplicationProcessWatchTimer();
        lock (_appProcessWatchGate)
        {
            _appProcessWatchUntil.Clear();
            _appProcessWatchExhausted.Clear();
        }

        ClearApplicationProcessMonitors();
    }

    private void StopApplicationProcessTracking()
    {
        ClearApplicationProcessTracking();
        _appSessionWatcher?.Dispose();
        _appSessionWatcher = null;
    }
}
