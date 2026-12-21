using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.CoreAudioApi;

namespace Notch.Services;

/// <summary>
/// Klavyedeki ses tuslarini (ac / kis / sessiz) Windows'tan once yakalar ve sesi kendisi degistirir.
/// Windows tusu hic gormedigi icin kendi ses kutusunu (OSD) gostermez; yalnizca notch'un gostergesi cikar.
/// Kanca yalnizca Enabled iken kurulur ve kendi mesaj dongusu olan ayri bir is parcaciginda calisir:
/// arayuz is parcacigi takilsa bile sistemdeki tus basislari gecikmez, Windows da kancayi dusurmez.
/// </summary>
public sealed class VolumeKeyHook : IDisposable
{
    const uint WM_QUIT = 0x12;
    const uint WM_APPLY = 0x8001; // WM_APP + 1: kancadan is parcacigina "bu tusu uygula" mesaji

    // Ses degistirilemezse tus Windows'a geri gonderilir; bu isaretli tuslari kanca yutmaz
    static readonly UIntPtr PassMark = new(0x4E4F5443); // "NOTC"
    const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2;
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    const int WH_KEYBOARD_LL = 13;
    const int WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    const uint VK_MUTE = 0xAD, VK_DOWN = 0xAE, VK_UP = 0xAF;
    const float Step = 0.02f; // Windows ile ayni adim

    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string? name);

    readonly LowLevelKeyboardProc _proc;   // GC toplamasin diye alanda tutulur
    MMDeviceEnumerator? _enum;             // kanca is parcaciginda olusturulur ve kullanilir
    IntPtr _hook;
    Thread? _thread;
    uint _threadId;
    bool _installed, _enabled;

    /// <summary>Ses tuslarini yakala. Kapaliyken kanca hic kurulu degildir.</summary>
    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; if (_installed) Sync(); }
    }

    // Teshis: %AppData%\Notch\debug-keys dosyasi varsa ses olaylari keys.log'a yazilir
    static readonly string DebugFlag = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Notch", "debug-keys");
    static readonly string DebugLog = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Notch", "keys.log");
    public static readonly bool DebugOn = System.IO.File.Exists(DebugFlag);
    public static void Log(string line)
    {
        if (!DebugOn) return;
        try { System.IO.File.AppendAllText(DebugLog, $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n"); } catch { }
    }

    public VolumeKeyHook() => _proc = HookProc;

    public void Install()
    {
        _installed = true;
        Sync();
    }

    bool _running; // is parcacigi istenmis ve WM_QUIT gonderilmemis

    void Sync()
    {
        if (_enabled && !_running) Start();
        else if (!_enabled && _running) Stop();
    }

    void Start()
    {
        // Onceki is parcacigi hala kapaniyorsa bitmesini bekle: iki kanca ayni anda kurulmasin
        if (_thread != null)
        {
            if (!_thread.Join(5000)) return;
            _thread = null;
        }
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // mesaj kuyrugunu olustur (WM_QUIT alinabilsin)
            _threadId = GetCurrentThreadId();
            try { _enum = new MMDeviceEnumerator(); } catch { }
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            ready.Set();
            // Ses degisikligi kancanin icinde degil burada yapilir: kanca hemen doner, Windows'un
            // kanca zaman asimina takilip kancanin sessizce kaldirilmasi riski kalmaz
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                if (msg.message == WM_APPLY) Handle((uint)msg.wParam.ToInt64());
            if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
            _enum?.Dispose();
            _enum = null;
        })
        { IsBackground = true, Name = "Notch volume keys" };
        _thread.Start();
        ready.Wait(2000);
        _running = true;
    }

    void Stop()
    {
        _running = false;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _threadId = 0;
        // Zaman asiminda referans tutulur; Start onu bitmesini bekler
        if (_thread != null && _thread.Join(2000)) _thread = null;
    }

    IntPtr HookProc(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0 && Enabled)
        {
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
            bool volumeKey = kb.vkCode is VK_MUTE or VK_DOWN or VK_UP;
            // Not: Bazi klavyeler ses tuslarini kendi yazilimlari uzerinden "yapay" (injected) olarak
            // gonderir (or. SteelSeries GG). Bu yuzden yapay tuslar da yakalanir.
            if (volumeKey && kb.extra != PassMark)
            {
                Log($"TUS vk=0x{kb.vkCode:X2} msg=0x{w.ToInt32():X} flags=0x{kb.flags:X} YAKALANDI");
                int msg = w.ToInt32();
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                    PostThreadMessage(GetCurrentThreadId(), WM_APPLY, new IntPtr(kb.vkCode), IntPtr.Zero);
                return new IntPtr(1); // tusu yut: Windows ses kutusu acilmaz
            }
        }
        return CallNextHookEx(_hook, code, w, l);
    }

    /// <summary>Kanca is parcaciginda calisir. Ses degistirilemezse tus Windows'a birakilir.</summary>
    void Handle(uint vk)
    {
        if (TryApply(vk)) return;
        // Uykudan donus, ses servisinin yeniden baslamasi veya Sonar'in cihazlari yeniden kurmasi
        // eski enumerator'u bozar: yenisini olusturup bir kez daha dene
        Log("SES UYGULANAMADI, cihaz listesi yenileniyor");
        try { _enum?.Dispose(); } catch { }
        try { _enum = new MMDeviceEnumerator(); } catch { _enum = null; }
        if (TryApply(vk)) return;
        // Yine olmadi: tusu Windows'a gonder, ses en azindan degissin (Windows kutusu acilir)
        Log("SES UYGULANAMADI, tus Windows'a birakildi");
        keybd_event((byte)vk, 0, KEYEVENTF_EXTENDEDKEY, PassMark);
        keybd_event((byte)vk, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, PassMark);
    }

    bool TryApply(uint vk)
    {
        try
        {
            if (_enum == null) return false;
            using var dev = _enum.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var v = dev.AudioEndpointVolume;
            if (vk == VK_MUTE) { v.Mute = !v.Mute; return true; }
            float cur = v.MasterVolumeLevelScalar;
            float next = vk == VK_UP ? cur + Step : cur - Step;
            next = MathF.Round(Math.Clamp(next, 0f, 1f) * 50f) / 50f; // %2'lik adimlara oturt
            v.MasterVolumeLevelScalar = next;
            if (vk == VK_UP && v.Mute) v.Mute = false; // Windows gibi: sesi acmak sessizi kaldirir
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        _installed = false;
        if (_running) Stop();
    }
}
