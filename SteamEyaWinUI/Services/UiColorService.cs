using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace SteamEyaWinUI.Services;

internal sealed class UiColorService
{
    private static readonly Color AuroraPrimaryColor = Color.FromArgb(255, 236, 72, 153);
    private static readonly Color DefaultDarkUiColor = Color.FromArgb(255, 38, 38, 38);
    private static readonly Color DefaultLightUiColor = Color.FromArgb(255, 242, 242, 242);
    private static readonly Color FixedDarkCanvasColor = Color.FromArgb(255, 39, 39, 39);
    private static readonly Color FixedDarkPaneColor = Color.FromArgb(255, 32, 32, 32);
    private static readonly Color FixedDarkCardColor = Color.FromArgb(255, 50, 50, 50);
    private static readonly Color FixedDarkStrongCardColor = Color.FromArgb(255, 52, 52, 52);
    private static readonly Color FixedDarkButtonColor = Color.FromArgb(255, 52, 52, 52);
    private static readonly Color FixedDarkInputColor = Color.FromArgb(255, 62, 62, 62);
    private static readonly Color FixedDarkBorderColor = Color.FromArgb(255, 60, 60, 60);
    private static readonly Color FixedDarkAcrylicCanvasColor = Color.FromArgb(56, 24, 24, 30);
    private static readonly Color FixedDarkAcrylicPaneColor = Color.FromArgb(88, 47, 47, 55);
    private static readonly Color FixedDarkAcrylicCardColor = Color.FromArgb(96, 60, 60, 70);
    private static readonly Color FixedDarkAcrylicStrongCardColor = Color.FromArgb(120, 68, 68, 79);
    private static readonly Color FixedDarkAcrylicInputColor = Color.FromArgb(112, 68, 68, 79);
    private static readonly Color FixedDarkAcrylicBorderColor = Color.FromArgb(0, 255, 255, 255);
    private static readonly Color FixedDarkAcrylicButtonColor = Color.FromArgb(90, 70, 70, 82);
    private static readonly Color FixedDarkAcrylicTableHeaderColor = Color.FromArgb(60, 255, 255, 255);
    private static readonly Color FixedDarkAcrylicNavHoverColor = Color.FromArgb(64, 255, 255, 255);
    private static readonly Color FixedDarkAcrylicNavSelectedColor = Color.FromArgb(82, 255, 255, 255);
    private static readonly Color FixedDarkAcrylicDialogColor = Color.FromArgb(238, 38, 38, 45);
    private static readonly string[] AccentBrushKeys =
    [
        "AccentFillColorDefaultBrush",
        "AccentFillColorSecondaryBrush",
        "AccentFillColorTertiaryBrush",
    ];

    private DispatcherQueueTimer? _timer;
    private Color _baseColor = AuroraPrimaryColor;
    private double _baseHue;
    private double _baseSaturation;
    private double _baseLightness;
    private bool _animated;
    private bool _darkTheme;
    private bool _fixedDark;
    private bool _customUiColor;

    public Color BaseColor => _baseColor;

    public bool IsAnimated => _animated;

    public void Apply(string? customColor, bool animated, string? theme)
    {
        var parsedColor = TryParseColor(customColor);
        _fixedDark = string.Equals(theme, "FixedDark", StringComparison.OrdinalIgnoreCase);
        _customUiColor = UsesCustomUiColor(theme);
        _darkTheme = IsDarkTheme(theme, parsedColor ?? AuroraPrimaryColor);
        var baseColor = parsedColor ?? (_darkTheme ? DefaultDarkUiColor : DefaultLightUiColor);
        _baseColor = _darkTheme ? baseColor : NormalizeDisplayHue(baseColor);
        _animated = animated;
        (_baseHue, _baseSaturation, _baseLightness) = ToHsl(_baseColor);

        EnsureTimer();
        if (_animated)
        {
            if (!_timer!.IsRunning)
            {
                _timer.Start();
            }
        }
        else
        {
            _timer?.Stop();
        }

        ApplyColor(_baseColor);
    }

