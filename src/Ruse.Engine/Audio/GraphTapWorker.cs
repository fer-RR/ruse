using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

internal sealed class GraphTapWorker : IDisposable
{
    private static int SampleRate => AudioEngineConfig.SampleRate;
    private const int Channels = 2;
    private const int BlockFrames = 240;
    private const int BlockFloats = BlockFrames * Channels;

    private readonly ModifierNode _modifier;
    private readonly int[] _speechTaps;
    private readonly SpectrumProcessor[] _spectra;
    private readonly SpectrogramProcessor[] _spectrograms;
    private readonly WaveformProcessor[] _waveforms;
    private readonly int[] _dbTaps;
    private readonly int[] _loudnessTaps;
    private readonly int[] _noteTaps;
    private readonly FloatRingBuffer _ring = new(SampleRate * Channels * 2, Channels);
    private long _droppedFrames;
    private int _trimRequested;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private readonly AudioWatchdogToken _watchdog;

    public GraphTapWorker(ModifierNode modifier)
    {
        _modifier = modifier;
        _speechTaps = modifier.Processors
            .OfType<TranscriptionProcessor>()
            .Select(processor => processor.TapId)
            .Concat(modifier.Processors
                .OfType<TranslatorProcessor>()
                .Select(processor => processor.TapId))
            .Where(id => id > 0)
            .ToArray();
        _spectra = modifier.Processors
            .OfType<SpectrumProcessor>()
            .Where(processor => processor.TapId > 0)
            .ToArray();
        _spectrograms = modifier.Processors
            .OfType<SpectrogramProcessor>()
            .Where(processor => processor.TapId > 0)
            .ToArray();
        _waveforms = modifier.Processors
            .OfType<WaveformProcessor>()
            .Where(processor => processor.TapId > 0)
            .ToArray();
        _dbTaps = modifier.Processors
            .OfType<DbMeterProcessor>()
            .Select(processor => processor.TapId)
            .Where(id => id > 0)
            .ToArray();
        _loudnessTaps = modifier.Processors
            .OfType<LoudnessProcessor>()
            .Select(processor => processor.TapId)
            .Where(id => id > 0)
            .ToArray();
        _noteTaps = modifier.Processors
            .OfType<NoteDetectorProcessor>()
            .Select(processor => processor.TapId)
            .Where(id => id > 0)
            .ToArray();

        _watchdog = AudioThreadWatchdog.Register($"TapWorker-{modifier.Title}", TimeSpan.FromSeconds(5),
            () => AppLog.Error($"Tap worker for '{modifier.Title}' stopped making progress."));
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = $"TapWorker-{modifier.Title}",
        };
        _thread.Start();
    }

    public long DroppedFrames => Interlocked.Read(ref _droppedFrames);

    public void Feed(ReadOnlySpan<float> block)
    {
        int written = _ring.Write(block);
        if (written >= block.Length)
        {
            return;
        }

        int dropped = (block.Length - written) / Channels;
        if (dropped > 0)
        {
            Interlocked.Add(ref _droppedFrames, dropped);
            Interlocked.Exchange(ref _trimRequested, 1);
        }
    }

    private void Loop()
    {
        var block = new float[BlockFloats];
        bool faulted = false;
        while (_running)
        {
            _watchdog.Beat();
            if (Interlocked.Exchange(ref _trimRequested, 0) != 0)
            {
                int available = _ring.AvailableToRead;
                int keep = Math.Min(available, BlockFloats * 2);
                if (available > keep)
                {
                    _ring.Skip(available - keep);
                }
            }

            int read = _ring.Read(block);
            if (read <= 0)
            {
                Thread.Sleep(2);
                continue;
            }

            try
            {
                int frames = read / Channels;
                var samples = block.AsSpan(0, frames * Channels);
                for (int i = 0; i < _speechTaps.Length; i++)
                {
                    TranscriptionProcessor.WriteTap(_speechTaps[i], samples, frames);
                }

                for (int i = 0; i < _spectra.Length; i++)
                {
                    var spectrum = _spectra[i];
                    SpectrumProcessor.WriteTap(spectrum.TapId, samples, frames,
                        spectrum.Smoothing, spectrum.Floor, spectrum.Ceiling);
                }

                for (int i = 0; i < _spectrograms.Length; i++)
                {
                    var spectrogram = _spectrograms[i];
                    SpectrogramProcessor.WriteTap(spectrogram.TapId, samples, frames,
                        spectrogram.Contrast, spectrogram.Floor, spectrogram.Ceiling,
                        spectrogram.Quality, spectrogram.HistoryColumns);
                }

                for (int i = 0; i < _waveforms.Length; i++)
                {
                    WaveformProcessor.WriteTap(_waveforms[i].TapId, samples, frames);
                }

                for (int i = 0; i < _dbTaps.Length; i++)
                {
                    DbMeterProcessor.WriteTap(_dbTaps[i], samples, frames);
                }

                for (int i = 0; i < _loudnessTaps.Length; i++)
                {
                    LoudnessProcessor.WriteTap(_loudnessTaps[i], samples, frames);
                }
                for (int i = 0; i < _noteTaps.Length; i++)
                {
                    NoteDetectorProcessor.WriteTap(_noteTaps[i], samples, frames);
                }
            }
            catch (Exception ex)
            {
                if (!faulted)
                {
                    faulted = true;
                    AppLog.Error($"Tap worker for '{_modifier.Title}' failed.", ex);
                }
            }
        }
    }

    public void Dispose()
    {
        _running = false;
        _watchdog.Dispose();
        if (!_thread.Join(2000))
        {
            AppLog.Warning($"Tap worker for '{_modifier.Title}' did not stop in time.");
        }
    }
}
