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
    private void MoveNode(string id, double x, double y)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        double oldX = entry.X;
        double oldY = entry.Y;
        entry.X = x;
        entry.Y = y;
        double newX = entry.X;
        double newY = entry.Y;
        PushAction("Move node",
            undo: () => SetNodePosition(id, oldX, oldY, publish: true),
            redo: () => SetNodePosition(id, newX, newY, publish: true),
            coalesceKey: $"move:{id}");
        PublishGraph();
    }

    private void SetNodePosition(string id, double x, double y, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        entry.X = x;
        entry.Y = y;
        if (publish) PublishGraph();
    }

    private void SetNodeGain(string id, float value)
    {
        value = Math.Clamp(value, 0, 1.5f);
        if (!_nodes.TryGetValue(id, out var entry)) return;
        float old = entry.Source?.Gain ?? entry.Output?.Volume ?? 1;
        if (entry.Source != null) entry.Source.Gain = value;
        if (entry.Output != null) entry.Output.Volume = value;
        PushAction("Change volume",
            undo: () => ApplyNodeGain(id, old, publish: true),
            redo: () => ApplyNodeGain(id, value, publish: true),
            coalesceKey: $"gain:{id}",
            structural: false);
        PublishNodeState(id);
    }

    private void ApplyNodeGain(string id, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Source != null) entry.Source.Gain = value;
        if (entry.Output != null) entry.Output.Volume = value;
        if (publish) PublishNodeState(id);
    }

    private void SetNodeMute(string id, bool muted)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        bool old = entry.Source?.Muted ?? entry.Output?.Muted ?? false;
        ApplyNodeMute(id, muted, publish: true);
        PushAction("Mute node",
            undo: () => ApplyNodeMute(id, old, publish: true),
            redo: () => ApplyNodeMute(id, muted, publish: true),
            structural: false);
    }

    private void ApplyNodeMute(string id, bool muted, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        bool current = entry.Source?.Muted ?? entry.Output?.Muted ?? false;
        if (current == muted)
        {
            if (publish) PublishNodeState(id);
            return;
        }

        if (entry.Source != null)
        {
            entry.Source.Muted = muted;
            if (entry.Source.Kind == SourceKind.Network)
            {
                try
                {
                    if (muted) entry.Source.Stop();
                    else entry.Source.Start();
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not start network input: {ex.Message}", isError: true);
                }
            }
        }

        if (entry.Output != null)
        {
            entry.Output.Muted = muted;
            if (entry.Output.IsNetworkOutput)
            {
                try
                {
                    if (muted) entry.Output.Stop();
                    else entry.Output.Start();
                }
                catch (Exception ex)
                {
                    SetStatus($"Could not start network output: {ex.Message}", isError: true);
                }
            }
        }

        if (publish) PublishNodeState(id);
    }

    private void RetargetApplication(string id, uint processId, string processName)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Source is not { Kind: SourceKind.Application } source)
        {
            ShowError("That application source is no longer on the canvas.");
            return;
        }

        source.RetargetApplication(processId, processName);
        _graph.EnsureRunning(source);
        SetStatus($"{entry.Title}: following {processName} ({processId}).");
        PublishGraph();
        PublishTelemetry(force: true);
    }

    private void SetNodeSolo(string id, bool solo)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        if (entry.Source != null) entry.Source.Solo = solo;
        if (entry.Output != null) entry.Output.Solo = solo;
        PublishNodeState(id);
    }

    private void SetGroupGain(string key, float value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings
        {
            Gain = Math.Clamp(value, 0f, 2f),
            Muted = before.Muted,
            Solo = before.Solo,
        };
        ApplyGroupState(key, after, publish: true);
        PushAction("Change group volume",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true),
            coalesceKey: $"group-gain:{key}");
    }

    private void SetGroupMuted(string key, bool muted)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings { Gain = before.Gain, Muted = muted, Solo = before.Solo };
        ApplyGroupState(key, after, publish: true);
        PushAction(muted ? "Mute group" : "Unmute group",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true));
    }

    private void SetGroupSolo(string key, bool solo)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var before = MixerGroupBus.Snapshot(key);
        var after = new MixerGroupSettings { Gain = before.Gain, Muted = before.Muted, Solo = solo };
        ApplyGroupState(key, after, publish: true);
        PushAction(solo ? "Solo group" : "Unsolo group",
            undo: () => ApplyGroupState(key, before, publish: true),
            redo: () => ApplyGroupState(key, after, publish: true));
    }

    private void ApplyGroupState(string key, MixerGroupSettings state, bool publish)
    {
        MixerGroupBus.SetGain(key, state.Gain);
        MixerGroupBus.SetMuted(key, state.Muted);
        MixerGroupBus.SetSolo(key, state.Solo);
        _settings.MixerGroups ??= new Dictionary<string, MixerGroupSettings>(
            StringComparer.OrdinalIgnoreCase);
        _settings.MixerGroups[key] = state;
        if (publish)
        {
            PublishGroupState(key);
        }
    }

    private void PublishGroupState(string key)
    {
        foreach (var entry in _nodes.Values)
        {
            string? groupKey = entry.Source?.GroupKey ?? entry.Output?.GroupKey;
            if (string.Equals(groupKey, key, StringComparison.OrdinalIgnoreCase))
            {
                PublishNodeState(entry.Id);
            }
        }
    }

    private void SetNodeColor(string id, string color)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        string? normalized = NormalizeNodeColor(color);
        if (string.IsNullOrWhiteSpace(color))
        {
            entry.Color = null;
        }
        else if (normalized == null)
        {
            return;
        }
        else
        {
            entry.Color = normalized;
        }

        SyncEntryGroup(entry);
        PublishGraph();
    }

    private static string? GroupKeyFor(string kind, string? color) =>
        string.IsNullOrWhiteSpace(color) ? null : $"{kind}:{color.Trim().ToUpperInvariant()}";

    private static void SyncEntryGroup(NodeEntry entry)
    {
        if (entry.Source != null)
        {
            entry.Source.GroupKey = entry.GroupId is { Length: > 0 } group
                ? $"source:g:{group}"
                : GroupKeyFor("source", entry.Color);
        }

        if (entry.Output != null)
        {
            entry.Output.GroupKey = entry.GroupId is { Length: > 0 } group
                ? $"output:g:{group}"
                : GroupKeyFor("output", entry.Color);
        }
    }

    private void GroupMixerNodes(string fromId, string toId)
    {
        if (!_nodes.TryGetValue(fromId, out var from) ||
            !_nodes.TryGetValue(toId, out var to) ||
            fromId == toId)
        {
            return;
        }

        bool bothSources = from.Source != null && to.Source != null;
        bool bothOutputs = from.Output != null && to.Output != null;
        if (!bothSources && !bothOutputs)
        {
            SetStatus("Mixer groups can only combine sources with sources or outputs with outputs.", isError: true);
            return;
        }

        string groupId = to.GroupId ?? $"{from.Kind}-{Guid.NewGuid():N}";
        if (from.GroupId == groupId) return;

        string? fromBefore = from.GroupId;
        string? toBefore = to.GroupId;
        void Apply(string? fromGroup, string? toGroup)
        {
            from.GroupId = fromGroup;
            to.GroupId = toGroup;
            SyncEntryGroup(from);
            SyncEntryGroup(to);
            PublishGraph();
        }

        Apply(groupId, groupId);
        PushAction("Group mixer channels",
            undo: () => Apply(fromBefore, toBefore),
            redo: () => Apply(groupId, groupId));
        SetStatus($"Grouped {from.Title} with {to.Title}.");
    }

    private void UngroupMixerGroup(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        var members = _nodes.Values.Where(entry =>
            string.Equals(entry.GroupId, groupId, StringComparison.Ordinal)).ToList();
        if (members.Count == 0) return;

        var before = members.Select(entry => (Entry: entry, Group: entry.GroupId)).ToList();
        void Apply(string? group)
        {
            foreach (var item in before)
            {
                item.Entry.GroupId = group;
                SyncEntryGroup(item.Entry);
            }
            PublishGraph();
        }

        Apply(null);
        PushAction("Ungroup mixer channels",
            undo: () => Apply(groupId),
            redo: () => Apply(null));
        SetStatus("Mixer group dissolved.");
    }

    private static string? NormalizeNodeColor(string? color) =>
        !string.IsNullOrWhiteSpace(color) && color.Length == 7 && color[0] == '#' &&
        color.Skip(1).All(Uri.IsHexDigit)
            ? color.ToUpperInvariant()
            : null;

    private void SetParameter(BridgeMessage message)
    {
        string id = String(message, "id");
        int processorIndex = (int)Number(message, "processor");
        int parameterIndex = (int)Number(message, "parameter");
        float value = (float)Number(message, "value");
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        if (!float.IsFinite(value))
        {
            return;
        }

        var parameter = parameterized.Parameters[parameterIndex];
        value = Math.Clamp(value, parameter.Min, parameter.Max);
        if (parameter.IsInteger) value = MathF.Round(value);
        float old = parameter.Value;
        int latencyBefore = parameterized is IAudioProcessor audioBefore ? audioBefore.LatencySamples : 0;
        parameter.Request(value);
        if (parameterized is IAudioProcessor audioAfter && audioAfter.LatencySamples != latencyBefore)
        {
            _graph.RefreshModifiers();
        }
        string key = $"param:{id}:{processorIndex}:{parameterIndex}";
        PushAction($"Change {parameter.Name}",
            undo: () => ApplyParameter(id, processorIndex, parameterIndex, old, publish: true),
            redo: () => ApplyParameter(id, processorIndex, parameterIndex, value, publish: true),
            coalesceKey: key);
        PublishParameterChange(id, processorIndex, parameterIndex);
    }

    private void PublishParameterChange(string id, int processorIndex, int parameterIndex)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        Post("param", new
        {
            id,
            processor = processorIndex,
            parameter = parameterIndex,
            value = parameterized.Parameters[parameterIndex].Value,
        });
    }

    private void ApplyParameter(string id, int processorIndex, int parameterIndex, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null ||
            processorIndex < 0 || processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 || parameterIndex >= parameterized.Parameters.Count)
        {
            return;
        }

        if (!float.IsFinite(value))
        {
            return;
        }

        var parameter = parameterized.Parameters[parameterIndex];
        value = Math.Clamp(value, parameter.Min, parameter.Max);
        if (parameter.IsInteger) value = MathF.Round(value);
        int latencyBefore = parameterized is IAudioProcessor audioBefore ? audioBefore.LatencySamples : 0;
        parameter.Request(value);
        if (parameterized is IAudioProcessor audioAfter && audioAfter.LatencySamples != latencyBefore)
        {
            _graph.RefreshModifiers();
        }
        if (publish)
        {
            PublishParameterChange(id, processorIndex, parameterIndex);
            PublishGraph();
        }
    }

    private void SetEffectEnabled(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        bool old = entry.Modifier.Enabled;
        ApplyEffectEnabled(id, enabled, publish: true);
        PushAction(enabled ? "Enable effect" : "Bypass effect",
            undo: () => ApplyEffectEnabled(id, old, publish: true),
            redo: () => ApplyEffectEnabled(id, enabled, publish: true),
            structural: false);
        SetStatus($"{entry.Title}: {(enabled ? "enabled" : "bypassed")}.");
    }

    private void RetryEffectChain(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        entry.Modifier.ClearChainFault();
        _graph.RefreshModifiers();
        PublishGraph();
        SetStatus($"{entry.Title}: effect chain retried.");
    }

    private void ApplyEffectEnabled(string id, bool enabled, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        entry.Modifier.Enabled = enabled;
        foreach (var output in _graph.Outputs)
        {
            // The graph renderer reads Modifier.Enabled every block and
            // crossfades wet/dry in place. Recompiling would reset that fade
            // and make the bypass click. Only non-graph outputs need their
            // cloned chains rebuilt.
            if (!output.UsesGraphEngine)
            {
                _graph.RebuildRouteProcessors(output);
            }
        }

        if (publish) PublishNodeState(id);
    }

    private void SetModifierParallel(string id, bool parallel)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        bool old = entry.Modifier.Parallel;
        ApplyModifierParallel(id, parallel, publish: true);
        PushAction(parallel ? "Enable parallel send" : "Disable parallel send",
            undo: () => ApplyModifierParallel(id, old, publish: true),
            redo: () => ApplyModifierParallel(id, parallel, publish: true),
            structural: false);
    }

    private void ApplyModifierParallel(string id, bool parallel, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        _graph.WithEngineLock(() =>
        {
            entry.Modifier.Parallel = parallel;
            _graph.RefreshModifiers();
        });
        if (publish) PublishNodeState(id);
    }

    private void SetModifierSend(string id, float value)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        float old = entry.Modifier.Send;
        float send = Math.Clamp(value, 0f, 1f);
        ApplyModifierSend(id, send, publish: true);
        PushAction("Change send amount",
            undo: () => ApplyModifierSend(id, old, publish: true),
            redo: () => ApplyModifierSend(id, send, publish: true),
            coalesceKey: $"send:{id}",
            structural: false);
    }

    private void ApplyModifierSend(string id, float value, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        _graph.UpdateModifierSend(entry.Modifier, value);
        if (publish) PublishNodeState(id);
    }

    private void ResetLoudness(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null) return;
        foreach (var loudness in entry.Modifier.Processors.OfType<LoudnessProcessor>())
        {
            LoudnessProcessor.ResetTap(loudness.TapId);
        }

        PublishTelemetry(force: true);
    }

    private void SetDbMeterOrientation(string id, bool vertical)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var meter = entry.Modifier.Processors.OfType<DbMeterProcessor>().FirstOrDefault();
        if (meter == null)
        {
            return;
        }

        meter.IsVertical = vertical;
        SetStatus($"{entry.Title}: {(vertical ? "vertical" : "horizontal")} meter.");
        PublishTelemetry(force: true);
    }

    private void RenameNode(string id, string title)
    {
        if (!_nodes.TryGetValue(id, out var entry) || string.IsNullOrWhiteSpace(title)) return;
        string old = entry.Title;
        title = title.Trim();
        title = title.Length > 80 ? title[..80] : title;
        if (FindTimelineTrackForNode(id) is { } timelineTrack)
        {
            RenameTimelineTrack(timelineTrack.Id, title);
            return;
        }

        ApplyRename(id, title, publish: true);
        PushAction("Rename node",
            undo: () => ApplyRename(id, old, publish: true),
            redo: () => ApplyRename(id, title, publish: true));
        SetStatus($"Renamed node to {title}.");
    }

    private void ApplyRename(string id, string title, bool publish)
    {
        if (!_nodes.TryGetValue(id, out var entry)) return;
        entry.Title = title;
        if (entry.Source != null) entry.Source.Title = title;
        if (entry.Output != null) entry.Output.Title = title;
        if (entry.Modifier != null) entry.Modifier.Title = title;
        if (publish) PublishGraph();
    }

}
