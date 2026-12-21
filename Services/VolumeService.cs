using System;
using System.Collections.Generic;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Notch.Services;

/// <summary>
/// Tum aktif ses cikis cihazlarinin Windows ses seviyesini olay tabanli izler.
/// Hoparlor topuzu (orn. Logi Z407) cihazin Windows sesini degistirdigi icin aninda yakalanir.
/// </summary>
public sealed class VolumeService : IMMNotificationClient, IDisposable
{
    public event Action<string, int, bool>? Changed;        // ad, %, sessiz
    public event Action<string>? DefaultDeviceChanged;       // yeni varsayilan cihazin adi

    readonly Dispatcher _ui;
    MMDeviceEnumerator _enum = new();
    readonly List<(MMDevice Dev, AudioEndpointVolumeNotificationDelegate Handler)> _subs = new();
    readonly DispatcherTimer _resubscribe, _rebuild, _serviceWatch;
    string? _lastDefaultId;
    uint _audioPid;
    bool _disposed;

    public VolumeService(Dispatcher ui)
    {
        _ui = ui;
        _resubscribe = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(600) };
        _resubscribe.Tick += (_, _) =>
        {
            _resubscribe.Stop();
            Subscribe();
        };
        // Uykudan donuste cihazlar birkac saniyede geri gelir: biraz bekleyip her seyi bastan kur
        _rebuild = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(3) };
        _rebuild.Tick += (_, _) =>
        {
            _rebuild.Stop();
            Rebuild();
        };
        // Windows ses servisi yeniden baslarsa eski abonelikler ve bildirim kaydi olur, olay gelmez.
        // Servisin islem kimligi degistiyse yeniden basladi demektir.
        _serviceWatch = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromSeconds(5) };
        _serviceWatch.Tick += (_, _) =>
        {
            uint pid = AudioServicePid();
            if (pid == 0 || pid == _audioPid) return;
            bool restarted = _audioPid != 0;
            _audioPid = pid;
            if (restarted) { VolumeKeyHook.Log("SES SERVISI YENIDEN BASLADI"); _rebuild.Stop(); _rebuild.Start(); }
        };
    }

    public void Start()
    {
        Register();
        _audioPid = AudioServicePid();
        _serviceWatch.Start();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    void Register()
    {
        Subscribe();
        try { _lastDefaultId = _enum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID; } catch { }
        try { _enum.RegisterEndpointNotificationCallback(this); } catch { }
    }

    /// <summary>Enumerator, bildirim kaydi ve cihaz aboneliklerini sifirdan kurar.</summary>
    void Rebuild()
    {
        if (_disposed) return;
        VolumeKeyHook.Log("SES ABONELIKLERI YENILENIYOR");
        try { _enum.UnregisterEndpointNotificationCallback(this); } catch { }
        Unsubscribe();
        try { _enum.Dispose(); } catch { }
        try { _enum = new MMDeviceEnumerator(); } catch { return; }
        Register();
    }

    void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        _ui.BeginInvoke(() => { _rebuild.Stop(); _rebuild.Start(); });
    }

    // ---- Windows ses servisinin (Audiosrv) islem kimligi ----
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct SERVICE_STATUS_PROCESS
    {
        public uint Type, State, ControlsAccepted, Win32ExitCode, ServiceExitCode, CheckPoint, WaitHint, ProcessId, Flags;
    }
    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr OpenSCManager(string? machine, string? db, uint access);
    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr OpenService(IntPtr scm, string name, uint access);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    static extern bool QueryServiceStatusEx(IntPtr svc, int level, out SERVICE_STATUS_PROCESS buf, int size, out int needed);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr h);

    static uint AudioServicePid()
    {
        IntPtr scm = OpenSCManager(null, null, 0x1 /* SC_MANAGER_CONNECT */);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            IntPtr svc = OpenService(scm, "Audiosrv", 0x4 /* SERVICE_QUERY_STATUS */);
            if (svc == IntPtr.Zero) return 0;
            try
            {
                int size = System.Runtime.InteropServices.Marshal.SizeOf<SERVICE_STATUS_PROCESS>();
                return QueryServiceStatusEx(svc, 0 /* SC_STATUS_PROCESS_INFO */, out var st, size, out _) ? st.ProcessId : 0;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    void Subscribe()
    {
        Unsubscribe();
        foreach (var dev in _enum.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            try
            {
                var name = PrettyName(dev.FriendlyName);
                var vol = dev.AudioEndpointVolume;
                int lastV = (int)Math.Round(vol.MasterVolumeLevelScalar * 100);
                bool lastM = vol.Mute;
                AudioEndpointVolumeNotificationDelegate h = d =>
                {
                    int v = (int)Math.Round(d.MasterVolume * 100);
                    if (v == lastV && d.Muted == lastM) return;
                    lastV = v; lastM = d.Muted;
                    Changed?.Invoke(name, v, d.Muted);
                };
                vol.OnVolumeNotification += h;
                _subs.Add((dev, h));
            }
            catch { /* erisilemeyen cihazi atla */ }
        }
    }

    void Unsubscribe()
    {
        foreach (var (dev, h) in _subs)
        {
            try { dev.AudioEndpointVolume.OnVolumeNotification -= h; dev.Dispose(); } catch { }
        }
        _subs.Clear();
    }

    public static string PrettyName(string n)
    {
        const string sonar = "SteelSeries Sonar - ";
        int p = n.IndexOf(" (", StringComparison.Ordinal);
        string outer = p > 0 ? n[..p] : n;
        if (outer.StartsWith(sonar, StringComparison.Ordinal))
            return "Sonar · " + outer[sonar.Length..].Replace("Gaming", "Game");
        if (p > 0 && n.EndsWith(')')) return n[(p + 2)..^1];
        return n;
    }

    void QueueResubscribe() => _ui.BeginInvoke(() => { _resubscribe.Stop(); _resubscribe.Start(); });

    // IMMNotificationClient
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => QueueResubscribe();
    public void OnDeviceAdded(string pwstrDeviceId) => QueueResubscribe();
    public void OnDeviceRemoved(string deviceId) => QueueResubscribe();
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow != DataFlow.Render || role != Role.Multimedia || defaultDeviceId == _lastDefaultId) return;
        _lastDefaultId = defaultDeviceId;
        _ui.BeginInvoke(() =>
        {
            try
            {
                using var d = _enum.GetDevice(defaultDeviceId);
                DefaultDeviceChanged?.Invoke(PrettyName(d.FriendlyName));
            }
            catch { }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _serviceWatch.Stop();
        _rebuild.Stop();
        _resubscribe.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        try { _enum.UnregisterEndpointNotificationCallback(this); } catch { }
        Unsubscribe();
        _enum.Dispose();
    }
}
