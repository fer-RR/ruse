using System.Numerics;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>Speaker roles defined by the Windows WAVEFORMATEXTENSIBLE mask.</summary>
[Flags]
public enum AudioChannelRole : uint
{
    None = 0,
    FrontLeft = 0x1,
    FrontRight = 0x2,
    FrontCenter = 0x4,
    LowFrequency = 0x8,
    BackLeft = 0x10,
    BackRight = 0x20,
    FrontLeftOfCenter = 0x40,
    FrontRightOfCenter = 0x80,
    BackCenter = 0x100,
    SideLeft = 0x200,
    SideRight = 0x400,
    TopCenter = 0x800,
    TopFrontLeft = 0x1000,
    TopFrontCenter = 0x2000,
    TopFrontRight = 0x4000,
    TopBackLeft = 0x8000,
    TopBackCenter = 0x10000,
    TopBackRight = 0x20000,
}

/// <summary>
/// How a multichannel capture is reduced to the graph's stereo input.
/// </summary>
public enum SourceChannelMode
{
    /// <summary>Use the source kind and layout to choose a safe default.</summary>
    Auto = 0,

    /// <summary>Take one interleaved stereo pair, for example inputs 1+2 or 3+4.</summary>
    StereoPair = 1,

    /// <summary>Take one channel and duplicate it to left and right.</summary>
    Mono = 2,

    /// <summary>Fold a surround layout to stereo using the layout's speaker roles.</summary>
    SurroundDownmix = 3,
}

/// <summary>
/// Describes the speaker layout of an interleaved stream. WAVEFORMATEXTENSIBLE
/// channels are ordered by ascending channel-mask bit; streams without a mask
/// are either treated as discrete channels or mapped to a conventional layout.
/// </summary>
public sealed class AudioChannelLayout
{
    private static readonly AudioChannelRole[] KnownRoles =
    {
        AudioChannelRole.FrontLeft,
        AudioChannelRole.FrontRight,
        AudioChannelRole.FrontCenter,
        AudioChannelRole.LowFrequency,
        AudioChannelRole.BackLeft,
        AudioChannelRole.BackRight,
        AudioChannelRole.FrontLeftOfCenter,
        AudioChannelRole.FrontRightOfCenter,
        AudioChannelRole.BackCenter,
        AudioChannelRole.SideLeft,
        AudioChannelRole.SideRight,
        AudioChannelRole.TopCenter,
        AudioChannelRole.TopFrontLeft,
        AudioChannelRole.TopFrontCenter,
        AudioChannelRole.TopFrontRight,
        AudioChannelRole.TopBackLeft,
        AudioChannelRole.TopBackCenter,
        AudioChannelRole.TopBackRight,
    };

    public static AudioChannelLayout Mono { get; } =
        Resolve(1, (uint)AudioChannelRole.FrontCenter, preferDiscrete: false);

    public static AudioChannelLayout Stereo { get; } =
        Resolve(2, (uint)(AudioChannelRole.FrontLeft | AudioChannelRole.FrontRight),
            preferDiscrete: false);

    private AudioChannelLayout(
        int channels,
        uint mask,
        AudioChannelRole[] roles,
        bool hasSpeakerMask,
        bool isDiscrete,
        string name)
    {
        Channels = channels;
        Mask = mask;
        Roles = roles;
        HasSpeakerMask = hasSpeakerMask;
        IsDiscrete = isDiscrete;
        Name = name;
        HasSurroundRoles = roles.Any(IsSurroundRole);
        HasHeightRoles = roles.Any(IsHeightRole);
        HasLfe = roles.Contains(AudioChannelRole.LowFrequency);
        uint speakerMask = 0;
        foreach (var role in roles)
        {
            speakerMask |= (uint)role;
        }

        SpeakerMask = speakerMask;
    }

    public int Channels { get; }
    public uint Mask { get; }
    public uint SpeakerMask { get; }
    public IReadOnlyList<AudioChannelRole> Roles { get; }
    public bool HasSpeakerMask { get; }
    public bool IsDiscrete { get; }
    public string Name { get; }
    public bool HasSurroundRoles { get; }
    public bool HasHeightRoles { get; }
    public bool HasLfe { get; }

    public int IndexOf(AudioChannelRole role)
    {
        for (int i = 0; i < Roles.Count; i++)
        {
            if (Roles[i] == role)
            {
                return i;
            }
        }

        return -1;
    }

    public static uint ChannelMaskOf(WaveFormat? format) =>
        format is WaveFormatExtensible extensible ? unchecked((uint)extensible.ChannelMask) : 0;

