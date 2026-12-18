using System.Runtime.InteropServices;

namespace Ruse.App.Audio;

/// <summary>
/// Optional DeepFilterNet3 speech cleanup. The native libdf C API is mono and
/// fixed-frame, so each stereo channel gets its own state. The effect reports
/// the four-hop model/block latency and delays its dry path to match.
/// </summary>
public sealed class DeepFilterNetProcessor : IAudioProcessor, IParameterizedProcessor, IDisposable
{
    public const string Id = "deepfilternet";

    private const int ModelLatencyFrames = 3;
    private static readonly object NativeGate = new();
    private static DeepFilterNative? _native;
    private static string? _nativeError;

    private readonly DeepFilterNative? _api;
    private readonly AudioParameter[] _parameters;
    private IntPtr _leftState;
    private IntPtr _rightState;
    private const int ModelSampleRate = 48000;
    private readonly int _frameSize;
    private readonly int _latency48k;
    private readonly FixedRate48kBridge _bridge;
    private readonly int _latency;
    private readonly float[] _inputLeft;
    private readonly float[] _inputRight;
    private readonly float[] _outputLeft;
    private readonly float[] _outputRight;
    private readonly float[] _dryLeft;
    private readonly float[] _dryRight;
    private readonly float[] _graphDryLeft;
    private readonly float[] _graphDryRight;
    private float[] _output48;
    private float[] _graphWet;
    private int _graphDryPosition;
    private volatile float _attenuationLimitDb = 100f;
    private volatile float _postFilter;
    private volatile float _mix = 1f;
    private int _fill;
    private int _outputPosition;
    private int _dryPosition;
    private bool _hasOutput;
    private bool _available;
    private int _disposed;

