using NAudio.Wave;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>Device ids that belong to an ASIO driver instead of a Core Audio endpoint.</summary>
public static class AsioIds
{
    /// <summary>Prefix that marks a device id as an ASIO driver name.</summary>
    public const string Prefix = "asio:";

    public static string For(string driverName) => Prefix + driverName;

    public static bool IsAsio(string? deviceId) =>
        deviceId != null &&
        deviceId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string NameFromId(string deviceId) =>
        deviceId.Length > Prefix.Length ? deviceId[Prefix.Length..] : deviceId;
}

/// <summary>One ASIO driver as reported by the registry and the driver itself.</summary>
public sealed class AsioDriverDescriptor
{
    public string Name { get; init; } = string.Empty;
    public int InputChannels { get; init; }
    public int OutputChannels { get; init; }
    public int SampleRate { get; init; }
    public int BufferMinSize { get; init; }
    public int BufferMaxSize { get; init; }
    public int BufferPreferredSize { get; init; }
    public int BufferGranularity { get; init; }
    public int InputLatencySamples { get; init; }
    public int OutputLatencySamples { get; init; }
    public string[] InputChannelNames { get; init; } = Array.Empty<string>();
    public string[] OutputChannelNames { get; init; } = Array.Empty<string>();

    /// <summary>Why the driver cannot be used, or null when it can.</summary>
    public string? Error { get; init; }

    public bool Supports48k { get; init; } = true;

    public string Id => AsioIds.For(Name);

    public bool CanOutput => Error == null && Supports48k && OutputChannels >= 2;
    public bool CanInput => Error == null && Supports48k && InputChannels >= 1;
    public bool Available => CanOutput || CanInput;
}

/// <summary>ASIO buffer-size selection rules.</summary>
public static class AsioBufferPolicy
{
    /// <summary>Preferred request for a low-latency host: 128 frames = 2.67 ms at 48 kHz.</summary>
    public const int DefaultRequestedFrames = 128;

    /// <summary>
    /// The graph renderer runs on its own thread. Keep at least two ASIO device
    /// buffers queued so a late render wake cannot starve the next callback.
    /// </summary>
    public static int EngineTargetFrames(int deviceFrames) =>
        Math.Max(1, deviceFrames) * 2;

    /// <summary>
    /// Clamps a request to the driver's range and rounds it to the driver's
    /// granularity. The result is still a request: always read back the
    /// granted size from <c>FramesPerBuffer</c>.
    /// </summary>
    public static int Choose(AsioDriverDescriptor descriptor, int requestedFrames)
    {
        int min = Math.Max(1, descriptor.BufferMinSize);
        int max = descriptor.BufferMaxSize > 0
            ? Math.Max(min, descriptor.BufferMaxSize)
            : Math.Max(min, 2048);
        int value = Math.Clamp(
            requestedFrames > 0 ? requestedFrames : DefaultRequestedFrames,
            min,
            max);

        int granularity = descriptor.BufferGranularity;
        if (granularity == -1)
        {
            // ASIO uses -1 to mean "power-of-two sizes starting at minSize,
            // doubling up to maxSize" (asio.h). That is not always an absolute
            // power of two when the driver's minimum is not one.
            value = ChoosePowerOfTwo(value, min, max);
        }
        else if (granularity > 1)
        {
            int lower = (value / granularity) * granularity;
            int upper = lower == value ? value : lower + granularity;
            if (lower < min)
            {
                // The grid starts below the driver's minimum; use the first
                // valid step above it, or the minimum if the range is tiny.
                value = upper <= max ? upper : min;
            }
            else if (upper > max)
            {
                value = lower;
            }
            else
            {
                value = value - lower <= upper - value ? lower : upper;
            }

            value = Math.Clamp(value, min, max);
        }

        return value;
    }

    private static int ChoosePowerOfTwo(int value, int min, int max)
    {
        // Valid sizes are min, min*2, min*4, ... <= max. Pick the closest.
        int best = min;
        int bestDelta = Math.Abs(min - value);
        for (long size = min; size <= max && size <= int.MaxValue; size *= 2)
        {
            int candidate = (int)size;
            int delta = Math.Abs(candidate - value);
            if (delta < bestDelta)
            {
                best = candidate;
                bestDelta = delta;
            }

            if (size > int.MaxValue / 2)
            {
                break;
            }
        }

        return Math.Clamp(best, min, max);
    }
}

/// <summary>
/// Enumerates installed ASIO drivers. The registry read is cheap; opening a
/// driver is not, so the result is cached and the UI uses <see cref="Snapshot"/>
/// while <see cref="WarmUp"/> probes in the background.
/// </summary>
public static class AsioCatalog
{
    private static readonly object CacheGate = new();
    private static readonly object ProbeGate = new();
    private static AsioDriverDescriptor[] _cache = Array.Empty<AsioDriverDescriptor>();
    private static long _cacheAt;
    private static bool _cacheValid;
    private static int _probing;
    private const long CacheMs = 15_000;

    /// <summary>Raised on a background thread after a probe completes.</summary>
    public static event Action? Changed;

    /// <summary>Last probe result. Never blocks and never opens a driver.</summary>
    public static IReadOnlyList<AsioDriverDescriptor> Snapshot()
    {
        lock (CacheGate)
        {
            return _cache;
        }
    }

