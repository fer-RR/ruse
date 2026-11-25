using System.Collections.Concurrent;

namespace Ruse.App.Audio;

/// <summary>
/// Global mixer-group state. Group processing is a gain/mute/solo stage that
/// runs separately from each member's own fader, so group moves do not
/// overwrite per-node levels. Readers always see one complete snapshot.
/// </summary>
public static class MixerGroupBus
{
    private sealed class State
    {
        public volatile float Gain = 1f;
        public volatile bool Muted;
        public volatile bool Solo;
    }

    private sealed record BusSnapshot(
        ConcurrentDictionary<string, State> Groups,
        bool AnySourceSolo,
        bool AnyOutputSolo);

    private static readonly object WriteGate = new();
    private static volatile BusSnapshot _snapshot = new(new(StringComparer.OrdinalIgnoreCase), false, false);

    private static BusSnapshot Current => _snapshot;

    public static bool AnySourceSolo => Current.AnySourceSolo;
    public static bool AnyOutputSolo => Current.AnyOutputSolo;

    public static void Configure(IReadOnlyDictionary<string, MixerGroupSettings>? groups)
    {
        lock (WriteGate)
        {
            var next = new ConcurrentDictionary<string, State>(StringComparer.OrdinalIgnoreCase);
            if (groups != null)
            {
                foreach (var (key, value) in groups)
                {
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    next[key] = new State
                    {
                        Gain = Math.Clamp(value.Gain, 0f, 2f),
                        Muted = value.Muted,
                        Solo = value.Solo,
                    };
                }
            }

            Publish(next);
        }
    }

    public static float Gain(string? key)
    {
        BusSnapshot snapshot = Current;
        return !string.IsNullOrEmpty(key) && snapshot.Groups.TryGetValue(key, out var state)
            ? state.Gain
            : 1f;
    }

    public static bool Muted(string? key)
    {
        BusSnapshot snapshot = Current;
        return !string.IsNullOrEmpty(key) && snapshot.Groups.TryGetValue(key, out var state) &&
            state.Muted;
    }

    public static bool Solo(string? key)
    {
        BusSnapshot snapshot = Current;
        return !string.IsNullOrEmpty(key) && snapshot.Groups.TryGetValue(key, out var state) &&
            state.Solo;
    }

    public static void SetGain(string key, float gain)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (WriteGate)
        {
            State state = EnsureState(key);
            state.Gain = Math.Clamp(gain, 0f, 2f);
        }
    }

    public static void SetMuted(string key, bool muted)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (WriteGate)
        {
            EnsureState(key).Muted = muted;
        }
    }

    public static void SetSolo(string key, bool solo)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (WriteGate)
        {
            EnsureState(key).Solo = solo;
            Publish(Current.Groups);
        }
    }

    public static MixerGroupSettings Snapshot(string key) =>
        Current.Groups.TryGetValue(key, out var state)
            ? new MixerGroupSettings { Gain = state.Gain, Muted = state.Muted, Solo = state.Solo }
            : new MixerGroupSettings();

    private static State EnsureState(string key)
    {
        BusSnapshot snapshot = Current;
        if (snapshot.Groups.TryGetValue(key, out var state))
        {
            return state;
        }

        state = new State();
        var next = new ConcurrentDictionary<string, State>(snapshot.Groups, StringComparer.OrdinalIgnoreCase)
        {
            [key] = state,
        };
        Publish(next);
        return state;
    }

    private static void Publish(ConcurrentDictionary<string, State> groups)
    {
        bool source = false;
        bool output = false;
        foreach (var (key, state) in groups)
        {
            if (!state.Solo) continue;
            if (key.StartsWith("source:", StringComparison.OrdinalIgnoreCase)) source = true;
            else if (key.StartsWith("output:", StringComparison.OrdinalIgnoreCase)) output = true;
        }

        _snapshot = new BusSnapshot(groups, source, output);
    }
}
