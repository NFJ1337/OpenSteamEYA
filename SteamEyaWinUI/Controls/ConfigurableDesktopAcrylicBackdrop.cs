using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace SteamEyaWinUI.Controls;

/// <summary>
/// WinUI 3 的可配置桌面 Acrylic。参考程序的 AcrylicIntensity=50，
/// 对应 0.5 的 TintOpacity；使用 Thin 变体获得更明显的背景透视。
/// </summary>
internal sealed partial class ConfigurableDesktopAcrylicBackdrop : SystemBackdrop
{
    private readonly float _tintOpacity;
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _configuration;

    public ConfigurableDesktopAcrylicBackdrop(float tintOpacity)
    {
        _tintOpacity = Math.Clamp(tintOpacity, 0f, 1f);
    }

    protected override void OnTargetConnected(
        ICompositionSupportsSystemBackdrop connectedTarget,
        XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);

        _configuration = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            IsHighContrast = false,
            Theme = SystemBackdropTheme.Dark
        };
        _controller = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin,
            TintColor = Color.FromArgb(255, 24, 24, 30),
            TintOpacity = _tintOpacity,
            LuminosityOpacity = 0.5f,
            FallbackColor = Color.FromArgb(255, 30, 30, 36)
        };
        _controller.SetSystemBackdropConfiguration(_configuration);
        _controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        ForceActive();
    }

    public void ForceActive()
    {
        if (_configuration is null)
        {
            return;
        }

        _configuration.IsInputActive = true;
        _configuration.IsHighContrast = false;
        _configuration.Theme = SystemBackdropTheme.Dark;
        _controller?.SetSystemBackdropConfiguration(_configuration);
    }

    protected override void OnTargetDisconnected(
        ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        if (_controller is not null)
        {
            _controller.RemoveSystemBackdropTarget(disconnectedTarget);
            _controller.Dispose();
            _controller = null;
        }

        _configuration = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }
}
