using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Threading;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

internal sealed partial class WebShellController
{
    private sealed class MidiBindingEntry
    {
        public string NodeId { get; init; } = "";
        public string Target { get; init; } = "parameter";
        public int ProcessorIndex { get; init; }
        public int ParameterIndex { get; init; }
        public int Channel { get; init; }
        public MidiInputKind Kind { get; init; }
        public int Number { get; init; }
        public float Min { get; init; }
        public float Max { get; init; } = 1f;

        public string Label => MidiBindingText(Kind, Channel, Number);
    }

    private sealed record MidiLearnTarget(
        string NodeId,
        int ProcessorIndex,
        int ParameterIndex,
        string Target = "parameter",
        string? Action = null);

    private sealed record MidiActionMatch(
        string Action,
        int Channel,
        MidiInputKind Kind,
        int Number);

    private const int MidiClockWindow = 25;
    private const int NrpnTimeoutMs = 1000;

    private sealed record Vst3MidiTarget(
        IVst3Processor Processor,
        int Channel,
        bool TransportEnabled);

    private sealed record MidiBindingSnapshot(
        string Target,
        int ProcessorIndex,
        int ParameterIndex,
        int Channel,
        MidiInputKind Kind,
        int Number,
        float Min,
        float Max);

    private readonly MidiInputManager _midi = new();
    private readonly MidiInputManager _midiTransport = new();
    private readonly MidiOutputManager _midiOut = new();
    private readonly List<MidiBindingEntry> _midiBindings = new();
    private readonly ConcurrentQueue<MidiInputEvent> _midiUiQueue = new();
    private readonly ConcurrentQueue<MidiInputEvent> _midiTransportUiQueue = new();
    private int _midiUiScheduled;
    private int _midiTransportUiScheduled;
    private bool _midiDeviceWasAvailable = true;
    private bool _midiTransportDeviceWasAvailable = true;
    private string _midiDeviceSignature = "";
    private int _midiMonitorBusy;
    private int _midiTransportMonitorBusy;
    private int _midiOpenFailures;
    private int _midiTransportOpenFailures;
    private long _midiOpenRetryAtTicks;
    private long _midiTransportOpenRetryAtTicks;
    private readonly long[] _midiClockTicks = new long[MidiClockWindow];
    private Vst3MidiTarget[] _vst3MidiTargets = Array.Empty<Vst3MidiTarget>();
    private int _midiClockIndex;
    private int _nrpnAddress;
    private int _nrpnDataMsb;
    private int _nrpnDataLsb;
    private bool _nrpnActive;
    private int _nrpnChannel = -1;
    private long _nrpnLastTick;
    private int _midiClockCount;
    private long _midiLastClockTimestamp;
    private long _midiLastTempoTimestamp;
    private long _midiLastTimelinePublishTimestamp;
    private MidiLearnTarget? _midiLearnTarget;
    private MidiActionMatch[] _midiActionMatches = Array.Empty<MidiActionMatch>();
    private string? _midiTransportLearnAction;
    private readonly Dictionary<string, long> _midiActionTriggerAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _midiActionCcDown = new(StringComparer.Ordinal);
    private readonly object _midiActionLock = new();
    private bool _midiFeedbackInitialized;
    private bool _midiFeedbackPlaying;
    private bool _midiFeedbackRecording;
    private bool _midiFeedbackLoop;
    // Keep the echo window short: it only needs to cover the driver round
    // trip, and a long window would also swallow fast user double-presses.
    private const int MidiFeedbackEchoMs = 120;
    private readonly ConcurrentDictionary<(int Channel, MidiInputKind Kind, int Number, bool On), long> _midiFeedbackSent = new();
    private readonly HashSet<(string NodeId, int ProcessorIndex, int ParameterIndex)> _midiParameterChanges = new();
    private readonly HashSet<string> _midiNodeStateChanges = new();
    private readonly object _midiParameterLock = new();

    private void InitializeMidi()
    {
        RefreshMidiActionBindings();
        _midiOut.RefreshDevices();
        _midiTransport.RefreshDevices();
        _midi.MessageReceived += OnMidiMessageReceived;
        _midi.ClockReceived += OnMidiClockReceived;
        _midi.TransportReceived += OnMidiTransportReceived;
        _midiTransport.MessageReceived += OnMidiTransportMessageReceived;
        _midiTransport.TransportReceived += OnMidiTransportReceived;
        _ = ConfigureMidiInputsAsync();
        _ = ConfigureMidiOutputAsync();
    }

    private async Task ConfigureMidiInputsAsync()
    {
        await ConfigureMidiAsync().ConfigureAwait(true);
        await ConfigureMidiTransportAsync().ConfigureAwait(true);
    }

