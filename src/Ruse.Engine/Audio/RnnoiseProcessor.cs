using RNNoise.NET;

namespace Ruse.App.Audio;

/// <summary>
/// Native RNNoise suppression. RNNoise works on fixed 480-sample mono frames,
/// so each channel gets its own denoiser and the processor reports that frame
/// as latency. The dry path is delayed to match, keeping Mix phase-safe.
/// </summary>
public sealed class RnnoiseProcessor : IAudioProcessor, IParameterizedProcessor, IDisposable
{
    public const string Id = "rnnoise";

    private const int FrameSize = 480;
    private const int SampleRate = 48000;

    private readonly Denoiser _left = new();
    private readonly Denoiser _right = new();
    private readonly float[] _inputLeft = new float[FrameSize];
    private readonly float[] _inputRight = new float[FrameSize];
    private readonly float[] _dryLeft = new float[FrameSize];
    private readonly float[] _dryRight = new float[FrameSize];
    private readonly float[] _outputLeft = new float[FrameSize];
    private readonly float[] _outputRight = new float[FrameSize];
    private readonly AudioParameter[] _parameters;

    private volatile float _mix = 1f;
    private int _framePosition;
    private int _outputPosition;
    private bool _hasOutput;
    private int _disposed;

    public RnnoiseProcessor()
    {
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

    public int LatencySamples => FrameSize;

    public void Process(Span<float> samples, int frames)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        float mix = _mix;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            _inputLeft[_framePosition] = samples[index];
            _inputRight[_framePosition] = samples[index + 1];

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

            samples[index] = dryLeft * (1f - mix) + wetLeft * mix;
            samples[index + 1] = dryRight * (1f - mix) + wetRight * mix;

            _framePosition++;
            if (_framePosition >= FrameSize)
            {
                _framePosition = 0;
                ProcessFrame();
            }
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
        _framePosition = 0;
        _outputPosition = 0;
        _hasOutput = false;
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