    public static AudioChannelLayout Resolve(
        int channels,
        uint channelMask = 0,
        bool preferDiscrete = false)
    {
        channels = Math.Clamp(channels, 1, 64);
        if (channelMask != 0)
        {
            var roles = new AudioChannelRole[channels];
            int index = 0;
            foreach (var role in KnownRoles)
            {
                if ((channelMask & (uint)role) != 0 && index < channels)
                {
                    roles[index++] = role;
                }
            }

            while (index < channels)
            {
                roles[index++] = AudioChannelRole.None;
            }

            return new AudioChannelLayout(
                channels,
                channelMask,
                roles,
                hasSpeakerMask: true,
                isDiscrete: false,
                NameForMask(channelMask, channels));
        }

        if (preferDiscrete && channels > 2)
        {
            var roles = new AudioChannelRole[channels];
            return new AudioChannelLayout(
                channels,
                0,
                roles,
                hasSpeakerMask: false,
                isDiscrete: true,
                name: $"{channels} discrete");
        }

        var assumed = AssumeRoles(channels);
        return new AudioChannelLayout(
            channels,
            0,
            assumed,
            hasSpeakerMask: false,
            isDiscrete: false,
            NameForAssumed(channels));
    }

    private static AudioChannelRole[] AssumeRoles(int channels)
    {
        var roles = new AudioChannelRole[channels];
        AudioChannelRole[] prefix = channels switch
        {
            1 => new[] { AudioChannelRole.FrontCenter },
            2 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
            },
            3 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
            },
            4 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
            },
            5 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
            },
            6 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.LowFrequency,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
            },
            7 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.LowFrequency,
                AudioChannelRole.BackCenter,
                AudioChannelRole.SideLeft,
                AudioChannelRole.SideRight,
            },
            8 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.LowFrequency,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
                AudioChannelRole.SideLeft,
                AudioChannelRole.SideRight,
            },
            10 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.LowFrequency,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
                AudioChannelRole.TopFrontLeft,
                AudioChannelRole.TopFrontRight,
                AudioChannelRole.TopBackLeft,
                AudioChannelRole.TopBackRight,
            },
            12 => new[]
            {
                AudioChannelRole.FrontLeft,
                AudioChannelRole.FrontRight,
                AudioChannelRole.FrontCenter,
                AudioChannelRole.LowFrequency,
                AudioChannelRole.BackLeft,
                AudioChannelRole.BackRight,
                AudioChannelRole.SideLeft,
                AudioChannelRole.SideRight,
                AudioChannelRole.TopFrontLeft,
                AudioChannelRole.TopFrontRight,
                AudioChannelRole.TopBackLeft,
                AudioChannelRole.TopBackRight,
            },
            _ => Array.Empty<AudioChannelRole>(),
        };

        for (int i = 0; i < channels; i++)
        {
            roles[i] = i < prefix.Length ? prefix[i] : AudioChannelRole.None;
        }

        return roles;
    }

    private static string NameForMask(uint mask, int channels)
    {
        if (BitOperations.PopCount(mask) != channels)
        {
            return channels switch
            {
                1 => "Mono",
                2 => "Stereo",
                _ => $"{channels} ch",
            };
        }

        return mask switch
        {
            0x3 => "Stereo",
            0x4 => "Mono",
            0x33 => "Quad",
            0x3F => "5.1",
            0x60F => "5.1 side",
            0x63F => "7.1",
            0x13F => "6.1",
            0x637 => "7.0",
            0x503F => "5.1.2",
            0x563F => "7.1.2",
            0x2D03F => "5.1.4",
            0x2D63F => "7.1.4",
            _ => $"{channels} ch",
        };
    }

    private static string NameForAssumed(int channels) => channels switch
    {
        1 => "Mono",
        2 => "Stereo",
        3 => "3.0 (assumed)",
        4 => "Quad (assumed)",
        5 => "5.0 (assumed)",
        6 => "5.1 (assumed)",
        7 => "6.1 (assumed)",
        8 => "7.1 (assumed)",
        10 => "5.1.4 (assumed)",
        12 => "7.1.4 (assumed)",
        _ => $"{channels} ch",
    };

    private static bool IsSurroundRole(AudioChannelRole role) => role is
        AudioChannelRole.BackLeft or
        AudioChannelRole.BackRight or
        AudioChannelRole.BackCenter or
        AudioChannelRole.SideLeft or
        AudioChannelRole.SideRight;

    private static bool IsHeightRole(AudioChannelRole role) => role is
        AudioChannelRole.TopCenter or
        AudioChannelRole.TopFrontLeft or
        AudioChannelRole.TopFrontCenter or
        AudioChannelRole.TopFrontRight or
        AudioChannelRole.TopBackLeft or
        AudioChannelRole.TopBackCenter or
        AudioChannelRole.TopBackRight;
}
