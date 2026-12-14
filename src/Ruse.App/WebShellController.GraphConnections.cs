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
    /// <summary>
    /// Connects two nodes with a default audio cable when their roles allow it.
    /// Mirrors <see cref="ConnectNodes"/> validation so an overlap drop never
    /// opens an error dialog. Returns the new link, or null when no safe
    /// connection exists.
    /// </summary>
    private LinkEntry? TryAutoConnect(NodeEntry a, NodeEntry b)
    {
        if (a.Id == b.Id)
        {
            return null;
        }

        NodeEntry from;
        NodeEntry to;
        if (CanProvideAudio(a) && CanReceiveAudio(b))
        {
            from = a;
            to = b;
        }
        else if (CanProvideAudio(b) && CanReceiveAudio(a))
        {
            from = b;
            to = a;
        }
        else
        {
            return null;
        }

        if (WouldCreateCycle(from.Id, to.Id) ||
            _links.Any(link => link.From == from.Id && link.To == to.Id &&
                               link.Kind != "sidechain" && link.Kind != "barge-key"))
        {
            return null;
        }

        try
        {
            var link = ConnectEntries(from, to, publish: false);
            link.Enabled = true;
            ApplyLinkRouting(link, publish: false);
            SetStatus($"Connected {from.Title} to {to.Title}.");
            return link;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Could not auto-connect '{from.Title}' to '{to.Title}': {ex.Message}");
            return null;
        }
    }

    private static bool CanProvideAudio(NodeEntry entry) =>
        entry.Source != null || entry.Modifier != null;

    private static bool CanReceiveAudio(NodeEntry entry) =>
        entry.Output != null || entry.Modifier != null;

    private void ConnectNodes(string fromId, string toId, string kind = "", float gain = 1, bool enabled = true)
    {
        if (!_nodes.TryGetValue(fromId, out var from) || !_nodes.TryGetValue(toId, out var to) || fromId == toId)
        {
            SetStatus("Choose a source or modifier OUT and a modifier or output IN.", isError: true);
            return;
        }

        bool sidechain = string.Equals(kind, "sidechain", StringComparison.OrdinalIgnoreCase);
        bool barge = string.Equals(kind, "barge-key", StringComparison.OrdinalIgnoreCase);
        if (!sidechain && !barge && WouldCreateCycle(fromId, toId))
        {
            SetStatus("That cable would create an audio loop.", isError: true);
            return;
        }

        if (sidechain &&
            ((from.Source == null && from.Modifier == null) || to.Modifier == null ||
             !to.Modifier.Processors.Any(SidechainRouting.Supports)))
        {
            SetStatus("Connect a source or effect output to a modifier that supports sidechain input.", isError: true);
            return;
        }

        if (barge && (from.Modifier == null ||
                      !from.Modifier.Processors.Any(processor => processor is TranscriptionProcessor or TranslatorProcessor) ||
                      to.Source?.Kind != SourceKind.Tts))
        {
            SetStatus("Connect a transcriber or translator output to a TTS key input.", isError: true);
            return;
        }

        if (barge && string.Equals(to.TtsSourceNodeId, from.Id, StringComparison.Ordinal))
        {
            SetStatus("A TTS node cannot use its own text source as a barge-in key.", isError: true);
            return;
        }

        if (_links.Any(link => link.From == fromId && link.To == toId &&
                               (barge
                                   ? link.Kind == "barge-key"
                                   : sidechain
                                       ? link.Kind == "sidechain"
                                       : link.Kind != "sidechain" && link.Kind != "barge-key")))
        {
            SetStatus("Those nodes are already connected.", isError: true);
            return;
        }

        var link = ConnectEntries(from, to, gain: gain, publish: false,
            kind: barge ? "barge-key" : sidechain ? "sidechain" : null);
        link.Enabled = enabled;
        ApplyLinkRouting(link, publish: false);
        PushConnect(link);
        SetStatus(barge
            ? $"Connected {from.Title} as a TTS barge-in key."
            : sidechain
                ? $"Connected {from.Title} as a sidechain key."
                : $"Connected {from.Title} to {to.Title}.");
        PublishGraph();
    }

    private bool WouldCreateCycle(string fromId, string toId)
    {
        var pending = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        pending.Push(toId);
        while (pending.Count > 0)
        {
            string id = pending.Pop();
            if (string.Equals(id, fromId, StringComparison.Ordinal))
            {
                return true;
            }

            if (!seen.Add(id))
            {
                continue;
            }

            foreach (var link in _links)
            {
                if (link.From == id && link.Kind is not ("sidechain" or "barge-key"))
                {
                    pending.Push(link.To);
                }
            }
        }

        return false;
    }

    private LinkEntry ConnectEntries(NodeEntry from, NodeEntry to, float gain = 1, bool publish = false, string? linkId = null, string? kind = null)
    {
        if (to.Output != null)
        {
            // Inactive file recorders join the graph lazily, on first route.
            _graph.AddOutputNode(to.Output);
        }

        if (kind == "barge-key")
        {
            // Control-only cable: speech activity from the producer stops the
            // connected TTS; nothing is routed through the audio graph.
        }
        else if (kind == "sidechain")
        {
            if (to.Modifier == null ||
                !to.Modifier.Processors.Any(SidechainRouting.Supports))
            {
                throw new InvalidOperationException($"Cannot use {from.Title} as a sidechain key for {to.Title}.");
            }

            if (from.Source != null)
            {
                _graph.ConnectSourceToModifierSidechain(from.Source, to.Modifier);
            }
            else if (from.Modifier != null)
            {
                _graph.ConnectModifierToModifierSidechain(from.Modifier, to.Modifier);
            }
            else
            {
                throw new InvalidOperationException($"Cannot use {from.Title} as a sidechain key for {to.Title}.");
            }

            SetNoteKey(from, to, true);
        }
        else if (from.Source != null && to.Output != null)
        {
            kind = "direct";
            _graph.Connect(from.Source, to.Output, gain);
        }
        else if (from.Source != null && to.Modifier != null)
        {
            kind = "source-modifier";
            _graph.ConnectSourceToModifier(from.Source, to.Modifier);
        }
        else if (from.Modifier != null && to.Output != null)
        {
            kind = "modifier-output";
            _graph.ConnectModifierToOutput(from.Modifier, to.Output, gain);
        }
        else if (from.Modifier != null && to.Modifier != null)
        {
            kind = "modifier-modifier";
            _graph.ConnectModifierToModifier(from.Modifier, to.Modifier);
        }
        else
        {
            throw new InvalidOperationException($"Cannot connect {from.Title} to {to.Title}.");
        }

        var link = new LinkEntry
        {
            Id = linkId ?? Guid.NewGuid().ToString("N"),
            From = from.Id,
            To = to.Id,
            Kind = kind!,
            Gain = gain,
        };
        _links.Add(link);
        InvalidateLinkIndex();
        SyncMixerInput(link);
        if (to.Output != null)
        {
            DisableNativeOnSharedOutput(to.Output);
        }

        if (_running)
        {
            AutoEnableNativeRoutes();
            if (to.Output != null)
            {
                // Re-evaluate the callback producer and recorder follower
                // flags whenever an output joins the live route. A recorder
                // added mid-route must not pace a second render clock, and a
                // new direct/ASIO output changes which output owns the clock.
                ApplyDirectOutputPolicy();
            }
        }

        if (publish) PublishGraph();
        return link;
    }

    private void DisconnectLink(string id)
    {
        var link = _links.FirstOrDefault(item => item.Id == id);
        if (link == null) return;
        var captured = CloneLink(link);
        RemoveLinkInternal(link);
        PushDisconnect(captured);
        SetStatus("Cable disconnected.");
        PublishGraph();
    }

    private void RemoveLinkInternal(LinkEntry link, bool releaseNative = true)
    {
        var current = _links.FirstOrDefault(item => item.Id == link.Id);
        if (current == null)
        {
            return;
        }

        RemoveMixerInput(current);
        if (releaseNative && current.Native)
        {
            DisableNativeChainForLink(current);
        }

        if (_nodes.TryGetValue(current.From, out var from) && _nodes.TryGetValue(current.To, out var to))
        {

            switch (current.Kind)
            {
                case "direct" when from.Source != null && to.Output != null:
                    _graph.Disconnect(from.Source, to.Output);
                    break;
                case "sidechain" when from.Source != null && to.Modifier != null:
                    _graph.DisconnectSourceFromModifierSidechain(from.Source, to.Modifier);
                    break;
                case "sidechain" when from.Modifier != null && to.Modifier != null:
                    _graph.DisconnectModifierFromModifierSidechain(from.Modifier, to.Modifier);
                    break;
                case "source-modifier" when from.Source != null && to.Modifier != null:
                    _graph.DisconnectSourceFromModifier(from.Source, to.Modifier);
                    break;
                case "modifier-output" when from.Modifier != null && to.Output != null:
                    _graph.DisconnectModifierFromOutput(from.Modifier, to.Output);
                    break;
                case "modifier-modifier" when from.Modifier != null && to.Modifier != null:
                    _graph.DisconnectModifierFromModifier(from.Modifier, to.Modifier);
                    break;
            }

            if (current.Kind == "sidechain")
            {
                SetNoteKey(from, to, false);
            }
        }

        _links.Remove(current);
        InvalidateLinkIndex();
        if (_nodes.TryGetValue(current.To, out var removedTarget) && removedTarget.Output != null)
        {
            TryRestoreNativeFallback(removedTarget.Output);
            if (_running)
            {
                ApplyDirectOutputPolicy();
            }
        }
    }

    private void DisconnectNode(string id)
    {
        var links = _links.Where(link => link.From == id || link.To == id).Select(CloneLink).ToList();
        if (links.Count == 0) return;

        foreach (var link in _links.Where(link => link.From == id || link.To == id).ToList())
        {
            RemoveLinkInternal(link);
        }

        PushAction("Disconnect routes",
            undo: () =>
            {
                RestoreLinks(links);
                PublishGraph();
            },
            redo: () =>
            {
                foreach (var link in links) RemoveLinkInternal(link);
                PublishGraph();
            });

        SetStatus("Node routes disconnected.");
        PublishGraph();
    }

    private void AddRouteCheckTestTone()
    {
        var output = _nodes.Values.FirstOrDefault(entry =>
            entry.Output != null && !entry.Output.IsFileRecorder && !entry.Output.IsNetworkOutput);
        if (output == null)
        {
            ShowError("Add an output before testing the route.");
            return;
        }

        ClearRouteCheckTestTone(announce: false);

        var existing = _nodes.Values.FirstOrDefault(entry =>
            entry.Source is { Kind: SourceKind.Tone } source &&
            string.Equals(source.Title, "Route test tone", StringComparison.Ordinal));
        NodeEntry toneEntry;
        bool createdNode = false;
        if (existing?.Source is { } toneSource)
        {
            toneEntry = existing;
            toneSource.SetTone(1000f, ToneWaveform.Sine, -30f);
        }
        else
        {
            var tone = new SourceNode("Route test tone", SourceKind.Tone);
            tone.SetTone(1000f, ToneWaveform.Sine, -30f);
            toneEntry = RegisterSource(tone, 80, 520);
            createdNode = true;
        }

        bool addedLink = false;
        LinkEntry? link = _links.FirstOrDefault(item =>
            item.From == toneEntry.Id && item.To == output.Id && item.Enabled);
        if (link == null)
        {
            link = ConnectEntries(toneEntry, output);
            addedLink = true;
        }

        if (!_running)
        {
            StartRouting();
        }

        _routeTestToneNodeId = toneEntry.Id;
        _routeTestToneLinkId = link?.Id;
        _routeTestToneOutputTitle = output.Title;
        _routeTestToneLinkAdded = addedLink;
        _routeTestToneNodeCreated = createdNode;
        _routeTestToneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _routeTestToneTimer.Tick += OnRouteTestToneExpired;
        _routeTestToneTimer.Start();

        PublishGraph();
        SetStatus($"Test tone connected to {output.Title} for 10 seconds.");
    }

    private void OnRouteTestToneExpired(object? sender, EventArgs e)
    {
        if (sender is DispatcherTimer timer)
        {
            timer.Stop();
            timer.Tick -= OnRouteTestToneExpired;
        }

        if (ReferenceEquals(_routeTestToneTimer, sender))
        {
            _routeTestToneTimer = null;
        }

        ClearRouteCheckTestTone();
    }

    private void ClearRouteCheckTestTone(bool announce = true)
    {
        _routeTestToneTimer?.Stop();
        if (_routeTestToneTimer != null)
        {
            _routeTestToneTimer.Tick -= OnRouteTestToneExpired;
            _routeTestToneTimer = null;
        }

        string? nodeId = _routeTestToneNodeId;
        string? linkId = _routeTestToneLinkId;
        string? outputTitle = _routeTestToneOutputTitle;
        bool addedLink = _routeTestToneLinkAdded;
        bool createdNode = _routeTestToneNodeCreated;
        _routeTestToneNodeId = null;
        _routeTestToneLinkId = null;
        _routeTestToneOutputTitle = null;
        _routeTestToneLinkAdded = false;
        _routeTestToneNodeCreated = false;

        bool changed = false;
        if (addedLink && linkId != null)
        {
            var link = _links.FirstOrDefault(item => item.Id == linkId);
            if (link != null)
            {
                RemoveLinkInternal(link);
                changed = true;
            }
        }

        if (createdNode && nodeId != null && _nodes.TryGetValue(nodeId, out _) &&
            !_links.Any(link => link.From == nodeId || link.To == nodeId))
        {
            RemoveEntryInternal(nodeId);
            changed = true;
        }

        if (changed)
        {
            PublishGraph();
            if (announce)
            {
                SetStatus(outputTitle == null
                    ? "Test tone removed."
                    : $"Test tone disconnected from {outputTitle}.");
            }
        }
    }

    private void RememberAppRoutes(NodeEntry entry)
    {
        if (entry.Source is not { Kind: SourceKind.Application } source ||
            string.IsNullOrWhiteSpace(source.ProcessName))
        {
            return;
        }

        var routes = new List<AppRouteMemory.SavedRoute>();
        foreach (var link in _links.Where(link => link.From == entry.Id))
        {
            if (!_nodes.TryGetValue(link.To, out var target) || target.Id == entry.Id)
            {
                continue;
            }

            routes.Add(new AppRouteMemory.SavedRoute
            {
                TargetControlId = target.ControlId,
                TargetTitle = target.Title,
                Kind = link.Kind,
                Gain = link.Gain,
                Native = link.Native,
            });
        }

        AppRouteMemory.Remember(source.ProcessName, routes);
    }

    private List<LinkEntry> RestoreSavedAppRoutes(NodeEntry entry)
    {
        var restoredLinks = new List<LinkEntry>();
        if (!_settings.RestoreAppRoutes ||
            entry.Source is not { Kind: SourceKind.Application } source)
        {
            return restoredLinks;
        }

        int restored = 0;
        foreach (var saved in AppRouteMemory.Load(source.ProcessName))
        {
            NodeEntry? target = _nodes.Values.FirstOrDefault(candidate =>
                candidate.Id != entry.Id &&
                !string.IsNullOrWhiteSpace(saved.TargetControlId) &&
                string.Equals(candidate.ControlId, saved.TargetControlId, StringComparison.Ordinal));
            target ??= _nodes.Values.FirstOrDefault(candidate =>
                candidate.Id != entry.Id &&
                !string.IsNullOrWhiteSpace(saved.TargetTitle) &&
                string.Equals(candidate.Title, saved.TargetTitle, StringComparison.Ordinal));
            if (target == null || _links.Any(link => link.From == entry.Id && link.To == target.Id))
            {
                continue;
            }

            try
            {
                var link = ConnectEntries(entry, target, saved.Gain, kind: saved.Kind);
                link.Native = saved.Native;
                if (saved.Native)
                {
                    ApplyLinkRouting(link, publish: false);
                }

                restoredLinks.Add(link);
                restored++;
            }
            catch
            {
                // A target that no longer accepts this route is left alone.
            }
        }

        if (restored > 0)
        {
            SetStatus($"Restored {restored} saved route{(restored == 1 ? "" : "s")} for {source.ProcessName}.");
        }

        return restoredLinks;
    }

    private void RemoveNode(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        RememberAppRoutes(entry);
        var snapshot = CaptureNode(entry);
        var links = _links.Where(link => link.From == id || link.To == id).Select(CloneLink).ToList();
        var upstream = entry.Modifier == null
            ? new List<LinkEntry>()
            : links.Where(link => link.To == id && link.Kind != "sidechain").ToList();
        var downstream = entry.Modifier == null
            ? new List<LinkEntry>()
            : links.Where(link => link.From == id && link.Kind != "sidechain").ToList();
        var bridges = new List<LinkEntry>();

        RemoveEntryInternal(id);
        CreateBridges(upstream, downstream, bridges);

        PushAction("Remove node",
            undo: () =>
            {
                foreach (var bridge in bridges) RemoveLinkInternal(bridge);
                bridges.Clear();
                RestoreNodeSnapshot(snapshot);
                RestoreLinks(links);
                PublishGraph();
            },
            redo: () =>
            {
                RemoveEntryInternal(entry.Id);
                CreateBridges(upstream, downstream, bridges);
                PublishGraph();
            });

        SetStatus($"Removed {entry.Title}.");
        PublishGraph();
    }

    /// <summary>
    /// Keeps a chain intact when its middle node is removed: every upstream
    /// node is joined to every downstream node that the removed node fed.
    /// </summary>
    private void CreateBridges(List<LinkEntry> upstream, List<LinkEntry> downstream, List<LinkEntry> bridges)
    {
        bridges.Clear();
        foreach (var incoming in upstream)
        {
            if (!_nodes.TryGetValue(incoming.From, out var from)) continue;

            foreach (var outgoing in downstream)
            {
                if (!_nodes.TryGetValue(outgoing.To, out var to) || from.Id == to.Id) continue;
                if (_links.Any(link => link.From == from.Id && link.To == to.Id && link.Kind != "sidechain")) continue;

                try
                {
                    var bridge = ConnectEntries(from, to, incoming.Gain);
                    if (to.Modifier is { IsMixer: true })
                    {
                        bridge.Gain = outgoing.Gain;
                        bridge.Pan = outgoing.Pan;
                        bridge.DelayMs = outgoing.DelayMs;
                        bridge.Enabled = outgoing.Enabled;
                        bridge.Solo = outgoing.Solo;
                        bridge.BusB = outgoing.BusB;
                        bridge.Inverted = outgoing.Inverted;
                        ApplyLinkRouting(bridge, publish: false);
                        SyncMixerInput(bridge);
                    }

                    bridges.Add(bridge);
                }
                catch
                {
                    // A stale endpoint should not prevent removing the node.
                }
            }
        }
    }

    private void RemoveEntryInternal(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (!_disposed)
        {
            // Drop a queued stem job for this node, or cancel the active one,
            // before the node disappears.
            CancelStemJob(id);
        }

        if (string.Equals(_chat.Snapshot().OwnerNodeId, id, StringComparison.Ordinal))
        {
            _chat.Stop();
        }

        entry.TranslatorText?.Dispose();
        entry.TranslatorText = null;
        _networkIncomingText.Remove(id);
        foreach (var candidate in _nodes.Values)
        {
            if (string.Equals(candidate.TtsSourceNodeId, id, StringComparison.Ordinal))
            {
                candidate.TtsSourceNodeId = null;
                candidate.TtsSpokenLength = 0;
            }

            if (!string.Equals(candidate.TranslatorTextSourceId, id, StringComparison.Ordinal))
            {
                continue;
            }

            candidate.TranslatorTextSourceId = null;
            candidate.TranslatorText?.Dispose();
            candidate.TranslatorText = null;
        }

        bool linked = _links.Any(link => link.From == id || link.To == id);
        bool hasTap = entry.Modifier?.Processors.Any(processor => processor is ITapProcessor) == true;
        bool affectsEngine = linked || hasTap;
        foreach (var link in _links.Where(link => link.From == id || link.To == id).ToList())
        {
            RemoveLinkInternal(link);
        }

        if (entry.Source != null) _graph.RemoveSource(entry.Source, affectsEngine);
        if (entry.Output != null) _graph.RemoveOutput(entry.Output, affectsEngine || entry.Output.IsRunning);
        if (entry.Modifier != null)
        {
            foreach (var processor in entry.Modifier.Processors)
            {
                CleanupTapProcessor(processor);
            }

            _graph.RemoveModifier(entry.Modifier, affectsEngine);
        }

        _nodes.Remove(id);
        RemoveApplicationProcessMonitor(id);
        _generatorSources.TryRemove(id, out _);
        _modifierNodes.TryRemove(id, out _);
        _timelineInstruments.TryRemove(id, out _);
        RefreshTimelineInstrumentSnapshot();
        _timelineMidiChannels.TryRemove(id, out _);
        if (string.Equals(_instrumentTakeNodeId, id, StringComparison.Ordinal))
        {
            AbortInstrumentTake();
        }
        if (string.Equals(_midiRecordNodeId, id, StringComparison.Ordinal))
        {
            AbortMidiRecord();
        }
        ReleaseFrozenProxyPath(entry.Source?.FilePath);
        _nodeClipHoldUntil.Remove(id);
        _spectrogramCursors.Remove(id);
        _telemetryText.Remove(id);
        _midiBindings.RemoveAll(binding => binding.NodeId == id);
        if (_midiLearnTarget?.NodeId == id)
        {
            _midiLearnTarget = null;
        }
    }

    private static void CleanupTapProcessor(IAudioProcessor processor)
    {
        switch (processor)
        {
            case TranscriptionProcessor transcriber:
            {
                int tapId = transcriber.TapId;
                TranscriptionProcessor.RemoveTap(tapId);
                ThreadPool.QueueUserWorkItem(_ => TranscriptionRegistry.Stop(tapId));
                break;
            }
            case TranslatorProcessor translator:
            {
                int tapId = translator.TapId;
                TranscriptionProcessor.RemoveTap(tapId);
                ThreadPool.QueueUserWorkItem(_ => TranslationRegistry.Stop(tapId));
                break;
            }
            case SpectrumProcessor spectrum:
                SpectrumProcessor.RemoveTap(spectrum.TapId);
                break;
            case SpectrogramProcessor spectrogram:
                SpectrogramProcessor.RemoveTap(spectrogram.TapId);
                break;
            case WaveformProcessor waveform:
                WaveformProcessor.RemoveTap(waveform.TapId);
                break;
            case DbMeterProcessor dbMeter:
                DbMeterProcessor.RemoveTap(dbMeter.TapId);
                break;
            case LoudnessProcessor loudness:
                LoudnessProcessor.RemoveTap(loudness.TapId);
                break;
            case NoteDetectorProcessor note:
                NoteDetectorProcessor.RemoveTap(note.TapId);
                break;
            case ChainProcessor chain:
                foreach (var inner in chain.Processors)
                {
                    CleanupTapProcessor(inner);
                }
                break;
            case ParallelChainProcessor parallel:
                foreach (var inner in parallel.Processors)
                {
                    CleanupTapProcessor(inner);
                }
                break;
        }
    }

    private void ClearGraph()
    {
        CancelTimelineCountIn();
        AbortTimelineRecording();
        AbortInstrumentTake();
        AbortMidiRecord();
        _timeline?.Dispose();
        _timeline = null;
        _graph.AutoRun = false;
        foreach (var entry in _nodes.Values)
        {
            if (entry.Modifier == null)
            {
                continue;
            }

            foreach (var processor in entry.Modifier.Processors)
            {
                CleanupTapProcessor(processor);
            }
        }

        TranscriptionRegistry.StopAll();
        TranslationRegistry.StopAll();
        DisposeInactiveOutputs();
        _graph.Dispose();
        _graph = new AudioGraph { AutoRun = false, FileAutoplay = _settings.FileAutoplay };
        _nodes.Clear();
        ClearApplicationProcessTracking();
        _generatorSources.Clear();
        _modifierNodes.Clear();
        _timelineInstruments.Clear();
        RefreshTimelineInstrumentSnapshot();
        _timelineMidiChannels.Clear();
        _links.Clear();
        InvalidateLinkIndex();
        _frames.Clear();
        _spectrogramCursors.Clear();
        _nativeFallbackSources.Clear();
        ClearMidiBindings();
        _running = false;
        PublishTelemetry();
    }
}
