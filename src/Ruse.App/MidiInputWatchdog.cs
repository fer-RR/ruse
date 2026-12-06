using System.Windows.Threading;
using Ruse.App.Audio;
using Ruse.App.Diagnostics;

namespace Ruse.App;

/// <summary>
/// Keeps one MIDI input open, publishes device-list changes, and retries a
/// disconnected or failed device with a widening backoff.
/// </summary>
internal sealed class MidiInputWatchdog : IDisposable
{
    private readonly MidiInputManager _input = new();
    private readonly Dispatcher _dispatcher;
    private readonly Func<string?> _deviceName;
    private readonly Func<bool> _canRun;
    private readonly Action _changed;
    private readonly Action<string, bool>? _status;
    private readonly Action? _disconnected;
    private readonly string _label;
    private string _deviceSignature = "";
    private int _monitorBusy;
    private bool _deviceWasAvailable = true;
    private int _openFailures;
    private long _openRetryAtTicks;
    private int _disposed;

    public MidiInputWatchdog(
        Dispatcher dispatcher,
        Func<string?> deviceName,
        Func<bool> canRun,
        Action changed,
        Action<string, bool>? status,
        string label,
        Action? disconnected = null)
    {
        _dispatcher = dispatcher;
        _deviceName = deviceName;
        _canRun = canRun;
        _changed = changed;
        _status = status;
        _disconnected = disconnected;
        _label = label;
    }

    public MidiInputManager Input => _input;

    public void RefreshDevices() => _input.RefreshDevices();

    public async Task ConfigureAsync(bool refreshDevices = true)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string? deviceName = DesiredDevice();
        if (deviceName == null)
        {
            await _input.CloseAsync().ConfigureAwait(true);
            _input.ClearError();
            _deviceWasAvailable = true;
            _openFailures = 0;
            _openRetryAtTicks = 0;
            _changed();
            return;
        }

        if (refreshDevices)
        {
            await Task.Run(_input.RefreshDevices).ConfigureAwait(true);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            !string.Equals(DesiredDevice(), deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await OpenAsync(deviceName).ConfigureAwait(true);
    }

    public void Monitor()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.Exchange(ref _monitorBusy, 1) != 0)
        {
            return;
        }

        string? deviceName = DesiredDevice();
        if (deviceName == null)
        {
            Interlocked.Exchange(ref _monitorBusy, 0);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _input.RefreshDevices();
                string signature = string.Join("|", _input.Devices.Select(device => device.Name));
                bool available = _input.Devices.Any(device =>
                    string.Equals(device.Name, deviceName, StringComparison.OrdinalIgnoreCase));
                try
                {
                    _ = _dispatcher.BeginInvoke(new Action(() =>
                        ApplyMonitor(deviceName, signature, available)));
                }
                catch
                {
                }
            }
            catch (Exception ex)
            {
                AppLog.Warning($"{_label} monitor failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _monitorBusy, 0);
            }
        });
    }

    private void ApplyMonitor(string deviceName, string signature, bool available)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            !string.Equals(DesiredDevice(), deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!string.Equals(signature, _deviceSignature, StringComparison.Ordinal))
        {
            _deviceSignature = signature;
            _changed();
        }

        if (!available)
        {
            if (_deviceWasAvailable)
            {
                _deviceWasAvailable = false;
                _openFailures = 0;
                _openRetryAtTicks = 0;
                _ = CloseAsync(deviceName);
            }

            return;
        }

        if (_deviceWasAvailable || Environment.TickCount64 < _openRetryAtTicks)
        {
            return;
        }

        _deviceWasAvailable = true;
        _ = OpenAsync(deviceName);
    }

    private async Task OpenAsync(string deviceName)
    {
        try
        {
            await _input.OpenAsync(deviceName).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Could not open {_label}: " + ex.Message);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            !string.Equals(DesiredDevice(), deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_input.IsOpen)
        {
            _deviceWasAvailable = true;
            _openFailures = 0;
            _openRetryAtTicks = 0;
            _status?.Invoke($"{_label} '{deviceName}' connected.", false);
        }
        else
        {
            // Let the monitor retry after the backoff instead of treating the
            // device as connected just because it is present in the list.
            _deviceWasAvailable = false;
            _openFailures = Math.Min(_openFailures + 1, 6);
            long backoffMs = Math.Min(60_000L, 5_000L << Math.Min(_openFailures - 1, 4));
            _openRetryAtTicks = Environment.TickCount64 + backoffMs;
            _status?.Invoke($"Could not open {_label} '{deviceName}'. Retrying.", true);
        }

        _changed();
    }

    private async Task CloseAsync(string deviceName)
    {
        _disconnected?.Invoke();
        try
        {
            await _input.CloseAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warning($"Could not close {_label}: " + ex.Message);
        }

        if (Volatile.Read(ref _disposed) != 0 ||
            _input.IsOpen ||
            !string.Equals(DesiredDevice(), deviceName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _input.SetError($"{_label} '{deviceName}' disconnected.");
        _status?.Invoke($"{_label} '{deviceName}' disconnected.", true);
        _changed();
    }

    private string? DesiredDevice()
    {
        if (!_canRun())
        {
            return null;
        }

        string name = _deviceName() ?? "";
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _input.Dispose();
    }
}
