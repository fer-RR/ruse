using Ruse.App.Audio;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private bool _directMasterOutput;

    private void ConfigureAudioEngine()
    {
        bool auto = _settings.AudioAutoMode;
        bool lowLatency = !auto && _settings.LowLatencyMode;
        double blockMs = auto ? 5.0 : lowLatency ? 2.5 : Math.Clamp(_settings.AudioBlockSizeMs, 2.5, 10.0);
        int block = AudioEngineConfig.FramesForMs(blockMs);

        bool cushionAuto = auto || !string.Equals(
            _settings.EngineCushionMode, "manual", StringComparison.OrdinalIgnoreCase);
        int cushion = lowLatency
            ? block
            : cushionAuto
                ? block * 2
                : Math.Max(block, AudioEngineConfig.CushionFramesForMs(_settings.EngineCushionManualMs));

        string mode = auto ? "balanced" : lowLatency ? "low" : _settings.OutputBufferMode?.Trim().ToLowerInvariant() ?? "balanced";
        int periods = mode switch
        {
            "low" => 1,
            "safe" => 3,
            "manual" => 0,
            _ => 2,
        };
        int manualMs = mode == "manual" ? Math.Clamp(_settings.OutputBufferManualMs, 2, 40) : 0;

        AudioEngineConfig.Configure(block, cushion, periods == 0 ? 2 : periods, manualMs);
        AudioEngineConfig.ConfiguredBlockFrames = block;
        // In the automatic profile the block size is ours to choose, so let a
        // direct ASIO output match it to the driver buffer instead of holding a
        // 5 ms block (and a bigger ring) on top of a 2.67 ms callback.
        AudioEngineConfig.MatchBlockToDevice = auto;
        AudioEngineConfig.ManualCaptureBuffer = lowLatency || string.Equals(
            _settings.CaptureBufferMode, "manual", StringComparison.OrdinalIgnoreCase);
        AudioEngineConfig.CaptureBufferMs = lowLatency
            ? Math.Min(_settings.CaptureBufferMs, 5)
            : _settings.CaptureBufferMs;
        AudioEngineConfig.GeneratorPrebufferMs = lowLatency ? 5 : 30;
        AudioEngineConfig.ExclusiveSafetyMarginMs = _settings.ExclusiveSafetyMarginMs;
        AudioEngineConfig.CrossfadeMs = _settings.CrossfadeMs;
        OutputNode.ClipGuardLookaheadFrames = !auto && (lowLatency || block <= AudioEngineConfig.MinBlockFrames)
            ? (lowLatency ? 16 : 32)
            : 64;
        AudioEngineConfig.ElasticRing = auto || lowLatency || _settings.ElasticRing;
        OutputNode.ExclusiveMode = _settings.ExclusiveOutput;
        _directMasterOutput = !auto && (_settings.DirectMasterOutput || lowLatency);
        ApplyDirectOutputPolicy();
    }

    /// <summary>
    /// Gives direct callback ownership to the first device output only. Secondary
    /// outputs keep the pump path; recorders, network links and ASIO are never
    /// selected as the direct primary. A file recorder follows whichever
    /// callback output owns the graph clock.
    /// </summary>
    private void ApplyDirectOutputPolicy()
    {
        OutputNode? primary = null;
        if (_directMasterOutput)
        {
            foreach (var output in _graph.Outputs)
            {
                if (!output.IsFileRecorder && !output.IsNetworkOutput &&
                    !output.IsAsioOutput && output.Inputs.Count > 0)
                {
                    primary = output;
                    break;
                }
            }

            if (primary == null)
            {
                foreach (var output in _graph.Outputs)
                {
                    if (!output.IsFileRecorder && !output.IsNetworkOutput && !output.IsAsioOutput)
                    {
                        primary = output;
                        break;
                    }
                }
            }
        }

        // A direct WASAPI callback and an ASIO callback both drain their own
        // engine ring. A recorder must not pace a second render clock while one
        // of them is producing, or the callback ring is overfilled and trimmed
        // audibly. The recorder still receives its own mix; it only stops asking
        // for extra render passes.
        bool callbackProducer = primary != null ||
            _graph.Outputs.Any(output => output.IsAsioOutput && output.Inputs.Count > 0);
        foreach (var output in _graph.Outputs)
        {
            output.DirectGraphOutput = primary != null && ReferenceEquals(output, primary);
            output.FollowGraphClock = callbackProducer && output.IsFileRecorder;
            ApplyPumpBufferPolicy(output);
        }
    }

    /// <summary>
    /// Keeps a secondary pump output from inheriting the aggressive 1-period
    /// low profile. Direct outputs ignore the pump buffer, but the override also
    /// protects them if direct mode falls back to the pump path.
    /// </summary>
    private void ApplyPumpBufferPolicy(OutputNode output)
    {
        output.PumpBufferPeriodsOverride = _directMasterOutput
            ? Math.Max(2, AudioEngineConfig.OutputBufferPeriods)
            : 0;
    }
}
