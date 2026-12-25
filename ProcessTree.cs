using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyDot;

// Finds the descendants of a process (used to size the Copilot runtime child of the node host).
/// <summary>Process-tree queries based on a Toolhelp snapshot.</summary>
internal static class ProcessTree
{
    /// <summary>Process ids of all descendants of <paramref name="rootPid"/>, from a current process snapshot.</summary>
    public static List<int> Descendants(int rootPid) => Descendants(rootPid, Snapshot());

    // Pure: parent map entries are (pid, parentPid).
    internal static List<int> Descendants(int rootPid, IReadOnlyList<(int Pid, int Parent)> all)
    {
        var found = new List<int>();
        var queue = new Queue<int>(); queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var (pid, p) in all)
                if (p == parent && pid != rootPid && !found.Contains(pid)) { found.Add(pid); queue.Enqueue(pid); }
        }
        return found;
    }

    /// <summary>Working set in MB of matching descendants (see <see cref="DescendantMemory"/>).</summary>
    public static double DescendantMemoryMb(int rootPid, string namePrefix) => DescendantMemory(rootPid, namePrefix).WorkingSetMb;

    /// <summary>Count, working set (MB) and private bytes (MB) of descendants whose process name starts with <paramref name="namePrefix"/> (case-insensitive); processes that cannot be read are skipped.</summary>
    public static (int Count, double WorkingSetMb, double PrivateMb) DescendantMemory(int rootPid, string namePrefix)
    {
        double ws = 0, priv = 0; var count = 0;
        foreach (var pid in Descendants(rootPid))
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.ProcessName.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase)) continue;
                count++; ws += p.WorkingSet64 / 1048576.0; priv += p.PrivateMemorySize64 / 1048576.0;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException) { }
        }
        return (count, Math.Round(ws, 1), Math.Round(priv, 1));
    }

    private static List<(int, int)> Snapshot()
    {
        var list = new List<(int, int)>();
        var handle = CreateToolhelp32Snapshot(2, 0);
        if (handle == new IntPtr(-1)) return list;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32First(handle, ref entry); ok; ok = Process32Next(handle, ref entry))
                list.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
        }
        finally { CloseHandle(handle); }
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