    public DeepFilterNetProcessor()
    {
        int graphRate = AudioEngineConfig.SampleRate;
        _bridge = new FixedRate48kBridge(graphRate);
        var api = EnsureNative();
        int frameSize = 480;
        int latency = 1920;
        if (api != null && DeepFilterNetPaths.IsInstalled)
        {
            try
            {
                _leftState = api.Create(DeepFilterNetPaths.ModelPath, 100f, IntPtr.Zero);
                _rightState = api.Create(DeepFilterNetPaths.ModelPath, 100f, IntPtr.Zero);
                if (_leftState == IntPtr.Zero || _rightState == IntPtr.Zero)
                {
                    throw new InvalidOperationException("DeepFilterNet could not create its decoder.");
                }

                int queried = (int)api.FrameLength(_leftState);
                if (queried > 0)
                {
                    frameSize = queried;
                }

                latency = Math.Max(frameSize, frameSize * (ModelLatencyFrames + 1));
                _available = true;
            }
            catch
            {
                FreeState(ref _leftState);
                FreeState(ref _rightState);
            }
        }

        _api = _available ? api : null;
        _frameSize = frameSize;
        _latency48k = _available ? latency : 0;
        _latency = !_available
            ? 0
            : _bridge.IsNative
                ? _latency48k
                : _bridge.ConversionLatencyFrames +
                  (int)Math.Round(_latency48k * (double)graphRate / ModelSampleRate);
        _inputLeft = new float[frameSize];
        _inputRight = new float[frameSize];
        _outputLeft = new float[frameSize];
        _outputRight = new float[frameSize];
        _dryLeft = new float[Math.Max(2, _latency48k + 2)];
        _dryRight = new float[Math.Max(2, _latency48k + 2)];
        if (!_bridge.IsNative && _available)
        {
            int delayLength = Math.Max(2, _latency + 2);
            _graphDryLeft = new float[delayLength];
            _graphDryRight = new float[delayLength];
            _output48 = new float[8192 * 2];
            _graphWet = new float[8192 * 2];
        }
        else
        {
            _graphDryLeft = Array.Empty<float>();
            _graphDryRight = Array.Empty<float>();
            _output48 = Array.Empty<float>();
            _graphWet = Array.Empty<float>();
        }

        _parameters =
        [
            new AudioParameter
            {
                Name = "Max attenuation",
                Min = 0f,
                Max = 100f,
                Default = 100f,
                Unit = "dB",
                Get = () => _attenuationLimitDb,
                Set = value =>
                {
                    _attenuationLimitDb = Math.Clamp(value, 0f, 100f);
                    if (_leftState != IntPtr.Zero) _api?.SetAttenuation(_leftState, _attenuationLimitDb);
                    if (_rightState != IntPtr.Zero) _api?.SetAttenuation(_rightState, _attenuationLimitDb);
                },
            },
            new AudioParameter
            {
                Name = "Post filter",
                Min = 0f,
                Max = 0.1f,
                Default = 0f,
                Get = () => _postFilter,
                Set = value =>
                {
                    _postFilter = Math.Clamp(value, 0f, 0.1f);
                    if (_leftState != IntPtr.Zero) _api?.SetPostFilter(_leftState, _postFilter);
                    if (_rightState != IntPtr.Zero) _api?.SetPostFilter(_rightState, _postFilter);
                },
            },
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
    public string DisplayName => "DeepFilterNet";

    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public int LatencySamples => _latency;

    public bool IsAvailable => _available;

    public string? UnavailableReason => _available
        ? null
        : DeepFilterNetPaths.IsInstalled ? "DeepFilterNet could not load." : "DeepFilterNet model is not installed.";

    public void Process(Span<float> samples, int frames)
    {
        if (!_available || Volatile.Read(ref _disposed) != 0 || frames <= 0)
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

        int delayLength = _graphDryLeft.Length;
        for (int frame = 0; frame < frames; frame++)
        {
            int index = frame * 2;
            _graphDryLeft[_graphDryPosition] = samples[index];
            _graphDryRight[_graphDryPosition] = samples[index + 1];
            int readPosition = _graphDryPosition - _latency;
            if (readPosition < 0)
            {
                readPosition += delayLength;
            }

            samples[index] =
                (_graphDryLeft[readPosition] * dryGain) + (_graphWet[index] * mix);
            samples[index + 1] =
                (_graphDryRight[readPosition] * dryGain) + (_graphWet[index + 1] * mix);
            _graphDryPosition++;
            if (_graphDryPosition >= delayLength)
            {
                _graphDryPosition = 0;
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
            float left = input[index];
            float right = input[index + 1];
            _dryLeft[_dryPosition] = left;
            _dryRight[_dryPosition] = right;

            int dryPosition = _dryPosition - _latency48k;
            if (dryPosition < 0)
            {
                dryPosition += _dryLeft.Length;
            }

            float wetLeft = 0f;
            float wetRight = 0f;
            if (_hasOutput)
            {
                wetLeft = _outputLeft[_outputPosition];
                wetRight = _outputRight[_outputPosition];
            }

            output[index] = _dryLeft[dryPosition] * dryGain + wetLeft * mix;
            output[index + 1] = _dryRight[dryPosition] * dryGain + wetRight * mix;

            _dryPosition++;
            if (_dryPosition >= _dryLeft.Length)
            {
                _dryPosition = 0;
            }

            _inputLeft[_fill] = left;
            _inputRight[_fill] = right;
            _fill++;
            bool justProduced = false;
            if (_fill >= _frameSize)
            {
                ProcessFrame();
                _fill = 0;
                _outputPosition = 0;
                _hasOutput = true;
                justProduced = true;
            }

            if (_hasOutput && !justProduced)
            {
                _outputPosition++;
                if (_outputPosition >= _frameSize)
                {
                    _outputPosition = 0;
                    _hasOutput = false;
                }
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
        Array.Clear(_outputLeft);
        Array.Clear(_outputRight);
        Array.Clear(_dryLeft);
        Array.Clear(_dryRight);
        Array.Clear(_graphDryLeft);
        Array.Clear(_graphDryRight);
        _fill = 0;
        _outputPosition = 0;
        _dryPosition = 0;
        _graphDryPosition = 0;
        _hasOutput = false;
        _bridge.Reset();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FreeState(ref _leftState);
        FreeState(ref _rightState);
    }

    private void ProcessFrame()
    {
        if (_leftState == IntPtr.Zero || _rightState == IntPtr.Zero || _api == null)
        {
            Array.Clear(_outputLeft);
            Array.Clear(_outputRight);
            return;
        }

        try
        {
            _api.ProcessFrame(_leftState, _inputLeft, _outputLeft);
            _api.ProcessFrame(_rightState, _inputRight, _outputRight);
        }
        catch
        {
            Array.Clear(_outputLeft);
            Array.Clear(_outputRight);
        }
    }

    private static DeepFilterNative? EnsureNative()
    {
        lock (NativeGate)
        {
            if (_native != null)
            {
                return _native;
            }

            if (!DeepFilterNetPaths.IsInstalled)
            {
                _nativeError = "DeepFilterNet model is not installed.";
                return null;
            }

            if (DeepFilterNative.TryLoad(DeepFilterNetPaths.LibraryPath, out var api, out string error))
            {
                _native = api;
                _nativeError = null;
                return api;
            }

            _nativeError = error;
            return null;
        }
    }

    private static void FreeState(ref IntPtr state)
    {
        if (state == IntPtr.Zero)
        {
            return;
        }

        try
        {
            _native?.Free(state);
        }
        catch
        {
        }

        state = IntPtr.Zero;
    }

    private sealed class DeepFilterNative
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr CreateDelegate(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string modelPath, float attenuationLimit, IntPtr logLevel);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate UIntPtr FrameLengthDelegate(IntPtr state);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate float ProcessFrameDelegate(IntPtr state, [In] float[] input, [Out] float[] output);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SetFloatDelegate(IntPtr state, float value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeDelegate(IntPtr state);

        private readonly CreateDelegate _create;
        private readonly FrameLengthDelegate _frameLength;
        private readonly ProcessFrameDelegate _processFrame;
        private readonly SetFloatDelegate _setAttenuation;
        private readonly SetFloatDelegate _setPostFilter;
        private readonly FreeDelegate _free;

        private DeepFilterNative(
            CreateDelegate create,
            FrameLengthDelegate frameLength,
            ProcessFrameDelegate processFrame,
            SetFloatDelegate setAttenuation,
            SetFloatDelegate setPostFilter,
            FreeDelegate free)
        {
            _create = create;
            _frameLength = frameLength;
            _processFrame = processFrame;
            _setAttenuation = setAttenuation;
            _setPostFilter = setPostFilter;
            _free = free;
        }

        public static bool TryLoad(string path, out DeepFilterNative? api, out string error)
        {
            api = null;
            error = "";
            IntPtr library = IntPtr.Zero;
            try
            {
                library = NativeLibrary.Load(path);
                api = new DeepFilterNative(
                    Get<CreateDelegate>(library, "df_create"),
                    Get<FrameLengthDelegate>(library, "df_get_frame_length"),
                    Get<ProcessFrameDelegate>(library, "df_process_frame"),
                    Get<SetFloatDelegate>(library, "df_set_atten_lim"),
                    Get<SetFloatDelegate>(library, "df_set_post_filter_beta"),
                    Get<FreeDelegate>(library, "df_free"));
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (library != IntPtr.Zero)
                {
                    try { NativeLibrary.Free(library); } catch { }
                }

                return false;
            }
        }

        public IntPtr Create(string modelPath, float attenuationLimit, IntPtr logLevel) =>
            _create(modelPath, attenuationLimit, logLevel);

        public UIntPtr FrameLength(IntPtr state) => _frameLength(state);

        public float ProcessFrame(IntPtr state, float[] input, float[] output) =>
            _processFrame(state, input, output);

        public void SetAttenuation(IntPtr state, float value) => _setAttenuation(state, value);

        public void SetPostFilter(IntPtr state, float value) => _setPostFilter(state, value);

        public void Free(IntPtr state) => _free(state);

        private static T Get<T>(IntPtr library, string export) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, export));
    }
}
