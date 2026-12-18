using System;

namespace Ruse.App.Audio;

/// <summary>
/// Physically modelled Doppler pass-by. The source travels along a straight
/// path past the listener; a fractional delay line tracks the propagation
/// distance, so the pitch shift comes from the moving delay rather than a
/// separate pitch shifter. The dry signal can be mixed back for a subtler
/// effect.
/// </summary>
public sealed class DopplerProcessor : IAudioProcessor, IParameterizedProcessor
{
    public const string Id = "doppler";

    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int Channels = 2;
    private const int MaxDelayMs = 600;
    private static int MaxFrames => SampleRate * MaxDelayMs / 1000;
    private const int BaseDelayMs = 5;
    private static int BaseDelayFrames => SampleRate * BaseDelayMs / 1000;
    private const float SpeedOfSound = 343f;
    private const float InvSpeedOfSound = 1f / SpeedOfSound;
    private static float FadeStep => 1f / Math.Max(1f, 0.010f * SampleRate); // 10 ms at the graph rate
    private const float MinClosest = 0.5f;
    private const float MaxClosest = 20f;

    private readonly float[] _buffer = new float[MaxFrames * Channels];
    private readonly AudioParameter[] _parameters;

    private volatile float _speed = 40f;
    private volatile float _closest = 2f;
    private volatile float _doppler = 1f;
    private volatile float _levelDb = 0f;
    private volatile float _mix = 1f;
    private volatile float _width = 0.8f;
    private volatile float _elevation = 0f;
    private volatile float _air = 0f;
    private volatile bool _free3D;
    private volatile float _posX = -20f;
    private volatile float _posY;
    private volatile float _posZ;
    private volatile float _velX = 40f;
    private volatile float _velY;
    private volatile float _velZ;
    private volatile bool _loop = true;
    private volatile bool _leftToRight = true;

    private float _currentSpeed = 40f;
    private float _currentClosest = 2f;
    private float _currentDoppler = 1f;
    private float _currentLevel = 1f;
    private float _currentMix = 1f;
    private float _currentWidth = 0.8f;
    private float _currentElevation = 0f;
    private float _currentAir = 0f;
    private float _airLeft;
    private float _airRight;
    private double _x;
    private double _y;
    private double _z;
    private float _lastPosX;
    private float _lastPosY;
    private float _lastPosZ;
    private bool _currentLeftToRight = true;
    private bool _wasFree3D;

    private int _write;
    private double _position;
    private double _startDistance = 20;
    private float _fade;
    private bool _primed;
    private bool _resetting;
    private bool _finished;
    private bool _finishAfterFade;

