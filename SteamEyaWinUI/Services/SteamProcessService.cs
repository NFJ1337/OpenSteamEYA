using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Models;

namespace SteamEyaWinUI.Services;

internal sealed class SteamProcessService
{
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint SpiGetWorkArea = 0x0030;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpShowWindow = 0x0040;
    private static readonly nint HwndTopmost = -1;
    private static readonly nint HwndNotTopmost = -2;
    private static readonly TimeSpan SteamWindowWaitTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan SteamWindowUriFallbackDelay = TimeSpan.FromSeconds(5);

    public void EnsureSteamStopped(SteamPaths paths, IProgress<string>? progress)
    {
        if (!IsSteamRunning())
        {
            AppLog.Info("Steam 未在运行，无需关闭。");
            return;
        }

        AppLog.Info("检测到 Steam 正在运行，尝试关闭...");
        progress?.Report(Loc.T("Steam_Progress_StoppingSteam"));

        var steamExe = Path.Combine(paths.InstallPath, "steam.exe");
        if (File.Exists(steamExe))
        {
            try
            {
                using var shutdown = Process.Start(new ProcessStartInfo
                {
                    FileName = steamExe,
                    UseShellExecute = false
                }.WithArguments("-shutdown"));

                shutdown?.WaitForExit(3000);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"调用 steam.exe -shutdown 失败：{ex.Message}");
            }
        }
        else
        {
            AppLog.Warn($"关闭 Steam 时找不到 steam.exe：\"{steamExe}\"");
        }

        for (var i = 0; i < 10; i++)
        {
            if (!IsSteamRunning())
            {
                AppLog.Info("Steam 已退出。");
                return;
            }

            Thread.Sleep(1000);
        }

        AppLog.Warn("Steam 未在 10 秒内退出，强制结束相关进程。");
        progress?.Report(Loc.T("Steam_Progress_KillingSteam"));
        KillProcesses("steam");
        KillProcesses("steamwebhelper");

        for (var i = 0; i < 5; i++)
        {
            if (!IsSteamRunning())
            {
                AppLog.Info("已强制结束 Steam 相关进程。");
                return;
            }

            Thread.Sleep(1000);
        }

