using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Deferred logger for failures detected on the render thread. The renderer
/// only publishes a small preallocated entry; formatting and disk I/O happen on
/// a background thread.
/// </summary>
internal static class AudioFaultLog
{
    private const int Capacity = 32;

    private static readonly Entry[] Entries = new Entry[Capacity];
    private static readonly object Gate = new();
    private static int _write;
    private static int _read;
    private static int _started;

    private struct Entry
    {
        public string Title;
        public string? Message;
        public Exception? Exception;
        public bool Warning;
        public bool OutputPump;
        public bool Graph;
        public bool Underrun;
        public bool Engine;
        public int PenaltyMs;
        public int Step;
    }

    public static void ReportEffectFault(string title, Exception exception) =>
        Enqueue(new Entry { Title = title, Exception = exception });

    public static void ReportEffectWarning(string title) =>
        Enqueue(new Entry { Title = title, Warning = true });

    public static void ReportWarning(string message) =>
        Enqueue(new Entry { Message = message });

    public static void ReportOutputPumpFault(string title, Exception exception) =>
        Enqueue(new Entry { Title = title, Exception = exception, OutputPump = true });

    public static void ReportUnderrun(string title, int penaltyMs, int step) =>
        Enqueue(new Entry
        {
            Title = title,
            Underrun = true,
            PenaltyMs = penaltyMs,
            Step = step,
        });

    public static void ReportEngineUnderrun(string title) =>
        Enqueue(new Entry { Title = title, Underrun = true, Engine = true });

    public static void ReportGraphFault(Exception exception) =>
        Enqueue(new Entry { Title = "Audio graph", Exception = exception, Graph = true });

    /// <summary>
    /// Starts the drainer off the audio thread so the first fault never creates
    /// a thread from a render callback.
    /// </summary>
    public static void WarmUp() => EnsureThread();

    private static void Enqueue(Entry entry)
    {
        EnsureThread();

        // Producers can run on several audio threads. Never block them: if the
        // drainer is copying the queue, drop this rare diagnostic instead.
        if (!Monitor.TryEnter(Gate))
        {
            return;
        }

        try
        {
            int write = _write;
            int next = (write + 1) % Capacity;
            if (next == _read)
            {
                return;
            }

            Entries[write] = entry;
            Volatile.Write(ref _write, next);
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    private static void EnsureThread()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "AudioFaultLog",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    private static void Loop()
    {
        var batch = new Entry[Capacity];
        while (true)
        {
            Thread.Sleep(200);
            int count = 0;
            lock (Gate)
            {
                int read = _read;
                int write = Volatile.Read(ref _write);
                while (read != write && count < batch.Length)
                {
                    batch[count++] = Entries[read];
                    read = (read + 1) % Capacity;
                }

                Volatile.Write(ref _read, read);
            }

            for (int i = 0; i < count; i++)
            {
                Entry entry = batch[i];
                batch[i] = default;
                if (entry.Message != null)
                {
                    AppLog.Warning(entry.Message);
                }
                else if (entry.Warning)
                {
                    AppLog.Warning($"Effect chain '{entry.Title}' produced non-finite samples; state was reset.");
                }
                else if (entry.Graph)
                {
                    AppLog.Error(
                        "Audio graph render failed; the block was silenced.",
                        entry.Exception);
                }
                else if (entry.OutputPump)
                {
                    AppLog.Error(
                        $"Output '{entry.Title}' pump failed; the block was silenced.",
                        entry.Exception);
                }
                else if (entry.Underrun)
                {
                    AppLog.Warning(entry.Engine
                        ? $"Output '{entry.Title}' starved; check the capture buffer and render queue settings."
                        : $"Output '{entry.Title}' is underrunning; adding 4 ms of latency cushion " +
                          $"(total +{entry.PenaltyMs} ms, step {entry.Step}/3).");
                }
                else
                {
                    AppLog.Error(
                        $"Effect chain '{entry.Title}' failed; passing its input through.",
                        entry.Exception);
                }
            }
        }
    }
}
