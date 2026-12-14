namespace Ruse.App.Audio;

/// <summary>
/// Diffused feedback-delay-network plate reverb. Four input allpass diffusers
/// feed an eight-line Hadamard tank with damping, fractional delay modulation
/// and stereo output taps. The topology follows the published Dattorro plate
/// approach, implemented here rather than copied from a library.
/// </summary>
public sealed class PlateReverbProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "plate-reverb";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int LineCount = 8;
    private static int MaxPredelaySamples => SampleRate / 5 + 2; // 200 ms
    private const float MaxSize = 1.5f;
    private const float ModulationDepth = 46f; // samples at full modulation
    private const float InputGain = 0.28f;
    private const float HadamardScale = 0.3535533905932738f; // 1 / sqrt(8)

    private static readonly int[] BaseDelays = { 2203, 2539, 2887, 3251, 3643, 4051, 4481, 4931 };
    private static readonly int[] DiffuserDelays = { 155, 117, 413, 302 };
    private static readonly float[] InputSigns = { 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f };
    private static readonly float[] SineTable = BuildSineTable();

    private readonly DelayLine[] _tank = new DelayLine[LineCount];
    private readonly float[] _dampingState = new float[LineCount];
    private readonly float[] _modPhase = new float[LineCount];
    private readonly float[] _modIncrement = new float[LineCount];
    private readonly float[] _delays = new float[LineCount];
    private readonly float[] _feedback = new float[LineCount];
    private readonly DelayLine[] _diffusers = new DelayLine[DiffuserDelays.Length];
    private readonly DelayLine _predelay = new DelayLine(MaxPredelaySamples);
    private readonly AudioParameter[] _parameters;

    private volatile float _predelayMs = 18f;
    private volatile float _size = 1f;
    private volatile float _decay = 0.88f;
    private volatile float _damping = 0.42f;
    private volatile float _diffusion = 0.72f;
    private volatile float _modulation = 0.28f;
    private volatile float _width = 0.82f;
    private volatile float _mix = 0.28f;

    private float _currentPredelay = 18f * SampleRate / 1000f;
    private float _currentSize = 1f;
    private float _currentDamping = 0.42f;
    private float _currentMix = 0.28f;
    private float _currentWidth = 0.82f;

    public PlateReverbProcessor()
    {
        for (int i = 0; i < LineCount; i++)
        {
            _tank[i] = new DelayLine((int)(BaseDelays[i] * MaxSize) + (int)ModulationDepth + 2);
            _delays[i] = BaseDelays[i];
            _feedback[i] = 0f;
            _modPhase[i] = (i * 0.173f) % 1f;
            _modIncrement[i] = (0.11f + i * 0.017f) / SampleRate;
        }

        for (int i = 0; i < DiffuserDelays.Length; i++)
        {
            _diffusers[i] = new DelayLine(DiffuserDelays[i] + 2);
        }

        _parameters =
        [
            new AudioParameter
            {
                Name = "Predelay",
                Min = 0f,
                Max = 200f,
                Default = 18f,
                Unit = "ms",
                Get = () => _predelayMs,
                Set = value => _predelayMs = Math.Clamp(value, 0f, 200f),
            },
            new AudioParameter
            {
                Name = "Size",
                Min = 0.5f,
                Max = MaxSize,
                Default = 1f,
                Get = () => _size,
                Set = value => _size = Math.Clamp(value, 0.5f, MaxSize),
            },
            new AudioParameter
            {
                Name = "Decay",
                Min = 0f,
                Max = 1f,
                Default = 0.88f,
                Get = () => _decay,
                Set = value => _decay = Math.Clamp(value, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Damping",
                Min = 0f,
                Max = 1f,
                Default = 0.42f,
                Get = () => _damping,
                Set = value => _damping = Math.Clamp(value, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Diffusion",
                Min = 0f,
                Max = 1f,
                Default = 0.72f,
                Get = () => _diffusion,
                Set = value => _diffusion = Math.Clamp(value, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Modulation",
                Min = 0f,
                Max = 1f,
                Default = 0.28f,
                Get = () => _modulation,
                Set = value => _modulation = Math.Clamp(value, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Width",
                Min = 0f,
                Max = 1f,
                Default = 0.82f,
                Get = () => _width,
                Set = value => _width = Math.Clamp(value, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 1f,
                Default = 0.28f,
                Get = () => _mix,
                Set = value => _mix = Math.Clamp(value, 0f, 1f),
            },
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Plate reverb";

    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    public int LatencySamples => 0;

    public void Process(Span<float> samples, int frames)
    {
        float predelayTarget = _predelayMs * SampleRate / 1000f;
        float sizeTarget = _size;
        float dampingTarget = _damping;
        float mixTarget = _mix;
        float widthTarget = _width;
        float diffusion = _diffusion;
        float decay = 0.72f + _decay * 0.26f;
        float modulation = _modulation;
        float diffusionCoefficient = 0.52f + diffusion * 0.28f;

        for (int frame = 0; frame < frames; frame++)
        {
            _currentPredelay += (predelayTarget - _currentPredelay) * 0.001f;
            _currentSize += (sizeTarget - _currentSize) * 0.0008f;
            _currentDamping += (dampingTarget - _currentDamping) * 0.001f;
            _currentMix += (mixTarget - _currentMix) * 0.002f;
            _currentWidth += (widthTarget - _currentWidth) * 0.002f;

            int index = frame * 2;
            float left = samples[index];
            float right = samples[index + 1];
            float input = (left + right) * 0.5f;

            _predelay.Write(input);
            float diffused = _predelay.Read(_currentPredelay);
            for (int diffuser = 0; diffuser < _diffusers.Length; diffuser++)
            {
                diffused = ProcessAllpass(_diffusers[diffuser], DiffuserDelays[diffuser], diffused, diffusionCoefficient);
            }

            float tankInput = diffused * InputGain;
            float wetLeft = 0f;
            float wetRight = 0f;
            for (int line = 0; line < LineCount; line++)
            {
                _modPhase[line] += _modIncrement[line];
                if (_modPhase[line] >= 1f)
                {
                    _modPhase[line] -= 1f;
                }

                float modulationSamples = modulation * ModulationDepth *
                    SineTable[(int)(_modPhase[line] * (SineTable.Length - 1))];
                float read = _tank[line].Read(_delays[line] * _currentSize + modulationSamples);
                _dampingState[line] += (read - _dampingState[line]) *
                    (0.995f - _currentDamping * 0.75f);
                _feedback[line] = _dampingState[line] * decay;

                if ((line & 1) == 0)
                {
                    wetLeft += read;
                }
                else
                {
                    wetRight += read;
                }
            }

            Hadamard(_feedback);
            for (int line = 0; line < LineCount; line++)
            {
                _tank[line].Write(_feedback[line] + tankInput * InputSigns[line]);
            }

            wetLeft *= 0.25f;
            wetRight *= 0.25f;
            float middle = (wetLeft + wetRight) * 0.5f;
            float side = (wetLeft - wetRight) * 0.5f * _currentWidth;
            wetLeft = middle + side;
            wetRight = middle - side;

            float dry = 1f - _currentMix;
            samples[index] = left * dry + wetLeft * _currentMix;
            samples[index + 1] = right * dry + wetRight * _currentMix;
        }

        // The tank keeps feeding itself after the input stops. Flush the tiny
        // tail values at block boundaries so long decays do not fall into the
        // denormal range and spike the render thread.
        for (int i = 0; i < LineCount; i++)
        {
            _tank[i].Flush();
        }

        for (int i = 0; i < _diffusers.Length; i++)
        {
            _diffusers[i].Flush();
        }

        _predelay.Flush();
        DenormalMath.Flush(_dampingState);
        DenormalMath.Flush(_feedback);
    }

    public void Reset()
    {
        foreach (var line in _tank)
        {
            line.Clear();
        }

        foreach (var diffuser in _diffusers)
        {
            diffuser.Clear();
        }

        _predelay.Clear();
        Array.Clear(_dampingState);
        Array.Clear(_feedback);

        _currentPredelay = _predelayMs * SampleRate / 1000f;
        _currentSize = _size;
        _currentDamping = _damping;
        _currentMix = _mix;
        _currentWidth = _width;
        for (int i = 0; i < LineCount; i++)
        {
            _modPhase[i] = (i * 0.173f) % 1f;
        }
    }

    private static float ProcessAllpass(DelayLine line, int delaySamples, float input, float coefficient)
    {
        float delayed = line.Read(delaySamples);
        float output = delayed - coefficient * input;
        line.Write(input + coefficient * output);
        return output;
    }

    private static void Hadamard(float[] values)
    {
        for (int span = 1; span < LineCount; span <<= 1)
        {
            for (int i = 0; i < LineCount; i += span << 1)
            {
                for (int j = i; j < i + span; j++)
                {
                    float a = values[j];
                    float b = values[j + span];
                    values[j] = a + b;
                    values[j + span] = a - b;
                }
            }
        }

        for (int i = 0; i < LineCount; i++)
        {
            values[i] *= HadamardScale;
        }
    }

    private static float[] BuildSineTable()
    {
        var table = new float[1025];
        for (int i = 0; i < table.Length; i++)
        {
            table[i] = MathF.Sin(i * MathF.Tau / (table.Length - 1));
        }

        return table;
    }

    private sealed class DelayLine
    {
        private readonly float[] _buffer;
        private int _position;

        public DelayLine(int length)
        {
            _buffer = new float[Math.Max(2, length)];
        }

        public void Write(float value)
        {
            _buffer[_position] = value;
            _position++;
            if (_position >= _buffer.Length)
            {
                _position = 0;
            }
        }

        public float Read(float delaySamples)
        {
            if (delaySamples <= 0f)
            {
                return _buffer[(_position - 1 + _buffer.Length) % _buffer.Length];
            }

            float read = _position - 1 - delaySamples;
            while (read < 0f)
            {
                read += _buffer.Length;
            }

            while (read >= _buffer.Length)
            {
                read -= _buffer.Length;
            }

            int first = (int)read;
            int second = first + 1;
            if (second >= _buffer.Length)
            {
                second = 0;
            }

            float fraction = read - first;
            return _buffer[first] + (_buffer[second] - _buffer[first]) * fraction;
        }

        public void Clear() => Array.Clear(_buffer);

        public void Flush() => DenormalMath.Flush(_buffer);
    }
}
