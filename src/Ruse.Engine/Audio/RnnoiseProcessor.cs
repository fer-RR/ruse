using RNNoise.NET;

namespace Ruse.App.Audio;

/// <summary>
/// Native RNNoise suppression. RNNoise works on fixed 480-sample mono frames at
/// 48 kHz, so each channel gets its own denoiser and the processor reports that
/// frame as latency. At other graph rates the signal is bridged to 48 kHz and
/// back with the windowed-sinc converter, and the conversion latency is added
/// to the reported latency and the dry-path delay.
/// </summary>
public sealed class RnnoiseProcessor : IAudioProcessor, IParameterizedProcessor, IDisposable
{
    public const string Id = "rnnoise";

    private const int FrameSize = 480;
    private const int ModelSampleRate = 48000;

    private readonly Denoiser _left = new();
    private readonly Denoiser _right = new();
    private readonly float[] _inputLeft = new float[FrameSize];
    private readonly float[] _inputRight = new float[FrameSize];
    private readonly float[] _dryLeft = new float[FrameSize];
    private readonly float[] _dryRight = new float[FrameSize];
    private readonly float[] _outputLeft = new float[FrameSize];
    private readonly float[] _outputRight = new float[FrameSize];
    private readonly AudioParameter[] _parameters;
    private readonly FixedRate48kBridge _bridge;
    private readonly int _latency;
    private readonly float[] _dryDelayLeft;
    private readonly float[] _dryDelayRight;
    private float[] _output48;
    private float[] _graphWet;
    private int _delayPosition;

    private volatile float _mix = 1f;
    private int _framePosition;
    private int _outputPosition;
    private bool _hasOutput;
    private int _disposed;

    public RnnoiseProcessor()
    {
        int graphRate = AudioEngineConfig.SampleRate;
        _bridge = new FixedRate48kBridge(graphRate);
        _latency = _bridge.IsNative
            ? FrameSize
            : _bridge.ConversionLatencyFrames +
              (int)Math.Round(FrameSize * (double)graphRate / ModelSampleRate);
        if (!_bridge.IsNative)
        {
            int delayLength = Math.Max(2, _latency + 2);
            _dryDelayLeft = new float[delayLength];
            _dryDelayRight = new float[delayLength];
            _output48 = new float[8192 * 2];
            _graphWet = new float[8192 * 2];
        }
        else
        {
            _dryDelayLeft = Array.Empty<float>();
            _dryDelayRight = Array.Empty<float>();
            _output48 = Array.Empty<float>();
            _graphWet = Array.Empty<float>();
        }

        _parameters =
        [
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 1f,
                Default = 1f,
                Get = () => _mix,
                Set = value => _mix = Math.Clamp(value, 0f, 1f),
            },
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "RNNoise";

    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public int LatencySamples => _latency;

    public void Process(Span<float> samples, int frames)
    {
        if (Volatile.Read(ref _disposed) != 0 || frames <= 0)
        {
            return;
        }

        if (_bridge.IsNative)
        {
            ProcessCore(samples, samples, frames, _mix);
            return;
        }

        float mix = _mix;
        float dryGain = 1f - mix;
        var input48 = _bridge.ConvertTo48(samples, frames);
        int frames48 = input48.Length / 2;
        EnsureNonNativeBuffers(frames, frames48);
        if (frames48 > 0)
        {
            ProcessCore(
                input48,
                _output48.AsSpan(0, frames48 * 2),
                frames48,
                1f);
        }

        _bridge.ConvertFrom48AndDrain(
            _output48.AsSpan(0, frames48 * 2),
            frames48,
            _graphWet.AsSpan(0, frames * 2),
            frames);

        int delayLength = _dryDelayLeft.Length;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            float inputLeft = samples[index];
            float inputRight = samples[index + 1];
            _dryDelayLeft[_delayPosition] = inputLeft;
            _dryDelayRight[_delayPosition] = inputRight;
            int readPosition = _delayPosition - _latency;
            if (readPosition < 0)
            {
                readPosition += delayLength;
            }

            samples[index] =
                (_dryDelayLeft[readPosition] * dryGain) + (_graphWet[index] * mix);
            samples[index + 1] =
                (_dryDelayRight[readPosition] * dryGain) + (_graphWet[index + 1] * mix);
            _delayPosition++;
            if (_delayPosition >= delayLength)
            {
                _delayPosition = 0;
            }
        }
    }

    private void ProcessCore(
        ReadOnlySpan<float> input,
        Span<float> output,
        int frames,
        float mix)
    {
        float dryGain = 1f - mix;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            _inputLeft[_framePosition] = input[index];
            _inputRight[_framePosition] = input[index + 1];

            float dryLeft = 0f;
            float dryRight = 0f;
            float wetLeft = 0f;
            float wetRight = 0f;
            if (_hasOutput)
            {
                dryLeft = _dryLeft[_outputPosition];
                dryRight = _dryRight[_outputPosition];
                wetLeft = _outputLeft[_outputPosition];
                wetRight = _outputRight[_outputPosition];
                _outputPosition++;
                if (_outputPosition >= FrameSize)
                {
                    _outputPosition = 0;
                    _hasOutput = false;
                }
            }

            output[index] = (dryLeft * dryGain) + (wetLeft * mix);
            output[index + 1] = (dryRight * dryGain) + (wetRight * mix);

            _framePosition++;
            if (_framePosition >= FrameSize)
            {
                _framePosition = 0;
                ProcessFrame();
            }
        }
    }

    private void EnsureNonNativeBuffers(int graphFrames, int frames48)
    {
        int graphFloats = Math.Max(1, graphFrames) * 2;
        if (_graphWet.Length < graphFloats)
        {
            _graphWet = new float[Math.Max(graphFloats, _graphWet.Length * 2)];
        }

        int floats48 = Math.Max(1, frames48) * 2;
        if (_output48.Length < floats48)
        {
            _output48 = new float[Math.Max(floats48, _output48.Length * 2)];
        }
    }

    public void Reset()
    {
        Array.Clear(_inputLeft);
        Array.Clear(_inputRight);
        Array.Clear(_dryLeft);
        Array.Clear(_dryRight);
        Array.Clear(_outputLeft);
        Array.Clear(_outputRight);
        Array.Clear(_dryDelayLeft);
        Array.Clear(_dryDelayRight);
        _framePosition = 0;
        _outputPosition = 0;
        _delayPosition = 0;
        _hasOutput = false;
        _bridge.Reset();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _left.Dispose();
        _right.Dispose();
    }

    private void ProcessFrame()
    {
        Array.Copy(_inputLeft, _dryLeft, FrameSize);
        Array.Copy(_inputRight, _dryRight, FrameSize);
        Array.Copy(_inputLeft, _outputLeft, FrameSize);
        Array.Copy(_inputRight, _outputRight, FrameSize);

        try
        {
            _left.Denoise(_outputLeft, finish: false);
            _right.Denoise(_outputRight, finish: false);
        }
        catch
        {
            // If the native library cannot process a frame, keep the dry block
            // rather than muting the route.
            Array.Copy(_dryLeft, _outputLeft, FrameSize);
            Array.Copy(_dryRight, _outputRight, FrameSize);
        }

        _hasOutput = true;
        _outputPosition = 0;
    }
}
