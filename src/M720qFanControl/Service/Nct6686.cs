using System.ComponentModel;
using System.Runtime.InteropServices;

namespace M720qFanControl.Service;

readonly record struct Sensors(double Cpu, double CpuHot, double Ambient, int Rpm, int DutyRaw, int ModeReg);

/// <summary>
/// NCT6686D access through PawnIO's LpcIO module. EC-space window at HWM base + 4/5/6
/// (page, index, data). Fan channel 1: manual bit 0x02 in 0x0A00, duty in 0x0A29.
///
/// Handshake (from btyufe/nec8mon, verified on an M720q):
///   0x0A01 &lt;- 0x80, wait 0x0CF8 ready; 0x0A00 |= 0x02; 0x0A29 &lt;- duty; 0x0A01 &lt;- 0x00 (lock manual)
///   release: 0x0A01 &lt;- 0x80; clear the bit; 0x0A29 &lt;- original; 0x0A01 &lt;- 0x40 (hand back to BIOS)
/// </summary>
sealed class Nct6686 : IDisposable
{
    const string Lib = @"C:\Program Files\PawnIO\PawnIOLib.dll";
    public static bool PawnIOInstalled => File.Exists(Lib);

    [DllImport(Lib)] static extern int pawnio_open(out IntPtr handle);
    [DllImport(Lib)] static extern int pawnio_load(IntPtr handle, byte[] blob, nuint size);
    [DllImport(Lib)]
    static extern int pawnio_execute(IntPtr handle, [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[] input, nuint inSize, ulong[] output, nuint outSize, out nuint returnSize);
    [DllImport(Lib)] static extern int pawnio_close(IntPtr handle);

    IntPtr _h;
    readonly IsaBusMutex _mutex = new();
    public int ChipId { get; }
    public int Base { get; }

    public Nct6686(string lpcModulePath)
    {
        Check(pawnio_open(out _h), "pawnio_open");
        var blob = File.ReadAllBytes(lpcModulePath);
        Check(pawnio_load(_h, blob, (nuint)blob.Length), "pawnio_load");
        using (Lock())
        {
            Exec("ioctl_select_slot", 0, 0);                    // slot 0 = config port 0x2E
            Exec("ioctl_pio_outb", 0, 0x2E, 0x87);
            Exec("ioctl_pio_outb", 0, 0x2E, 0x87);              // enter config mode
            try
            {
                ChipId = (SioRead(0x20) << 8) | SioRead(0x21);
                if ((ChipId & 0xFFF0) != 0xD440) throw new InvalidOperationException($"Not an NCT6686D (chip ID 0x{ChipId:X4})");
                int ldn = SioRead(0x07);
                Exec("ioctl_superio_outb", 0, 0x07, 0x0B);      // logical device 0x0B = hardware monitor
                Base = (SioRead(0x60) << 8) | SioRead(0x61);
                Exec("ioctl_find_bars", 0);
                Exec("ioctl_superio_outb", 0, 0x07, (ulong)ldn);
            }
            finally { Exec("ioctl_pio_outb", 0, 0x2E, 0xAA); }  // leave config mode
            if (Base < 0x100 || Base >= 0xFFF0) throw new InvalidOperationException($"Bad hardware monitor base 0x{Base:X4}");
            ClearAddr();
        }
    }

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new Win32Exception(hr, $"{what} failed: HRESULT 0x{hr:X8}");
    }

    ulong Exec(string fn, int outCount, params ulong[] input)
    {
        var output = new ulong[Math.Max(outCount, 1)];
        Check(pawnio_execute(_h, fn, input, (nuint)input.Length, output, (nuint)outCount, out _), fn);
        return output[0];
    }

    int SioRead(int reg) => (int)(Exec("ioctl_superio_inb", 1, (ulong)reg) & 0xFF);
    int PioIn(int port) => (int)(Exec("ioctl_pio_inb", 1, (ulong)port) & 0xFF);
    void PioOut(int port, int value) => Exec("ioctl_pio_outb", 0, (ulong)port, (ulong)(value & 0xFF));

    // ---------- EC space ----------
    void ClearAddr() => PioOut(Base + 4, 0xFF);

