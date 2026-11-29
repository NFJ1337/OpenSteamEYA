using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using SteamEyaWinUI.Localization;
using SteamEyaWinUI.Services;

namespace SteamEyaWinUI;

public partial class App : Application
{
    private Window? _window;

    /// <summary>
    /// 界面当前实际主题。主题设在窗口根元素上（见 MainWindow.ApplyTheme），
    /// Application.RequestedTheme 始终是启动值，故需从根元素 ActualTheme 读取。
    /// </summary>
    internal static ElementTheme ActualTheme =>
        Current is App app && app._window?.Content is FrameworkElement root
            ? root.ActualTheme
            : ElementTheme.Default;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 在任何窗口/页面构造前确定界面语言，保证首帧即用所选语言渲染。
        Loc.Initialize(AppState.SettingsService);
        var settings = AppState.SettingsService.Load();
        AppState.UpdateService.SetProxySite(settings.UpdateProxySite);
        var effectiveTheme = UiColorService.ResolveEffectiveTheme(settings.Theme, settings.UiColor);
        var useCustomUiColor = UiColorService.UsesCustomUiColor(settings.Theme);
        ApplyTableSeparatorColor(settings.TableSeparatorColor, effectiveTheme, settings.ShowTableSeparators);
        AppState.UiColorService.Apply(
            useCustomUiColor ? settings.UiColor : null,
            useCustomUiColor && settings.UiColorAnimated,
            settings.Theme);

        // 旧加密版本升级后的首次启动：先把仍能从当前 Windows 用户/本机解开的凭据转为明文。
        // 迁移失败时不会写文件；账号读取路径会拒绝把残留密文当明文保存。
        foreach (var migration in LegacyCredentialMigration.MigrateAccountFiles())
        {
            switch (migration.Status)
            {
                case LegacyCredentialMigrationStatus.Migrated:
                    AppLog.Info(
                        $"旧账号库已迁移为明文：{Path.GetFileName(migration.FilePath)}，" +
                        $"解密字段 {migration.DecryptedFields} 个。");
                    break;

                case LegacyCredentialMigrationStatus.NeedsPassphrase:
                    AppLog.Warn(
                        $"旧账号库启用了口令，未自动迁移：{Path.GetFileName(migration.FilePath)}。");
                    break;

                case LegacyCredentialMigrationStatus.WrongPassphrase:
                    AppLog.Warn(
                        $"旧账号库口令不正确：{Path.GetFileName(migration.FilePath)}。");
                    break;

                case LegacyCredentialMigrationStatus.Failed:
                    AppLog.Error(
                        $"旧账号库迁移失败：{Path.GetFileName(migration.FilePath)}：{migration.Error}");
                    break;
            }
        }

        // 上次自动更新下载的安装包：装完之后首次启动时删掉（仍在被安装器占用则跳过）。
        AppState.UpdateInstallerService.CleanupDownloadedInstallers();

        _window = new MainWindow();
        _window.Activate();
    }

    internal static Color GetTableSeparatorColor()
    {
        return Current.Resources["TableRowSeparatorBrush"] is SolidColorBrush brush
            ? brush.Color
            : Color.FromArgb(255, 128, 128, 128);
    }

    internal static void ApplyTableSeparatorColor(string? customColor, string? theme = null, bool showSeparators = true)
    {
        var color = TryParseColor(customColor) ?? GetDefaultTableSeparatorColor(theme);
        if (Current.Resources["TableRowSeparatorBrush"] is SolidColorBrush brush)
        {
            brush.Color = color;
            brush.Opacity = showSeparators ? 1 : 0;
        }
        else
        {
            Current.Resources["TableRowSeparatorBrush"] =
                new SolidColorBrush(color) { Opacity = showSeparators ? 1 : 0 };
        }

        Current.Resources["TableRowSeparatorThickness"] = new Thickness(0, 0, 0, 1);
    }

    private static Color GetDefaultTableSeparatorColor(string? theme)
    {
        var dark = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(theme, "Default", StringComparison.OrdinalIgnoreCase) &&
                Current.RequestedTheme == ApplicationTheme.Dark);
        return dark
            ? Color.FromArgb(255, 62, 62, 62)
            : Color.FromArgb(255, 216, 216, 216);
    }

    private static Color? TryParseColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var hex = value.Trim().TrimStart('#');
        if (hex.Length == 6)
        {
            hex = "FF" + hex;
        }

        if (hex.Length != 8 ||
            !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw))
        {
            return null;
        }

        return Color.FromArgb(
            (byte)(raw >> 24),
            (byte)(raw >> 16),
            (byte)(raw >> 8),
            (byte)raw);
    }
    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        // 崩溃前尽力落盘，便于排查 AOT 产物上的现场问题。
        try
        {
            var logFolder = AppPaths.DataRoot;
            Directory.CreateDirectory(logFolder);
            File.AppendAllText(
                Path.Combine(logFolder, "crash.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {e.Exception}{Environment.NewLine}");
        }
        catch
        {
            // 日志写入失败不影响异常继续传播。
        }
    }
}
