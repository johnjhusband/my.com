// Meeting detection (Teams/Zoom/Webex) and the policy that decides whether listening continues during a meeting.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using NAudio.CoreAudioApi;

namespace MyDot;

/// <summary>Whether a meeting app's recording or transcription is known to be on.</summary>
internal enum RecordingState { Unknown, On, NotObserved }

/// <summary>A detected (or absent) meeting, the app name, its recording state and a human-readable evidence string.</summary>
internal sealed record MeetingSignal(bool Detected, string App, RecordingState Recording, string Evidence)
{
    /// <summary>The "no meeting" signal.</summary>
    public static readonly MeetingSignal None = new(false, "", RecordingState.Unknown, "no meeting app has an active microphone session");
}

/// <summary>Whether to keep listening and why.</summary>
internal sealed record MeetingDecision(bool Listen, string Reason);

// What listening does while a meeting is detected. Pure and self-tested.
/// <summary>Maps a meeting policy and signal to a listen/private decision.</summary>
internal static class MeetingPolicy
{
    /// <summary>Listens when no meeting is detected; in Follow mode, listens only if the meeting's recording or transcription is known to be on.</summary>
    public static MeetingDecision Decide(MeetingPolicyMode mode, MeetingSignal signal)
    {
        if (!signal.Detected) return new(true, "no meeting detected");
        return mode switch
        {
            MeetingPolicyMode.AlwaysListen => new(true, "policy: always listen in meetings"),
            MeetingPolicyMode.AlwaysPrivate => new(false, "policy: always private in meetings"),
            _ => signal.Recording == RecordingState.On
                ? new(true, "meeting recording or transcription is on")
                : new(false, signal.Recording == RecordingState.Unknown ? "meeting state cannot be determined, so private" : "meeting recording or transcription is not on, so private")
        };
    }
}

// Debounces the meeting decision: going private is immediate, going back to listening needs two consecutive allowed polls.
/// <summary>Debounces meeting decisions: private takes effect at once, returning to listening needs two consecutive allowed polls. Not thread-safe.</summary>
internal sealed class MeetingGate
{
    private int allowedPolls;
    /// <summary>True while listening is held private by the gate.</summary>
    public bool Private { get; private set; }
    /// <summary>Feeds one poll result and returns the resulting <see cref="Private"/> state.</summary>
    public bool Update(bool allowed)
    {
        if (!allowed) { allowedPolls = 0; Private = true; }
        else if (Private && ++allowedPolls >= 2) Private = false;
        return Private;
    }
}

// Detects a Teams/Zoom/Webex call from an ACTIVE capture audio session owned by the meeting app, and reads Teams'
// own recording/transcription banners with read-only UI Automation limited to the Teams windows (no screenshots).
/// <summary>Source of the latest meeting signal.</summary>
internal interface IMeetingProbe { MeetingSignal Current { get; } }

