using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MyDot;

// Win32 interop helpers: a global hotkey window and a job object that kills child processes with the app.
/// <summary>Message-only native window that registers a system-wide hotkey and raises <see cref="Pressed"/> on the UI thread's message loop.</summary>
internal sealed class HotKey : NativeWindow, IDisposable
{
    private readonly int id;
    /// <summary>Raised when the registered hotkey is pressed.</summary>
    public event Action? Pressed;
    public HotKey(int id = 0x4D44) { this.id = id; CreateHandle(new CreateParams()); }
    /// <summary>Replaces any current registration with the given modifier flags and virtual key (MOD_NOREPEAT is added); throws Win32Exception if the combination is taken.</summary>
    public void Register(uint modifiers, uint key)
    {
        UnregisterHotKey(Handle, id);
        if (!RegisterHotKey(Handle, id, modifiers | 0x4000, key))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Hotkey is unavailable. Choose a different shortcut in Settings.");
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == id) Pressed?.Invoke();
        base.WndProc(ref m);
    }
    public void Dispose() { UnregisterHotKey(Handle, id); DestroyHandle(); }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}

/// <summary>Windows job object configured to kill all assigned processes when the job handle closes (kill-on-close).</summary>
internal sealed class ChildProcessJob : IDisposable
{
    private IntPtr handle;
    public ChildProcessJob()
    {
        handle = CreateJobObject(IntPtr.Zero, null);
        if (handle == IntPtr.Zero) throw new Win32Exception();
        var limits = new ExtendedLimitInformation();
        limits.BasicLimitInformation.LimitFlags = 0x2000;
        if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            throw new Win32Exception();
    }
    /// <summary>Adds the process (and its future children) to the job; throws Win32Exception on failure.</summary>
    public void Attach(System.Diagnostics.Process process)
    {
        if (!AssignProcessToJobObject(handle, process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not contain the worker process tree.");
    }
    public void Dispose()
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
        handle = IntPtr.Zero;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong A, B, C, D, E, F; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int type, ref ExtendedLimitInformation info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
