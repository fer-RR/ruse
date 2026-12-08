using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Ruse.App.Audio;

public sealed partial class OutputNode : IDisposable
{
    private WasapiPlayer OpenWasapiOutput(IWaveProvider provider, bool exclusive)
    {
        _exclusiveStream = false;

        if (exclusive)
        {
            try
            {
                return Open(wantExclusive: true, raw: false);
            }
            catch (Exception ex)
            {
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Output '{Title}': exclusive mode unavailable; using shared mode. {ex.Message}");
            }

            if (RawMode)
            {
                try
                {
                    return Open(wantExclusive: false, raw: true);
                }
                catch (Exception ex)
                {
                    Ruse.App.Diagnostics.AppLog.Warning(
                        $"Output '{Title}': raw WASAPI is unavailable; using normal shared output. {ex.Message}");
                }
            }

            return Open(wantExclusive: false, raw: false);
        }

        if (RawMode)
        {
            try
            {
                return Open(wantExclusive: false, raw: true);
            }
            catch (Exception ex)
            {
                Ruse.App.Diagnostics.AppLog.Warning(
                    $"Output '{Title}': raw WASAPI is unavailable; using normal output. {ex.Message}");
            }
        }

        return Open(wantExclusive: false, raw: false);

        WasapiPlayer Open(bool wantExclusive, bool raw)
        {
            var builder = new WasapiPlayerBuilder()
                .WithDevice(_device)
                .WithEventSync()
                .WithMmcssThreadPriority("Pro Audio");

            if (raw)
            {
                builder = builder.WithRawMode();
            }

            if (wantExclusive)
            {
                builder = builder
                    .WithExclusiveMode()
                    .WithLatency(Math.Clamp(
                        ChooseWasapiLatencyMs(exclusive: true, useLowLatency: false), 3, 10));
            }
            else
            {
                builder = builder.WithSharedMode();
                if (LowLatencyWasapi)
                {
                    builder = builder.WithLowLatency();
                }

                builder = builder.WithLatency(
                    ChooseWasapiLatencyMs(exclusive: false, useLowLatency: LowLatencyWasapi));
            }

            WasapiPlayer player = builder.Build();
            try
            {
                player.Init(provider);
                _exclusiveStream = wantExclusive;
                if (wantExclusive)
                {
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': exclusive WASAPI stream opened at {player.LatencyMilliseconds} ms.");
                }
                else if (LowLatencyWasapi &&
                         !player.LowLatencyActive &&
                         !string.IsNullOrWhiteSpace(player.LowLatencyUnavailableReason))
                {
                    Ruse.App.Diagnostics.AppLog.Warning(
                        $"Output '{Title}': WASAPI low-latency shared mode was unavailable; " +
                        $"using standard shared mode. {player.LowLatencyUnavailableReason}");
                }

                if (raw)
                {
                    Ruse.App.Diagnostics.AppLog.Info(
                        $"Output '{Title}': raw WASAPI stream opened.");
                }

                return player;
            }
            catch
            {
                player.Dispose();
                throw;
            }
        }
    }

    private int ChooseWasapiLatencyMs(bool exclusive, bool useLowLatency)
    {
        try
        {
            using var client = _device.CreateAudioClient();
            if (exclusive)
            {
                // Exclusive endpoints use the device period, not the shared
                // engine period. Using the shared minimum here can request a
                // period the exclusive endpoint rejects, forcing an avoidable
                // fallback to shared mode.
                double deviceMs = client.MinimumDevicePeriod / 10_000.0;
                return Math.Max(3, (int)Math.Ceiling(deviceMs));
            }

            // IAudioClient3 is available from Windows 10 1607 onward. Avoid a
            // failed COM call on older Windows 10 builds and use the device's
            // normal shared period instead.
            if (useLowLatency && client.SupportsAudioClient3)
            {
                var mix = client.MixFormat;
                var info = client.GetSharedModeEnginePeriod(mix);
                if (info.MinPeriodInFrames > 0)
                {
                    double milliseconds = info.MinPeriodInFrames * 1000.0 /
                        Math.Max(1, mix.SampleRate);
                    return Math.Clamp((int)Math.Ceiling(milliseconds), 3, 10);
                }
            }

            // Standard shared mode is safer at the device's default period than
            // at the engine minimum; the low-latency path above overrides this.
            double defaultMs = client.DefaultDevicePeriod / 10_000.0;
            return Math.Clamp((int)Math.Ceiling(defaultMs), 5, 20);
        }
        catch
        {
            // IAudioClient3 and device-period probing are optional; use the
            // conservative shared-mode value on older Windows 10 builds.
            return useLowLatency ? 5 : 10;
        }
    }

    // Small enough for low latency, large enough to absorb a scheduling hiccup.
    private const double TargetBufferMs = 12;

    /// <summary>Target one endpoint period instead of two when true.</summary>
    public static volatile bool AggressiveCushion;

    // Native plugins start at 6 ms. A route that keeps underrunning steps up
    // to 10/14/18 ms through the automatic cushion downgrade.
    private const double NativePluginTargetBufferMs = 6;

    private double RenderTargetBufferMs
    {
        get
        {
            if (IsAsioOutput && MinimumEngineTargetFrames > 0)
            {
                return MinimumEngineTargetFrames * 1000.0 / SampleRate;
            }

            DecayLatencyPenalty();
            int manualMs = AudioEngineConfig.OutputBufferManualMs;
            int margin = ExclusiveMode
                ? Math.Clamp(AudioEngineConfig.ExclusiveSafetyMarginMs, 0, 10)
                : 0;
            if (manualMs > 0)
            {
                if (ExclusiveMode && _outputLatencyMs > 0)
                {
                    // Exclusive endpoints consume in device periods. Keep at
                    // least two periods plus the configured safety margin so
                    // one late pump wake cannot starve the device.
                    manualMs = Math.Max(
                        manualMs, (int)Math.Ceiling(_outputLatencyMs * 2.0) + margin);
                }

                return Math.Clamp(manualMs + _latencyPenaltyMs, 2, 40);
            }

            if (HasNativePlugin || (!UseGraphEngine && RoutesHaveNativeProcessor()))
            {
                return Math.Min(30, NativePluginTargetBufferMs + _latencyPenaltyMs);
            }

            // Keep roughly two device periods buffered; that is the minimum
            // that survives one late pump wake without inserting silence.
            // Aggressive mode keeps one period instead.
            double endpointMs = _outputLatencyMs;

            if (endpointMs <= 0)
            {
                endpointMs = AggressiveCushion ? 4 : TargetBufferMs;
            }

            int periods = AudioEngineConfig.OutputBufferPeriods;
            if (periods <= 0)
            {
                periods = AggressiveCushion ? 1 : 2;
            }

            double minimum = periods > 1 ? 6 : 3;
            return Math.Clamp(endpointMs * periods + margin + _latencyPenaltyMs, minimum, 24);
        }
    }

    private bool RoutesHaveNativeProcessor()
    {
        var routes = _routeSnapshot;
        for (int r = 0; r < routes.Length; r++)
        {
            var templates = routes[r].Templates;
            for (int i = 0; i < templates.Length; i++)
            {
                if (HasNativeProcessor(templates[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasNativeProcessor(IAudioProcessor processor)
    {
        if (processor is ISharedProcessor)
        {
            return true;
        }

        if (processor is ChainProcessor chain)
        {
            foreach (var inner in chain.Processors)
            {
                if (HasNativeProcessor(inner))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Set by diagnostics to pace a test sink at real time instead of full speed.</summary>
}