        // 不中止会导致旧 Steam 退出时回写 loginusers.vdf 覆盖新配置，表现为"上号成功但没切账号"。
        AppLog.Error("强制结束后 Steam 进程仍在运行，中止上号流程。");
        throw new InvalidOperationException(Loc.T("Steam_Error_CannotStopSteam"));
    }

    public void EnsureCs2Stopped()
    {
        KillProcesses("cs2");
    }

    public void LaunchSteamWithPassword(
        SteamPaths paths,
        string accountName,
        string password,
        IProgress<string>? progress = null)
    {
        var steamExe = Path.Combine(paths.InstallPath, "steam.exe");
        if (!File.Exists(steamExe))
        {
            throw new InvalidOperationException(Loc.Tf("Steam_Error_SteamExeNotFound_Format", steamExe));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = steamExe,
            WorkingDirectory = paths.InstallPath,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-login");
        startInfo.ArgumentList.Add(accountName);
        startInfo.ArgumentList.Add(password);
        startInfo.ArgumentList.Add("-RememberPassword");

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                throw new InvalidOperationException(Loc.T("Steam_Error_LaunchNoProcess"));
            }

            EnsureSteamWindowVisible(steamExe, process, progress);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(Loc.Tf("Steam_Error_LaunchFailed_Format", ex.Message), ex);
        }
    }


    public void LaunchSteamWithLogin(
        SteamPaths paths,
        string accountName,
        IProgress<string>? progress = null)
    {
        var steamExe = Path.Combine(paths.InstallPath, "steam.exe");
        if (!File.Exists(steamExe))
        {
            AppLog.Error($"启动失败：找不到 steam.exe：\"{steamExe}\"");
            throw new InvalidOperationException(Loc.Tf("Steam_Error_SteamExeNotFound_Format", steamExe));
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = steamExe,
            WorkingDirectory = paths.InstallPath,
            UseShellExecute = false
        };

        startInfo.ArgumentList.Add("-login");
        startInfo.ArgumentList.Add(accountName);

        AppLog.Info($"启动 Steam：\"{steamExe}\" -login {accountName}");
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                AppLog.Error("Process.Start 返回 null，系统未创建 Steam 进程。");
                throw new InvalidOperationException(Loc.T("Steam_Error_LaunchNoProcess"));
            }

            AppLog.Info($"已启动 Steam 进程，PID={process.Id}。");
            EnsureSteamWindowVisible(steamExe, process, progress);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            // Win32Exception（被杀软拦截、文件不可执行、权限不足等）原始信息对诊断很关键。
            AppLog.Error($"启动 Steam 抛出异常：\"{steamExe}\"", ex);
            throw new InvalidOperationException(Loc.Tf("Steam_Error_LaunchFailed_Format", ex.Message), ex);
        }
    }

    /// <summary>
    /// Steam 有时会先起一个转交参数的短进程，真正的客户端窗口则延迟创建、隐藏在托盘，
    /// 或沿用了已断开显示器上的旧坐标。这里等到真实窗口出现后主动恢复并置前；
    /// 等待一段时间仍无窗口时，再用 Steam 注册的 URI 请求打开主界面。
    /// </summary>
    private static void EnsureSteamWindowVisible(
        string steamExe,
        Process launchedProcess,
        IProgress<string>? progress)
    {
        progress?.Report(Loc.T("Steam_Progress_ShowingWindow"));
        AppLog.Info("等待 Steam 桌面窗口显示...");

        var stopwatch = Stopwatch.StartNew();
        var uriFallbackRequested = false;
        while (stopwatch.Elapsed < SteamWindowWaitTimeout)
        {
            var candidate = FindBestSteamWindow();
            if (candidate is not null && ActivateSteamWindow(candidate.Value))
            {
                AppLog.Info(
                    $"Steam 桌面窗口已显示并置前：HWND=0x{candidate.Value.Handle:X}，标题=\"{candidate.Value.Title}\"。");
                return;
            }

            if (!uriFallbackRequested &&
                stopwatch.Elapsed >= SteamWindowUriFallbackDelay)
            {
                uriFallbackRequested = true;
                TryOpenSteamMainWindow(steamExe);
            }

            Thread.Sleep(300);
        }

        AppLog.Warn(
            $"等待 {SteamWindowWaitTimeout.TotalSeconds:0} 秒仍未检测到可见 Steam 窗口；" +
            $"启动进程 PID={launchedProcess.Id}，进程可能仍在后台更新或已被其它 Steam 实例接管。");
    }

    private static SteamWindowCandidate? FindBestSteamWindow()
    {
        var steamProcessIds = GetSteamProcessIds();
        if (steamProcessIds.Count == 0)
        {
            return null;
        }

        var candidates = new List<SteamWindowCandidate>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var processId);
            if (!steamProcessIds.Contains(processId) ||
                !GetWindowRect(window, out var rect))
            {
                return true;
            }

            var width = Math.Max(0, rect.Right - rect.Left);
            var height = Math.Max(0, rect.Bottom - rect.Top);
            var area = (long)width * height;
            var visible = IsWindowVisible(window);
            var title = GetWindowTitle(window);

            // Steam 会创建不少隐藏的辅助窗口；无标题的隐藏窗口不参与匹配。
            if (!visible &&
                (string.IsNullOrWhiteSpace(title) ||
                 !title.Contains("Steam", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (visible && area < 120 * 120)
            {
                return true;
            }

            candidates.Add(new SteamWindowCandidate(window, title, visible, area));
            return true;
        }, 0);

        return candidates
            .OrderByDescending(candidate => candidate.Visible)
            .ThenByDescending(candidate =>
                candidate.Title.Contains("Steam", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(candidate => candidate.Area)
            .Cast<SteamWindowCandidate?>()
            .FirstOrDefault();
    }

    private static HashSet<uint> GetSteamProcessIds()
    {
        var processIds = new HashSet<uint>();
        foreach (var processName in new[] { "steam", "steamwebhelper" })
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(processName))
                {
                    using (process)
                    {
                        processIds.Add((uint)process.Id);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"枚举 {processName} 进程失败：{ex.Message}");
            }
        }

        return processIds;
    }

    private static bool ActivateSteamWindow(SteamWindowCandidate candidate)
    {
        var window = candidate.Handle;
        _ = ShowWindowAsync(window, IsIconic(window) ? SwRestore : SwShow);
        MoveOnScreenIfNeeded(window);
        _ = BringWindowToTop(window);

        if (!SetForegroundWindow(window))
        {
            // 某些 Windows 版本会拒绝后台进程直接抢前台；短暂切换 TOPMOST 再恢复，
            // 可在用户刚点了登录的前提下稳定把 Steam 窗口带到前台。
            _ = SetWindowPos(
                window,
                HwndTopmost,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpShowWindow);
            _ = SetWindowPos(
                window,
                HwndNotTopmost,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpShowWindow);
            _ = SetForegroundWindow(window);
        }

        return IsWindowVisible(window);
    }

    private static void MoveOnScreenIfNeeded(nint window)
    {
        if (IsIconic(window) ||
            IsZoomed(window) ||
            !GetWindowRect(window, out var rect) ||
            MonitorFromWindow(window, 0) != 0)
        {
            return;
        }

        var width = Math.Max(800, rect.Right - rect.Left);
        var height = Math.Max(600, rect.Bottom - rect.Top);
        if (!SystemParametersInfo(SpiGetWorkArea, 0, out var workArea, 0))
        {
            return;
        }

        var x = workArea.Left + Math.Max(0, (workArea.Right - workArea.Left - width) / 2);
        var y = workArea.Top + Math.Max(0, (workArea.Bottom - workArea.Top - height) / 2);
        _ = SetWindowPos(
            window,
            0,
            x,
            y,
            width,
            height,
            SwpNoZOrder | SwpShowWindow);
        AppLog.Warn($"Steam 窗口位于所有显示器之外，已移到主屏幕：{x},{y} {width}x{height}。");
    }

    private static string GetWindowTitle(nint window)
    {
        var length = GetWindowTextLength(window);
        if (length <= 0)
        {
            return string.Empty;
        }

        var title = new StringBuilder(length + 1);
        _ = GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    private static void TryOpenSteamMainWindow(string steamExe)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "steam://open/games",
                UseShellExecute = true
            });
            AppLog.Info("尚未检测到 Steam 窗口，已请求 Steam 打开主界面。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"请求 Steam 打开主界面失败，将回退到直接启动 steam.exe：{ex.Message}");
            try
            {
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = steamExe,
                    WorkingDirectory = Path.GetDirectoryName(steamExe),
                    Arguments = "steam://open/games",
                    UseShellExecute = true
                });
            }
            catch (Exception fallbackException)
            {
                AppLog.Warn($"直接请求 steam.exe 打开主界面也失败：{fallbackException.Message}");
            }
        }
    }

    private static bool IsSteamRunning()
    {
        return Process.GetProcessesByName("steam").Length > 0 ||
            Process.GetProcessesByName("steamwebhelper").Length > 0;
    }

    private static void KillProcesses(string processName)
    {
        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    process.Kill(true);
                    process.WaitForExit(3000);
                }
                catch (Exception ex)
                {
                    // 单个进程结束失败（典型为 Steam 以管理员权限运行导致 Access Denied）不在此抛出，
                    // 由调用方复查存活情况统一处理。
                    AppLog.Warn($"结束进程 {processName}（PID={process.Id}）失败：{ex.Message}");
                }
            }
        }
    }

    private readonly record struct SteamWindowCandidate(
        nint Handle,
        string Title,
        bool Visible,
        long Area);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        nint window,
        nint insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint action,
        uint parameter,
        out NativeRect data,
        uint update);
}

internal static class ProcessStartInfoExtensions
{
    public static ProcessStartInfo WithArguments(this ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }
}