    void WaitIdle()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (PioIn(Base + 4) != 0xFF)
        {
            if (sw.ElapsedMilliseconds > 500) { ClearAddr(); throw new TimeoutException("EC window busy"); }
        }
    }

    void SetAddr(int a)
    {
        WaitIdle();
        PioOut(Base + 4, a >> 8);
        PioOut(Base + 5, a & 0xFF);
    }

    int ReadEc(int a)
    {
        SetAddr(a);
        try { return PioIn(Base + 6); } finally { ClearAddr(); }
    }

    void WriteEc(int a, int v)
    {
        SetAddr(a);
        try { PioOut(Base + 6, v); } finally { ClearAddr(); }
    }

    void OpenConfig()
    {
        WriteEc(0xA01, 0x80);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int st;
        do { Thread.Sleep(5); st = ReadEc(0xCF8); }
        while (sw.ElapsedMilliseconds < 1000 && !((st & 0x08) != 0 && (st & 0x10) == 0));
        Thread.Sleep(50);
    }

    double ReadTemp(int a)
    {
        int t = ReadEc(a);
        if (t > 127) t -= 256;
        return t + 0.5 * ((ReadEc(a + 1) >> 7) & 1);
    }

    // ---------- public operations (each takes the ISA bus mutex) ----------
    public IDisposable Lock() => _mutex.Acquire(TimeSpan.FromSeconds(2));

    public (int Mode, int Duty) ReadControl()
    {
        using (Lock()) return (ReadEc(0xA00), ReadEc(0xA29));
    }

    public Sensors ReadSensors()
    {
        using (Lock())
        {
            return new Sensors(
                Cpu: ReadTemp(0x100),
                CpuHot: ReadTemp(0x110),
                Ambient: ReadTemp(0x106),
                Rpm: (ReadEc(0x142) << 8) | ReadEc(0x143),
                DutyRaw: ReadEc(0x161),
                ModeReg: ReadEc(0xA00));
        }
    }

    public void SetManualDuty(int raw)
    {
        using (Lock())
        {
            OpenConfig();
            WriteEc(0xA00, ReadEc(0xA00) | 0x02);
            WriteEc(0xA29, Math.Clamp(raw, 0, 255));
            WriteEc(0xA01, 0x00);
            Thread.Sleep(50);
        }
    }

    /// <param name="force">Restore even if the bus mutex can't be taken; leaving the fan in manual mode is worse.</param>
    public void RestoreBios(int originalDuty, bool force, Action<string>? log = null)
    {
        IDisposable? held = null;
        try { held = Lock(); }
        catch when (force) { log?.Invoke("Restore: bus mutex unavailable, restoring without it"); }
        try
        {
            OpenConfig();
            WriteEc(0xA00, ReadEc(0xA00) & ~0x02);
            WriteEc(0xA29, originalDuty);
            WriteEc(0xA01, 0x40);
            Thread.Sleep(50);
        }
        finally { held?.Dispose(); }
    }

    public void Dispose()
    {
        if (_h != IntPtr.Zero) { pawnio_close(_h); _h = IntPtr.Zero; }
        _mutex.Dispose();
    }
}

/// <summary>
/// The ISA bus mutex shared with LibreHardwareMonitor, HWiNFO, FanControl and others. Created with
/// a DACL for SYSTEM and Administrators so elevated monitoring tools can still open it while
/// standard users can't hold it.
/// </summary>
sealed class IsaBusMutex : IDisposable
{
    const string Name = @"Global\Access_ISABUS.HTP.Method";
    const uint SYNCHRONIZE = 0x00100000, MUTEX_MODIFY_STATE = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr sd, IntPtr size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateMutexW(ref SECURITY_ATTRIBUTES sa, bool initialOwner, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenMutexW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

    readonly Mutex _mutex;

    public IsaBusMutex()
    {
        IntPtr handle = IntPtr.Zero;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW("D:(A;;GA;;;SY)(A;;GA;;;BA)", 1, out var sd, IntPtr.Zero))
        {
            try
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
                handle = CreateMutexW(ref sa, false, Name);
            }
            finally { LocalFree(sd); }
        }
        if (handle == IntPtr.Zero) handle = OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, false, Name);
        if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Can't open the ISA bus mutex");
        _mutex = new Mutex(false);
        _mutex.SafeWaitHandle.Dispose();
        _mutex.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle, ownsHandle: true);
    }

    public IDisposable Acquire(TimeSpan timeout)
    {
        bool ok;
        try { ok = _mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { ok = true; }
        if (!ok) throw new TimeoutException("ISA bus mutex busy");
        return new Releaser(_mutex);
    }

    sealed class Releaser(Mutex m) : IDisposable
    {
        bool _done;
        public void Dispose() { if (!_done) { _done = true; m.ReleaseMutex(); } }
    }

    public void Dispose() => _mutex.Dispose();
}
