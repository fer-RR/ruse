using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;
using OwnVST3Host;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private int _appsIdleScans;
    private int _appsScanRunning;
    private IReadOnlyList<PluginDescriptor> _vst3Descriptors = Array.Empty<PluginDescriptor>();
    private Dictionary<string, List<ParameterDto>>? _effectParameterCache;
    private Task? _effectParameterBuild;
    private bool _vst3ScanRequested;
    private readonly Dictionary<string, CatalogItemDto> _appCatalogCache = new(StringComparer.OrdinalIgnoreCase);
    private Task? _vst3ScanTask;
    private int _vst3ScanGeneration;
    private string _lastDeviceSignature = "";
    private string _lastAppsSignature = "";

    private void RefreshCatalog()
    {
        try
        {
            RefreshDevices();
            RememberDeviceSignature();
            RefreshEffectsAndChains();
            Post("catalog", _catalog);
            InvalidateActiveEndpointCache();
            PublishGraph();
            SetStatus("Devices refreshed.");
        }
        catch (Exception ex)
        {
            ShowError("Device enumeration failed: " + ex.Message, ex);
        }
    }

    private bool _catalogPanelsWarmed;

    private void WarmCatalogPanels(bool force = false)
    {
        if (_disposed || (_catalogPanelsWarmed && !force))
        {
            return;
        }

        RefreshApps(publish: true, force: true);
        RefreshSamples();
        RefreshMediaLibrary();
        _catalogPanelsWarmed = true;
        Post("catalog", _catalog);
    }

    private void EnsureAppCatalogForRouting()
    {
        if (_catalogPanelsWarmed || _disposed)
        {
            return;
        }

        if (!_nodes.Values.Any(entry => entry.Source?.Kind == SourceKind.Application))
        {
            return;
        }

        RefreshApps(publish: true, force: true);
        Post("catalog", _catalog);
    }

    private void EnsureVst3Scan()
    {
        if (_vst3ScanRequested || _disposed)
        {
            return;
        }

        _vst3ScanRequested = true;
        QueueVst3Scan();
    }

    private void RememberDeviceSignature()
    {
        try
        {
            _lastDeviceSignature = DeviceSignature();
        }
        catch
        {
        }
    }

    private static string DeviceSignature()
    {
        using var enumerator = new MMDeviceEnumerator();
        var ids = new List<string>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                ids.Add("o:" + device.ID);
            }
        }

        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                ids.Add("i:" + device.ID);
            }
        }

        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            ids.Add("d:" + defaultDevice.ID);
        }
        catch
        {
        }

        ids.Sort(StringComparer.Ordinal);
        return string.Join("|", ids);
    }

    private void RefreshDevicesIfChanged(bool force = false)
    {
        if (_disposed || Interlocked.Exchange(ref _deviceScanRunning, 1) != 0)
        {
            return;
        }

        string lastSignature = _lastDeviceSignature;
        _ = Task.Run(() =>
        {
            string? signature = null;
            DeviceCatalogSnapshot? snapshot = null;
            try
            {
                signature = DeviceSignature();
                if (signature != null &&
                    (force || !string.Equals(signature, lastSignature, StringComparison.Ordinal)))
                {
                    snapshot = BuildDeviceCatalog();
                }
            }
            catch
            {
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

                        if (signature == null ||
                            (!force && string.Equals(signature, _lastDeviceSignature, StringComparison.Ordinal)))
                        {
                            return;
                        }

                        _lastDeviceSignature = signature;
                        if (snapshot != null)
                        {
                            ApplyDeviceCatalog(snapshot);
                        }

                        _appSessionWatcher?.RequestRefresh();
                        bool recovered = RecoverOutputDevices();
                        Post("catalog", _catalog);
                        InvalidateActiveEndpointCache();
                        PublishGraph();
                        if (!recovered)
                        {
                            SetStatus("Audio devices refreshed.");
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning("Device refresh failed: " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _deviceScanRunning, 0);
                    }
                }));
            }
            catch
            {
                Interlocked.Exchange(ref _deviceScanRunning, 0);
            }
        });
    }
    private void QueueVst3Scan()
    {
        if (_vst3ScanTask is { IsCompleted: false } || _disposed)
        {
            return;
        }

        int generation = Interlocked.Increment(ref _vst3ScanGeneration);

        _vst3ScanTask = Task.Run(async () =>
        {
            try
            {
                var found = await PluginScanner.ScanAsync(PluginFormat.Vst3, ScanMode.Fast);
                var descriptors = found
                    .Where(plugin => !string.IsNullOrWhiteSpace(plugin.Identifier))
                    .Where(plugin => IsRunnableVst3Bundle(plugin.Identifier))
                    .OrderBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (_disposed || generation != Volatile.Read(ref _vst3ScanGeneration))
                {
                    return;
                }

                _ = _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_disposed || generation != Volatile.Read(ref _vst3ScanGeneration))
                    {
                        return;
                    }

                    _vst3Descriptors = descriptors;
                    _catalog.Vst3Plugins = descriptors.Select(CreateVst3CatalogItem).ToList();
                    Post("catalog", _catalog);
                    SetStatus($"Found {descriptors.Length} VST3 plugin(s).");
                }));
            }
            catch (Exception ex)
            {
                AppLog.Warning("VST3 scan failed: " + ex.Message);
            }
        });
    }

    private static bool IsRunnableVst3Bundle(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return new FileInfo(path).Length > 0;
            }

            if (!Directory.Exists(path) || !path.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string contents = Path.Combine(path, "Contents");
            return Directory.Exists(contents) &&
                   Directory.EnumerateFiles(contents, "*", SearchOption.AllDirectories)
                       .Any(file => file.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase) ||
                                    file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static CatalogItemDto CreateVst3CatalogItem(PluginDescriptor plugin) => new()
    {
        Id = plugin.Identifier,
        Kind = "vst3",
        Name = string.IsNullOrWhiteSpace(plugin.Name) ? "VST3 plugin" : plugin.Name,
        Subtitle = plugin.IsInstrument
            ? string.IsNullOrWhiteSpace(plugin.Vendor) ? "VST3 instrument" : $"{plugin.Vendor} · VST3 instrument"
            : string.IsNullOrWhiteSpace(plugin.Vendor) ? "VST3 effect" : $"{plugin.Vendor} · VST3",
        Details = Vst3Details(plugin),
        IsVst3Instrument = plugin.IsInstrument,
    };

    private static string Vst3Details(PluginDescriptor plugin) =>
        !string.IsNullOrWhiteSpace(plugin.Category)
            ? plugin.Category
            : plugin.FilePath;

    private PluginDescriptor? FindVst3Descriptor(string identifier) =>
        _vst3Descriptors.FirstOrDefault(plugin =>
            string.Equals(plugin.Identifier, identifier, StringComparison.OrdinalIgnoreCase));

    private void MarkVst3Instrument(string identifier)
    {
        var item = _catalog.Vst3Plugins.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, identifier, StringComparison.OrdinalIgnoreCase));
        if (item == null || item.IsVst3Instrument)
        {
            return;
        }

        item.IsVst3Instrument = true;
        Post("catalog", _catalog);
    }

    private void RescanVst3Plugins()
    {
        if (_vst3ScanTask is { IsCompleted: false })
        {
            SetStatus("A VST3 scan is already running.");
            return;
        }

        SetStatus("Scanning for VST3 plugins...");
        _vst3ScanRequested = true;
        QueueVst3Scan();
    }

    private sealed record DeviceCatalogSnapshot(
        List<CatalogItemDto> Outputs,
        List<CatalogItemDto> Inputs,
        string DefaultOutputId,
        string DefaultOutputName,
        List<CatalogItemDto> Virtuals);

    private void RefreshDevices() => ApplyDeviceCatalog(BuildDeviceCatalog());

    private static DeviceCatalogSnapshot BuildDeviceCatalog()
    {
        using var enumerator = new MMDeviceEnumerator();
        var outputs = new List<CatalogItemDto>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                     .OrderBy(device => device.FriendlyName))
        {
            using (device)
            {
                outputs.Add(new CatalogItemDto
                {
                    Id = device.ID,
                    Kind = "output",
                    Name = device.FriendlyName,
                    Subtitle = "Speaker / headphones - playback",
                    Details = "Send routed audio to this device.",
                    Direction = "playback",
                    Provider = ProviderFromName(device.FriendlyName),
                });
            }
        }

        var inputs = new List<CatalogItemDto>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                     .OrderBy(device => device.FriendlyName))
        {
            using (device)
            {
                string provider = ProviderFromName(device.FriendlyName) ?? "";
                bool virtualCapture = IsVirtualCapture(device.FriendlyName);
                inputs.Add(new CatalogItemDto
                {
                    Id = device.ID,
                    DeviceId = device.ID,
                    Kind = "input",
                    Name = device.FriendlyName,
                    Subtitle = virtualCapture ? "Virtual bus - capture" : "Microphone - capture",
                    Details = virtualCapture
                        ? $"Capture audio leaving {provider} on this bus."
                        : "Capture audio from this input device.",
                    Direction = "capture",
                    Virtual = virtualCapture,
                    Provider = provider,
                    Badge = virtualCapture ? "VIRTUAL" : null,
                });
            }
        }

        // ASIO drivers are not Core Audio endpoints. The snapshot is probed in
        // the background so opening a slow or broken driver never blocks the
        // device list.
        AsioCatalog.WarmUp();
        foreach (var driver in AsioCatalog.Snapshot())
        {
            bool added = false;
            string details = driver.Available
                ? $"ASIO driver - {driver.OutputChannels} out / {driver.InputChannels} in, " +
                  $"{driver.SampleRate} Hz, preferred buffer {driver.BufferPreferredSize} frames. " +
                  "Exclusive: other apps cannot open this driver while Ruse is routing."
                : driver.Error ?? "The ASIO driver is not available.";
            string subtitle = driver.Available
                ? $"ASIO - {driver.OutputChannels} out / {driver.InputChannels} in"
                : "ASIO - unavailable";

            if (driver.OutputChannels >= 2)
            {
                outputs.Add(new CatalogItemDto
                {
                    Id = driver.Id,
                    Kind = "output",
                    Name = driver.Name,
                    Subtitle = subtitle,
                    Details = details,
                    Direction = "playback",
                    Provider = "ASIO",
                    Badge = "ASIO",
                });
                added = true;
            }

            if (driver.InputChannels >= 1)
            {
                inputs.Add(new CatalogItemDto
                {
                    Id = driver.Id,
                    DeviceId = driver.Id,
                    Kind = "input",
                    Name = driver.Name,
                    Subtitle = subtitle,
                    Details = details,
                    Direction = "capture",
                    Provider = "ASIO",
                    Badge = "ASIO",
                });
                added = true;
            }

            if (!added && driver.Error != null)
            {
                // A failed probe has no channel counts, but hiding the driver
                // also hides the reason (for example the Realtek default-
                // endpoint hint, or a bad FlexASIO TOML).
                outputs.Add(new CatalogItemDto
                {
                    Id = driver.Id,
                    Kind = "output",
                    Name = driver.Name,
                    Subtitle = subtitle,
                    Details = driver.Error,
                    Direction = "playback",
                    Provider = "ASIO",
                    Badge = "ASIO",
                });
            }
        }

        string defaultOutputId = "";
        string defaultOutputName = "";
        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultOutputId = defaultDevice.ID;
            defaultOutputName = defaultDevice.FriendlyName;
        }
        catch
        {
        }

        var virtuals = VirtualDeviceCatalog.Discover()
            .Select(info => new CatalogItemDto
            {
                Id = info.RenderDeviceId,
                Kind = "virtual",
                Name = info.RenderFriendlyName,
                Subtitle = "Virtual input - playback",
                Details = info.Description,
                MicHint = info.CaptureFriendlyName,
                Direction = "playback",
                Virtual = true,
                Provider = info.Provider,
                Badge = "VIRTUAL",
            }).ToList();

        return new DeviceCatalogSnapshot(outputs, inputs, defaultOutputId, defaultOutputName, virtuals);
    }

    private void ApplyDeviceCatalog(DeviceCatalogSnapshot snapshot)
    {
        _catalog.Outputs = snapshot.Outputs;
        _catalog.Inputs = snapshot.Inputs;
        _catalog.DefaultOutputId = snapshot.DefaultOutputId;
        _catalog.DefaultOutputName = snapshot.DefaultOutputName;
        _catalog.Virtuals = snapshot.Virtuals;

        if (!string.IsNullOrEmpty(_catalog.DefaultOutputId))
        {
            _catalog.Outputs = _catalog.Outputs
                .OrderByDescending(item => string.Equals(
                    item.Id, _catalog.DefaultOutputId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // A virtual render device is already represented in Virtuals. Keeping it
        // in Outputs too made every Voicemeeter input appear twice.
        var virtualIds = new HashSet<string>(
            _catalog.Virtuals.Select(item => item.Id), StringComparer.OrdinalIgnoreCase);
        _catalog.Outputs = _catalog.Outputs
            .Where(item => !virtualIds.Contains(item.Id))
            .ToList();

        foreach (var item in _catalog.Outputs.Concat(_catalog.Virtuals))
        {
            item.IsDefault = string.Equals(
                item.Id, _catalog.DefaultOutputId, StringComparison.OrdinalIgnoreCase);
            if (item.IsDefault) item.Badge = "DEFAULT";
        }
    }
    private static string? ProviderFromName(string name)
    {
        if (name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase)) return "Virtual Audio Cable";
        if (name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)) return "VB-Cable";
        if (name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase))
        {
            return "Voicemeeter";
        }

        return null;
    }

    private static bool IsVirtualCapture(string name) =>
        name.Contains("Voicemeeter Out", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    private void RefreshApps(bool publish = true, bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        // Background scans are only needed when following playing apps or
        // after the library panel has been used at least once.
        if (!force &&
            (!_catalogPanelsWarmed || !_window.IsActive) &&
            !_settings.FollowPlayingApps)
        {
            return;
        }

        _catalog.PerAppCaptureAvailable = ProcessLoopbackCapture.IsSupported;
        _catalog.PerAppCaptureMessage = _catalog.PerAppCaptureAvailable
            ? ""
            : "Per-app capture needs Windows 11 or Windows Server 2022. Use System audio or a virtual cable instead.";
        if (!_catalog.PerAppCaptureAvailable)
        {
            bool wasPopulated = _catalog.Apps.Count > 0;
            _catalog.Apps = new List<CatalogItemDto>();
            _appCatalogCache.Clear();
            _lastAppsSignature = "";
            if (publish && wasPopulated)
            {
                Post("catalog", _catalog);
            }

            return;
        }

        if (Interlocked.Exchange(ref _appsScanRunning, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            IReadOnlyList<AudioSessionInfo>? sessions = null;
            string? error = null;
            try
            {
                sessions = AudioSessionEnumerator.GetRenderSessions();
            }
            catch (Exception ex)
            {
                error = ex.Message;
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

                        if (error != null || sessions == null)
                        {
                            AppLog.Warning("Session enumeration failed: " + (error ?? "unknown error"));
                            return;
                        }

                        ApplySessionScan(sessions, publish);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warning("Session scan failed: " + ex.Message);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _appsScanRunning, 0);
                    }
                }));
            }
            catch
            {
                Interlocked.Exchange(ref _appsScanRunning, 0);
            }
        });
    }

    private void ApplySessionScan(IReadOnlyList<AudioSessionInfo> sessions, bool publish)
    {
        var apps = new List<CatalogItemDto>(sessions.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var signature = new StringBuilder(sessions.Count * 48);

        foreach (var session in sessions)
        {
            string key = $"{session.ProcessId}:{session.ProcessName}";
            seen.Add(key);
            if (!_appCatalogCache.TryGetValue(key, out var app))
            {
                app = new CatalogItemDto
                {
                    Id = key,
                    Kind = "app",
                };
                _appCatalogCache[key] = app;
            }

            app.Name = session.Label;
            app.Subtitle = session.IsActive ? "Active audio session" : "Application";
            app.Details = session.Details;
            app.ProcessId = session.ProcessId;
            app.ProcessName = session.ProcessName;
            app.Active = session.IsActive;
            app.DeviceId = session.DeviceId;
            app.DeviceName = session.DeviceName;
            app.IconDataUrl ??= GetProcessIcon(session.ProcessId);
            apps.Add(app);

            signature.Append(key).Append('|')
                .Append(app.Name).Append('|')
                .Append(app.Subtitle).Append('|')
                .Append(app.Details).Append('|')
                .Append(app.Active ? '1' : '0').Append('|')
                .Append(app.DeviceId).Append('|')
                .Append(app.DeviceName).Append(';');
        }

        foreach (string stale in _appCatalogCache.Keys.Where(key => !seen.Contains(key)).ToList())
        {
            _appCatalogCache.Remove(stale);
        }

        _catalog.Apps = apps;
        string nextSignature = signature.ToString();
        bool appsChanged = !string.Equals(nextSignature, _lastAppsSignature, StringComparison.Ordinal);
        _lastAppsSignature = nextSignature;

        bool reattached = ReattachPlayingApps();
        bool autoAdded = _settings.FollowPlayingApps && AutoAddPlayingApps();
        bool endpointsChanged = RefreshSourceEndpoints();
        RefreshApplicationProcessMonitors();
        bool changed = appsChanged || reattached || autoAdded || endpointsChanged;
        if (endpointsChanged || reattached || autoAdded)
        {
            PublishGraph();
        }

        SetAppsScanCadence(changed);

        if (publish && appsChanged)
        {
            Post("catalog", _catalog);
        }
    }
    private void SetAppsScanCadence(bool changed)
    {
        int baseMs = _settings.FollowPlayingApps ? 750 : 4000;
        _appsIdleScans = changed ? 0 : Math.Min(_appsIdleScans + 1, 4);
        int interval = baseMs + (_appsIdleScans * 250);
        if (Math.Abs(_appsTimer.Interval.TotalMilliseconds - interval) > 0.5)
        {
            _appsTimer.Interval = TimeSpan.FromMilliseconds(interval);
        }
    }


    private bool ReattachPlayingApps()
    {
        bool changed = false;
        var active = _catalog.Apps
            .Where(app => app.Active && app.ProcessId.HasValue && !string.IsNullOrEmpty(app.ProcessName))
            .GroupBy(app => app.ProcessName!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in active)
        {
            var processIds = group.Select(app => app.ProcessId!.Value).ToHashSet();
            string appName = group.First().Name;
            var entry = _nodes.Values.FirstOrDefault(entry =>
                entry.Source is { Kind: SourceKind.Application } source &&
                (string.Equals(source.ProcessName, group.Key, StringComparison.OrdinalIgnoreCase) ||
                 (string.IsNullOrEmpty(source.ProcessName) &&
                  string.Equals(source.Title, appName, StringComparison.OrdinalIgnoreCase))));
            if (entry?.Source == null ||
                (entry.Source.ProcessId is uint current && processIds.Contains(current)))
            {
                continue;
            }

            uint processId = processIds.First();
            RemoveApplicationProcessMonitor(entry.Id);
            entry.Source.RetargetApplication(processId, group.Key);
            _graph.EnsureRunning(entry.Source);
            TrackApplicationProcess(entry, processId);
            UpdateSourceEndpoint(entry);
            StopApplicationProcessWatch(group.Key);
            AppLog.Info($"Reattached '{entry.Title}' to process {processId}.");
            SetStatus($"{entry.Title}: reconnected to the playing app.");
            changed = true;
        }

        return changed;
    }

    private bool AutoAddPlayingApps()
    {
        if (string.IsNullOrWhiteSpace(_settings.FollowOutputId))
        {
            return false;
        }

        var target = _catalog.Outputs
            .Concat(_catalog.Virtuals)
            .FirstOrDefault(item => string.Equals(item.Id, _settings.FollowOutputId, StringComparison.OrdinalIgnoreCase));
        if (target == null)
        {
            return false;
        }

        var outputEntry = FindOutputByDevice(target.Id);
        if (outputEntry == null)
        {
            var position = FindFreeNodePosition(640, 120, 240, 180);
            outputEntry = _catalog.Virtuals.Any(item =>
                string.Equals(item.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                ? AddVirtualOutput(target.Id, position.X, position.Y)
                : AddDeviceOutput(target.Id, position.X, position.Y);
            if (outputEntry == null)
            {
                return false;
            }
        }

        bool changed = false;
        int index = 0;
        var active = _catalog.Apps
            .Where(app => app.Active && app.ProcessId.HasValue && !string.IsNullOrEmpty(app.ProcessName))
            .GroupBy(app => app.ProcessName!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in active)
        {
            var app = group.First();
            uint processId = app.ProcessId!.Value;
            bool known = _nodes.Values.Any(entry =>
                entry.Source is { Kind: SourceKind.Application } source &&
                (source.ProcessId == processId ||
                 string.Equals(source.ProcessName, group.Key, StringComparison.OrdinalIgnoreCase)));
            if (known)
            {
                continue;
            }

            try
            {
                var source = new SourceNode(app.Name, SourceKind.Application, processId,
                    processName: app.ProcessName);
                var position = FindFreeNodePosition(60, 120 + index * 160, 220, 180);
                var entry = RegisterSource(source, position.X, position.Y);
                var restored = RestoreSavedAppRoutes(entry);
                if (restored.Count == 0)
                {
                    ConnectEntries(entry, outputEntry, publish: false);
                }

                index++;
                changed = true;
                SetStatus(restored.Count > 0
                    ? $"{app.Name}: added and restored {restored.Count} saved route{(restored.Count == 1 ? "" : "s")}."
                    : $"{app.Name}: added and connected to {outputEntry.Title}.");
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Could not auto-add '{app.Name}': {ex.Message}");
            }
        }

        if (changed && !_graph.AutoRun && _nodes.Values.Any(entry => entry.Source != null))
        {
            StartRouting();
        }

        return changed;
    }
    private (double X, double Y) FindFreeNodePosition(double x, double y, double width, double height)
    {
        const double gap = 24;
        const int columns = 32;
        const int rows = 64;
        for (int column = 0; column < columns; column++)
        {
            double candidateX = x + column * (width + gap);
            for (int row = 0; row < rows; row++)
            {
                double candidateY = y + row * (height + gap);
                bool overlaps = _nodes.Values.Any(entry =>
                {
                    double nodeWidth = entry.Width ?? 204;
                    double nodeHeight = entry.Height ?? 140;
                    return candidateX < entry.X + nodeWidth + gap &&
                           candidateX + width + gap > entry.X &&
                           candidateY < entry.Y + nodeHeight + gap &&
                           candidateY + height + gap > entry.Y;
                });

                if (!overlaps)
                {
                    return (candidateX, candidateY);
                }
            }
        }

        return (x, y);
    }

    private (string Id, string Name) DefaultRenderEndpoint()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return (device.ID, device.FriendlyName);
        }
        catch
        {
            return ("", "");
        }
    }

    /// <summary>Records the device a source is currently playing through.</summary>
    private void UpdateSourceEndpoint(NodeEntry entry)
    {
        if (entry.Source == null)
        {
            entry.SourceEndpointId = null;
            entry.SourceEndpointName = null;
            return;
        }

        switch (entry.Source.Kind)
        {
            case SourceKind.SystemLoopback:
            {
                var endpoint = DefaultRenderEndpoint();
                entry.SourceEndpointId = string.IsNullOrEmpty(endpoint.Id) ? null : endpoint.Id;
                entry.SourceEndpointName = string.IsNullOrEmpty(endpoint.Name) ? null : endpoint.Name;
                break;
            }
            case SourceKind.Application:
            {
                var app = _catalog.Apps.FirstOrDefault(item => item.ProcessId == entry.Source.ProcessId);
                entry.SourceEndpointId = string.IsNullOrEmpty(app?.DeviceId) ? null : app.DeviceId;
                entry.SourceEndpointName = string.IsNullOrEmpty(app?.DeviceName) ? null : app.DeviceName;
                break;
            }
            default:
                entry.SourceEndpointId = null;
                entry.SourceEndpointName = null;
                break;
        }
    }

    private bool RefreshSourceEndpoints()
    {
        var defaultEndpoint = DefaultRenderEndpoint();
        bool changed = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Source == null)
            {
                continue;
            }

            string? id = null;
            string? name = null;
            switch (entry.Source.Kind)
            {
                case SourceKind.SystemLoopback:
                    id = string.IsNullOrEmpty(defaultEndpoint.Id) ? null : defaultEndpoint.Id;
                    name = string.IsNullOrEmpty(defaultEndpoint.Name) ? null : defaultEndpoint.Name;
                    break;
                case SourceKind.Application:
                {
                    var app = _catalog.Apps.FirstOrDefault(item => item.ProcessId == entry.Source.ProcessId);
                    if (app != null)
                    {
                        id = string.IsNullOrEmpty(app.DeviceId) ? null : app.DeviceId;
                        name = string.IsNullOrEmpty(app.DeviceName) ? null : app.DeviceName;
                    }
                    else
                    {
                        // Keep the last endpoint while the app is silent.
                        id = entry.SourceEndpointId;
                        name = entry.SourceEndpointName;
                    }

                    break;
                }
            }

            if (entry.SourceEndpointId == id && entry.SourceEndpointName == name)
            {
                continue;
            }

            entry.SourceEndpointId = id;
            entry.SourceEndpointName = name;
            changed = true;
        }

        return changed;
    }

    private const uint ShgfiIcon = 0x100;
    private const uint ShgfiLargeIcon = 0x0;
    private readonly Dictionary<string, string?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    private string? GetProcessIcon(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            string? path = process.MainModule?.FileName;
            if (string.IsNullOrEmpty(path)) return null;
            if (_iconCache.TryGetValue(path, out var cached)) return cached;

            var info = new ShellFileInfo();
            IntPtr result = SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(),
                ShgfiIcon | ShgfiLargeIcon);
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero)
            {
                _iconCache[path] = null;
                return null;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(
                    info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                string dataUrl = "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
                _iconCache[path] = dataUrl;
                return dataUrl;
            }
            finally
            {
                DestroyIcon(info.Icon);
            }
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string path, uint fileAttributes, ref ShellFileInfo info, uint infoSize, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    private void RefreshEffectsAndChains()
    {
        _catalog.Effects = AudioProcessorCatalog.All
            .OrderBy(effect => effect.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(effect =>
            {
                var item = new CatalogItemDto
                {
                    Id = effect.TypeId,
                    Kind = "effect",
                    Name = effect.DisplayName,
                    Subtitle = effect.Description,
                    Details = effect.Description,
                };

                if (_effectParameterCache != null &&
                    _effectParameterCache.TryGetValue(effect.TypeId, out var parameters))
                {
                    item.Parameters = parameters;
                }

                return item;
            }).ToList();

        _catalog.Effects.Insert(0, new CatalogItemDto
        {
            Id = "mixer",
            Kind = "mixer",
            Name = "Mixer",
            Subtitle = "Mix with pan, polarity, delay, mute, solo and A/B crossfade.",
            Details = "A summing mixer with per-input alignment delay and polarity, bus peak metering, width and auto gain.",
        });

        _catalog.Chains = SubgraphLibrary.Chains
            .Select(chain => new CatalogItemDto
            {
                Id = chain.Name,
                Kind = "chain",
                Name = chain.Name,
                Subtitle = chain.Description,
                Details = "Saved processing chain",
                Elements = chain.Elements.Select(element => new ChainElementDto
                {
                    TypeId = element.TypeId,
                    Parameters = new Dictionary<string, float>(element.Parameters),
                }).ToList(),
            }).ToList();

        _catalog.FrameTemplates = BuildFrameTemplateCatalog();
    }

    /// <summary>
    /// Builds effect parameter metadata on first use (chain editor) instead of
    /// constructing every processor during startup.
    /// </summary>
    private void EnsureEffectParameterCatalog()
    {
        if (_effectParameterCache != null ||
            _effectParameterBuild is { IsCompleted: false } ||
            _disposed)
        {
            return;
        }

        _effectParameterBuild = Task.Run(() =>
        {
            var cache = new Dictionary<string, List<ParameterDto>>(StringComparer.Ordinal);
            foreach (var descriptor in AudioProcessorCatalog.All)
            {
                IAudioProcessor? live = null;
                try
                {
                    live = descriptor.Create();
                    if (live is IParameterizedProcessor parameterized)
                    {
                        cache[descriptor.TypeId] = BuildParameterDtos(parameterized);
                    }
                }
                catch
                {
                }
                finally
                {
                    if (live is IDisposable disposable)
                    {
                        try { disposable.Dispose(); } catch { }
                    }
                }
            }

            if (_disposed || _window.Dispatcher.HasShutdownStarted ||
                _window.Dispatcher.HasShutdownFinished)
            {
                return;
            }

            try
            {
                _window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_disposed) return;
                    _effectParameterCache = cache;
                    RefreshEffectsAndChains();
                    Post("catalog", _catalog);
                }));
            }
            catch
            {
                // The window may be closing while the background build finishes.
            }
        });
    }

    private static Dictionary<string, List<ParameterDto>> BuildEffectParameterCatalog(
        IEnumerable<string>? typeIds = null)
    {
        var wanted = typeIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cache = new Dictionary<string, List<ParameterDto>>(StringComparer.Ordinal);
        foreach (var descriptor in AudioProcessorCatalog.All)
        {
            if (wanted != null && !wanted.Contains(descriptor.TypeId))
            {
                continue;
            }

            IAudioProcessor? live = null;
            try
            {
                live = descriptor.Create();
                if (live is IParameterizedProcessor parameterized)
                {
                    cache[descriptor.TypeId] = BuildParameterDtos(parameterized);
                }
            }
            catch
            {
            }
            finally
            {
                if (live is IDisposable disposable)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }
        }

        return cache;
    }

    private static List<ParameterDto> BuildParameterDtos(IParameterizedProcessor parameterized)
    {
        var result = new List<ParameterDto>();
        for (int index = 0; index < parameterized.Parameters.Count; index++)
        {
            var parameter = parameterized.Parameters[index];
            if (parameter.Name is SpectrumProcessor.TapParameterName or SpectrogramProcessor.TapParameterName or TranscriptionProcessor.TapParameterName or DbMeterProcessor.TapParameterName) continue;
            if (parameterized is DbMeterProcessor && parameter.Name == "Orientation") continue;
            result.Add(new ParameterDto
            {
                ProcessorIndex = 0,
                ParameterIndex = index,
                Name = parameter.Name,
                Min = parameter.Min,
                Max = parameter.Max,
                Value = parameter.Get(),
                Unit = parameter.Unit,
                Logarithmic = parameter.Logarithmic,
                IsToggle = parameter.IsToggle,
                IsInteger = parameter.IsInteger,
                IsChoice = parameter.IsChoice,
                Options = parameter.Options,
            });
        }

        return result;
    }
}