    public DopplerProcessor()
    {
        _parameters =
        [
            new AudioParameter
            {
                Name = "Speed",
                Min = 1f,
                Max = 200f,
                Default = 40f,
                Unit = "m/s",
                Logarithmic = true,
                Get = () => _speed,
                Set = value => _speed = Math.Clamp(value, 1f, 200f),
            },
            new AudioParameter
            {
                Name = "Closest",
                Min = MinClosest,
                Max = MaxClosest,
                Default = 2f,
                Unit = "m",
                Logarithmic = true,
                Get = () => _closest,
                Set = value => _closest = Math.Clamp(value, MinClosest, MaxClosest),
            },
            new AudioParameter
            {
                Name = "Doppler",
                Min = 0f,
                Max = 200f,
                Default = 100f,
                Unit = "%",
                Get = () => _doppler * 100f,
                Set = value => _doppler = Math.Clamp(value / 100f, 0f, 2f),
            },
            new AudioParameter
            {
                Name = "Level",
                Min = -40f,
                Max = 12f,
                Default = 0f,
                Unit = "dB",
                Get = () => _levelDb,
                Set = value => _levelDb = Math.Clamp(value, -40f, 12f),
            },
            new AudioParameter
            {
                Name = "Mix",
                Min = 0f,
                Max = 100f,
                Default = 100f,
                Unit = "%",
                Get = () => _mix * 100f,
                Set = value => _mix = Math.Clamp(value / 100f, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Width",
                Min = 0f,
                Max = 100f,
                Default = 80f,
                Unit = "%",
                Get = () => _width * 100f,
                Set = value => _width = Math.Clamp(value / 100f, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Elevation",
                Min = 0f,
                Max = 50f,
                Default = 0f,
                Unit = "m",
                Get = () => _elevation,
                Set = value => _elevation = Math.Clamp(value, 0f, 50f),
            },
            new AudioParameter
            {
                Name = "Air absorption",
                Min = 0f,
                Max = 100f,
                Default = 0f,
                Unit = "%",
                Get = () => _air * 100f,
                Set = value => _air = Math.Clamp(value / 100f, 0f, 1f),
            },
            new AudioParameter
            {
                Name = "Mode",
                Min = 0f,
                Max = 1f,
                Default = 0f,
                IsInteger = true,
                IsChoice = true,
                Options = ["Pass-by", "Free 3D"],
                Get = () => _free3D ? 1f : 0f,
                Set = value => _free3D = value >= 0.5f,
            },
            new AudioParameter
            {
                Name = "Position X",
                Min = -50f,
                Max = 50f,
                Default = -20f,
                Unit = "m",
                Get = () => _posX,
                Set = value => _posX = Math.Clamp(value, -50f, 50f),
            },
            new AudioParameter
            {
                Name = "Position Y",
                Min = -20f,
                Max = 50f,
                Default = 0f,
                Unit = "m",
                Get = () => _posY,
                Set = value => _posY = Math.Clamp(value, -20f, 50f),
            },
            new AudioParameter
            {
                Name = "Position Z",
                Min = -50f,
                Max = 50f,
                Default = 0f,
                Unit = "m",
                Get = () => _posZ,
                Set = value => _posZ = Math.Clamp(value, -50f, 50f),
            },
            new AudioParameter
            {
                Name = "Velocity X",
                Min = -200f,
                Max = 200f,
                Default = 40f,
                Unit = "m/s",
                Get = () => _velX,
                Set = value => _velX = Math.Clamp(value, -200f, 200f),
            },
            new AudioParameter
            {
                Name = "Velocity Y",
                Min = -200f,
                Max = 200f,
                Default = 0f,
                Unit = "m/s",
                Get = () => _velY,
                Set = value => _velY = Math.Clamp(value, -200f, 200f),
            },
            new AudioParameter
            {
                Name = "Velocity Z",
                Min = -200f,
                Max = 200f,
                Default = 0f,
                Unit = "m/s",
                Get = () => _velZ,
                Set = value => _velZ = Math.Clamp(value, -200f, 200f),
            },
            new AudioParameter
            {
                Name = "Direction",
                Min = 0f,
                Max = 1f,
                Default = 0f,
                IsInteger = true,
                IsChoice = true,
                Options = ["Left to right", "Right to left"],
                Get = () => _leftToRight ? 0f : 1f,
                Set = value => _leftToRight = value < 0.5f,
            },
            new AudioParameter
            {
                Name = "Loop",
                Min = 0f,
                Max = 1f,
                Default = 1f,
                IsToggle = true,
                Get = () => _loop ? 1f : 0f,
                Set = value => _loop = value >= 0.5f,
            },
        ];
    }

    public string TypeId => Id;
    public string DisplayName => "Doppler";
    public IReadOnlyList<AudioParameter> Parameters => _parameters;

    // The fixed pre-delay is the only latency that can be aligned; the rest is
    // the intentional pass-by movement.
    public int LatencySamples => BaseDelayFrames;

    public void Process(Span<float> samples, int frames)
    {
        if (frames <= 0 || samples.Length <= 0)
        {
            return;
        }

        int channels = Math.Clamp(samples.Length / frames, 1, Channels);
        float targetSpeed = _speed;
        float targetClosest = _closest;
        float targetDoppler = _doppler;
        float targetLevel = MathF.Pow(10f, _levelDb / 20f);
        float targetMix = _mix;
        float targetWidth = _width;
        float targetElevation = _elevation;
        float targetAir = _air;
        bool targetFree3D = _free3D;
        bool targetDirection = _leftToRight;
        bool wantLoop = _loop;

        if (!_primed)
        {
            _currentSpeed = targetSpeed;
            _currentClosest = targetClosest;
            _currentDoppler = targetDoppler;
            _currentLevel = targetLevel;
            _currentMix = targetMix;
            _currentWidth = targetWidth;
            _currentElevation = targetElevation;
            _currentAir = targetAir;
            _currentLeftToRight = targetDirection;
            ResetPass();
            _primed = true;
        }

        if (targetDirection != _currentLeftToRight)
        {
            _currentLeftToRight = targetDirection;
            RestartPass();
        }

        bool free3D = targetFree3D;
        if (free3D != _wasFree3D)
        {
            _wasFree3D = free3D;
            if (free3D)
            {
                _x = _posX;
                _y = _posY;
                _z = _posZ;
                _lastPosX = _posX;
                _lastPosY = _posY;
                _lastPosZ = _posZ;
                _fade = 0f;
            }
            else
            {
                ResetPass();
            }
        }

        if (free3D)
        {
            if (_lastPosX != _posX)
            {
                _x = _posX;
                _lastPosX = _posX;
            }
            if (_lastPosY != _posY)
            {
                _y = _posY;
                _lastPosY = _posY;
            }
            if (_lastPosZ != _posZ)
            {
                _z = _posZ;
                _lastPosZ = _posZ;
            }
        }

        if (wantLoop && _finished)
        {
            _finished = false;
            RestartPass();
        }

        float airAlpha = 0f;
        if (_currentAir > 0.0001f)
        {
            double distance;
            if (free3D)
            {
                distance = Math.Sqrt((_x * _x) + (_y * _y) + (_z * _z));
            }
            else
            {
                double horizontal = Math.Sqrt((_currentClosest * _currentClosest) + (_position * _position));
                double elevation = Math.Max(0f, _currentElevation);
                distance = Math.Sqrt((horizontal * horizontal) + (elevation * elevation));
            }

            float cutoff = Math.Clamp(
                20000f * MathF.Exp(-(float)distance * 0.12f * _currentAir), 600f, 20000f);
            airAlpha = 1f - MathF.Exp(-2f * MathF.PI * cutoff / SampleRate);
        }

        float velocityX = _velX;
        float velocityY = _velY;
        float velocityZ = _velZ;

        for (int frame = 0; frame < frames; frame++)
        {
            _currentSpeed = ParameterSmoothing.Approach(_currentSpeed, targetSpeed, ParameterSmoothing.FastAlpha);
            _currentClosest = ParameterSmoothing.Approach(_currentClosest, targetClosest, ParameterSmoothing.SlowAlpha);
            _currentDoppler = ParameterSmoothing.Approach(_currentDoppler, targetDoppler, ParameterSmoothing.SlowAlpha);
            _currentLevel = ParameterSmoothing.Approach(_currentLevel, targetLevel, ParameterSmoothing.FastAlpha);
            _currentMix = ParameterSmoothing.Approach(_currentMix, targetMix, ParameterSmoothing.FastAlpha);
            _currentWidth = ParameterSmoothing.Approach(_currentWidth, targetWidth, ParameterSmoothing.FastAlpha);
            _currentElevation = ParameterSmoothing.Approach(_currentElevation, targetElevation, ParameterSmoothing.SlowAlpha);
            _currentAir = ParameterSmoothing.Approach(_currentAir, targetAir, ParameterSmoothing.SlowAlpha);

            float closest = MathF.Max(MinClosest, _currentClosest);
            double horizontal;
            double distance;
            double panPosition;
            if (free3D)
            {
                horizontal = Math.Sqrt((_x * _x) + (_z * _z));
                distance = Math.Sqrt((_x * _x) + (_y * _y) + (_z * _z));
                panPosition = _x;
            }
            else
            {
                double position = _position;
                horizontal = Math.Sqrt((double)closest * closest + (position * position));
                double elevation = Math.Max(0f, _currentElevation);
                distance = Math.Sqrt((horizontal * horizontal) + (elevation * elevation));
                panPosition = position;
            }

            float pan = (float)Math.Clamp(
                _currentWidth * panPosition / Math.Max(0.001, horizontal), -1f, 1f);

            float delayFrames = (float)(BaseDelayFrames +
                (closest * InvSpeedOfSound * SampleRate) +
                (_currentDoppler * Math.Max(0.0, distance - closest) * InvSpeedOfSound * SampleRate));
            delayFrames = Math.Clamp(delayFrames, 2f, MaxFrames - 4);

            float distanceGain = (float)(closest / Math.Max(closest, distance));
            float gain = _currentLevel * distanceGain * _fade;
            float wetLeft = ReadSample(0, delayFrames) * gain;
            float wetRight = channels > 1 ? ReadSample(1, delayFrames) * gain : wetLeft;

            if (airAlpha > 0f)
            {
                _airLeft += airAlpha * (wetLeft - _airLeft);
                _airRight += airAlpha * (wetRight - _airRight);
                wetLeft = _airLeft;
                wetRight = _airRight;
            }
            else
            {
                _airLeft = wetLeft;
                _airRight = wetRight;
            }

            if (_currentWidth > 0f && channels > 1)
            {
                float panLeft = MathF.Sqrt((1f - pan) * 0.5f);
                float panRight = MathF.Sqrt((1f + pan) * 0.5f);
                wetLeft *= panLeft;
                wetRight *= panRight;
            }

            int index = frame * channels;
            float dryLeft = samples[index];
            float dryRight = channels > 1 ? samples[index + 1] : dryLeft;
            samples[index] = Math.Clamp(
                dryLeft + ((wetLeft - dryLeft) * _currentMix), -4f, 4f);
            if (channels > 1)
            {
                samples[index + 1] = Math.Clamp(
                    dryRight + ((wetRight - dryRight) * _currentMix), -4f, 4f);
            }

            _buffer[(_write * Channels)] = dryLeft;
            _buffer[(_write * Channels) + 1] = dryRight;
            _write++;
            if (_write >= MaxFrames)
            {
                _write = 0;
            }

            if (free3D)
            {
                _x += velocityX / SampleRate;
                _y += velocityY / SampleRate;
                _z += velocityZ / SampleRate;
                _fade = MathF.Min(1f, _fade + FadeStep);
            }
            else
            {
                AdvancePosition();
            }
        }
    }

    private void AdvancePosition()
    {
        if (_finished)
        {
            _fade = MathF.Max(0f, _fade - FadeStep);
            return;
        }

        double direction = _currentLeftToRight ? 1.0 : -1.0;
        _position += (double)_currentSpeed * direction / SampleRate;

        bool pastEnd = _currentLeftToRight
            ? _position >= _startDistance
            : _position <= -_startDistance;
        if (pastEnd && !_resetting)
        {
            _resetting = true;
            _finishAfterFade = !_loop;
        }

        if (_resetting)
        {
            _fade = MathF.Max(0f, _fade - FadeStep);
            if (_fade > 0f)
            {
                return;
            }

            if (_finishAfterFade)
            {
                _finishAfterFade = false;
                _resetting = false;
                _finished = true;
                return;
            }

            ResetPass();
        }
        else
        {
            _fade = MathF.Min(1f, _fade + FadeStep);
        }
    }

    private float ReadSample(int channel, float delayFrames)
    {
        double read = _write - delayFrames;
        while (read < 0.0)
        {
            read += MaxFrames;
        }

        while (read >= MaxFrames)
        {
            read -= MaxFrames;
        }

        int i1 = (int)read;
        float fraction = (float)(read - i1);
        int i0 = i1 - 1;
        if (i0 < 0) i0 += MaxFrames;
        int i2 = i1 + 1;
        if (i2 >= MaxFrames) i2 -= MaxFrames;
        int i3 = i1 + 2;
        if (i3 >= MaxFrames) i3 -= MaxFrames;

        float y0 = _buffer[(i0 * Channels) + channel];
        float y1 = _buffer[(i1 * Channels) + channel];
        float y2 = _buffer[(i2 * Channels) + channel];
        float y3 = _buffer[(i3 * Channels) + channel];

        // Catmull-Rom keeps moving delay reads clean without a pitch shifter.
        float a = (-0.5f * y0) + (1.5f * y1) - (1.5f * y2) + (0.5f * y3);
        float b = y0 - (2.5f * y1) + (2.0f * y2) - (0.5f * y3);
        float c = (-0.5f * y0) + (0.5f * y2);
        return (((a * fraction) + b) * fraction + c) * fraction + y1;
    }

    private void RestartPass()
    {
        // Keep the current fade so a live direction/loop change fades out
        // before the buffer is cleared and the new pass starts.
        _finished = false;
        _resetting = true;
        _finishAfterFade = false;
    }

    private void ResetPass()
    {
        _startDistance = Math.Clamp(_currentClosest * 10.0, 12.0, 60.0);
        _position = _currentLeftToRight ? -_startDistance : _startDistance;
        Array.Clear(_buffer);
        _write = 0;
        _fade = 0f;
        _resetting = false;
        _finishAfterFade = false;
        _finished = false;
    }

    public void Reset()
    {
        Array.Clear(_buffer);
        _write = 0;
        _position = 0;
        _startDistance = 20;
        _fade = 0f;
        _primed = false;
        _resetting = false;
        _finished = false;
        _finishAfterFade = false;
        _currentSpeed = _speed;
        _currentClosest = _closest;
        _currentDoppler = _doppler;
        _currentLevel = MathF.Pow(10f, _levelDb / 20f);
        _currentMix = _mix;
        _currentWidth = _width;
        _currentElevation = _elevation;
        _currentAir = _air;
        _airLeft = 0f;
        _airRight = 0f;
        _currentLeftToRight = _leftToRight;
        _x = _posX;
        _y = _posY;
        _z = _posZ;
        _lastPosX = _posX;
        _lastPosY = _posY;
        _lastPosZ = _posZ;
        _wasFree3D = _free3D;
    }
}
