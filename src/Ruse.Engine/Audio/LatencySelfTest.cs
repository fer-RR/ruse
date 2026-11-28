using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>
/// Measures the software latency the routing graph adds between a source and an
/// output. It bypasses physical hardware by using an in-memory sink, so the
/// result reflects only what Ruse itself contributes (ring buffer + pump).
/// </summary>
public static partial class LatencySelfTest
{
    public sealed record Result(
        double SourceToSinkMs,
        double PumpChunkMs,
        int SamplesDelivered,
        string Summary);

    public static Result Run(int iterations = 200, int chunkFrames = 240)
    {
        const int sampleRate = 48000;
        const int channels = 2;

        var source = new SourceNode("selftest", SourceKind.Application);

        int framesReceived = 0;
        int signalFrame = -1;
        float signalValue = 0f;

        var output = OutputNode.CreateForTest((mix, length) =>
        {
            int frames = length / channels;
            for (int f = 0; f < frames; f++)
            {
                // Look for a non-zero frame (the impulse we injected).
                if (mix[f * channels] != 0f && signalFrame < 0)
                {
                    signalFrame = framesReceived + f;
                    signalValue = mix[f * channels];
                }
            }

            framesReceived += frames;
        });

        // Apply a modifier in the real render path: half gain. The impulse must
        // emerge at half amplitude, proving Route.Processors runs before mixing.
        var gain = new GainProcessor();
        gain.Gain = 0.5f;
        output.Inputs.Add(new OutputNode.Route
        {
            Source = source,
            Gain = 1f,
            Processors = new IAudioProcessor[] { gain },
        });
        output.RefreshRoutes();

        // Render synchronously (no pump thread) so the result is deterministic:
        // 5 chunks of leading silence put the impulse at a known frame index.
        int leadFrames = chunkFrames * 5;
        var mix = new float[chunkFrames * channels];
        var temp = new float[chunkFrames * channels];
        var byteBuffer = new byte[mix.Length * 4];

        source.WriteTestSamples(new float[leadFrames * channels]);

        var impulse = new float[chunkFrames * channels];
        impulse[0] = 1f;
        impulse[1] = 1f;
        source.WriteTestSamples(impulse);

        int guard = 0;
        while (signalFrame < 0 && guard < iterations)
        {
            output.RenderChunk(mix, temp, byteBuffer, channels);
            guard++;
        }

        output.Dispose();
        source.Dispose();

        double chunkMs = chunkFrames * 1000.0 / sampleRate;
        int addedFrames = signalFrame - leadFrames;
        double latencyMs = signalFrame < 0 ? -1 : addedFrames * 1000.0 / sampleRate;

        string summary;
        if (signalFrame < 0)
        {
            summary = $"FAILED: impulse never reached the sink (pump chunk {chunkMs:0.0} ms).";
        }
        else if (addedFrames != 0)
        {
            summary = $"FAILED: software path added {addedFrames} frames " +
                      $"(expected 0; impulse at {leadFrames} emerged at {signalFrame}).";
        }
        else if (Math.Abs(signalValue - 0.5f) > 1e-4)
        {
            summary = $"FAILED: modifier not applied (impulse amplitude {signalValue:0.###}, want 0.5).";
        }
        else
        {
            summary = $"Software path 0.0 ms added / sample-accurate " +
                      $"(impulse at frame {leadFrames} emerged at {signalFrame}, amplitude {signalValue:0.00}) " +
                      $"| pump chunk {chunkMs:0.0} ms.";
        }

        return new Result(latencyMs, chunkMs, framesReceived, summary);
    }

    public sealed record LowLatencyTestResult(bool Passed, string Summary);

}