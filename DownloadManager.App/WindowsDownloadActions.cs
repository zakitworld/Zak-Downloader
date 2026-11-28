using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using DownloadManager.Core;
using Microsoft.Win32.SafeHandles;

namespace DownloadManager.App;

internal sealed class WindowsDownloadActions : IDownloadCompletionActions
{
    public Func<CompletionAction, CancellationToken, Task<bool>>? ConfirmPowerAsync { get; set; }

    public async Task<string> ExecuteAsync(CompletionAction action, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (action is CompletionAction.OpenFile or CompletionAction.OpenFolder)
        {
            var path = action == CompletionAction.OpenFile ? target : Path.GetDirectoryName(target)!;
            using var opened = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return "Opened";
        }
        if (action == CompletionAction.DefenderScan)
            return await ScanAsync(target, token);
        if (!DownloadSchedulerService.IsPower(action) || ConfirmPowerAsync is not { } confirm ||
            !await confirm(action, token))
            return "Canceled";

        token.ThrowIfCancellationRequested();
        if (action == CompletionAction.Shutdown)
        {
            using var process = Process.Start(new ProcessStartInfo(SystemTool("shutdown.exe"))
            {
                ArgumentList = { "/s", "/t", "0" }, CreateNoWindow = true
            }) ?? throw new IOException("Windows could not start shutdown.");
            await process.WaitForExitAsync(token);
            return process.ExitCode == 0 ? "Requested" : $"Windows rejected shutdown ({process.ExitCode}).";
        }
        RequestSuspend(action == CompletionAction.Hibernate);
        return "Requested";
    }

    private static async Task<string> ScanAsync(string target, CancellationToken token)
    {
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft", "Windows Defender", "Platform");
        var executable = Directory.Exists(platform)
            ? Directory.EnumerateDirectories(platform)
                .OrderByDescending(path => Version.TryParse(Path.GetFileName(path).Split('-')[0], out var version) ? version : null)
                .Select(path => Path.Combine(path, "MpCmdRun.exe")).FirstOrDefault(File.Exists)
            : null;
        executable ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Windows Defender", "MpCmdRun.exe");
        if (!File.Exists(executable)) return "Windows Defender unavailable";

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            ArgumentList = { "-Scan", "-ScanType", "3", "-File", target, "-DisableRemediation" },
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false
        }) ?? throw new IOException("Windows Defender did not start.");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var report = (await output) + (await error);
            if (report.Contains("Threat name", StringComparison.OrdinalIgnoreCase) ||
                report.Contains("Threat detected", StringComparison.OrdinalIgnoreCase))
                return "Threat detected";
            return process.ExitCode == 0 ? "Defender scan clean"
                : $"Defender scan inconclusive or failed ({process.ExitCode})";
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            try { await Task.WhenAll(output, error); }
            catch (OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            return "Defender scan timed out";
        }
    }

    private static string SystemTool(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), name);

    private static void RequestSuspend(bool hibernate)
    {
        const uint adjustPrivileges = 0x20;
        const uint query = 0x08;
        const uint enabled = 0x02;
        using var process = Process.GetCurrentProcess();
        if (!OpenProcessToken(process.Handle, adjustPrivileges | query, out var handle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (handle)
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var privilege))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var requested = new TokenPrivileges { Count = 1, Privilege = privilege, Attributes = enabled };
            var size = Marshal.SizeOf<TokenPrivileges>();
            var adjusted = AdjustTokenPrivileges(handle, false, ref requested, size, out var previous, out _);
            var error = Marshal.GetLastWin32Error();
            if (!adjusted || error != 0) throw new Win32Exception(error);
            try
            {
                if (!SetSuspendState(hibernate, false, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                AdjustTokenPrivileges(handle, false, ref previous, size, out _, out _);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public uint Count;
        public Luid Privilege;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out Luid privilege);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges requested, int length, out TokenPrivileges previous, out int required);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWakeEvent);
}
