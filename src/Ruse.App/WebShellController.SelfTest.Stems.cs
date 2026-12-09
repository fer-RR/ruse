using System.IO;
using NAudio.Wave;
using Ruse.App.Audio;
using TagLibSharp2.Core;
using TagLibSharp2.Riff;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private static void RunStemSelfTests(SelfTestContext run)
    {
        run.Check("stem workers by duration",
            StemSeparationService.WorkerCount(44100L * 2, 24) == 1 &&
            StemSeparationService.WorkerCount(44100L * 10, 24) == 3 &&
            StemSeparationService.WorkerCount(44100L * 600, 24) == 4 &&
            StemSeparationService.WorkerCount(44100L * 600, 2) == 1);
        run.Check("stem output names",
            StemSeparationService.OutputFileName("vocals") == "Vocals.wav" &&
            StemSeparationService.OutputFileName("drums") == "Drums.wav" &&
            StemSeparationService.OutputFileName("bass") == "Bass.wav" &&
            StemSeparationService.OutputFileName("other") == "Other.wav" &&
            StemSeparationService.OutputFileName("guitar") == "Guitar.wav" &&
            StemSeparationService.OutputFileName("piano") == "Piano.wav" &&
            StemSeparationService.OutputFileName("karaoke") == "Karaoke.wav" &&
            StemSeparationService.OutputFileName("vocals", StemOutputFormat.Flac) == "Vocals.flac");
        run.Check("stem models",
            StemSeparationService.Models.Count == 2 &&
            StemSeparationService.FindModel("htdemucs").StemKeys.Count == 4 &&
            StemSeparationService.FindModel("htdemucs_6s").StemKeys.Count == 6 &&
            StemSeparationService.NormalizeSampleRate(44100) == 44100 &&
            StemSeparationService.NormalizeSampleRate(12345) == 48000 &&
            StemSeparationService.ParseFormat("flac") == StemOutputFormat.Flac &&
            StemSeparationService.ParseFormat("wav") == StemOutputFormat.WavFloat);
        run.Check("stem safe folder name",
            StemSeparationService.SafeName("a/b:c*?") == "a_b_c__" &&
            StemSeparationService.SafeName("..") == "Stems" &&
            StemSeparationService.SafeName("   ") == "Stems" &&
            StemSeparationService.SafeName("CON") != "CON" &&
            StemSeparationService.SafeName("com1") != "com1");
        run.Check("stem karaoke is input minus vocals", TestKaraokeMix());
        run.Check("stem metadata tags", TestStemMetadataTags());
    }

    private static bool TestStemMetadataTags()
    {
        string root = Path.Combine(
            Path.GetTempPath(), "ruse-stem-meta-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "Vocals.wav");
            var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            using (var writer = new WaveFileWriter(path, format))
            {
                writer.WriteSamples(new float[4800 * 2], 0, 4800 * 2);
            }

            var metadata = new StemMetadata
            {
                Title = "Bohemian Rhapsody",
                Artist = "Queen",
                Album = "A Night at the Opera",
                Comment = "Original comment",
                ModelName = "HTDemucs 4-source",
            };
            StemSeparationService.ApplyStemTags(path, "Vocals", metadata);

            WavFileReadResult result = WavFile.ReadFromFile(path, DefaultFileSystem.Instance);
            if (!result.IsSuccess || result.File is not { } file)
            {
                return false;
            }

            RiffInfoTag? info = file.InfoTag;
            return info != null &&
                   info.Title == "Bohemian Rhapsody" &&
                   info.Artist == "Queen" &&
                   info.Album == "A Night at the Opera" &&
                   info.Comment != null &&
                   info.Comment.Contains("Ruse stem: Vocals", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static bool TestKaraokeMix()
    {
        string root = Path.Combine(
            Path.GetTempPath(), "ruse-karaoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const int rate = 44100;
            const int frames = rate;
            WriteKaraokeTone(Path.Combine(root, "input.wav"), rate, frames,
                (440.0, 0.5f), (2000.0, 0.4f));
            WriteKaraokeTone(Path.Combine(root, "target_3_vocals.wav"), rate, frames,
                (440.0, -0.5f));
            WriteKaraokeTone(Path.Combine(root, "target_0_drums.wav"), rate, frames,
                (2000.0, 0.4f));
            // A reversed non-vocal stem would cancel if the karaoke were a
            // naive sum; subtracting the vocal from the input must ignore it.
            WriteKaraokeTone(Path.Combine(root, "target_1_bass.wav"), rate, frames,
                (2000.0, -0.4f));

            string karaokePath = Path.Combine(root, "karaoke.wav");
            float peak = StemSeparationService.WriteKaraoke(
                root, StemSeparationService.FindModel("htdemucs_6s"),
                karaokePath, CancellationToken.None);
            var reader = new AudioFileReader(karaokePath);
            var samples = new float[frames * reader.WaveFormat.Channels];
            int read = ((ISampleProvider)reader).Read(samples);
            reader.Dispose();
            if (read < frames || peak > 0.4001f)
            {
                return false;
            }

            double sum = 0;
            for (int index = 0; index < frames; index++)
            {
                float value = samples[index * 2];
                sum += value * value;
            }

            double rms = Math.Sqrt(sum / frames);
            return Math.Abs(rms - (0.4 / Math.Sqrt(2.0))) < 0.01;
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void WriteKaraokeTone(
        string path,
        int rate,
        int frames,
        params (double Frequency, float Amplitude)[] tones)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        using var writer = new WaveFileWriter(path, format);
        var buffer = new float[frames * 2];
        for (int frame = 0; frame < frames; frame++)
        {
            float value = 0;
            foreach (var (frequency, amplitude) in tones)
            {
                value += amplitude * (float)Math.Sin(
                    2 * Math.PI * frequency * frame / rate);
            }

            buffer[frame * 2] = value;
            buffer[frame * 2 + 1] = value;
        }

        writer.WriteSamples(buffer, 0, buffer.Length);
    }

    private void RunStemGraphSelfTests(SelfTestContext run)
    {
        string root = Path.Combine(
            Path.GetTempPath(), "ruse-stem-graph-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        NodeEntry? origin = null;
        NodeEntry? mixer = null;
        bool oldAutoRun = _graph.AutoRun;
        bool oldFileAutoplay = _graph.FileAutoplay;
        try
        {
            // AddFilePlayer returns early while AutoRun is true, so this stays
            // headless. Autoplay is on: the old explicit start block would run
            // the stem players here, so the stopped assertion is meaningful.
            _graph.AutoRun = true;
            _graph.FileAutoplay = true;
            string originPath = Path.Combine(root, "origin.wav");
            WriteStemTestWav(originPath);
            var source = new SourceNode("Stem graph origin", SourceKind.File);
            source.SetFile(originPath, loop: false);
            var originEntry = RegisterSource(source, 80, 120);
            origin = originEntry;
            var mixerEntry = AddMixer(600, 120);
            mixer = mixerEntry;
            var originalLink = ConnectEntries(originEntry, mixerEntry);
            originalLink.Gain = 0.8f;
            originalLink.Pan = 0.35f;
            originalLink.DelayMs = 8f;
            originalLink.Solo = true;
            originalLink.BusB = true;
            originalLink.Inverted = true;
            SyncMixerInput(originalLink);

            var stems = new List<StemOutput>();
            foreach (string name in new[] { "Vocals", "Drums", "Bass", "Other" })
            {
                string path = Path.Combine(root, name + ".wav");
                WriteStemTestWav(path);
                stems.Add(new StemOutput(name, path));
            }

            AddStemPlayers(originEntry.Id, originEntry, new StemResult(root, stems));

            var stemEntries = _nodes.Values
                .Where(entry => entry.Title.StartsWith(
                    "Stem graph origin - ", StringComparison.Ordinal))
                .ToList();
            var stemIds = stemEntries
                .Select(entry => entry.Id)
                .ToHashSet(StringComparer.Ordinal);
            var stemLinks = _links
                .Where(link => stemIds.Contains(link.From) && link.To == mixerEntry.Id)
                .ToList();
            run.Check("stems stay stopped",
                stemEntries.All(entry => entry.Source is not { IsRunning: true }));

            _stemQueue.Enqueue(new StemJob(
                "queue-test-a", "htdemucs", new StemExportOptions(
                    48000, StemOutputFormat.WavFloat, false)));
            _stemQueue.Enqueue(new StemJob(
                "queue-test-b", "htdemucs", new StemExportOptions(
                    48000, StemOutputFormat.WavFloat, false)));
            bool queueDetected = HasStemJob("queue-test-a") && HasStemJob("queue-test-b");
            bool queueRemoved = RemoveQueuedStemJob("queue-test-a");
            run.Check("stem queue dedupe and cancel",
                queueDetected &&
                queueRemoved &&
                !HasStemJob("queue-test-a") &&
                HasStemJob("queue-test-b"));
            RemoveQueuedStemJob("queue-test-b");

            var queueOptions = new StemExportOptions(
                48000, StemOutputFormat.WavFloat, false);
            var removedQueueEntry = RegisterSource(
                new SourceNode("Queue delete", SourceKind.File), 0, 0);
            _stemQueue.Enqueue(new StemJob(
                removedQueueEntry.Id, "htdemucs", queueOptions));
            RemoveEntryInternal(removedQueueEntry.Id);
            run.Check("deleting a node drops its queued stem job",
                !HasStemJob(removedQueueEntry.Id));

            var activeQueueEntry = RegisterSource(
                new SourceNode("Active queue delete", SourceKind.File), 0, 0);
            using var activeCancel = new CancellationTokenSource();
            _stemNodeId = activeQueueEntry.Id;
            _stemCancel = activeCancel;
            RemoveEntryInternal(activeQueueEntry.Id);
            run.Check("deleting a node cancels its active stem job",
                activeCancel.IsCancellationRequested);
            _stemNodeId = null;
            _stemCancel = null;

            var frame = _frames.LastOrDefault(candidate =>
                candidate.Name == "Stems: Stem graph origin");
            bool frameFits = frame != null && stemEntries.All(entry =>
                entry.X >= frame.X &&
                entry.Y >= frame.Y &&
                entry.X + (entry.Width ?? 0) <= frame.X + frame.Width &&
                entry.Y + (entry.Height ?? 0) <= frame.Y + frame.Height);
            bool linksCopied = stemLinks.Count == 4 && stemLinks.All(link =>
                Math.Abs(link.Gain - 0.8f) < 1e-5f &&
                Math.Abs(link.Pan - 0.35f) < 1e-5f &&
                Math.Abs(link.DelayMs - 8f) < 1e-5f &&
                link.Solo && link.BusB && link.Inverted);
            var mixerModifier = mixerEntry.Modifier;
            bool mixerSettingsCopied = mixerModifier != null &&
                stemEntries.All(entry =>
                {
                    var stemSource = entry.Source;
                    return stemSource != null &&
                        mixerModifier!.MixerSourceInputs.TryGetValue(
                            stemSource, out var settings) &&
                        Math.Abs(settings.Gain - 0.8f) < 1e-5f &&
                        Math.Abs(settings.Pan - 0.35f) < 1e-5f &&
                        Math.Abs(settings.DelayMs - 8f) < 1e-5f &&
                        settings.Solo && settings.BusB && settings.Inverted;
                });
            run.Check("stem auto-connect copies route settings",
                originEntry.Source?.Muted == true &&
                linksCopied && mixerSettingsCopied && frameFits);

            Undo();
            bool undoOk = originEntry.Source?.Muted == false &&
                !_nodes.Values.Any(entry => stemIds.Contains(entry.Id)) &&
                !_frames.Any(candidate => candidate.Id == frame?.Id) &&
                !_links.Any(link => stemIds.Contains(link.From));
            Redo();
            bool redoOk = originEntry.Source?.Muted == true &&
                _nodes.Values.Count(entry => entry.Title.StartsWith(
                    "Stem graph origin - ", StringComparison.Ordinal)) == 4 &&
                _links.Count(link => stemIds.Contains(link.From) && link.To == mixerEntry.Id) == 4 &&
                _links.Where(link => stemIds.Contains(link.From))
                    .All(link => Math.Abs(link.DelayMs - 8f) < 1e-5f) &&
                _frames.Any(candidate => candidate.Id == frame?.Id);
            run.Check("stem graph undo/redo", undoOk && redoOk);
        }
        finally
        {
            foreach (var entry in _nodes.Values
                         .Where(entry => entry.Title.StartsWith(
                             "Stem graph origin - ", StringComparison.Ordinal))
                         .ToList())
            {
                RemoveEntryInternal(entry.Id);
            }

            _frames.RemoveAll(candidate => candidate.Name == "Stems: Stem graph origin");
            if (mixer != null && _nodes.ContainsKey(mixer.Id))
            {
                RemoveEntryInternal(mixer.Id);
            }

            if (origin != null && _nodes.ContainsKey(origin.Id))
            {
                RemoveEntryInternal(origin.Id);
            }

            ClearHistory();
            _graph.AutoRun = oldAutoRun;
            _graph.FileAutoplay = oldFileAutoplay;
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static void WriteStemTestWav(string path)
    {
        var format = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        using var writer = new WaveFileWriter(path, format);
        var buffer = new float[4800 * 2];
        for (int index = 0; index < buffer.Length; index += 2)
        {
            float value = (float)Math.Sin(
                2 * Math.PI * 440 * (index / 2) / format.SampleRate) * 0.1f;
            buffer[index] = value;
            buffer[index + 1] = value;
        }

        writer.WriteSamples(buffer, 0, buffer.Length);
    }
}
