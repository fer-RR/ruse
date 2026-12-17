using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    /// <summary>Disposes recorders that are not in the render graph yet.</summary>
    private void DisposeInactiveOutputs()
    {
        foreach (var entry in _nodes.Values)
        {
            if (entry.Output is { } output && !_graph.Outputs.Contains(output))
            {
                output.Dispose();
            }
        }
    }

    // Keep a parameterless overload: WPF dispatches this method as a
    // zero-argument delegate during startup.
    private void StartRouting() => StartRouting(null);

    private void StartRouting(IReadOnlySet<string>? fileIds)
    {
        StartupTrace("StartRouting enter");
        EnsureAppCatalogForRouting();
        if (_routingStopTask is { IsCompleted: false })
        {
            _restartAfterStop = true;
            SetStatus("Stopping routing; start is queued.");
            return;
        }

        if (_routingStartTask is { IsCompleted: false })
        {
            return;
        }

        _pendingFileStartIds = fileIds;
        _routingStartTask = StartRoutingAsync();
    }

    private static bool ShouldAutostartFile(
        string entryId, IReadOnlySet<string>? fileIds, bool fileAutoplay) =>
        fileIds != null ? fileIds.Contains(entryId) : fileAutoplay;

    private async Task StartRoutingAsync()
    {
        IReadOnlySet<string>? fileIds = _pendingFileStartIds;
        _pendingFileStartIds = null;
        _recoveryFileIds = null;
        try
        {
            if (_disposed)
            {
                return;
            }

            _routingFaultStopped = false;
            string? endpointConflict = FindOutputEndpointConflict();
            if (endpointConflict != null)
            {
                ShowError(endpointConflict);
                return;
            }

            int graphRate = ResolveGraphSampleRate();
            bool timelineLocked = _timeline is { } lockedTimeline &&
                lockedTimeline.Project.Tracks?.Any(track => track is { Clips: { Count: > 0 } }) == true;
            var incompatibleOutput = _graph.Outputs.FirstOrDefault(output =>
                !output.IsFileRecorder && !output.CanAcceptGraphRate(graphRate));
            if (incompatibleOutput != null)
            {
                ShowError(timelineLocked
                    ? $"The timeline project is {_timeline!.Project.SampleRate} Hz, so the graph " +
                      $"stays at {graphRate} Hz, but output '{incompatibleOutput.Title}' " +
                      $"supports {incompatibleOutput.PreferredSampleRate} Hz. Use a matching " +
                      "output or convert the project to that rate."
                    : $"The graph is running at {graphRate} Hz but output " +
                      $"'{incompatibleOutput.Title}' prefers " +
                      $"{incompatibleOutput.PreferredSampleRate} Hz. Choose the matching graph " +
                      "rate in Advanced audio settings, then start routing again.");
                return;
            }

            if (timelineLocked &&
                _timeline is { } activeTimeline &&
                activeTimeline.Project.SampleRate is 44100 or 48000 or 96000 &&
                activeTimeline.Project.SampleRate != graphRate)
            {
                ShowError(
                    $"The timeline project is {activeTimeline.Project.SampleRate} Hz " +
                    $"but the graph is {graphRate} Hz. The graph must follow the " +
                    "timeline rate; apply the matching rate in Advanced audio settings " +
                    "before starting routing.");
                return;
            }

            AppLog.Info(
                $"Graph rate: {graphRate} Hz " +
                $"(requested {_settings.GraphSampleRate}, primary " +
                $"{(_graph.Outputs.FirstOrDefault(output => !output.IsFileRecorder && !output.IsNetworkOutput)?.PreferredSampleRate ?? 0)} Hz).");
            ApplyAsioEngineTiming();
            _graph.AutoRun = true;
            _graph.StartEngine();
            int started = 0;
            int recordings = 0;
            int armed = 0;
            int unarmed = 0;
            int playersWithoutFile = 0;
            var outputsToStart = new List<(string Title, OutputNode Output)>();
            var sourcesToStart = new List<(string Title, SourceNode Source)>();

            // Recorder setup touches files and controller state, so keep it on
            // the UI thread. Ordinary endpoints are initialized below.
            foreach (var entry in _nodes.Values)
            {
                if (entry.Output is not { IsRunning: false } output)
                {
                    continue;
                }

                try
                {
                    if (output.IsNetworkOutput && output.Muted)
                    {
                        continue;
                    }

                    if (output.IsFileRecorder)
                    {
                        if (!output.AutoStart)
                        {
                            continue;
                        }

                        if (output.RecorderMode == RecorderMode.On)
                        {
                            if (StartRecorder(entry, output, autoStarted: true)) recordings++;
                            else if (!output.AutoSave && !output.HasRecordingPath) unarmed++;
                        }
                        else if (output.RecorderMode == RecorderMode.Armed)
                        {
                            armed++;
                            if (!output.AutoSave && !output.HasRecordingPath) unarmed++;
                        }
                        else if (!output.AutoSave && !output.HasRecordingPath)
                        {
                            unarmed++;
                        }

                        continue;
                    }

                    outputsToStart.Add((entry.Title, output));
                }
                catch (Exception ex)
                {
                    ShowError($"Could not start '{entry.Title}': {ex.Message}", ex,
                        "Retry routing", "retry-routing");
                }
            }

            foreach (var entry in _nodes.Values)
            {
                if (entry.Source is not { IsRunning: false } source)
                {
                    continue;
                }

                if (source.Kind == SourceKind.Tts)
                {
                    continue;
                }
                if (source.Kind == SourceKind.File)
                {
                    if (!source.HasFile)
                    {
                        playersWithoutFile++;
                        continue;
                    }

                    // A group Play starts routing but must not start file
                    // players from other frames. A plain routing start follows
                    // the autoplay setting and leaves players stopped otherwise.
                    if (!ShouldAutostartFile(entry.Id, fileIds, _graph.FileAutoplay))
                    {
                        continue;
                    }
                }

                if (source.Kind == SourceKind.Network && source.Muted)
                {
                    continue;
                }

                sourcesToStart.Add((entry.Title, source));
            }

            ApplyDirectOutputPolicy();
            SetStatus("Starting routing...");
            PublishGraph();
            PublishTelemetry(force: true);

            var errors = new List<string>();
            await Task.Run(() =>
            {
                foreach (var item in outputsToStart)
                {
                    try
                    {
                        item.Output.Start();
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Could not start '{item.Title}': {ex.Message}");
                    }
                }

                long fileStart = _graph.NextFileStartTimestamp();
                foreach (var item in sourcesToStart)
                {
                    try
                    {
                        // File players share one future anchor so stems and
                        // other grouped files start sample-aligned instead of
                        // at each thread's wake time.
                        if (item.Source.Kind == SourceKind.File)
                        {
                            item.Source.StartAt(fileStart);
                        }
                        else
                        {
                            item.Source.Start();
                        }

                        started++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Could not start '{item.Title}': {ex.Message}");
                    }
                }
            }).ConfigureAwait(true);

            if (_disposed)
            {
                return;
            }

            foreach (string error in errors)
            {
                ShowError(error, null, "Retry routing", "retry-routing");
            }

            AutoEnableNativeRoutes();
            ActivateNativeRoutes();
            _graph.StartEngine();
            RefreshApplicationProcessMonitors();
            EnsureApplicationProcessWatch();
            _running = _graph.AutoRun;
            SetAudioPriorityBoost(_running);
            int outputCount = _graph.Outputs.Count;
            string recordingNote = recordings > 0 ? $", {recordings} recording(s)" : string.Empty;
            string armedNote = armed > 0 ? $", {armed} armed" : string.Empty;
            string unarmedNote = unarmed > 0 ? $"; {unarmed} recorder(s) need a file" : string.Empty;
            string playerNote = playersWithoutFile > 0
                ? $"; {playersWithoutFile} file player(s) need a file"
                : string.Empty;
            SetStatus($"Routing started \u2014 {started} source(s), {outputCount} output(s){recordingNote}{unarmedNote}{playerNote}.");
            PublishGraph();
            PublishTelemetry(force: true);
            WarnIfWindows10LowLatencySampleRate();
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ShowError("Routing could not start: " + ex.Message, ex,
                    "Retry routing", "retry-routing");
            }
        }
        finally
        {
            _routingStartTask = null;
        }
    }
    private void StopRouting() => _ = StopRoutingAsync();

    /// <summary>
    /// Realtek ASIO is a WASAPI shim over the Realtek HD Audio endpoint. A
    /// WASAPI output on that same endpoint (or the endpoint properties dialog)
    /// reopens the device under the ASIO driver and has crashed
    /// <c>rthdasio64.dll</c>. Keep one path per physical endpoint.
    /// </summary>
    private static bool SamePhysicalEndpoint(OutputNode a, OutputNode b)
    {
        if (ReferenceEquals(a, b) ||
            a.IsFileRecorder || b.IsFileRecorder ||
            a.IsNetworkOutput || b.IsNetworkOutput ||
            a.IsAsioOutput == b.IsAsioOutput)
        {
            return false;
        }

        OutputNode asio = a.IsAsioOutput ? a : b;
        OutputNode wasapi = a.IsAsioOutput ? b : a;
        string driver = AsioIds.NameFromId(asio.DeviceId);
        return driver.Contains("Realtek", StringComparison.OrdinalIgnoreCase) &&
               wasapi.Title.Contains("Realtek", StringComparison.OrdinalIgnoreCase);
    }

    private string? FindOutputEndpointConflict()
    {
        var outputs = _nodes.Values
            .Select(entry => entry.Output)
            .Where(output => output != null && !output.IsFileRecorder && !output.IsNetworkOutput)
            .Cast<OutputNode>()
            .ToList();
        for (int i = 0; i < outputs.Count; i++)
        {
            for (int j = i + 1; j < outputs.Count; j++)
            {
                if (!SamePhysicalEndpoint(outputs[i], outputs[j]))
                {
                    continue;
                }

                return $"'{outputs[i].Title}' and '{outputs[j].Title}' use the same physical Realtek endpoint. " +
                       "Keep only one: Realtek ASIO takes the endpoint exclusively and the Realtek driver crashes " +
                       "when a WASAPI output reopens it. Delete one of the two output nodes, then start routing again.";
            }
        }

        return null;
    }

    private bool HasRunningAsioConflict(OutputNode output)
    {
        foreach (var entry in _nodes.Values)
        {
            var other = entry.Output;
            if (other != null && other.IsAsioOutput && other.IsRunning &&
                SamePhysicalEndpoint(other, output))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Aligns the graph block with the ASIO device buffer before the renderer
    /// compiles. When the device buffer is a whole number of blocks the ring
    /// settles at one block instead of overshooting to two, which is the
    /// difference between ~5 ms and ~9 ms output latency.
    /// </summary>
    private int ResolveGraphSampleRate()
    {
        int requested = _settings.GraphSampleRate switch
        {
            "44100" => 44100,
            "48000" => 48000,
            "96000" => 96000,
            _ => 0,
        };

        int current = AudioEngineConfig.SampleRate;
        if (requested > 0 && requested != current)
        {
            AppLog.Info(
                $"Graph rate request {requested} Hz is not active; " +
                $"the current output/timeline keeps {current} Hz.");
        }

        return current;
    }

    private void ApplyAsioEngineTiming()
    {
        OutputNode? asio = _graph.Outputs.FirstOrDefault(output =>
            output.IsAsioOutput && output.AutoStart);
        if (asio == null)
        {
            return;
        }

        AsioDriverDescriptor? descriptor =
            AsioCatalog.Find(AsioIds.NameFromId(asio.DeviceId), refreshUnavailable: true);
        if (descriptor == null)
        {
            return;
        }

        int buffer = AsioBufferPolicy.Choose(
            descriptor, AsioBufferPolicy.DefaultRequestedFrames);
        if (buffer < AudioEngineConfig.MinBlockFrames ||
            buffer > AudioEngineConfig.MaxBlockFrames)
        {
            return;
        }

        // Only override the low-latency profile. A manual 5/7.5/10 ms choice is
        // the user's explicit trade-off and stays in charge.
        if (AudioEngineConfig.BlockFrames <= 120 && buffer >= 96)
        {
            AudioEngineConfig.Configure(
                buffer,
                buffer,
                AudioEngineConfig.OutputBufferPeriods,
                AudioEngineConfig.OutputBufferManualMs);
            asio.AsioAlignedBlockFrames = buffer;
            AppLog.Info(
                $"ASIO '{descriptor.Name}': engine block aligned to {buffer} frames " +
                $"({buffer * 1000.0 / AudioEngineConfig.SampleRate:0.00} ms).");
        }
    }

    private void WarnIfWindows10LowLatencySampleRate()
    {
        if (!_settings.LowLatencyWasapi ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ||
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            _lastWindows10SampleRateWarning = "";
            return;
        }

        var mismatches = _graph.Outputs
            .Where(output => output.IsRunning &&
                !output.IsExclusiveActive &&
                output.EndpointMixSampleRate > 0 &&
                output.EndpointMixSampleRate != AudioEngineConfig.SampleRate)
            .GroupBy(output => output.DeviceId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        if (mismatches.Count == 0)
        {
            _lastWindows10SampleRateWarning = "";
            return;
        }

        string devices = string.Join(", ", mismatches.Select(output =>
            $"'{output.Title}' ({output.EndpointMixSampleRate} Hz)"));
        string message =
            "Windows 10 low-latency WASAPI needs a 48 kHz playback endpoint. " +
            $"Not 48 kHz: {devices}. Ruse is using standard shared mode. " +
            "Fix it in Windows: Settings > System > Sound > device properties > " +
            "Advanced > Default Format > 48,000 Hz (Studio Quality), then restart routing.";
        if (string.Equals(message, _lastWindows10SampleRateWarning, StringComparison.Ordinal))
        {
            return;
        }

        _lastWindows10SampleRateWarning = message;
        AppLog.Warning(message);
        ShowToast(message);
    }

    private async Task StopRoutingAsync()
    {
        if (_routingStartTask is { IsCompleted: false } starting)
        {
            SetStatus("Waiting for routing to start before stopping...");
            await starting.ConfigureAwait(true);
        }

        if (_routingStopTask is { IsCompleted: false } stopping)
        {
            await stopping.ConfigureAwait(true);
            return;
        }

        if (_disposed)
        {
            return;
        }

        _routingFaultStopped = false;
        var recorders = _nodes.Values.Select(entry => entry.Output)
            .Where(output => output?.IsRecording == true).Cast<OutputNode>().ToList();
        var sources = _graph.Sources.ToArray();
        var outputs = _graph.Outputs.ToArray();
        _graph.AutoRun = false;
        _running = false;
        SetAudioPriorityBoost(false);
        SetStatus("Stopping routing...");
        PublishGraph();
        PublishTelemetry(force: true);

        var stopTask = Task.Run(() =>
        {
            _graph.StopEngine();
            foreach (var source in sources)
            {
                try { source.Stop(); }
                catch (Exception ex)
                {
                    AppLog.Warning($"Could not stop source '{source.Title}': {ex.Message}");
                }
            }

            foreach (var output in outputs)
            {
                try { output.Stop(); }
                catch (Exception ex)
                {
                    AppLog.Warning($"Could not stop output '{output.Title}': {ex.Message}");
                }
            }
        });

        _routingStopTask = stopTask;
        try
        {
            await stopTask.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Routing stop failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_routingStopTask, stopTask))
            {
                _routingStopTask = null;
            }
        }

        if (_disposed)
        {
            return;
        }

        int saved = recorders.Count(output => string.IsNullOrEmpty(output.RecordingError));
        int failed = recorders.Count - saved;
        SetStatus(recorders.Count == 0
            ? "Routing stopped."
            : $"Routing stopped · {saved} recording(s) saved{(failed > 0 ? $", {failed} failed" : string.Empty)}.");
        PublishGraph();
        PublishTelemetry(force: true);

        if (_restartAfterStop && !_disposed)
        {
            _restartAfterStop = false;
            StartRouting();
        }
    }

    private void SetMicrophoneMute(bool muted)
    {
        _micMuted = muted;
        int affected = 0;
        foreach (var source in _graph.Sources.Where(source => source.Kind == SourceKind.Device))
        {
            source.Muted = muted;
            affected++;
        }

        SetStatus(muted ? $"Microphones muted · {affected} input(s)." : "Microphones live again.");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void ChooseRecorderFile(string id, string formatName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output) return;
        var format = AudioFileFormats.Get(AudioFileFormats.Parse(formatName));
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Choose recording destination",
            Filter = format.Filter,
            FileName = output.HasRecordingPath ? output.RecordingPath : $"ruse-recording.{format.Extension}",
            DefaultExt = format.Extension,
            AddExtension = true,
            InitialDirectory = output.SaveToSamples ? SampleDirectory() : RecordingDirectory(),
        };
        if (dialog.ShowDialog(_window) != true) return;

        output.SetRecordingDestination(dialog.FileName, format.Format);
        entry.Title = output.Title;
        if (_graph.AutoRun && output.RecorderMode == RecorderMode.On)
        {
            StartRecorder(entry, output);
        }

        SetStatus($"Recorder destination set: {Path.GetFileName(dialog.FileName)}");
        PublishGraph();
    }

    private void StopRecorder(string id)
    {
        SetRecorderMode(id, RecorderMode.Off.ToString());
    }

    private void SetRecorderFormat(string id, string formatName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output) return;
        var format = AudioFileFormats.Get(AudioFileFormats.Parse(formatName));
        string path = output.HasRecordingPath
            ? Path.ChangeExtension(output.RecordingPath, format.Extension)
            : string.Empty;
        output.SetRecordingDestination(path, format.Format);
        if (!AudioFileFormats.SupportsSampleRate(format.Format, output.RecorderSampleRate))
        {
            output.SetRecorderSampleRate(48000);
        }

        entry.Title = string.IsNullOrEmpty(path) ? "File recorder" : output.Title;
        output.Title = entry.Title;
        PublishGraph();
    }

    private void SetRecorderSampleRate(string id, int sampleRate)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Output is not { IsFileRecorder: true } output)
        {
            return;
        }

        if (output.IsRecording)
        {
            SetStatus("Stop recording before changing the sample rate.", isError: true);
            return;
        }

        if (!AudioFileFormats.SupportsSampleRate(output.RecordingFormat, sampleRate))
        {
            SetStatus(
                $"{AudioFileFormats.Get(output.RecordingFormat).DisplayName} does not support {sampleRate} Hz recording.",
                isError: true);
            return;
        }

        output.SetRecorderSampleRate(sampleRate);
        PublishGraph();
    }

    private void DuplicateNode(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Output != null)
        {
            SetStatus("Outputs and recorders cannot be duplicated.", isError: true);
            return;
        }

        var copy = CaptureNode(entry) with
        {
            Id = Guid.NewGuid().ToString("N"),
            X = entry.X + 40,
            Y = entry.Y + 40,
            Title = entry.Title,
        };
        var restored = RestoreNodeSnapshot(copy);
        if (restored == null) return;
        var redoSnapshot = CaptureNode(restored);
        PushAction("Duplicate node",
            undo: () =>
            {
                RemoveEntryInternal(restored.Id);
                PublishGraph();
            },
            redo: () =>
            {
                RestoreNodeSnapshot(redoSnapshot);
                PublishGraph();
            });
        SetStatus($"Duplicated '{entry.Title}'.");
        PublishGraph();
    }

    private void MoveNodes(BridgeMessage message)
    {
        if (!message.Payload.TryGetProperty("positions", out var positions) ||
            positions.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var changes = new List<(string Id, double OldX, double OldY, double NewX, double NewY)>();
        foreach (var item in positions.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idValue) ||
                !item.TryGetProperty("x", out var xValue) ||
                !item.TryGetProperty("y", out var yValue) ||
                idValue.GetString() is not { } nodeId ||
                !_nodes.TryGetValue(nodeId, out var entry))
            {
                continue;
            }

            double x = xValue.GetDouble();
            double y = yValue.GetDouble();
            changes.Add((nodeId, entry.X, entry.Y, x, y));
            entry.X = x;
            entry.Y = y;
        }

        if (changes.Count == 0) return;
        PushAction("Tidy graph",
            undo: () =>
            {
                foreach (var change in changes) SetNodePosition(change.Id, change.OldX, change.OldY, publish: false);
                PublishGraph();
            },
            redo: () =>
            {
                foreach (var change in changes) SetNodePosition(change.Id, change.NewX, change.NewY, publish: false);
                PublishGraph();
            });
        PublishGraph();
    }

    private void BuildLiveGraph(uint processId)
    {
        _graph.AutoRun = false;
        var source = RegisterSource(new SourceNode("Live audio", SourceKind.Application, processId), 40, 140);
        var modifier = AddEffect(HighPassProcessor.Id, 400, 140);
        var output = _catalog.Outputs.FirstOrDefault() is { } first
            ? AddDeviceOutput(first.Id, 740, 140)
            : null;
        ConnectEntries(source, modifier);
        if (output != null)
        {
            ConnectEntries(modifier, output);
        }

        SetStatus("Live graph · carrying real audio.");
        StartRouting();
    }

    private void BuildDemoGraph()
    {
        _graph.AutoRun = false;
        var discord = RegisterSource(new SourceNode("Discord", SourceKind.Application, 1234), 40, 40);
        var game = RegisterSource(new SourceNode("Game (Counter-Strike)", SourceKind.Application, 5678), 40, 280);
        var mic = RegisterSource(new SourceNode("Microphone", SourceKind.Device, deviceId: _catalog.Inputs.FirstOrDefault()?.Id), 40, 560);
        var spotify = RegisterSource(new SourceNode("Spotify", SourceKind.Application, 91011), 40, 800);
        var highPass = AddEffect(HighPassProcessor.Id, 390, 250);
        var compressor = AddEffect("compressor", 680, 500);

        var headphones = _catalog.Outputs.FirstOrDefault() is { } first ? AddDeviceOutput(first.Id, 900, 70) : null;
        var virtualOutput = _catalog.Virtuals.FirstOrDefault() is { } virtualItem ? AddVirtualOutput(virtualItem.Id, 930, 560) : null;
        var recorder = RegisterOutput(OutputNode.CreateForFile(string.Empty, AudioFileFormat.Wav24), 930, 850);

        if (headphones != null)
        {
            ConnectEntries(discord, headphones);
            ConnectEntries(game, headphones);
            ConnectEntries(spotify, headphones);
        }

        ConnectEntries(mic, highPass);
        ConnectEntries(highPass, compressor);
        if (virtualOutput != null)
        {
            ConnectEntries(compressor, virtualOutput);
            ConnectEntries(discord, virtualOutput);
        }

        ConnectEntries(compressor, recorder);
        StartRouting();
    }
}