    private async Task ConfigureMidiTransportAsync()
    {
        if (_disposed)
        {
            return;
        }

        string deviceName = _settings.MidiTransportInputDevice;
        if (!_settings.MidiEnabled ||
            string.IsNullOrWhiteSpace(deviceName) ||
            string.Equals(_settings.MidiInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            await _midiTransport.CloseAsync().ConfigureAwait(true);
            PublishSettings();
            return;
        }

        await Task.Run(_midiTransport.RefreshDevices).ConfigureAwait(true);
        if (_disposed || !_settings.MidiEnabled ||
            !string.Equals(_settings.MidiTransportInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await _midiTransport.OpenAsync(deviceName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not open the MIDI transport input: " + ex.Message);
        }

        if (_disposed)
        {
            return;
        }

        _midiTransportDeviceWasAvailable = _midiTransport.IsOpen;
        _midiTransportOpenFailures = 0;
        _midiTransportOpenRetryAtTicks = 0;
        PublishSettings();
    }

    private async Task ConfigureMidiOutputAsync()
    {
        if (!_settings.MidiEnabled || string.IsNullOrWhiteSpace(_settings.MidiOutputDevice))
        {
            await _midiOut.CloseAsync().ConfigureAwait(true);
        }
        else
        {
            _midiOut.RefreshDevices();
            await _midiOut.OpenAsync(_settings.MidiOutputDevice).ConfigureAwait(true);
        }

        if (_disposed)
        {
            return;
        }

        _midiFeedbackInitialized = false;
        UpdateMidiTransportFeedback(force: true);
        PublishSettings();
    }

    private void RefreshMidiActionBindings()
    {
        var matches = new List<MidiActionMatch>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var saved in _settings.MidiActionBindings)
        {
            if (!MidiTransportActions.IsValid(saved.Action) || !seen.Add(saved.Action))
            {
                continue;
            }

            MidiInputKind kind = MidiKindFromId(saved.Kind);
            if (kind is not (MidiInputKind.Note or MidiInputKind.ControlChange))
            {
                continue;
            }

            matches.Add(new MidiActionMatch(
                saved.Action,
                Math.Clamp(saved.Channel, -1, 15),
                kind,
                Math.Clamp(saved.Number, 0, 16383)));
        }

        Volatile.Write(ref _midiActionMatches, matches.ToArray());
    }

    private static MidiInputKind MidiKindFromId(string? kind) => kind?.ToLowerInvariant() switch
    {
        "bend" => MidiInputKind.PitchBend,
        "nrpn" => MidiInputKind.Nrpn,
        "cc" => MidiInputKind.ControlChange,
        _ => MidiInputKind.Note,
    };

    private static string MidiKindId(MidiInputKind kind) => kind switch
    {
        MidiInputKind.Note => "note",
        MidiInputKind.PitchBend => "bend",
        MidiInputKind.Nrpn => "nrpn",
        _ => "cc",
    };

    private static string MidiBindingText(MidiInputKind kind, int channel, int number) =>
        kind switch
        {
            MidiInputKind.Note => $"CH{channel + 1} NOTE {number}",
            MidiInputKind.ControlChange => $"CH{channel + 1} CC {number}",
            MidiInputKind.Nrpn => $"CH{channel + 1} NRPN {number}",
            _ => $"CH{channel + 1} BEND",
        };

    private static string MidiBindingText(string? kind, int channel, int number) =>
        MidiBindingText(MidiKindFromId(kind), channel, number);

    private async Task ConfigureMidiAsync()
    {
        RefreshMidiActionBindings();
        PanicMidiTargets();
        _midiDeviceWasAvailable = true;
        _midiOpenFailures = 0;
        _midiOpenRetryAtTicks = 0;
        if (!_settings.MidiEnabled)
        {
            Volatile.Write(ref _midiTransportLearnAction, null);
            if (_midiLearnTarget is { Target: "transport" })
            {
                _midiLearnTarget = null;
            }
            _midiDeviceTimer.Stop();
            await _midi.CloseAsync().ConfigureAwait(true);
            return;
        }

        _midiDeviceTimer.Start();
        await Task.Run(_midi.RefreshDevices).ConfigureAwait(true);
        if (_disposed || !_settings.MidiEnabled)
        {
            _midiDeviceTimer.Stop();
            await _midi.CloseAsync().ConfigureAwait(true);
            return;
        }

        _midiDeviceSignature = MidiDeviceSignature();
        if (string.IsNullOrWhiteSpace(_settings.MidiInputDevice))
        {
            _settings.MidiInputDevice = _midi.Devices
                .FirstOrDefault(device => !string.Equals(
                    device.Name, MidiInputManager.TestDeviceName, StringComparison.Ordinal))
                .Name ?? "";
            _settings.Save();
        }

        await TryOpenMidiAsync(_settings.MidiInputDevice).ConfigureAwait(true);
        PublishSettings();
    }

    private async Task TryOpenMidiAsync(string deviceName)
    {
        try
        {
            await _midi.OpenAsync(deviceName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not open the MIDI input: " + ex.Message);
        }
    }

    private void MonitorMidiDevice()
    {
        if (_disposed ||
            !_settings.MidiEnabled ||
            string.IsNullOrWhiteSpace(_settings.MidiInputDevice) ||
            Interlocked.Exchange(ref _midiMonitorBusy, 1) != 0)
        {
            return;
        }

        string deviceName = _settings.MidiInputDevice;
        _ = Task.Run(() =>
        {
            try
            {
                _midi.RefreshDevices();
                string signature = string.Join("|", _midi.Devices.Select(device => device.Name));
                bool available = _midi.Devices.Any(device =>
                    string.Equals(device.Name, deviceName, StringComparison.OrdinalIgnoreCase));
                try
                {
                    _ = _window.Dispatcher.BeginInvoke(new Action(() =>
                        ApplyMidiDeviceMonitor(deviceName, signature, available)));
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning("MIDI device monitor failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _midiMonitorBusy, 0);
            }
        });
    }

    private void ApplyMidiDeviceMonitor(string deviceName, string signature, bool available)
    {
        if (_disposed ||
            !_settings.MidiEnabled ||
            !string.Equals(_settings.MidiInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool listChanged = !string.Equals(signature, _midiDeviceSignature, StringComparison.Ordinal);
        if (listChanged)
        {
            _midiDeviceSignature = signature;
            PublishSettings();
        }

        if (!available)
        {
            if (_midiDeviceWasAvailable)
            {
                PanicMidiTargets();
                _midiDeviceWasAvailable = false;
                _midiOpenFailures = 0;
                _midiOpenRetryAtTicks = 0;
                _ = CloseMidiDeviceAsync(deviceName);
            }

            return;
        }

        if (_midiDeviceWasAvailable || Environment.TickCount64 < _midiOpenRetryAtTicks)
        {
            return;
        }

        _midiDeviceWasAvailable = true;
        _ = OpenMidiDeviceAsync(deviceName);
    }

    private async Task OpenMidiDeviceAsync(string deviceName)
    {
        await TryOpenMidiAsync(deviceName).ConfigureAwait(true);
        if (_disposed ||
            !_settings.MidiEnabled ||
            !string.Equals(_settings.MidiInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool open = _midi.IsOpen;
        if (open)
        {
            _midiOpenFailures = 0;
            _midiOpenRetryAtTicks = 0;
        }
        else
        {
            // Let the monitor try again after a widening backoff instead of
            // blocking forever on a transient open failure.
            _midiDeviceWasAvailable = false;
            _midiOpenFailures = Math.Min(_midiOpenFailures + 1, 6);
            long backoffMs = Math.Min(60_000L, 5_000L << Math.Min(_midiOpenFailures - 1, 4));
            _midiOpenRetryAtTicks = Environment.TickCount64 + backoffMs;
        }

        SetStatus(
            open
                ? $"MIDI input '{deviceName}' connected."
                : $"Could not open MIDI input '{deviceName}'. Retrying.",
            isError: !open);
        PublishSettings();
    }

    private async Task CloseMidiDeviceAsync(string deviceName)
    {
        try
        {
            await _midi.CloseAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not close the MIDI input: " + ex.Message);
        }

        if (_disposed)
        {
            return;
        }

        _midi.SetError($"MIDI input '{deviceName}' disconnected.");
        SetStatus($"MIDI input '{deviceName}' disconnected.", isError: true);
        PublishSettings();
    }

    private void MonitorMidiTransportDevice()
    {
        string deviceName = _settings.MidiTransportInputDevice;
        if (_disposed ||
            !_settings.MidiEnabled ||
            string.IsNullOrWhiteSpace(deviceName) ||
            string.Equals(_settings.MidiInputDevice, deviceName, StringComparison.OrdinalIgnoreCase) ||
            Interlocked.Exchange(ref _midiTransportMonitorBusy, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _midiTransport.RefreshDevices();
                bool available = _midiTransport.Devices.Any(device =>
                    string.Equals(device.Name, deviceName, StringComparison.OrdinalIgnoreCase));
                try
                {
                    _ = _window.Dispatcher.BeginInvoke(new Action(() =>
                        ApplyMidiTransportDeviceMonitor(deviceName, available)));
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning("MIDI transport device monitor failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _midiTransportMonitorBusy, 0);
            }
        });
    }

    private void ApplyMidiTransportDeviceMonitor(string deviceName, bool available)
    {
        if (_disposed ||
            !_settings.MidiEnabled ||
            !string.Equals(_settings.MidiTransportInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!available)
        {
            if (_midiTransportDeviceWasAvailable)
            {
                _midiTransportDeviceWasAvailable = false;
                _midiTransportOpenFailures = 0;
                _midiTransportOpenRetryAtTicks = 0;
                _ = CloseMidiTransportDeviceAsync(deviceName);
            }

            return;
        }

        if (_midiTransportDeviceWasAvailable || Environment.TickCount64 < _midiTransportOpenRetryAtTicks)
        {
            return;
        }

        _midiTransportDeviceWasAvailable = true;
        _ = OpenMidiTransportDeviceAsync(deviceName);
    }

    private async Task OpenMidiTransportDeviceAsync(string deviceName)
    {
        try
        {
            await _midiTransport.OpenAsync(deviceName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not open the MIDI transport input: " + ex.Message);
        }

        if (_disposed ||
            !_settings.MidiEnabled ||
            !string.Equals(_settings.MidiTransportInputDevice, deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_midiTransport.IsOpen)
        {
            _midiTransportOpenFailures = 0;
            _midiTransportOpenRetryAtTicks = 0;
        }
        else
        {
            // Let the monitor retry after the backoff instead of treating the
            // device as connected just because it is present in the list.
            _midiTransportDeviceWasAvailable = false;
            _midiTransportOpenFailures = Math.Min(_midiTransportOpenFailures + 1, 6);
            long backoffMs = Math.Min(60_000L, 5_000L << Math.Min(_midiTransportOpenFailures - 1, 4));
            _midiTransportOpenRetryAtTicks = Environment.TickCount64 + backoffMs;
        }

        PublishSettings();
    }

    private async Task CloseMidiTransportDeviceAsync(string deviceName)
    {
        try
        {
            await _midiTransport.CloseAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning("Could not close the MIDI transport input: " + ex.Message);
        }

        if (_disposed)
        {
            return;
        }

        _midiTransport.SetError($"MIDI transport input '{deviceName}' disconnected.");
        PublishSettings();
    }

    private string MidiDeviceSignature() =>
        string.Join("|", _midi.Devices.Select(device => device.Name));

    private async Task RefreshMidiDevicesAsync()
    {
        await Task.Run(() =>
        {
            _midi.RefreshDevices();
            _midiTransport.RefreshDevices();
            _midiOut.RefreshDevices();
        }).ConfigureAwait(true);
        if (!_disposed)
        {
            _midiDeviceSignature = MidiDeviceSignature();
            PublishSettings();
            if (!string.IsNullOrWhiteSpace(_settings.MidiTransportInputDevice))
            {
                await ConfigureMidiTransportAsync().ConfigureAwait(true);
            }
            if (!string.IsNullOrWhiteSpace(_settings.MidiOutputDevice))
            {
                await ConfigureMidiOutputAsync().ConfigureAwait(true);
            }
        }
    }

    private void OnMidiMessageReceived(MidiInputEvent message)
    {
        if (_disposed || IsMidiFeedbackEcho(message))
        {
            return;
        }

        if (Volatile.Read(ref _midiTransportLearnAction) != null ||
            TryFindMidiAction(message, out _))
        {
            // Transport bindings are global. Consume them before MIDI recording
            // and VST3 routing so MCU Play/Stop/Record notes do not play notes
            // on an instrument.
            EnqueueMidiUi(message);
            return;
        }

        CaptureMidiRecord(message);
        RouteMidiToVst3(message);
        EnqueueMidiUi(message);
    }

    private void EnqueueMidiUi(MidiInputEvent message)
    {
        _midiUiQueue.Enqueue(message);
        if (Interlocked.Exchange(ref _midiUiScheduled, 1) == 0)
        {
            try
            {
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainMidiUiQueue));
            }
            catch
            {
                Interlocked.Exchange(ref _midiUiScheduled, 0);
            }
        }
    }

    private void DrainMidiUiQueue()
    {
        if (_disposed)
        {
            return;
        }

        int processed = 0;
        while (processed < 512 && _midiUiQueue.TryDequeue(out var message))
        {
            try
            {
                ApplyMidiMessage(message);
            }
            catch (Exception ex)
            {
                AppLog.Warning("MIDI mapping failed: " + ex.Message);
            }

            processed++;
        }

        Interlocked.Exchange(ref _midiUiScheduled, 0);
        if (!_midiUiQueue.IsEmpty && Interlocked.Exchange(ref _midiUiScheduled, 1) == 0)
        {
            try
            {
                _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainMidiUiQueue));
            }
            catch
            {
                Interlocked.Exchange(ref _midiUiScheduled, 0);
            }
        }
    }

    private void OnMidiTransportMessageReceived(MidiInputEvent message)
    {
        if (_disposed || IsMidiFeedbackEcho(message))
        {
            return;
        }

        // The secondary input exists for MCU-style transport buttons. Only
        // transport learning and bound transport actions consume its events,
        // so it never doubles as a note source for an instrument.
        if (Volatile.Read(ref _midiTransportLearnAction) == null &&
            !TryFindMidiAction(message, out _))
        {
            return;
        }

        _midiTransportUiQueue.Enqueue(message);
        if (Interlocked.Exchange(ref _midiTransportUiScheduled, 1) == 0)
        {
            try
            {
                _window.Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(DrainMidiTransportUiQueue));
            }
            catch
            {
                Interlocked.Exchange(ref _midiTransportUiScheduled, 0);
            }
        }
    }

    private void DrainMidiTransportUiQueue()
    {
        if (_disposed)
        {
            return;
        }

        int processed = 0;
        while (processed < 256 && _midiTransportUiQueue.TryDequeue(out var message))
        {
            try
            {
                ApplyMidiTransportMessage(message);
            }
            catch (Exception ex)
            {
                AppLog.Warning("MIDI transport mapping failed: " + ex.Message);
            }

            processed++;
        }

        Interlocked.Exchange(ref _midiTransportUiScheduled, 0);
        if (!_midiTransportUiQueue.IsEmpty &&
            Interlocked.Exchange(ref _midiTransportUiScheduled, 1) == 0)
        {
            try
            {
                _window.Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(DrainMidiTransportUiQueue));
            }
            catch
            {
                Interlocked.Exchange(ref _midiTransportUiScheduled, 0);
            }
        }
    }

    private void ApplyMidiTransportMessage(MidiInputEvent message)
    {
        if (_midiLearnTarget is { Target: "transport" } target &&
            target.Action is { } action)
        {
            if (message.Kind == MidiInputKind.Note && message.Value == 0)
            {
                return;
            }

            if (message.Kind is MidiInputKind.Note or MidiInputKind.ControlChange)
            {
                BindTransportAction(action, message);
            }

            return;
        }

        TryApplyTransportAction(message);
    }

    private void RouteMidiToVst3(MidiInputEvent message)
    {
        Vst3MidiTarget[] targets = Volatile.Read(ref _vst3MidiTargets);
        if (targets.Length == 0)
        {
            return;
        }

        byte channel = (byte)Math.Clamp(message.Channel, 0, 15);
        if (message.Kind == MidiInputKind.PitchBend)
        {
            int bend = Math.Clamp(message.Value, 0, 16383);
            byte pitchStatus = (byte)(0xE0 | channel);
            byte lsb = (byte)(bend & 0x7F);
            byte msb = (byte)((bend >> 7) & 0x7F);
            for (int i = 0; i < targets.Length; i++)
            {
                var target = targets[i];
                if (!MidiRouting.AcceptsChannel(target.Channel, message.Channel))
                {
                    continue;
                }

                target.Processor.EnqueueMidi(pitchStatus, lsb, msb);
            }

            return;
        }

        byte number = (byte)Math.Clamp(message.Number, 0, 127);
        byte value = (byte)Math.Clamp(message.Value, 0, 127);
        byte status = message.Kind == MidiInputKind.Note
            ? value == 0 ? (byte)(0x80 | channel) : (byte)(0x90 | channel)
            : (byte)(0xB0 | channel);

        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!MidiRouting.AcceptsChannel(target.Channel, message.Channel))
            {
                continue;
            }

            target.Processor.EnqueueMidi(status, number, value);
        }
    }

    private void OnMidiClockReceived()
    {
        long now = Stopwatch.GetTimestamp();
        if (_midiLastClockTimestamp != 0 &&
            now - _midiLastClockTimestamp > Stopwatch.Frequency)
        {
            _midiClockIndex = 0;
            _midiClockCount = 0;
        }

        _midiLastClockTimestamp = now;
        _midiClockTicks[_midiClockIndex] = now;
        _midiClockIndex = (_midiClockIndex + 1) % MidiClockWindow;
        if (_midiClockCount < MidiClockWindow)
        {
            _midiClockCount++;
        }

        if (_midiClockCount < MidiClockWindow ||
            now - _midiLastTempoTimestamp < Stopwatch.Frequency / 4)
        {
            return;
        }

        long oldest = _midiClockTicks[_midiClockIndex];
        long elapsed = now - oldest;
        if (elapsed <= 0)
        {
            return;
        }

        double bpm = Math.Clamp(
            60.0 * Stopwatch.Frequency / elapsed,
            20.0,
            300.0);
        _midiLastTempoTimestamp = now;
        Vst3MidiTarget[] targets = Volatile.Read(ref _vst3MidiTargets);
        for (int i = 0; i < targets.Length; i++)
        {
            if (!targets[i].TransportEnabled)
            {
                continue;
            }

            try
            {
                targets[i].Processor.SetTempo(bpm);
            }
            catch
            {
                // A node can be removed while the clock callback is running.
            }
        }

        QueueTimelineTempo(bpm);
    }

    private void QueueTimelineTempo(double bpm)
    {
        if (_disposed)
        {
            return;
        }

        // The engine follows the clock at 4 Hz, but cloning and posting the
        // whole project four times a second is wasteful. Publish the visible
        // tempo at most once a second while the metronome and processors keep
        // following each clock update.
        long now = Stopwatch.GetTimestamp();
        bool publish = _midiLastTimelinePublishTimestamp == 0 ||
            now - _midiLastTimelinePublishTimestamp >= Stopwatch.Frequency;
        if (publish)
        {
            _midiLastTimelinePublishTimestamp = now;
        }

        try
        {
            _ = _window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_disposed && _timeline != null)
                {
                    TimelineSetTempo(bpm, remember: false, publish: publish);
                }
            }));
        }
        catch
        {
        }
    }

    private void OnMidiTransportReceived(MidiTransportKind kind)
    {
        if (Volatile.Read(ref _storageChangeBusy) != 0)
        {
            return;
        }

        bool playing = kind != MidiTransportKind.Stop;
        Vst3MidiTarget[] targets = Volatile.Read(ref _vst3MidiTargets);
        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (!target.TransportEnabled)
            {
                continue;
            }

            if (kind == MidiTransportKind.Start)
            {
                try
                {
                    target.Processor.ResetTransportPosition();
                }
                catch
                {
                    // A node can be removed while the transport callback is running.
                }
            }

            try
            {
                target.Processor.SetTransportState(playing);
            }
            catch
            {
            }
        }

        if (!playing)
        {
            PanicMidiTargets();
        }

        try
        {
            _window.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    if (_timeline != null)
                    {
                        if (kind == MidiTransportKind.Start)
                        {
                            _timeline.Seek(0);
                        }

                        if (playing)
                        {
                            TimelinePlay();
                        }
                        else
                        {
                            TimelinePause();
                        }
                    }

                    if (playing)
                    {
                        StartRouting();
                    }
                    else
                    {
                        StopRouting();
                    }
                }
                catch (Exception ex)
                {
                    // A MIDI transport message must not take down the app when
                    // the output device is busy or unavailable.
                    AppLog.Warning(
                        "Could not follow the MIDI transport: " + ex.GetBaseException().Message);
                    SetStatus(
                        $"Could not follow the MIDI transport: {ex.GetBaseException().Message}",
                        isError: true);
                }
            }));
        }
        catch
        {
        }
    }

    private static void SendAllNotesOff(IVst3Processor processor, bool realtime = false) =>
        MidiRouting.EnqueueAllNotesOff(processor, realtime);

    private void PanicMidiTargets()
    {
        Vst3MidiTarget[] targets = Volatile.Read(ref _vst3MidiTargets);
        for (int i = 0; i < targets.Length; i++)
        {
            try
            {
                SendAllNotesOff(targets[i].Processor);
            }
            catch
            {
                // A node can be removed while a panic is being delivered.
            }
        }
    }

    private void RefreshVst3MidiTargets()
    {
        var targets = new List<Vst3MidiTarget>();
        foreach (var entry in _nodes.Values)
        {
            if (!entry.Vst3MidiEnabled || entry.Modifier == null)
            {
                continue;
            }

            foreach (var processor in entry.Modifier.Processors.OfType<IVst3Processor>())
            {
                targets.Add(new Vst3MidiTarget(
                    processor, entry.Vst3MidiChannel, entry.Vst3TransportEnabled));
            }
        }

        Volatile.Write(ref _vst3MidiTargets, targets.ToArray());
    }

    private void SetVst3Midi(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var processors = entry.Modifier.Processors.OfType<IVst3Processor>().ToArray();
        if (processors.Length == 0)
        {
            return;
        }

        if (!enabled)
        {
            foreach (var processor in processors)
            {
                SendAllNotesOff(processor);
            }
        }

        entry.Vst3MidiEnabled = enabled;
        entry.Vst3MidiConfigured = true;
        RefreshVst3MidiTargets();
        SetStatus(enabled ? $"{entry.Title}: receiving MIDI input." : $"{entry.Title}: MIDI input disabled.");
        PublishGraph();
    }

    private void SetVst3InstrumentMode(string id)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var processors = entry.Modifier.Processors.OfType<IVst3Processor>().ToArray();
        if (processors.Length == 0)
        {
            return;
        }

        foreach (var processor in processors)
        {
            processor.SetInstrumentOverride(true);
            MarkVst3Instrument(processor.Identifier);
        }

        entry.Vst3MidiEnabled = true;
        entry.Vst3MidiConfigured = true;
        RefreshVst3MidiTargets();
        PublishGraph();
        SetStatus($"{entry.Title}: treated as an instrument. Record MIDI is now available.");
    }

    private void SetVst3MidiChannel(string id, int channel)
    {
        if (!_nodes.TryGetValue(id, out var entry) || entry.Modifier == null)
        {
            return;
        }

        var processors = entry.Modifier.Processors.OfType<IVst3Processor>().ToArray();
        if (processors.Length == 0)
        {
            return;
        }

        foreach (var processor in processors)
        {
            SendAllNotesOff(processor);
        }

        entry.Vst3MidiChannel = Math.Clamp(channel, -1, 15);
        _timelineMidiChannels[id] = entry.Vst3MidiChannel;
        entry.Vst3MidiConfigured = true;
        RefreshVst3MidiTargets();
        SetStatus(entry.Vst3MidiChannel < 0
            ? $"{entry.Title}: receiving all MIDI channels."
            : $"{entry.Title}: receiving MIDI channel {entry.Vst3MidiChannel + 1}.");
        PublishGraph();
    }

    private void SetVst3Transport(string id, bool enabled)
    {
        if (!_nodes.TryGetValue(id, out var entry) ||
            entry.Modifier?.Processors.OfType<IVst3Processor>().FirstOrDefault() == null)
        {
            return;
        }

        entry.Vst3TransportEnabled = enabled;
        entry.Vst3MidiConfigured = true;
        RefreshVst3MidiTargets();
        SetStatus(enabled
            ? $"{entry.Title}: follows transport and tempo."
            : $"{entry.Title}: ignores transport and tempo.");
        PublishGraph();
    }

    private void ApplyMidiMessage(MidiInputEvent message)
    {
        if (TryHandleNrpn(message))
        {
            return;
        }

        ApplyMidiEvent(message);
    }

    private bool TryHandleNrpn(MidiInputEvent message)
    {
        if (message.Kind != MidiInputKind.ControlChange)
        {
            return false;
        }

        long now = message.TimestampMs > 0 ? message.TimestampMs : Environment.TickCount64;
        bool sameSequence = _nrpnActive &&
            _nrpnChannel == message.Channel &&
            now - _nrpnLastTick <= NrpnTimeoutMs;
        switch (message.Number)
        {
            case 99:
                if (!sameSequence)
                {
                    _nrpnAddress = 0;
                    _nrpnDataMsb = 0;
                    _nrpnDataLsb = 0;
                }

                _nrpnAddress = (_nrpnAddress & 0x7F) | (message.Value << 7);
                _nrpnDataMsb = 0;
                _nrpnDataLsb = 0;
                _nrpnActive = true;
                _nrpnChannel = message.Channel;
                _nrpnLastTick = now;
                return true;
            case 98:
                if (!sameSequence)
                {
                    _nrpnAddress = 0;
                    _nrpnDataMsb = 0;
                    _nrpnDataLsb = 0;
                }

                _nrpnAddress = (_nrpnAddress & ~0x7F) | message.Value;
                _nrpnDataMsb = 0;
                _nrpnDataLsb = 0;
                _nrpnActive = true;
                _nrpnChannel = message.Channel;
                _nrpnLastTick = now;
                return true;
            case 6:
                if (!sameSequence)
                {
                    // Do not let a stale NRPN selection swallow a plain CC6.
                    if (_nrpnChannel == message.Channel)
                    {
                        _nrpnActive = false;
                    }

                    return false;
                }

                _nrpnDataMsb = message.Value;
                _nrpnLastTick = now;
                ApplyMidiEvent(new MidiInputEvent(
                    message.Channel, MidiInputKind.Nrpn, _nrpnAddress,
                    (_nrpnDataMsb << 7) | _nrpnDataLsb, message.TimestampMs));
                return true;
            case 38:
                if (!sameSequence)
                {
                    if (_nrpnChannel == message.Channel)
                    {
                        _nrpnActive = false;
                    }

                    return false;
                }

                _nrpnDataLsb = message.Value;
                _nrpnLastTick = now;
                ApplyMidiEvent(new MidiInputEvent(
                    message.Channel, MidiInputKind.Nrpn, _nrpnAddress,
                    (_nrpnDataMsb << 7) | _nrpnDataLsb, message.TimestampMs));
                return true;
            default:
                return false;
        }
    }

    private void ApplyMidiEvent(MidiInputEvent message)
    {
        if (_midiLearnTarget is { } target)
        {
            if (message.Kind == MidiInputKind.Note && message.Value == 0)
            {
                return;
            }

            if (string.Equals(target.Target, "transport", StringComparison.Ordinal) &&
                target.Action is { } action)
            {
                BindTransportAction(action, message);
                return;
            }

            bool parameterTarget = string.Equals(target.Target, "parameter", StringComparison.Ordinal);
            AudioParameter? learned = null;
            if (parameterTarget)
            {
                learned = ResolveMidiParameter(target.NodeId, target.ProcessorIndex, target.ParameterIndex);
                if (learned == null)
                {
                    _midiLearnTarget = null;
                    return;
                }
            }
            else if (!IsNodeMidiTarget(target.NodeId, target.Target))
            {
                _midiLearnTarget = null;
                return;
            }

            var binding = new MidiBindingEntry
            {
                NodeId = target.NodeId,
                Target = target.Target,
                ProcessorIndex = target.ProcessorIndex,
                ParameterIndex = target.ParameterIndex,
                Channel = message.Channel,
                Kind = message.Kind,
                Number = message.Number,
                Min = learned == null ? 0f : learned.IsToggle ? 0f : learned.Min,
                Max = learned == null
                    ? string.Equals(target.Target, "gain", StringComparison.Ordinal) ? 1.5f : 1f
                    : learned.IsToggle ? 1f : learned.Max,
            };

            _midiBindings.RemoveAll(item =>
                item.NodeId == binding.NodeId &&
                string.Equals(item.Target, binding.Target, StringComparison.Ordinal) &&
                item.ProcessorIndex == binding.ProcessorIndex &&
                item.ParameterIndex == binding.ParameterIndex);
            _midiBindings.Add(binding);
            _midiLearnTarget = null;
            SetStatus($"MIDI bound to {binding.Label}.");
            PublishGraph();
            return;
        }

        if (TryApplyTransportAction(message))
        {
            return;
        }

        foreach (var binding in _midiBindings)
        {
            if (binding.Kind != message.Kind || binding.Number != message.Number)
            {
                continue;
            }

            if (binding.Channel >= 0 && binding.Channel != message.Channel)
            {
                continue;
            }

            if (!string.Equals(binding.Target, "parameter", StringComparison.Ordinal))
            {
                ApplyNodeMidiBinding(binding, message);
                continue;
            }

            if (ResolveMidiParameter(binding.NodeId, binding.ProcessorIndex, binding.ParameterIndex) is not { } parameter)
            {
                continue;
            }

            float min = ClampMidiBound(binding.Min, parameter, isMin: true);
            float max = ClampMidiBound(binding.Max, parameter, isMin: false);
            if (min > max)
            {
                (min, max) = (max, min);
            }

            if (message.Kind == MidiInputKind.Note)
            {
                if (parameter.IsToggle)
                {
                    if (message.Value > 0)
                    {
                        parameter.Set(parameter.Get() >= 0.5f ? 0f : 1f);
                        QueueMidiParameter(binding);
                    }

                    continue;
                }

                parameter.Set(message.Value > 0 ? max : min);
            }
            else if (parameter.IsToggle)
            {
                parameter.Set(NormalizeMidiValue(message) >= 0.5f ? 1f : 0f);
            }
            else
            {
                float normalized = NormalizeMidiValue(message);
                parameter.Set(min + (max - min) * normalized);
            }

            QueueMidiParameter(binding);
        }
    }

    private void QueueMidiParameter(MidiBindingEntry binding)
    {
        lock (_midiParameterLock)
        {
            _midiParameterChanges.Add(
                (binding.NodeId, binding.ProcessorIndex, binding.ParameterIndex));
        }
    }

    private bool IsNodeMidiTarget(string nodeId, string target)
    {
        if (!_nodes.TryGetValue(nodeId, out var entry) ||
            (entry.Source == null && entry.Output == null))
        {
            return false;
        }

        return target is "gain" or "mute";
    }

    private void ApplyNodeMidiBinding(MidiBindingEntry binding, MidiInputEvent message)
    {
        if (message.Kind == MidiInputKind.Note && message.Value == 0)
        {
            return;
        }

        if (!_nodes.TryGetValue(binding.NodeId, out var entry))
        {
            return;
        }

        if (string.Equals(binding.Target, "gain", StringComparison.Ordinal))
        {
            float normalized = NormalizeMidiValue(message);
            float gain = Math.Clamp(binding.Min + (binding.Max - binding.Min) * normalized, 0f, 2f);
            if (entry.Source != null)
            {
                entry.Source.Gain = gain;
            }
            else if (entry.Output != null)
            {
                entry.Output.Volume = gain;
            }

            lock (_midiParameterLock)
            {
                _midiNodeStateChanges.Add(entry.Id);
            }

            return;
        }

        if (string.Equals(binding.Target, "mute", StringComparison.Ordinal))
        {
            bool muted = message.Kind == MidiInputKind.Note
                ? !(entry.Source?.Muted ?? entry.Output?.Muted ?? false)
                : NormalizeMidiValue(message) >= 0.5f;
            ApplyNodeMute(entry.Id, muted, publish: false);
            lock (_midiParameterLock)
            {
                _midiNodeStateChanges.Add(entry.Id);
            }
        }
    }

    private static float NormalizeMidiValue(MidiInputEvent message) =>
        message.Kind switch
        {
            MidiInputKind.PitchBend => Math.Clamp(message.Value / 16383f, 0f, 1f),
            MidiInputKind.Nrpn => Math.Clamp(message.Value / 16383f, 0f, 1f),
            MidiInputKind.Note => message.Value > 0 ? 1f : 0f,
            _ => Math.Clamp(message.Value / 127f, 0f, 1f),
        };

    private AudioParameter? ResolveMidiParameter(string nodeId, int processorIndex, int parameterIndex)
    {
        if (!_nodes.TryGetValue(nodeId, out var entry) ||
            entry.Modifier == null ||
            processorIndex < 0 ||
            processorIndex >= entry.Modifier.Processors.Count ||
            entry.Modifier.Processors[processorIndex] is not IParameterizedProcessor parameterized ||
            parameterIndex < 0 ||
            parameterIndex >= parameterized.Parameters.Count)
        {
            return null;
        }

        return parameterized.Parameters[parameterIndex];
    }

    private static readonly (string Action, int Note)[] McuTransportNotes =
    {
        (MidiTransportActions.Rewind, 91),
        (MidiTransportActions.Forward, 92),
        (MidiTransportActions.Stop, 93),
        (MidiTransportActions.PlayPause, 94),
        (MidiTransportActions.Record, 95),
        (MidiTransportActions.Loop, 86),
    };

    private void StartTransportMidiLearn(string action)
    {
        if (!MidiTransportActions.IsValid(action))
        {
            return;
        }

        if (!_settings.MidiEnabled)
        {
            SetStatus("Enable MIDI input in Settings first.", isError: true);
            return;
        }

        if (!_midi.IsOpen && !_midiTransport.IsOpen)
        {
            SetStatus("No MIDI input is open. Check Settings > MIDI.", isError: true);
            return;
        }

        _midiLearnTarget = new MidiLearnTarget("", -1, -1, "transport", action);
        Volatile.Write(ref _midiTransportLearnAction, action);
        SetStatus($"Press a MIDI button or move a control to bind {MidiTransportActions.Label(action)}.");
        PublishSettings();
    }

    private void ClearTransportMidiBinding(string action)
    {
        if (!MidiTransportActions.IsValid(action))
        {
            return;
        }

        var existing = _settings.MidiActionBindings.FirstOrDefault(item =>
            string.Equals(item.Action, action, StringComparison.Ordinal));
        if (existing != null)
        {
            SendMidiActionBinding(existing, false);
        }

        int removed = _settings.MidiActionBindings.RemoveAll(item =>
            string.Equals(item.Action, action, StringComparison.Ordinal));
        lock (_midiActionLock)
        {
            _midiActionCcDown.Remove(action);
        }
        bool learningCleared = false;
        if (string.Equals(
                Volatile.Read(ref _midiTransportLearnAction), action, StringComparison.Ordinal))
        {
            Volatile.Write(ref _midiTransportLearnAction, null);
            learningCleared = true;
            if (_midiLearnTarget is { Target: "transport" })
            {
                _midiLearnTarget = null;
            }
        }

        if (removed > 0)
        {
            _settings.Save();
            RefreshMidiActionBindings();
            SetStatus("MIDI binding cleared.");
            _midiFeedbackInitialized = false;
            UpdateMidiTransportFeedback(force: true);
            PublishSettings();
        }
        else if (learningCleared)
        {
            PublishSettings();
        }
    }

    private void ApplyMcuTransportPreset()
    {
        foreach (var (action, note) in McuTransportNotes)
        {
            _settings.MidiActionBindings.RemoveAll(item =>
                string.Equals(item.Action, action, StringComparison.Ordinal));
            _settings.MidiActionBindings.Add(new MidiActionBinding
            {
                Action = action,
                Kind = "note",
                Channel = 0,
                Number = note,
            });
        }

        _settings.Save();
        RefreshMidiActionBindings();
        SetStatus("MCU transport preset applied.");
        _midiFeedbackInitialized = false;
        UpdateMidiTransportFeedback(force: true);
        PublishSettings();
    }

    private void BindTransportAction(string action, MidiInputEvent message)
    {
        if (!MidiTransportActions.IsValid(action) ||
            message.Kind is not (MidiInputKind.Note or MidiInputKind.ControlChange))
        {
            SetStatus("Use a note or control change for a transport binding.", isError: true);
            return;
        }

        var binding = new MidiActionBinding
        {
            Action = action,
            Kind = MidiKindId(message.Kind),
            Channel = Math.Clamp(message.Channel, -1, 15),
            Number = Math.Clamp(message.Number, 0, 16383),
        };
        _settings.MidiActionBindings.RemoveAll(item =>
            string.Equals(item.Action, action, StringComparison.Ordinal));
        _settings.MidiActionBindings.Add(binding);
        lock (_midiActionLock)
        {
            _midiActionCcDown.Remove(action);
        }
        _settings.Save();
        _midiLearnTarget = null;
        Volatile.Write(ref _midiTransportLearnAction, null);
        RefreshMidiActionBindings();
        SetStatus($"MIDI bound to {MidiTransportActions.Label(action)}.");
        _midiFeedbackInitialized = false;
        UpdateMidiTransportFeedback(force: true);
        PublishSettings();
    }

    private bool TryFindMidiAction(MidiInputEvent message, out MidiActionMatch match)
    {
        MidiActionMatch[] matches = Volatile.Read(ref _midiActionMatches);
        for (int index = 0; index < matches.Length; index++)
        {
            var candidate = matches[index];
            if (candidate.Kind != message.Kind || candidate.Number != message.Number)
            {
                continue;
            }

            if (candidate.Channel >= 0 && candidate.Channel != message.Channel)
            {
                continue;
            }

            match = candidate;
            return true;
        }

        match = null!;
        return false;
    }

    private bool TryApplyTransportAction(MidiInputEvent message)
    {
        if (!TryFindMidiAction(message, out var match))
        {
            return false;
        }

        // Consume note-off and the low half of a CC throw without retriggering.
        if (message.Kind == MidiInputKind.Note && message.Value == 0)
        {
            return true;
        }

        if (message.Kind == MidiInputKind.ControlChange)
        {
            bool down = message.Value >= 64;
            bool wasDown;
            lock (_midiActionLock)
            {
                wasDown = _midiActionCcDown.TryGetValue(match.Action, out bool previous) && previous;
                _midiActionCcDown[match.Action] = down;
            }

            if (!down || wasDown)
            {
                return true;
            }
        }

        if (!ShouldTriggerMidiAction(match.Action))
        {
            return true;
        }

        ApplyMidiTransportAction(match.Action);
        return true;
    }

    private bool ShouldTriggerMidiAction(string action)
    {
        long now = Environment.TickCount64;
        lock (_midiActionLock)
        {
            if (_midiActionTriggerAt.TryGetValue(action, out long last) && now - last < 50)
            {
                return false;
            }

            _midiActionTriggerAt[action] = now;
            return true;
        }
    }

    private void ApplyMidiTransportAction(string action)
    {
        switch (action)
        {
            case MidiTransportActions.PlayPause:
                if (_timeline?.IsPlaying == true)
                {
                    TimelinePause();
                }
                else
                {
                    TimelinePlay();
                }
                break;
            case MidiTransportActions.Stop:
                TimelineStop();
                break;
            case MidiTransportActions.Record:
                ToggleTimelineRecording();
                break;
            case MidiTransportActions.Rewind:
                TimelineSeek(0);
                break;
            case MidiTransportActions.Forward:
                if (_timeline != null)
                {
                    long step = Math.Max(1, _timeline.SampleRate * 5);
                    TimelineSeek(Math.Min(_timeline.ContentEndSample, _timeline.PlayheadSample + step));
                }
                break;
            case MidiTransportActions.Loop:
                if (_timeline != null)
                {
                    if (_timeline.HasLoop)
                    {
                        TimelineSetLoop(null, null);
                    }
                    else if (_timeline.ContentEndSample > 0)
                    {
                        TimelineSetLoop(0, _timeline.ContentEndSample);
                    }
                }
                break;
            case MidiTransportActions.Metronome:
                SetTimelineMetronome(!_timelineMetronome);
                break;
            case MidiTransportActions.Routing:
                if (_graph.Outputs.Any(output => output.IsRunning))
                {
                    StopRouting();
                }
                else
                {
                    StartRouting();
                }
                break;
        }
    }

    private void UpdateMidiTransportFeedback(bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        if (!_window.Dispatcher.CheckAccess())
        {
            try
            {
                _window.Dispatcher.BeginInvoke(new Action(() => UpdateMidiTransportFeedback(force)));
            }
            catch
            {
            }

            return;
        }

        if (!_settings.MidiEnabled || !_midiOut.IsOpen)
        {
            _midiFeedbackInitialized = false;
            return;
        }

        bool playing = _timeline?.IsPlaying == true;
        bool recording = _timelineRecordingActive || _timelineRecordingStarting;
        bool loop = _timeline?.HasLoop == true;
        if (!force && _midiFeedbackInitialized &&
            playing == _midiFeedbackPlaying &&
            recording == _midiFeedbackRecording &&
            loop == _midiFeedbackLoop)
        {
            return;
        }

        _midiFeedbackInitialized = true;
        _midiFeedbackPlaying = playing;
        _midiFeedbackRecording = recording;
        _midiFeedbackLoop = loop;

        SendMidiActionFeedback(MidiTransportActions.PlayPause, playing);
        SendMidiActionFeedback(MidiTransportActions.Stop, !playing);
        SendMidiActionFeedback(MidiTransportActions.Record, recording);
        SendMidiActionFeedback(MidiTransportActions.Loop, loop);
    }

    private void SendMidiActionFeedback(string action, bool on)
    {
        var binding = _settings.MidiActionBindings.FirstOrDefault(item =>
            string.Equals(item.Action, action, StringComparison.Ordinal));
        if (binding != null)
        {
            SendMidiActionBinding(binding, on);
        }
    }

    private void SendMidiActionBinding(MidiActionBinding binding, bool on)
    {
        MidiInputKind kind = MidiKindFromId(binding.Kind);
        if (kind == MidiInputKind.Note)
        {
            _midiOut.SendNote(binding.Channel, binding.Number, on);
        }
        else if (kind == MidiInputKind.ControlChange)
        {
            _midiOut.SendControlChange(binding.Channel, binding.Number, on);
        }
        else
        {
            return;
        }

        // Remember our own feedback so a controller that echoes MIDI output
        // back into its input cannot drive the transport in a loop.
        long now = Environment.TickCount64;
        _midiFeedbackSent[(
            Math.Clamp(binding.Channel, 0, 15),
            kind,
            Math.Clamp(binding.Number, 0, 127),
            on)] = now;
        if (_midiFeedbackSent.Count > 32)
        {
            foreach (var entry in _midiFeedbackSent)
            {
                if (now - entry.Value > MidiFeedbackEchoMs * 4)
                {
                    _midiFeedbackSent.TryRemove(entry.Key, out _);
                }
            }
        }
    }

    private bool IsMidiFeedbackEcho(MidiInputEvent message)
    {
        if (message.Kind is not (MidiInputKind.Note or MidiInputKind.ControlChange))
        {
            return false;
        }

        var key = (
            Math.Clamp(message.Channel, 0, 15),
            message.Kind,
            Math.Clamp(message.Number, 0, 127),
            message.Value > 0);
        if (!_midiFeedbackSent.TryGetValue(key, out long sentAt))
        {
            return false;
        }

        if (Environment.TickCount64 - sentAt > MidiFeedbackEchoMs)
        {
            return false;
        }

        _midiFeedbackSent.TryRemove(key, out _);
        return true;
    }

    private void StartMidiLearn(string nodeId, int processorIndex, int parameterIndex)
    {
        Volatile.Write(ref _midiTransportLearnAction, null);
        if (!_settings.MidiEnabled)
        {
            SetStatus("Enable MIDI input in Settings first.", isError: true);
            return;
        }

        if (!_midi.IsOpen)
        {
            SetStatus("No MIDI input is open. Check Settings > MIDI.", isError: true);
            return;
        }

        if (ResolveMidiParameter(nodeId, processorIndex, parameterIndex) is not { } parameter)
        {
            SetStatus("That parameter cannot be MIDI-mapped.", isError: true);
            return;
        }

        _midiLearnTarget = new MidiLearnTarget(nodeId, processorIndex, parameterIndex);
        SetStatus($"Move a MIDI control or press a note to bind {parameter.Name}.");
        PublishGraph();
    }

    private void StartNodeMidiLearn(string nodeId, string target)
    {
        Volatile.Write(ref _midiTransportLearnAction, null);
        if (!_settings.MidiEnabled)
        {
            SetStatus("Enable MIDI input in Settings first.", isError: true);
            return;
        }

        if (!_midi.IsOpen)
        {
            SetStatus("No MIDI input is open. Check Settings > MIDI.", isError: true);
            return;
        }

        if (!IsNodeMidiTarget(nodeId, target))
        {
            SetStatus("That node control cannot be MIDI-mapped.", isError: true);
            return;
        }

        _midiLearnTarget = new MidiLearnTarget(nodeId, -1, -1, target);
        SetStatus($"Move a MIDI control or press a note to bind {target}.");
        PublishGraph();
    }

    private void ClearNodeMidiBinding(string nodeId, string target)
    {
        int removed = _midiBindings.RemoveAll(item =>
            item.NodeId == nodeId &&
            string.Equals(item.Target, target, StringComparison.Ordinal));
        if (_midiLearnTarget is { } current &&
            current.NodeId == nodeId &&
            string.Equals(current.Target, target, StringComparison.Ordinal))
        {
            _midiLearnTarget = null;
        }

        if (removed > 0)
        {
            SetStatus("MIDI binding cleared.");
            PublishGraph();
        }
    }

    private void ClearMidiBinding(string nodeId, int processorIndex, int parameterIndex)
    {
        int removed = _midiBindings.RemoveAll(item =>
            item.NodeId == nodeId &&
            string.Equals(item.Target, "parameter", StringComparison.Ordinal) &&
            item.ProcessorIndex == processorIndex &&
            item.ParameterIndex == parameterIndex);
        if (_midiLearnTarget is { } target &&
            target.NodeId == nodeId &&
            string.Equals(target.Target, "parameter", StringComparison.Ordinal) &&
            target.ProcessorIndex == processorIndex &&
            target.ParameterIndex == parameterIndex)
        {
            _midiLearnTarget = null;
        }

        if (removed > 0)
        {
            SetStatus("MIDI binding cleared.");
            PublishGraph();
        }
    }

    private string? MidiBindingLabel(string nodeId, int processorIndex, int parameterIndex) =>
        _midiBindings.FirstOrDefault(item =>
            item.NodeId == nodeId &&
            string.Equals(item.Target, "parameter", StringComparison.Ordinal) &&
            item.ProcessorIndex == processorIndex &&
            item.ParameterIndex == parameterIndex)?.Label;

    private bool IsMidiLearning(string nodeId, int processorIndex, int parameterIndex) =>
        _midiLearnTarget is { } target &&
        target.NodeId == nodeId &&
        string.Equals(target.Target, "parameter", StringComparison.Ordinal) &&
        target.ProcessorIndex == processorIndex &&
        target.ParameterIndex == parameterIndex;

    private string? NodeMidiBindingLabel(string nodeId, string target) =>
        _midiBindings.FirstOrDefault(item =>
            item.NodeId == nodeId &&
            string.Equals(item.Target, target, StringComparison.Ordinal))?.Label;

    private bool IsNodeMidiLearning(string nodeId, string target) =>
        _midiLearnTarget is { } current &&
        current.NodeId == nodeId &&
        string.Equals(current.Target, target, StringComparison.Ordinal);

    private void ClearMidiBindings()
    {
        _midiBindings.Clear();
        _midiLearnTarget = null;
        lock (_midiParameterLock)
        {
            _midiParameterChanges.Clear();
            _midiNodeStateChanges.Clear();
        }
    }

    private List<MidiBindingSnapshot> SnapshotMidiBindings(string nodeId) =>
        _midiBindings
            .Where(binding => string.Equals(binding.NodeId, nodeId, StringComparison.Ordinal))
            .Select(binding => new MidiBindingSnapshot(
                binding.Target,
                binding.ProcessorIndex,
                binding.ParameterIndex,
                binding.Channel,
                binding.Kind,
                binding.Number,
                binding.Min,
                binding.Max))
            .ToList();

    private void RestoreMidiBindingsForNode(
        NodeEntry entry,
        IReadOnlyList<MidiBindingSnapshot>? bindings)
    {
        _midiBindings.RemoveAll(binding => string.Equals(binding.NodeId, entry.Id, StringComparison.Ordinal));
        if (bindings == null)
        {
            return;
        }

        foreach (var binding in bindings)
        {
            _midiBindings.Add(new MidiBindingEntry
            {
                NodeId = entry.Id,
                Target = binding.Target,
                ProcessorIndex = binding.ProcessorIndex,
                ParameterIndex = binding.ParameterIndex,
                Channel = binding.Channel,
                Kind = binding.Kind,
                Number = binding.Number,
                Min = binding.Min,
                Max = binding.Max,
            });
        }
    }

    private void SaveMidiBindings(
        Preset preset,
        Dictionary<string, int> modifierIndex,
        Dictionary<string, int> sourceIndex,
        Dictionary<string, int> outputIndex)
    {
        foreach (var binding in _midiBindings)
        {
            var saved = new PresetMidiBinding
            {
                Target = binding.Target,
                ProcessorIndex = binding.ProcessorIndex,
                ParameterIndex = binding.ParameterIndex,
                Channel = binding.Channel,
                Kind = binding.Kind switch
                {
                    MidiInputKind.Note => "note",
                    MidiInputKind.PitchBend => "bend",
                    MidiInputKind.Nrpn => "nrpn",
                    _ => "cc",
                },
                Number = binding.Number,
                Min = binding.Min,
                Max = binding.Max,
            };

            if (string.Equals(binding.Target, "parameter", StringComparison.Ordinal))
            {
                if (!modifierIndex.TryGetValue(binding.NodeId, out int modifier))
                {
                    continue;
                }

                saved.ModifierIndex = modifier;
            }
            else if (sourceIndex.TryGetValue(binding.NodeId, out int source))
            {
                saved.SourceIndex = source;
            }
            else if (outputIndex.TryGetValue(binding.NodeId, out int output))
            {
                saved.OutputIndex = output;
            }
            else
            {
                continue;
            }

            preset.MidiBindings.Add(saved);
        }
    }

    private void RestoreMidiBindings(
        Preset preset,
        List<NodeEntry?> modifiers,
        List<NodeEntry?> sources,
        List<NodeEntry?> outputs)
    {
        foreach (var saved in preset.MidiBindings)
        {
            string target = string.IsNullOrWhiteSpace(saved.Target) ? "parameter" : saved.Target;
            MidiInputKind kind = saved.Kind switch
            {
                "note" => MidiInputKind.Note,
                "bend" => MidiInputKind.PitchBend,
                "nrpn" => MidiInputKind.Nrpn,
                _ => MidiInputKind.ControlChange,
            };
            if (!string.Equals(target, "parameter", StringComparison.Ordinal))
            {
                NodeEntry? node = target is "gain" or "mute"
                    ? saved.SourceIndex >= 0
                        ? Resolve(sources, saved.SourceIndex)
                        : Resolve(outputs, saved.OutputIndex)
                    : null;
                if (node == null || !IsNodeMidiTarget(node.Id, target))
                {
                    continue;
                }

                _midiBindings.Add(new MidiBindingEntry
                {
                    NodeId = node.Id,
                    Target = target,
                    Channel = MidiBindingChannel(saved.Channel),
                    Kind = kind,
                    Number = MidiBindingNumber(kind, saved.Number),
                    Min = 0f,
                    Max = target == "gain" ? 1.5f : 1f,
                });
                continue;
            }

            var modifier = Resolve(modifiers, saved.ModifierIndex);
            if (modifier == null ||
                saved.ProcessorIndex < 0 ||
                saved.ParameterIndex < 0 ||
                modifier.Modifier == null ||
                saved.ProcessorIndex >= modifier.Modifier.Processors.Count ||
                modifier.Modifier.Processors[saved.ProcessorIndex] is not IParameterizedProcessor parameterized ||
                saved.ParameterIndex >= parameterized.Parameters.Count)
            {
                continue;
            }

            var parameter = parameterized.Parameters[saved.ParameterIndex];
            float min = ClampMidiBound(saved.Min, parameter, isMin: true);
            float max = ClampMidiBound(saved.Max, parameter, isMin: false);
            if (min > max)
            {
                (min, max) = (max, min);
            }

            _midiBindings.Add(new MidiBindingEntry
            {
                NodeId = modifier.Id,
                ProcessorIndex = saved.ProcessorIndex,
                ParameterIndex = saved.ParameterIndex,
                Channel = MidiBindingChannel(saved.Channel),
                Kind = kind,
                Number = MidiBindingNumber(kind, saved.Number),
                Min = min,
                Max = max,
            });
        }
    }

    private static int MidiBindingChannel(int channel) =>
        channel is >= -1 and <= 15 ? channel : -1;

    private static int MidiBindingNumber(MidiInputKind kind, int number) => kind switch
    {
        MidiInputKind.Nrpn => Math.Clamp(number, 0, 16383),
        MidiInputKind.PitchBend => 0,
        _ => Math.Clamp(number, 0, 127),
    };

    private static float ClampMidiBound(float value, AudioParameter parameter, bool isMin)
    {
        float fallback = isMin ? parameter.Min : parameter.Max;
        return float.IsFinite(value) ? Math.Clamp(value, parameter.Min, parameter.Max) : fallback;
    }

    private void FlushMidiParameterChanges()
    {
        (string NodeId, int ProcessorIndex, int ParameterIndex)[] changes;
        string[] nodeStates;
        lock (_midiParameterLock)
        {
            changes = _midiParameterChanges.ToArray();
            _midiParameterChanges.Clear();
            nodeStates = _midiNodeStateChanges.ToArray();
            _midiNodeStateChanges.Clear();
        }

        if (changes.Length == 0 && nodeStates.Length == 0)
        {
            return;
        }

        for (int i = 0; i < changes.Length; i++)
        {
            var change = changes[i];
            PublishParameterChange(change.NodeId, change.ProcessorIndex, change.ParameterIndex);
        }

        // A mapped knob can send far faster than the 10 Hz telemetry tick. The
        // audio gain already changed; publish the display state once per tick.
        for (int i = 0; i < nodeStates.Length; i++)
        {
            PublishNodeState(nodeStates[i]);
        }
    }
}
