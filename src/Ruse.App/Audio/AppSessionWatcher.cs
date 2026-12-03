using NAudio.CoreAudioApi;
using Ruse.App.Diagnostics;

namespace Ruse.App.Audio;

/// <summary>
/// Watches for new Core Audio sessions on every active render endpoint and
/// reports the owning process immediately. This is an event-driven fast path for
/// per-application capture; the controller still keeps a short process-name
/// watch for the window between a process starting and its audio session being
/// created.
/// </summary>
internal sealed class AppSessionWatcher : IDisposable
{
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly AudioSessionManager.SessionCreatedDelegate _sessionCreatedHandler;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _refresh = true;

    public AppSessionWatcher()
    {
        _sessionCreatedHandler = (_, session) => OnSessionCreated(session);
    }

    /// <summary>Raised with the process ID of a newly created audio session.</summary>
    public event Action<uint>? SessionCreated;

    public void Start()
    {
        if (_thread != null)
        {
            return;
        }

        _running = true;
        _refresh = true;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Ruse.AppSessionWatcher",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Re-enumerates render endpoints after a device change.</summary>
    public void RequestRefresh()
    {
        _refresh = true;
        _wake.Set();
    }

    private void Run()
    {
        while (_running)
        {
            if (_refresh)
            {
                _refresh = false;
                RebuildSubscriptions();
            }

            if (!_running)
            {
                break;
            }

            // Device notifications normally trigger an immediate refresh. The
            // timeout is a safety net for a missed notification, not a session
            // poll: it only re-enumerates render endpoints.
            if (!_wake.WaitOne(TimeSpan.FromSeconds(30)))
            {
                _refresh = true;
            }
        }

        DisposeSubscriptions();
    }

    private void RebuildSubscriptions()
    {
        DisposeSubscriptions();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                AudioSessionManager? manager = null;
                try
                {
                    manager = device.AudioSessionManager;
                    manager.OnSessionCreated += _sessionCreatedHandler;
                    lock (_gate)
                    {
                        _subscriptions.Add(new Subscription(device, manager));
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warning("Audio session watch failed for a render endpoint: " + ex.Message);
                    if (manager != null)
                    {
                        try { manager.OnSessionCreated -= _sessionCreatedHandler; } catch { }
                        try { manager.Dispose(); } catch { }
                    }

                    try { device.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warning("Audio session watch could not enumerate render devices: " + ex.Message);
        }
    }

    private void OnSessionCreated(object? session)
    {
        if (session is not AudioSessionControl control)
        {
            return;
        }

        try
        {
            uint processId = control.GetProcessID;
            if (processId == 0 || processId == (uint)Environment.ProcessId)
            {
                return;
            }

            SessionCreated?.Invoke(processId);
        }
        catch
        {
            // A session can disappear while it is being reported.
        }
        finally
        {
            try { control.Dispose(); } catch { }
        }
    }

    private void DisposeSubscriptions()
    {
        Subscription[] subscriptions;
        lock (_gate)
        {
            subscriptions = _subscriptions.ToArray();
            _subscriptions.Clear();
        }

        for (int i = 0; i < subscriptions.Length; i++)
        {
            subscriptions[i].Dispose(_sessionCreatedHandler);
        }
    }

    public void Dispose()
    {
        if (!_running && _thread == null)
        {
            return;
        }

        _running = false;
        _wake.Set();
        Thread? thread = _thread;
        _thread = null;
        bool joined = true;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { joined = thread.Join(3000); } catch { joined = false; }
        }

        if (joined)
        {
            DisposeSubscriptions();
            _wake.Dispose();
        }
    }

    private sealed class Subscription
    {
        private readonly MMDevice _device;
        private readonly AudioSessionManager _manager;

        public Subscription(MMDevice device, AudioSessionManager manager)
        {
            _device = device;
            _manager = manager;
        }

        public void Dispose(
            AudioSessionManager.SessionCreatedDelegate handler)
        {
            try { _manager.OnSessionCreated -= handler; } catch { }
            try { _manager.Dispose(); } catch { }
            try { _device.Dispose(); } catch { }
        }
    }
}