/// <summary>Polls every 5 seconds on a background thread and publishes the latest <see cref="MeetingSignal"/>; dispose to stop it.</summary>
internal sealed class MeetingMonitor : IMeetingProbe, IDisposable
{
    private static readonly Dictionary<string, string> Apps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ms-teams"] = "Teams", ["teams"] = "Teams", ["zoom"] = "Zoom", ["webex"] = "Webex", ["webexmta"] = "Webex", ["ciscocollabhost"] = "Webex"
    };
    private static readonly Regex RecordingOn = new(@"recording (has )?started|recording in progress|this meeting is being recorded|is recording|meeting is being recorded|stop recording|transcription (has )?started|transcription in progress|stop transcription|being transcribed|transcribing", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RecordingStopped = new(@"recording (has )?stopped|transcription (has )?stopped|recording ended|no longer (being )?recorded", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly CancellationTokenSource cancel = new();
    private readonly Thread thread;
    private volatile MeetingSignal current = MeetingSignal.None;
    private bool stickyOn;
    /// <summary>The most recent probe result.</summary>
    public MeetingSignal Current => current;

    /// <summary>Starts the polling thread.</summary>
    public MeetingMonitor()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "myDot meeting monitor", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    private void Loop()
    {
        while (!cancel.IsCancellationRequested)
        {
            try { current = Probe(ref stickyOn); }
            catch (Exception error) { current = new MeetingSignal(false, "", RecordingState.Unknown, "probe error: " + error.GetType().Name); }
            cancel.Token.WaitHandle.WaitOne(5000);
        }
    }

    public void Dispose() { cancel.Cancel(); thread.Join(3000); cancel.Dispose(); }

    // One detection cycle.
    public static MeetingSignal Probe(ref bool stickyOn)
    {
        var apps = ActiveCaptureApps();
        if (apps.Count == 0) { stickyOn = false; return MeetingSignal.None; }
        var app = apps.Contains("Teams") ? "Teams" : apps.First();
        if (app != "Teams")
        {
            stickyOn = false;
            return new MeetingSignal(true, app, RecordingState.Unknown, $"{app} has an active microphone session; its recording state is not readable by myDot");
        }
        var hits = new List<string>();
        var examined = ScanTeamsWindows(hits, out var stopped, out var note);
        if (hits.Count > 0 && !stopped) stickyOn = true;
        if (stopped) stickyOn = false;
        if (stickyOn)
            return new MeetingSignal(true, app, RecordingState.On, "Teams banner text: " + (hits.Count > 0 ? hits[0] : "seen earlier in this call"));
        return new MeetingSignal(true, app, examined > 0 ? RecordingState.NotObserved : RecordingState.Unknown,
            examined > 0 ? $"Teams call active; no recording/transcription indicator among {examined} UI elements read" + (stopped ? " (a stop notice was seen)" : "") : "Teams call active; " + note);
    }

    private static HashSet<string> ActiveCaptureApps()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var self = Environment.ProcessId;
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                        var pid = (int)session.GetProcessID;
                        if (pid == self || pid == 0) continue;
                        var app = AppOf(pid);
                        if (app != null) found.Add(app);
                    }
                }
                catch (Exception) { /* a device without session access is skipped */ }
            }
        }
        return found;
    }

    // Maps the process, or one of its ancestors (Teams' audio runs in a WebView2 child), to a meeting app.
    private static string? AppOf(int pid)
    {
        for (var depth = 0; depth < 6 && pid > 4; depth++)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (Apps.TryGetValue(process.ProcessName, out var app)) return app;
                pid = ParentOf(process);
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException) { return null; }
                    }
                    return null;
    }

    private static int ParentOf(Process process)
    {
        var info = new BasicInformation();
        return NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<BasicInformation>(), out _) == 0 ? (int)info.Parent : 0;
    }

    /// <summary>Scans Teams windows with read-only UI Automation (bounded to about 4000 elements or 2.5 s) for recording/transcription banners; returns the number of elements examined.</summary>
    internal static int ScanTeamsWindows(List<string> hits, out bool stopped, out string note)
    {
        stopped = false; note = "no Teams window was readable";
        var all = Process.GetProcesses();
        HashSet<int> pids;
        try { pids = all.Where(p => Apps.TryGetValue(SafeName(p), out var a) && a == "Teams").Select(p => p.Id).ToHashSet(); }
        finally { foreach (var p in all) p.Dispose(); }
        var windows = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && GetWindowTextLength(h) > 0) { GetWindowThreadProcessId(h, out var pid); if (pids.Contains((int)pid)) windows.Add(h); }
            return true;
        }, IntPtr.Zero);
        if (windows.Count == 0) return 0;
        var deadline = Stopwatch.StartNew();
        var examined = 0;
        foreach (var handle in windows)
        {
            if (deadline.ElapsedMilliseconds > 2500) break;
            try
            {
                var root = AutomationElement.FromHandle(handle);
                var walker = TreeWalker.ControlViewWalker;
                var queue = new Queue<AutomationElement>();
                queue.Enqueue(root);
                while (queue.Count > 0 && examined < 4000 && deadline.ElapsedMilliseconds < 2500)
                {
                    var element = queue.Dequeue();
                    examined++;
                    string name;
                    try { name = element.Current.Name ?? ""; } catch { continue; }
                    if (name.Length is > 0 and < 300)
                    {
                        if (RecordingStopped.IsMatch(name)) stopped = true;
                        else if (RecordingOn.IsMatch(name) && hits.Count < 3) hits.Add(name.Length > 90 ? name[..90] : name);
                    }
                    for (var child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child)) queue.Enqueue(child);
                }
            }
            catch (Exception error) { note = "UI Automation failed: " + error.GetType().Name; }
        }
        return examined;
    }

    private static string SafeName(Process p) { try { return p.ProcessName; } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { return ""; } }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation { public IntPtr Exit, Peb, Affinity, Priority, Id, Parent; }
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr handle, int cls, ref BasicInformation info, int size, out int returned);
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
