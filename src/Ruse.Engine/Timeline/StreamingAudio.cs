using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NAudio.Wave;

namespace Ruse.App.Audio;

/// <summary>Identifies the PCM cache for one long source file.</summary>
public sealed record StreamedClipInfo(string CachePath, int FrameCount);

/// <summary>
/// Builds and reuses a 48 kHz stereo float PCM cache for long source files.
/// Short files still decode into memory; long files stay on disk and are read
/// through <see cref="StreamingAudioStore"/>.
/// </summary>
internal static class StreamingAudioCache
{
    public const int BlockFrames = 4096;
    public const int HeaderBytes = 8 + 4 + 4 + 4 + (512 * 4);
    public const int Peaks = 512;

    /// <summary>Clips longer than this are cached on disk instead of held in RAM.</summary>
    public static int StreamingThresholdFrames { get; set; } = 48_000 * 30;

    /// <summary>Best-effort cap for the shared PCM cache.</summary>
    public static long MaxCacheBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("RUSEPCM1");
    private const int Version = 1;

    public static string Root => Path.Combine(Path.GetTempPath(), "Ruse", "audio-cache");

    public static bool TryPrepare(
        string path, out float[]? audio, out StreamedClipInfo? streamed,
        out float[] peaks, out string error, long maxDecodedBytes = long.MaxValue)
    {
        audio = null;
        streamed = null;
        peaks = Array.Empty<float>();
        error = "";

        if (!TrustedPath.IsLocalFile(path) || !File.Exists(path))
        {
            error = "The clip path must be a local file.";
            return false;
        }

        try
        {
            long estimatedFrames;
            using (var probe = new AudioFileReader(path))
            {
                estimatedFrames = (long)Math.Round(
                    probe.TotalTime.TotalSeconds * AudioEngineConfig.SampleRate);
            }

            if (estimatedFrames <= StreamingThresholdFrames)
            {
                if (estimatedFrames * 2 * sizeof(float) > maxDecodedBytes)
                {
                    error = "The clip would exceed the safe memory budget for decoded audio.";
                    return false;
                }

                audio = TimelineService.LoadClip(path);
                peaks = TimelineService.ComputePeaks(audio);
                return true;
            }

            if (estimatedFrames > TimelineService.MaxClipSamples)
            {
                error = "The clip is longer than the 10 minute MVP limit.";
                return false;
            }

            string cachePath = CachePathFor(path);
            if (TryReadHeader(cachePath, out int cachedFrames, out peaks))
            {
                streamed = new StreamedClipInfo(cachePath, cachedFrames);
                return true;
            }

            if (Build(path, cachePath, out streamed, out peaks, out error))
            {
                return true;
            }

            // A cache write can fail on a full or read-only temp drive. Keep
            // the audio usable by falling back to the in-memory path, but only
            // when the decoded clip still fits the remaining budget.
            if (estimatedFrames * 2 * sizeof(float) > maxDecodedBytes)
            {
                error = "The clip would exceed the safe memory budget for decoded audio.";
                return false;
            }

            audio = TimelineService.LoadClip(path);
            peaks = TimelineService.ComputePeaks(audio);
            streamed = null;
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool Build(
        string sourcePath, string cachePath, out StreamedClipInfo? streamed,
        out float[] peaks, out string error)
    {
        streamed = null;
        peaks = new float[Peaks];
        error = "";
        string tempPath = cachePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Root);
            using var reader = new AudioFileReader(sourcePath);
            var converter = new FormatConverter(
                reader.WaveFormat.Channels, reader.WaveFormat.SampleRate);
            var source = new float[8192 * Math.Max(1, reader.WaveFormat.Channels)];
            var converted = new List<float>(16384);
            long expectedFrames = Math.Max(1, (long)Math.Round(
                reader.TotalTime.TotalSeconds * AudioEngineConfig.SampleRate));
            long expectedBytes = HeaderBytes + expectedFrames * 2 * sizeof(float);
            try
            {
                string root = Path.GetPathRoot(Root) ?? Root;
                var drive = new DriveInfo(root);
                if (drive.AvailableFreeSpace > 0 &&
                    drive.AvailableFreeSpace < expectedBytes + 512L * 1024 * 1024)
                {
                    throw new InvalidOperationException(
                        "Not enough free disk space for the streamed audio cache.");
                }
            }
            catch (InvalidOperationException)
            {
                throw;
            }
            catch
            {
                // Free-space probing is best effort.
            }

            int framesWritten = 0;

            using (var stream = new FileStream(
                tempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                1 << 16, FileOptions.SequentialScan))
            {
                stream.Position = HeaderBytes;
                int read;
                while ((read = reader.Read(source.AsSpan())) > 0)
                {
                    converter.Convert(source.AsSpan(0, read), converted);
                    int frames = converted.Count / 2;
                    if (frames <= 0)
                    {
                        converted.Clear();
                        continue;
                    }

                    if ((long)framesWritten + frames > TimelineService.MaxClipSamples)
                    {
                        throw new InvalidOperationException(
                            "The clip is longer than the 10 minute MVP limit.");
                    }

                    for (int frame = 0; frame < frames; frame++)
                    {
                        int bucket = (int)Math.Clamp(
                            (long)(framesWritten + frame) * Peaks / expectedFrames,
                            0, Peaks - 1);
                        int index = frame * 2;
                        float peak = Math.Max(
                            Math.Abs(converted[index]), Math.Abs(converted[index + 1]));
                        if (peak > peaks[bucket])
                        {
                            peaks[bucket] = peak;
                        }
                    }

                    stream.Write(MemoryMarshal.AsBytes(
                        CollectionsMarshal.AsSpan(converted)));
                    framesWritten += frames;
                    converted.Clear();
                }

                stream.SetLength(HeaderBytes + (long)framesWritten * 2 * sizeof(float));
                stream.Position = 0;
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(framesWritten);
                writer.Write(Peaks);
                for (int i = 0; i < Peaks; i++)
                {
                    writer.Write(peaks[i]);
                }
            }

            if (framesWritten <= 0)
            {
                throw new InvalidOperationException("The clip contains no audio.");
            }

            File.Move(tempPath, cachePath, overwrite: true);
            streamed = new StreamedClipInfo(cachePath, framesWritten);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDelete(tempPath);
            return false;
        }
    }