    /// <summary>Starts a background probe when the cache is stale.</summary>
    public static void WarmUp(bool refresh = false)
    {
        lock (CacheGate)
        {
            // An empty result is still a valid cache entry: when no ASIO driver
            // is installed, treating it as stale made every catalog build probe
            // again, and Changed fed straight back into another catalog build.
            if (!refresh &&
                _cacheValid &&
                Environment.TickCount64 - _cacheAt < CacheMs)
            {
                return;
            }

            if (Interlocked.Exchange(ref _probing, 1) != 0)
            {
                return;
            }
        }

        _ = Task.Run(() =>
        {
            try
            {
                long started = Environment.TickCount64;
                AppLog.Info("ASIO catalog warm-up started.");
                lock (ProbeGate)
                {
                    var list = AsioThread.Invoke(ProbeAll, TimeSpan.FromSeconds(10));
                    lock (CacheGate)
                    {
                        _cache = list;
                        _cacheAt = Environment.TickCount64;
                        _cacheValid = true;
                    }
                }

                AppLog.Info(
                    $"ASIO catalog warm-up finished in {Environment.TickCount64 - started} ms.");

                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                AppLog.Warning("ASIO driver enumeration failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _probing, 0);
            }
        });
    }

    /// <summary>Synchronous probe used by diagnostics and the optimizer.</summary>
    public static IReadOnlyList<AsioDriverDescriptor> Discover(bool refresh = false)
    {
        lock (ProbeGate)
        {
            lock (CacheGate)
            {
                if (!refresh &&
                    _cacheValid &&
                    Environment.TickCount64 - _cacheAt < CacheMs)
                {
                    return _cache;
                }
            }

            var list = AsioThread.Invoke(ProbeAll, TimeSpan.FromSeconds(10));
            lock (CacheGate)
            {
                _cache = list;
                _cacheAt = Environment.TickCount64;
                _cacheValid = true;
            }

            return list;
        }
    }

    public static AsioDriverDescriptor? Find(string driverName, bool refreshUnavailable = false)
    {
        var snapshot = Snapshot();
        AsioDriverDescriptor? match = snapshot.FirstOrDefault(item =>
            string.Equals(item.Name, driverName, StringComparison.OrdinalIgnoreCase));
        if (match != null && (!refreshUnavailable || match.Error == null))
        {
            return match;
        }

        // A cached "busy"/"failed" entry can be stale after the other host
        // closes. Only then force a fresh probe; a healthy entry is reused.
        var fresh = Discover(refresh: true);
        return fresh.FirstOrDefault(item =>
            string.Equals(item.Name, driverName, StringComparison.OrdinalIgnoreCase));
    }

    private static AsioDriverDescriptor[] ProbeAll()
    {
        string[] names;
        try
        {
            names = AsioDevice.GetDriverNames();
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not read the ASIO driver list: " + ex.Message);
            return Array.Empty<AsioDriverDescriptor>();
        }

        var descriptors = new List<AsioDriverDescriptor>(names.Length);
        foreach (string name in names)
        {
            // Never probe a driver that a running session owns: the probe would
            // fail with "driver busy" and replace a good descriptor with an error.
            descriptors.Add(AsioRunner.ActiveDescriptor(name) ?? Probe(name));
        }

        return descriptors.ToArray();
    }

    private static AsioDriverDescriptor Probe(string name)
    {
        try
        {
            using var device = AsioDevice.Open(name);
            var caps = device.Capabilities;
            bool supports48k;
            try
            {
                supports48k = device.IsSampleRateSupported(48000);
            }
            catch
            {
                supports48k = Math.Abs(caps.SampleRate - 48000) < 0.5;
            }

            return new AsioDriverDescriptor
            {
                Name = name,
                InputChannels = caps.NbInputChannels,
                OutputChannels = caps.NbOutputChannels,
                SampleRate = (int)Math.Round(caps.SampleRate),
                BufferMinSize = caps.BufferMinSize,
                BufferMaxSize = caps.BufferMaxSize,
                BufferPreferredSize = caps.BufferPreferredSize,
                BufferGranularity = caps.BufferGranularity,
                InputLatencySamples = caps.InputLatency,
                OutputLatencySamples = caps.OutputLatency,
                InputChannelNames = ChannelNames(caps.InputChannelInfos),
                OutputChannelNames = ChannelNames(caps.OutputChannelInfos),
                Supports48k = supports48k,
                Error = supports48k ? null : "The driver does not support 48 kHz.",
            };
        }
        catch (Exception ex)
        {
            string message = ex.Message;
            if (name.Contains("Realtek", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("Init() returned false", StringComparison.OrdinalIgnoreCase))
            {
                message +=
                    " Realtek ASIO only initializes when the Realtek Speakers endpoint is " +
                    "the Windows default playback device. Set it in Sound settings and retry.";
            }

            return new AsioDriverDescriptor
            {
                Name = name,
                Supports48k = false,
                Error = message,
            };
        }
    }

    private static string[] ChannelNames(NAudio.Wave.Asio.AsioChannelInfo[]? infos)
    {
        if (infos == null || infos.Length == 0)
        {
            return Array.Empty<string>();
        }

        var names = new string[infos.Length];
        for (int i = 0; i < infos.Length; i++)
        {
            string name = infos[i].name ?? string.Empty;
            names[i] = string.IsNullOrWhiteSpace(name) ? $"Channel {i + 1}" : name;
        }

        return names;
    }
}