    /// <summary>
    /// WinUI 取色器把蓝色高亮区常落在约 240°～255°，大面积铺色时会明显偏紫。
    /// 仅把蓝紫交界压回标准蓝色，其他色相保持原样。
    /// </summary>
    private static Color NormalizeDisplayHue(Color color)
    {
        var (hue, saturation, lightness) = ToHsl(color);
        if (hue is >= 238 and <= 256 && saturation >= 0.45)
        {
            hue = 225;
            return FromHsl(hue, saturation, lightness);
        }

        return color;
    }

    private void EnsureTimer()
    {
        if (_timer is not null)
        {
            return;
        }

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null)
        {
            return;
        }

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            if (!_animated)
            {
                return;
            }

            _baseHue = (_baseHue + 12) % 360;
            ApplyColor(FromHsl(_baseHue, _baseSaturation, _baseLightness));
        };
    }

    private void ApplyColor(Color color)
    {
        var resources = Application.Current.Resources;
        resources["ControlCornerRadius"] = new CornerRadius(12);
        resources["CardCornerRadius"] = new CornerRadius(_darkTheme ? 16 : 12);
        var accentEnd = _fixedDark
            ? Color.FromArgb(255, 72, 72, 78)
            : _darkTheme
                ? ShiftHue(color, 48)
                : Blend(color, Color.FromArgb(255, 255, 255, 255), 0.08);

        resources["SystemAccentColor"] = color;
        resources["SystemAccentColorLight1"] = Lighten(color, 0.16);
        resources["SystemAccentColorLight2"] = Lighten(color, 0.28);
        resources["SystemAccentColorLight3"] = Lighten(color, 0.40);
        resources["SystemAccentColorDark1"] = Darken(color, 0.16);
        resources["SystemAccentColorDark2"] = Darken(color, 0.28);
        resources["SystemAccentColorDark3"] = Darken(color, 0.40);

        if (_fixedDark)
        {
            SetGradientColors(
                resources,
                "AuroraPageBackgroundBrush",
                FixedDarkAcrylicCanvasColor,
                FixedDarkAcrylicCanvasColor,
                FixedDarkAcrylicCanvasColor);
            SetGradientColors(
                resources,
                "AuroraAccentGradientBrush",
                FixedDarkStrongCardColor,
                accentEnd);
        }
        else
        {
            SetGradientColors(
                resources,
                "AuroraPageBackgroundBrush",
                PageBackgroundColor(color, _darkTheme ? 0.07 : 0.14),
                PageBackgroundColor(accentEnd, _darkTheme ? 0.15 : 0.28),
                PageBackgroundColor(
                    _darkTheme ? ShiftHue(color, 24) : color,
                    _darkTheme ? 0.11 : 0.20));
            SetGradientColors(resources, "AuroraAccentGradientBrush", color, accentEnd);
        }

        var glass = _fixedDark
            ? FixedDarkAcrylicCardColor
            : _darkTheme
                ? GlassColor(142)
                : Color.FromArgb(253, 255, 255, 255);
        var glassStrong = _fixedDark
            ? FixedDarkAcrylicStrongCardColor
            : _darkTheme
                ? GlassColor(196)
                : Color.FromArgb(255, 255, 255, 255);
        var glassInput = _fixedDark
            ? FixedDarkAcrylicInputColor
            : _darkTheme
                ? GlassColor(190)
                : Color.FromArgb(255, 252, 252, 252);
        var border = _fixedDark
            ? FixedDarkAcrylicBorderColor
            : _darkTheme
                ? GlassColor(154)
                : Color.FromArgb(255, 234, 234, 234);
        var controlBorder = _fixedDark
            ? FixedDarkAcrylicBorderColor
            : _darkTheme
                ? border
                : Color.FromArgb(255, 234, 234, 234);
        var buttonSurface = _fixedDark
            ? FixedDarkAcrylicButtonColor
            : _darkTheme
                ? GlassColor(132)
                : Color.FromArgb(255, 252, 252, 252);
        var loadoutSlotBackground = _fixedDark
            ? FixedDarkAcrylicButtonColor
            : _darkTheme
                ? GlassColor(132)
                : Color.FromArgb(255, 36, 54, 79);
        var loadoutPoolBackground = _fixedDark
            ? FixedDarkAcrylicPaneColor
            : _darkTheme
                ? GlassColor(132)
                : Color.FromArgb(255, 32, 43, 58);
        var loadoutSlotBorder = _darkTheme
            ? controlBorder
            : Color.FromArgb(255, 36, 54, 79);
        var pane = _fixedDark
            ? FixedDarkAcrylicPaneColor
            : _darkTheme
                ? GlassColor(112)
                : Color.FromArgb(255, 250, 250, 250);
        var tableHeader = _fixedDark
            ? FixedDarkAcrylicTableHeaderColor
            : _darkTheme
                ? GlassColor(48)
                : Color.FromArgb(255, 247, 247, 247);
        var navHover = _fixedDark
            ? FixedDarkAcrylicNavHoverColor
            : _darkTheme
                ? GlassColor(76)
                : Color.FromArgb(255, 237, 237, 237);
        var navSelected = _fixedDark
            ? FixedDarkAcrylicNavSelectedColor
            : _customUiColor
                ? WithAlpha(_darkTheme ? (byte)42 : (byte)72, color)
                : _darkTheme
                    ? Color.FromArgb(255, 52, 52, 52)
                    : Color.FromArgb(255, 230, 230, 230);

        SetBrushColor(resources, "AuroraGlassBrush", glass);
        SetBrushColor(resources, "AuroraGlassStrongBrush", glassStrong);
        var strongGlassBackdrop = _fixedDark
            ? FixedDarkAcrylicCanvasColor
            : PageBackgroundColor(color, _darkTheme ? 0.10 : 0.12);
        SetBrushColor(
            resources,
            "AuroraGlassStrongOpaqueBrush",
            _fixedDark
                ? FixedDarkAcrylicDialogColor
                : CompositeOver(glassStrong, strongGlassBackdrop));
        SetBrushColor(resources, "AuroraGlassButtonBrush", buttonSurface);
        SetBrushColor(resources, "AuroraGlassInputBrush", glassInput);
        SetBrushColor(resources, "AuroraGlassBorderBrush", border);
        SetBrushColor(resources, "AuroraPaneBrush", pane);
        SetBrushColor(resources, "AuroraTableHeaderBrush", tableHeader);
        SetBrushColor(
            resources,
            "TableSurfaceBrush",
            _fixedDark
                ? FixedDarkAcrylicPaneColor
                : _darkTheme
                    ? pane
                    : Color.FromArgb(255, 253, 253, 253));
        SetBrushColor(resources, "AuroraNavHoverBrush", navHover);
        SetBrushColor(resources, "AuroraNavSelectedBrush", navSelected);
        SetBrushColor(
            resources,
            "AuroraPillBrush",
            _fixedDark
                ? Color.FromArgb(48, 255, 255, 255)
                : WithAlpha(_darkTheme ? (byte)56 : (byte)76, color));

        var customUiForeground = _fixedDark || RelativeLuminance(color) <= 0.55
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(255, 17, 17, 17);
        SetBrushColor(resources, "CustomUiBrush", color);
        SetBrushColor(resources, "CustomUiForegroundBrush", customUiForeground);
        SetBrushColor(
            resources,
            "CustomUiMutedBrush",
            _fixedDark
                ? Color.FromArgb(48, 255, 255, 255)
                : WithAlpha(_darkTheme ? (byte)48 : (byte)68, color));
        SetBrushColor(
            resources,
            "LegacyCheckBoxFillBrush",
            _darkTheme ? Color.FromArgb(0, 0, 0, 0) : WithAlpha(68, color));
        SetBrushColor(resources, "CustomUiPageBrush", Color.FromArgb(0, 0, 0, 0));
        SetBrushColor(resources, "CustomUiCardBrush", glass);
        var dialogBackground = _fixedDark
            ? FixedDarkAcrylicDialogColor
            : _darkTheme
                ? Blend(Color.FromArgb(255, 27, 24, 45), color, 0.08)
                : Color.FromArgb(255, 252, 252, 252);
        SetBrushColor(resources, "CustomUiDialogBrush", dialogBackground);
        SetBrushColor(
            resources,
            "DialogSurfaceBrush",
            _fixedDark
                ? FixedDarkCardColor
                : _darkTheme
                    ? Blend(Color.FromArgb(255, 27, 24, 45), color, 0.08)
                    : Color.FromArgb(255, 255, 255, 255));
        SetBrushColor(resources, "CustomUiButtonBrush", buttonSurface);
        SetBrushColor(
            resources,
            "CustomUiBorderBrush",
            _fixedDark ? Color.FromArgb(0, 0, 0, 0) : controlBorder);

        SetBrushColor(
            resources,
            "ToggleSwitchOnFillBrush",
            _darkTheme
                ? Color.FromArgb(255, 76, 194, 255)
                : Color.FromArgb(255, 15, 108, 189));
        SetBrushColor(
            resources,
            "ToggleSwitchOnHoverBrush",
            _darkTheme
                ? Color.FromArgb(255, 112, 208, 255)
                : Color.FromArgb(255, 17, 94, 163));
        SetBrushColor(
            resources,
            "ToggleSwitchOnPressedBrush",
            _darkTheme
                ? Color.FromArgb(255, 42, 167, 232)
                : Color.FromArgb(255, 12, 59, 94));
        SetBrushColor(
            resources,
            "ToggleSwitchOnStrokeBrush",
            _darkTheme
                ? Color.FromArgb(255, 76, 194, 255)
                : Color.FromArgb(255, 15, 108, 189));
        SetBrushColor(
            resources,
            "ToggleSwitchOffFillBrush",
            _darkTheme
                ? Color.FromArgb(255, 76, 76, 76)
                : Color.FromArgb(255, 229, 229, 229));
        SetBrushColor(
            resources,
            "ToggleSwitchOffHoverBrush",
            _darkTheme
                ? Color.FromArgb(255, 90, 90, 90)
                : Color.FromArgb(255, 218, 218, 218));
        SetBrushColor(
            resources,
            "ToggleSwitchOffPressedBrush",
            _darkTheme
                ? Color.FromArgb(255, 104, 104, 104)
                : Color.FromArgb(255, 200, 200, 200));
        SetBrushColor(
            resources,
            "ToggleSwitchOffStrokeBrush",
            _darkTheme
                ? Color.FromArgb(255, 144, 144, 144)
                : Color.FromArgb(255, 138, 138, 138));
        SetBrushColor(
            resources,
            "ToggleSwitchOnKnobBrush",
            Color.FromArgb(255, 255, 255, 255));
        SetBrushColor(
            resources,
            "ToggleSwitchOffKnobBrush",
            _darkTheme
                ? Color.FromArgb(255, 218, 218, 218)
                : Color.FromArgb(255, 90, 90, 90));

        SetBrushColor(
            resources,
            "ThemedAccentButtonBackgroundBrush",
            _fixedDark ? FixedDarkButtonColor : _darkTheme ? color : buttonSurface);
        SetBrushColor(
            resources,
            "ThemedAccentButtonBorderBrush",
            _fixedDark ? Color.FromArgb(0, 0, 0, 0) : _darkTheme ? color : controlBorder);
        SetBrushColor(
            resources,
            "LegacyAccountControlBackgroundBrush",
            buttonSurface);
        SetBrushColor(
            resources,
            "LegacyAccountControlBorderBrush",
            _fixedDark ? Color.FromArgb(0, 0, 0, 0) : controlBorder);
        SetBrushColor(
            resources,
            "LegacyAccountControlDisabledBackgroundBrush",
            Color.FromArgb(0, 0, 0, 0));
        SetBrushColor(
            resources,
            "LegacyAccountControlDisabledBorderBrush",
            Color.FromArgb(0, 0, 0, 0));
        SetBrushColor(
            resources,
            "LegacyAccountControlDisabledForegroundBrush",
            _darkTheme ? Color.FromArgb(255, 154, 154, 163) : Color.FromArgb(255, 138, 138, 138));
        SetBrushColor(resources, "LoadoutSlotBackgroundBrush", loadoutSlotBackground);
        SetBrushColor(resources, "LoadoutPoolBackgroundBrush", loadoutPoolBackground);
        SetBrushColor(resources, "LoadoutSlotBorderBrush", loadoutSlotBorder);
        SetBrushColor(
            resources,
            "LoadoutSlotLineBrush",
            _fixedDark
                ? Color.FromArgb(255, 154, 154, 164)
                : _darkTheme
                    ? color
                    : Color.FromArgb(255, 146, 155, 167));

        var heading = _fixedDark
            ? Color.FromArgb(255, 255, 255, 255)
            : _darkTheme
                ? Color.FromArgb(255, 245, 243, 255)
                : Color.FromArgb(255, 0, 0, 0);
        var body = _fixedDark
            ? Color.FromArgb(255, 245, 245, 245)
            : _darkTheme
                ? Color.FromArgb(255, 233, 231, 255)
                : Color.FromArgb(255, 17, 17, 17);
        var secondary = _fixedDark
            ? Color.FromArgb(255, 220, 220, 220)
            : _darkTheme
                ? Color.FromArgb(255, 233, 231, 255)
                : Color.FromArgb(255, 74, 74, 74);
        var muted = _fixedDark
            ? Color.FromArgb(255, 170, 170, 176)
            : _darkTheme
                ? Color.FromArgb(255, 184, 180, 240)
                : Color.FromArgb(255, 82, 82, 82);
        SetBrushColor(resources, "AuroraTextHeadingBrush", heading);
        SetBrushColor(resources, "AuroraTextBodyBrush", body);
        SetBrushColor(resources, "AuroraTextSecondaryBrush", secondary);
        SetBrushColor(resources, "AuroraTextMutedBrush", muted);
        SetBrushColor(resources, "LegacyAccountControlForegroundBrush", body);
        SetBrushColor(
            resources,
            "ThemedAccentButtonForegroundBrush",
            _darkTheme ? customUiForeground : body);
        SetBrushColor(
            resources,
            "LoadoutSlotForegroundBrush",
            _darkTheme ? body : Color.FromArgb(255, 255, 255, 255));

        foreach (var key in AccentBrushKeys)
        {
            var brushColor = key == "AccentFillColorSecondaryBrush"
                ? Lighten(color, 0.14)
                : key == "AccentFillColorTertiaryBrush"
                    ? Darken(color, 0.10)
                    : color;
            SetBrushColor(resources, key, brushColor);
        }
    }

    private Color GlassColor(byte lightAlpha)
    {
        if (!_darkTheme)
        {
            return Color.FromArgb(lightAlpha, 255, 255, 255);
        }

        var alpha = (byte)Math.Clamp(lightAlpha * 0.28, 18, 72);
        return Color.FromArgb(alpha, 255, 255, 255);
    }

    private Color PageBackgroundColor(Color tint, double amount)
    {
        if (!_darkTheme)
        {
            return Blend(
                Color.FromArgb(255, 255, 255, 255),
                tint,
                Math.Clamp(amount * 2.4, 0, 0.70));
        }

        // 在保留深色层次的同时提亮页底，并让用户选择的界面颜色更明显地参与背景渐变。
        var effectiveAmount = Math.Clamp(amount * 1.8, 0, 0.32);
        var baseColor = Blend(Color.FromArgb(255, 36, 33, 52), tint, effectiveAmount);
        return Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B);
    }

    /// <summary>把自定义主题解析为实际使用的浅色/深色基础模式。</summary>
    internal static string ResolveEffectiveTheme(string? theme, string? customColor)
    {
        if (string.Equals(theme, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            var color = TryParseColor(customColor) ?? AuroraPrimaryColor;
            return IsDarkTheme(theme, color) ? "Dark" : "Light";
        }

        if (string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            return "Light";
        }

        if (string.Equals(theme, "FixedDark", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase))
        {
            return "Dark";
        }

        // Default/跟随系统必须解析成系统当前的实际明暗模式，否则 Windows 为浅色时
        // 自定义界面颜色仍会被视为可用，和明确的浅色主题表现不一致。
        return Application.Current.RequestedTheme == ApplicationTheme.Dark
            ? "Dark"
            : "Light";
    }

    /// <summary>返回与当前主题解析结果一致的 WinUI ElementTheme。</summary>
    internal static ElementTheme ResolveElementTheme(string? theme, string? customColor) =>
        ResolveEffectiveTheme(theme, customColor) switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

    /// <summary>只有「自定义」主题允许用户颜色和自定义背景。</summary>
    internal static bool UsesCustomUiColor(string? theme) =>
        string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);

    private static bool IsDarkTheme(string? theme, Color customColor)
    {
        if (string.Equals(theme, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            // 自定义主题按颜色亮度自动选择基础模式，避免深色配色配浅色文字。
            return RelativeLuminance(customColor) < 0.18;
        }

        return string.Equals(theme, "FixedDark", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(theme, "Default", StringComparison.OrdinalIgnoreCase) &&
                Application.Current.RequestedTheme == ApplicationTheme.Dark);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Linearize(byte channel)
        {
            var value = channel / 255.0;
            return value <= 0.04045
                ? value / 12.92
                : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(color.R) +
            0.7152 * Linearize(color.G) +
            0.0722 * Linearize(color.B);
    }
    private static void SetBrushColor(
        Microsoft.UI.Xaml.ResourceDictionary resources,
        string key,
        Color color)
    {
        if (resources[key] is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    private static void SetGradientColors(
        Microsoft.UI.Xaml.ResourceDictionary resources,
        string key,
        params Color[] colors)
    {
        if (colors.Length == 0)
        {
            return;
        }

        // Native AOT 下 ResourceDictionary 索引器可能把派生画刷投影成 Brush，
        // 导致 is LinearGradientBrush 失败；此时重建画刷并写回资源字典。
        LinearGradientBrush brush;
        if (resources[key] is LinearGradientBrush existing)
        {
            brush = existing;
        }
        else
        {
            brush = new LinearGradientBrush();
            resources[key] = brush;
        }

        var stops = brush.GradientStops;
        var offsets = colors.Length == 3 ? new[] { 0d, 0.42d, 1d } : new[] { 0d, 1d };
        for (var index = 0; index < colors.Length; index++)
        {
            var offset = index < offsets.Length ? offsets[index] : (double)index / (colors.Length - 1);
            if (index < stops.Count)
            {
                stops[index].Color = colors[index];
                stops[index].Offset = offset;
            }
            else
            {
                stops.Add(new GradientStop { Color = colors[index], Offset = offset });
            }
        }

        while (stops.Count > colors.Length)
        {
            stops.RemoveAt(stops.Count - 1);
        }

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

    private static (double Hue, double Saturation, double Lightness) ToHsl(Color color)
    {
        var r = color.R / 255.0;
        var g = color.G / 255.0;
        var b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var lightness = (max + min) / 2.0;
        var delta = max - min;
        if (delta == 0)
        {
            return (0, 0, lightness);
        }

        var saturation = lightness > 0.5
            ? delta / (2.0 - max - min)
            : delta / (max + min);
        double hue;
        if (max == r)
        {
            hue = ((g - b) / delta + (g < b ? 6 : 0)) * 60;
        }
        else if (max == g)
        {
            hue = ((b - r) / delta + 2) * 60;
        }
        else
        {
            hue = ((r - g) / delta + 4) * 60;
        }

        return (hue, saturation, lightness);
    }

    private static Color FromHsl(double hue, double saturation, double lightness)
    {
        hue = (hue % 360 + 360) % 360;
        var c = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = c * (1 - Math.Abs((hue / 60) % 2 - 1));
        var m = lightness - c / 2;
        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return Color.FromArgb(
            255,
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    private static Color ShiftHue(Color color, double delta)
    {
        var (hue, saturation, lightness) = ToHsl(color);
        return FromHsl(hue + delta, saturation, lightness);
    }

    private static Color Blend(Color first, Color second, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            255,
            (byte)Math.Round(first.R + (second.R - first.R) * amount),
            (byte)Math.Round(first.G + (second.G - first.G) * amount),
            (byte)Math.Round(first.B + (second.B - first.B) * amount));
    }

    private static Color CompositeOver(Color foreground, Color background)
    {
        var alpha = foreground.A / 255d;
        return Color.FromArgb(
            255,
            (byte)Math.Round(foreground.R * alpha + background.R * (1 - alpha)),
            (byte)Math.Round(foreground.G * alpha + background.G * (1 - alpha)),
            (byte)Math.Round(foreground.B * alpha + background.B * (1 - alpha)));
    }

    private static Color WithAlpha(byte alpha, Color color) =>
        Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Color Lighten(Color color, double amount)
    {
        return Color.FromArgb(
            color.A,
            (byte)Math.Min(255, color.R + (255 - color.R) * amount),
            (byte)Math.Min(255, color.G + (255 - color.G) * amount),
            (byte)Math.Min(255, color.B + (255 - color.B) * amount));
    }

    private static Color Darken(Color color, double amount)
    {
        return Color.FromArgb(
            color.A,
            (byte)Math.Max(0, color.R * (1 - amount)),
            (byte)Math.Max(0, color.G * (1 - amount)),
            (byte)Math.Max(0, color.B * (1 - amount)));
    }
}
