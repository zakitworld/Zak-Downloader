using System.Diagnostics;
using System.Runtime.InteropServices;
using DownloadManager.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace DownloadManager.App;

internal sealed class TaskbarProgressService : IDisposable
{
    private enum ProgressFlag : uint { None = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8 }
    private ITaskbarList3? taskbar;
    private DispatcherQueueTimer? timer;
    private nint hwnd;

    public void Attach(Window window, Func<IEnumerable<DownloadState>> downloads)
    {
        hwnd = WindowNative.GetWindowHandle(window);
        try
        {
            taskbar = (ITaskbarList3)Activator.CreateInstance(
                Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11D0-958A-006097C9A090"), throwOnError: true)!)!;
            Marshal.ThrowExceptionForHR(taskbar.HrInit());
            timer = window.DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(500);
            timer.Tick += (_, _) => Update(downloads());
            timer.Start();
        }
        catch (COMException ex)
        {
            Trace.TraceWarning("Windows taskbar progress is unavailable ({0:X8}).", ex.HResult);
            Dispose();
        }
    }

    private void Update(IEnumerable<DownloadState> downloads)
    {
        if (taskbar is not { } shell) return;
        var flag = ProgressFlag.None;
        var unknown = false;
        double written = 0, total = 0;
        foreach (var job in downloads)
        {
            var current = job.Status switch
            {
                DownloadStatus.Failed or DownloadStatus.LinkExpired or DownloadStatus.VerificationFailed => ProgressFlag.Error,
                DownloadStatus.Downloading or DownloadStatus.Merging or DownloadStatus.Finalizing => ProgressFlag.Normal,
                DownloadStatus.Paused => ProgressFlag.Paused,
                _ => ProgressFlag.None
            };
            if (current == ProgressFlag.None) continue;
            if (current != flag)
            {
                if (flag == ProgressFlag.Error || (flag == ProgressFlag.Normal && current == ProgressFlag.Paused))
                    continue;
                flag = current;
                written = total = 0;
                unknown = false;
            }
            if (job.Size is > 0)
            {
                total += job.Size.Value;
                written += Math.Clamp(job.BytesWritten, 0, job.Size.Value);
            }
            else unknown = true;
        }

        if (flag == ProgressFlag.Normal && unknown) flag = ProgressFlag.Indeterminate;
        if (flag is ProgressFlag.Normal or ProgressFlag.Error or ProgressFlag.Paused)
            shell.SetProgressValue(hwnd, total > 0 ? (ulong)Math.Clamp(10000 * written / total, 0, 10000) : 0, 10000);
        shell.SetProgressState(hwnd, flag);
    }

    public void Dispose()
    {
        timer?.Stop();
        timer = null;
        if (taskbar is not { } shell) return;
        taskbar = null;
        try { shell.SetProgressState(hwnd, ProgressFlag.None); }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(nint hwnd);
        [PreserveSig] int DeleteTab(nint hwnd);
        [PreserveSig] int ActivateTab(nint hwnd);
        [PreserveSig] int SetActiveAlt(nint hwnd);
        [PreserveSig] int MarkFullscreenWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        [PreserveSig] int SetProgressValue(nint hwnd, ulong completed, ulong total);
        [PreserveSig] int SetProgressState(nint hwnd, ProgressFlag flag);
    }
}