    private static bool TryReadHeader(string cachePath, out int frames, out float[] peaks)
    {
        frames = 0;
        peaks = Array.Empty<float>();
        try
        {
            if (!File.Exists(cachePath))
            {
                return false;
            }

            using var stream = new FileStream(
                cachePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length < HeaderBytes)
            {
                return false;
            }

            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            byte[] magic = reader.ReadBytes(Magic.Length);
            if (!magic.AsSpan().SequenceEqual(Magic) || reader.ReadInt32() != Version)
            {
                return false;
            }

            frames = reader.ReadInt32();
            int peakCount = reader.ReadInt32();
            if (frames <= 0 || frames > TimelineService.MaxClipSamples ||
                peakCount != Peaks ||
                stream.Length != HeaderBytes + (long)frames * 2 * sizeof(float))
            {
                return false;
            }

            peaks = new float[Peaks];
            for (int i = 0; i < Peaks; i++)
            {
                peaks[i] = reader.ReadSingle();
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string CachePathFor(string path)
    {
        var info = new FileInfo(path);
        string key = $"{Path.GetFullPath(path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Root, Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant() + ".pcm");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    /// <summary>Deletes the oldest unreferenced cache files over the cap.</summary>
    public static void TrimToLimit(IReadOnlyCollection<string> keepPaths)
    {
        try
        {
            string root = Root;
            if (!Directory.Exists(root))
            {
                return;
            }

            var keep = new HashSet<string>(keepPaths, StringComparer.OrdinalIgnoreCase);
            var files = new DirectoryInfo(root).GetFiles("*.pcm")
                .OrderBy(file => file.LastWriteTimeUtc)
                .ToArray();
            long total = 0;
            for (int i = 0; i < files.Length; i++) total += files[i].Length;
            if (total <= MaxCacheBytes)
            {
                return;
            }

            for (int i = 0; i < files.Length && total > MaxCacheBytes; i++)
            {
                var file = files[i];
                if (keep.Contains(file.FullName))
                {
                    continue;
                }

                try
                {
                    file.Delete();
                    total -= file.Length;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }
}

/// <summary>
/// Prefetches PCM cache blocks on a background thread. The audio callback only
/// reads immutable blocks from an in-memory LRU cache and never touches disk.
/// </summary>
internal sealed class StreamingAudioStore : IDisposable
{
    private const int PrefetchBlocks = 24;
    private const int MaxCachedBlocks = 1024;

    private readonly object _gate = new();
    private readonly object _fileGate = new();
    private readonly Dictionary<(string Path, int Block), float[]> _blocks = new();
    private readonly Queue<(string Path, int Block)> _blockOrder = new();
    private readonly Dictionary<string, int> _frames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _refCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileStream> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Path, int Block)> _queue = new();
    private readonly HashSet<(string Path, int Block)> _pending = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _worker;
    private volatile bool _stop;
    private int _disposeRequested;

    public StreamingAudioStore()
    {
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "Timeline audio prefetch",
        };
        _worker.Start();
    }

    public void Register(string cachePath, int frameCount)
    {
        lock (_gate)
        {
            _refCounts[cachePath] = _refCounts.TryGetValue(cachePath, out int count)
                ? count + 1
                : 1;
            _frames[cachePath] = frameCount;
        }
    }

    /// <summary>
    /// Drops state for cache files no longer referenced by the live project or
    /// its undo/redo history. Reconciles refcounts because split/duplicate
    /// clones share a StreamedClipInfo without going through Register.
    /// </summary>
    public void RetainOnly(IReadOnlyCollection<string> cachePaths)
    {
        var keep = new HashSet<string>(cachePaths, StringComparer.OrdinalIgnoreCase);
        var released = new List<string>();
        lock (_gate)
        {
            foreach (string path in _refCounts.Keys.ToArray())
            {
                if (keep.Contains(path))
                {
                    _refCounts[path] = 1;
                    continue;
                }

                _refCounts.Remove(path);
                _frames.Remove(path);
                released.Add(path);
                RemovePathStateLocked(path);
            }
        }

        for (int i = 0; i < released.Count; i++)
        {
            CloseFile(released[i]);
        }
    }

    private void RemovePathStateLocked(string cachePath)
    {
        foreach (var key in _blocks.Keys.Where(key =>
            string.Equals(key.Path, cachePath, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _blocks.Remove(key);
        }

        if (_blockOrder.Count > 0)
        {
            var order = _blockOrder.Where(key =>
                !string.Equals(key.Path, cachePath, StringComparison.OrdinalIgnoreCase)).ToArray();
            _blockOrder.Clear();
            for (int i = 0; i < order.Length; i++) _blockOrder.Enqueue(order[i]);
        }

        if (_queue.Count > 0)
        {
            var queued = _queue.Where(key =>
                !string.Equals(key.Path, cachePath, StringComparison.OrdinalIgnoreCase)).ToArray();
            _queue.Clear();
            for (int i = 0; i < queued.Length; i++) _queue.Enqueue(queued[i]);
        }

        _pending.RemoveWhere(key =>
            string.Equals(key.Path, cachePath, StringComparison.OrdinalIgnoreCase));
    }

    private void CloseFile(string cachePath)
    {
        FileStream? stream = null;
        lock (_fileGate)
        {
            if (_files.Remove(cachePath, out var existing))
            {
                stream = existing;
            }
        }

        try
        {
            stream?.Dispose();
        }
        catch
        {
        }
    }

    public void Prefetch(string cachePath, int block, int count = PrefetchBlocks)
    {
        if (_stop)
        {
            return;
        }

        lock (_gate)
        {
            int frames = _frames.TryGetValue(cachePath, out var known) ? known : 0;
            for (int i = 0; i < count; i++)
            {
                if (block + i >= 0 && (long)(block + i) * StreamingAudioCache.BlockFrames < frames)
                {
                    RequestLocked(cachePath, block + i);
                }
            }
        }

        Signal();
    }

    public bool TryGetBlock(string cachePath, int block, out float[]? data)
    {
        if (_stop)
        {
            data = null;
            return false;
        }

        var key = (cachePath, block);
        lock (_gate)
        {
            if (_blocks.TryGetValue(key, out data))
            {
                return true;
            }

            RequestLocked(cachePath, block);
            int frames = _frames.TryGetValue(cachePath, out var known) ? known : 0;
            for (int i = 1; i < PrefetchBlocks; i++)
            {
                if ((long)(block + i) * StreamingAudioCache.BlockFrames < frames)
                {
                    RequestLocked(cachePath, block + i);
                }
            }
        }

        Signal();
        data = null;
        return false;
    }

    public bool WaitForBlock(string cachePath, int block, int timeoutMs)
    {
        var started = Environment.TickCount64;
        while (!_stop && Environment.TickCount64 - started < timeoutMs)
        {
            if (TryGetBlock(cachePath, block, out _))
            {
                return true;
            }

            Thread.Sleep(2);
        }

        return !_stop && TryGetBlock(cachePath, block, out _);
    }

    private void Signal()
    {
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void RequestLocked(string cachePath, int block)
    {
        var key = (cachePath, block);
        if (_blocks.ContainsKey(key) || !_pending.Add(key))
        {
            return;
        }

        _queue.Enqueue(key);
    }

    public void Reset()
    {
        if (_stop) return;

        lock (_gate)
        {
            _blocks.Clear();
            _blockOrder.Clear();
            _queue.Clear();
            _pending.Clear();
            _frames.Clear();
            _refCounts.Clear();
        }

        FileStream[] files;
        lock (_fileGate)
        {
            files = _files.Values.ToArray();
            _files.Clear();
        }

        for (int i = 0; i < files.Length; i++)
        {
            try
            {
                files[i].Dispose();
            }
            catch
            {
            }
        }
    }

    private void WorkerLoop()
    {
        while (!_stop)
        {
            (string Path, int Block) key = default;
            bool hasWork = false;
            lock (_gate)
            {
                if (_queue.Count > 0)
                {
                    key = _queue.Dequeue();
                    hasWork = true;
                }
            }

            if (!hasWork)
            {
                try
                {
                    _wake.WaitOne(100);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(key.Path))
            {
                continue;
            }

            float[]? data = null;
            try
            {
                data = ReadBlock(key.Path, key.Block);
            }
            catch
            {
            }

            lock (_gate)
            {
                _pending.Remove(key);
                if (data != null)
                {
                    _blocks[key] = data;
                    _blockOrder.Enqueue(key);
                    while (_blocks.Count > MaxCachedBlocks && _blockOrder.Count > 0)
                    {
                        _blocks.Remove(_blockOrder.Dequeue());
                    }
                }
            }
        }
    }

    private float[]? ReadBlock(string cachePath, int block)
    {
        int frames;
        lock (_gate)
        {
            if (!_frames.TryGetValue(cachePath, out frames))
            {
                return null;
            }
        }

        long startFrame = (long)block * StreamingAudioCache.BlockFrames;
        if (startFrame < 0 || startFrame >= frames)
        {
            return null;
        }

        int count = (int)Math.Min(StreamingAudioCache.BlockFrames, frames - startFrame);
        int byteCount = count * 2 * sizeof(float);
        long offset = StreamingAudioCache.HeaderBytes + startFrame * 2 * sizeof(float);
        FileStream stream;
        lock (_fileGate)
        {
            if (!_files.TryGetValue(cachePath, out var existing))
            {
                existing = new FileStream(
                    cachePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 16, FileOptions.RandomAccess);
                _files[cachePath] = existing;
            }

            stream = existing;
        }

        var bytes = new byte[byteCount];
        stream.Position = offset;
        int total = 0;
        while (total < byteCount)
        {
            int read = stream.Read(bytes, total, byteCount - total);
            if (read <= 0)
            {
                return null;
            }

            total += read;
        }

        var data = new float[count * 2];
        Buffer.BlockCopy(bytes, 0, data, 0, byteCount);
        return data;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeRequested, 1) != 0)
        {
            return;
        }

        _stop = true;
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        bool joined;
        try
        {
            joined = _worker.Join(4000);
        }
        catch
        {
            joined = false;
        }

        // A stalled disk can outlive the join timeout. Leave the worker's
        // handles and wake event alone in that case; disposing them from this
        // thread would race the worker and can abort the process on exit.
        if (!joined)
        {
            return;
        }

        lock (_fileGate)
        {
            foreach (var stream in _files.Values)
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }

            _files.Clear();
        }

        lock (_gate)
        {
            _blocks.Clear();
            _blockOrder.Clear();
            _queue.Clear();
            _pending.Clear();
            _frames.Clear();
            _refCounts.Clear();
        }

        _wake.Dispose();
    }
}
