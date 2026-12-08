using System.Collections.Concurrent;
using NAudio.Midi;

namespace Ruse.App.Audio;

public readonly record struct MidiOutputDeviceInfo(int Index, string Name);

/// <summary>
/// Owns an optional Windows MIDI output and serializes short feedback
/// messages onto a background writer so a slow driver cannot block the UI.
/// </summary>
public sealed class MidiOutputManager : IDisposable
{
    private readonly BlockingCollection<MidiOutputMessage> _normal = new(
        new ConcurrentQueue<MidiOutputMessage>(), 512);
    private readonly BlockingCollection<MidiOutputMessage> _urgent = new(
        new ConcurrentQueue<MidiOutputMessage>(), 1024);
    private readonly BlockingCollection<MidiOutputMessage>[] _queues;
    private readonly Thread _writer;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MidiOut? _output;
    private MidiOutputDeviceInfo[] _devices = Array.Empty<MidiOutputDeviceInfo>();
    private string? _error;
    private int _disposed;

    private readonly record struct MidiOutputMessage(int Channel, int Number, bool Note, bool On);

    public MidiOutputManager()
    {
        _queues = new[] { _urgent, _normal };
        _writer = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = "MIDI output",
        };
        _writer.Start();
    }

    public IReadOnlyList<MidiOutputDeviceInfo> Devices => Volatile.Read(ref _devices);
    public bool IsOpen
    {
        get
        {
            lock (_sync)
            {
                return _output != null;
            }
        }
    }

    public string? LastError => Volatile.Read(ref _error);

    public void RefreshDevices()
    {
        var devices = new List<MidiOutputDeviceInfo>();
        try
        {
            int count = MidiOut.NumberOfDevices;
            for (int index = 0; index < count; index++)
            {
                string name = MidiOut.DeviceInfo(index).ProductName;
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = $"MIDI Out {index + 1}";
                }

                devices.Add(new MidiOutputDeviceInfo(index, name));
            }

            Volatile.Write(ref _error, null);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _error, ex.Message);
        }

        Volatile.Write(ref _devices, devices.ToArray());
    }

    public Task OpenAsync(string deviceName) => Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            OpenCore(deviceName);
        }
        finally
        {
            _gate.Release();
        }
    });

    public Task CloseAsync() => Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseCore();
            Volatile.Write(ref _error, null);
        }
        finally
        {
            _gate.Release();
        }
    });

    public void SendNote(int channel, int note, bool on)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var message = new MidiOutputMessage(
            Math.Clamp(channel, 0, 15), Math.Clamp(note, 0, 127), Note: true, On: on);
        (on ? _normal : _urgent).TryAdd(message);
    }

    public void SendControlChange(int channel, int controller, bool on)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _normal.TryAdd(new MidiOutputMessage(
            Math.Clamp(channel, 0, 15), Math.Clamp(controller, 0, 127), Note: false, On: on));
    }

    private void OpenCore(string deviceName)
    {
        CloseCore();
        if (string.IsNullOrWhiteSpace(deviceName) || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (Devices.Count == 0)
            {
                RefreshDevices();
            }

            var device = Devices.FirstOrDefault(item =>
                string.Equals(item.Name, deviceName, StringComparison.OrdinalIgnoreCase));
            if (device.Name == null)
            {
                Volatile.Write(ref _error, $"MIDI output '{deviceName}' was not found.");
                return;
            }

            var output = new MidiOut(device.Index);
            lock (_sync)
            {
                _output = output;
            }

            Volatile.Write(ref _error, null);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _error, ex.Message);
            CloseCore();
        }
    }

    private void CloseCore()
    {
        MidiOut? output;
        lock (_sync)
        {
            output = _output;
            _output = null;
        }

        try
        {
            output?.Dispose();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _error, ex.Message);
        }
    }

    private void WriteLoop()
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            // Wait on both queues at once: note-offs stay responsive and a
            // normal note does not pay an extra polling delay.
            if (BlockingCollection<MidiOutputMessage>.TryTakeFromAny(
                    _queues, out MidiOutputMessage message, 20) < 0)
            {
                continue;
            }

            try
            {
                int status = message.Note
                    ? 0x90 | message.Channel
                    : 0xB0 | message.Channel;
                int value = message.On ? 127 : 0;
                MidiOut? output;
                lock (_sync)
                {
                    output = _output;
                }

                // Send outside the lock: a wedged driver must not block
                // Open/Close/Dispose on the UI thread.
                output?.Send(status | (message.Number << 8) | (value << 16));
                Volatile.Write(ref _error, null);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _error, ex.Message);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _gate.Wait();
        try
        {
            _normal.CompleteAdding();
            _urgent.CompleteAdding();
            try
            {
                if (_writer != Thread.CurrentThread)
                {
                    _writer.Join(TimeSpan.FromSeconds(2));
                }
            }
            catch
            {
            }

            CloseCore();
            _normal.Dispose();
            _urgent.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}
