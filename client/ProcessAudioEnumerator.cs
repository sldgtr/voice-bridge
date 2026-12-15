using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NAudio.CoreAudioApi;

namespace VoiceBridge.Client;

internal sealed record AudioApp(string ProcessName, int[] Pids, string Title, bool Active, float Peak);
internal sealed record AudioProcess(int Pid, int ParentPid, string Name, long StartedAt = 0);
internal sealed record ProcessAudioSnapshot(AudioApp[] Apps, Dictionary<int, AudioProcess> Processes)
{
    public static ProcessAudioSnapshot Empty { get; } = new(Array.Empty<AudioApp>(), new());
}

internal static class ProcessAudioEnumerator
{
    private static readonly HashSet<string> CommonApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Weixin.exe", "WeChat.exe", "WeChatAppEx.exe", "QQ.exe", "QQNT.exe", "Discord.exe",
        "DiscordCanary.exe", "DiscordPTB.exe", "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe",
        "opera.exe", "vivaldi.exe", "Teams.exe", "ms-teams.exe", "Zoom.exe", "Meeting.exe",
        "wemeetapp.exe", "DingTalk.exe", "Feishu.exe", "Lark.exe", "Telegram.exe", "Signal.exe",
        "WhatsApp.exe", "Slack.exe", "Skype.exe", "mumble.exe", "ts3client_win64.exe", "OBS64.exe"
    };

    private static readonly Dictionary<string, string[]> Related = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Weixin.exe"] = new[] { "WeChatAppEx.exe" },
        ["WeChat.exe"] = new[] { "WeChatAppEx.exe" },
        ["QQ.exe"] = new[] { "QQNT.exe", "QQAppEx.exe" },
        ["QQNT.exe"] = new[] { "QQ.exe", "QQAppEx.exe" }
    };

    public static string NormalizeName(string name)
    {
        name = Path.GetFileName(name.Trim());
        return name.Length == 0 || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
    }

    public static ProcessAudioSnapshot Enumerate(string[] selected)
    {
        var processes = ProcessTree();
        var sessions = ReadSessions();
        var selectedNames = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var apps = processes.Values.Where(x => sessions.ContainsKey(x.Pid) || CommonApps.Contains(x.Name)
            || selectedNames.Contains(x.Name)).GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var result = new List<AudioApp>();
        foreach (var app in apps)
        {
            var all = app.OrderBy(x => x.Pid).ToArray();
            if (all.Any(x => x.Pid == Environment.ProcessId)) continue;
            var peaks = all.Select(x => sessions.TryGetValue(x.Pid, out var peak) ? peak : 0f);
            var peakValue = peaks.DefaultIfEmpty().Max();
            var title = all.Select(x => WindowTitle(x.Pid)).FirstOrDefault(x => x.Length > 0) ?? "";
            result.Add(new AudioApp(all[0].Name, all.Select(x => x.Pid).ToArray(), title, peakValue >= 0.001f, peakValue));
            foreach (var process in all)
                processes[process.Pid] = process with { StartedAt = StartTime(process.Pid) };
        }
        return new ProcessAudioSnapshot(result.OrderByDescending(x => x.Active).ThenBy(x => x.ProcessName,
            StringComparer.OrdinalIgnoreCase).ToArray(), processes);
    }

    public static AudioProcess[] CaptureRoots(ProcessAudioSnapshot snapshot, string[] selected)
    {
        var names = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        foreach (var name in selected)
        {
            if (snapshot.Apps.Any(x => x.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase))
                && Related.TryGetValue(name, out var related))
                names.UnionWith(related);
        }
        var candidates = snapshot.Processes.Values.Where(x => names.Contains(x.Name) && x.Pid != Environment.ProcessId).ToArray();
        var ids = candidates.Select(x => x.Pid).ToHashSet();
        return candidates.Where(process => !HasSelectedAncestor(process, ids, snapshot.Processes))
            .Select(x => x.StartedAt == 0 ? x with { StartedAt = StartTime(x.Pid) } : x).ToArray();
    }

    private static bool HasSelectedAncestor(AudioProcess process, HashSet<int> selected, Dictionary<int, AudioProcess> processes)
    {
        var parentId = process.ParentPid;
        for (var depth = 0; depth < 64 && parentId != 0 && parentId != process.Pid; depth++)
        {
            if (!processes.TryGetValue(parentId, out var parent)) break;
            if (process.StartedAt != 0 && parent.StartedAt > process.StartedAt) break;
            if (selected.Contains(parent.Pid)) return true;
            parentId = parent.ParentPid;
        }
        return false;
    }

    private static Dictionary<int, float> ReadSessions()
    {
        var result = new Dictionary<int, float>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                try
                {
                    // NAudio obtains IAudioSessionManager2 for each endpoint here.
                    var sessions = device.AudioSessionManager.Sessions;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        try
                        {
                            var pid = checked((int)session.GetProcessID);
                            if (pid <= 0) continue;
                            var peak = session.AudioMeterInformation?.MasterPeakValue ?? 0;
                            result[pid] = Math.Max(result.GetValueOrDefault(pid), peak);
                        }
                        catch (COMException) { }
                    }
                }
                catch (COMException) { }
            }
        }
        return result;
    }

    private static string WindowTitle(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.MainWindowTitle;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    private static long StartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    private static Dictionary<int, AudioProcess> ProcessTree()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new System.ComponentModel.Win32Exception();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        var result = new Dictionary<int, AudioProcess>();
        if (!Process32First(snapshot, ref entry)) return result;
        do
        {
            if (entry.ProcessId != 0 && entry.ExeFile is not null)
                result[(int)entry.ProcessId] = new AudioProcess((int)entry.ProcessId, (int)entry.ParentProcessId,
                    NormalizeName(entry.ExeFile));
        } while (Process32Next(snapshot, ref entry));
        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string? ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
