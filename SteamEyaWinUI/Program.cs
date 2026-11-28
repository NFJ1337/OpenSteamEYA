using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using SteamEyaWinUI.Services;

namespace SteamEyaWinUI;

/// <summary>
/// 自定义入口（csproj 已定义 DISABLE_XAML_GENERATED_MAIN）：
/// 以 <see cref="Cs2CloudPushWorker.CommandLineSwitch"/> 或
/// <see cref="UpdateLaunchWorker.CommandLineSwitch"/> 启动时进入短命辅助进程模式，
/// 完全不初始化 XAML/窗口；否则按 WinUI 生成入口的原样流程启动主界面。
/// </summary>
public static class Program
{
    internal const string RestartWaitSwitch = "--restart-wait";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == Cs2CloudPushWorker.CommandLineSwitch)
        {
            return Cs2CloudPushWorker.Run(args);
        }

        if (args.Length > 0 && args[0] == UpdateLaunchWorker.CommandLineSwitch)
        {
            return UpdateLaunchWorker.Run(args);
        }

        WaitForPreviousInstanceBeforeRestart(args);

        if (!SingleInstanceService.TryAcquire(
                MainWindow.RequestExternalActivation,
                out var singleInstance))
        {
            return 0;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        try
        {
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }
        finally
        {
            singleInstance?.Dispose();
        }

        return 0;
    }

    /// <summary>
    /// 主题切换会先启动新进程、再结束旧进程。新进程必须等旧进程释放单实例互斥量，
    /// 否则会把自己当成重复实例并立即退出，表现为切换浅色/深色后软件关闭却不再启动。
    /// </summary>
    private static void WaitForPreviousInstanceBeforeRestart(string[] args)
    {
        if (args.Length < 2 ||
            !string.Equals(args[0], RestartWaitSwitch, StringComparison.Ordinal) ||
            !int.TryParse(
                args[1],
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var previousProcessId) ||
            previousProcessId == Environment.ProcessId)
        {
            return;
        }

        try
        {
            AppLog.Info(
                $"主题重启等待进程启动：当前进程 {Environment.ProcessId}，等待旧进程 {previousProcessId}");
            using var previousProcess = Process.GetProcessById(previousProcessId);
            previousProcess.WaitForExit(milliseconds: 10_000);
            AppLog.Info("旧实例已退出，继续初始化重启后的主窗口。");
        }
        catch (ArgumentException)
        {
            // 旧进程已经退出，继续正常启动。
        }
        catch (InvalidOperationException)
        {
            // 进程已结束或等待期间被系统回收。
        }
        catch (Exception ex)
        {
            AppLog.Warn($"等待旧实例退出时发生异常，将继续启动：{ex.Message}");
        }
    }
}
