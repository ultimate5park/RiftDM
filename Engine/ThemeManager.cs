using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace RiftDM.Engine;

public static class ThemeManager
{
    public const string DefaultDarkBg = "#0D1119";
    public const string DefaultLightBg = "#F8FAFC";
    public const string DefaultAccent = "#0284C7";
    public const string DefaultEffect = "Solid";

    private static readonly object TrackedLock = new();
    private static readonly List<WeakReference<Window>> TrackedWindows = new();

    public static bool IsLightMode { get; private set; }
    public static string CurrentEffect { get; private set; } = DefaultEffect;
    public static string CurrentSolidWindowBg { get; private set; } = DefaultDarkBg;

    public static IBrush StatusActiveBrush { get; private set; } = new SolidColorBrush(Color.Parse("#38BDF8"));
    public static IBrush StatusCompletedBrush { get; private set; } = new SolidColorBrush(Color.Parse("#4ADE80"));
    public static IBrush StatusWarningBrush { get; private set; } = new SolidColorBrush(Color.Parse("#FBBF24"));
    public static IBrush StatusErrorBrush { get; private set; } = new SolidColorBrush(Color.Parse("#F87171"));
    public static IBrush StatusMutedBrush { get; private set; } = new SolidColorBrush(Color.Parse("#94A3B8"));

    public static IBrush ProgressActiveBrush { get; private set; } = BuildProgressGradient("#0369A1", "#0284C7", "#38BDF8");
    public static IBrush ProgressPausedBrush { get; private set; } = BuildProgressGradient("#B45309", "#F59E0B", "#FDE047");
    public static IBrush ProgressCompletedBrush { get; private set; } = BuildProgressGradient("#047857", "#10B981", "#4ADE80");
    public static IBrush ProgressErrorBrush { get; private set; } = BuildProgressGradient("#991B1B", "#DC2626", "#F87171");

    public static IBrush ProgressActiveGlowBrush { get; private set; } = new SolidColorBrush(Color.Parse("#38BDF8"));
    public static IBrush ProgressPausedGlowBrush { get; private set; } = new SolidColorBrush(Color.Parse("#F59E0B"));
    public static IBrush ProgressCompletedGlowBrush { get; private set; } = new SolidColorBrush(Color.Parse("#22C55E"));
    public static IBrush ProgressErrorGlowBrush { get; private set; } = new SolidColorBrush(Color.Parse("#EF4444"));

    private static LinearGradientBrush BuildProgressGradient(string startHex, string midHex, string endHex)
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops = new GradientStops
            {
                new GradientStop(Color.Parse(startHex), 0.0),
                new GradientStop(Color.Parse(midHex), 0.55),
                new GradientStop(Color.Parse(endHex), 1.0)
            }
        };
    }

    public static event Action? ThemeChanged;

    public static string NormalizeEffect(string? effect)
    {
        return (effect ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "mica" => "Mica",
            "acrylic" => "Acrylic",
            "frosted" => "Frosted",
            "liquidglass" or "liquid glass" or "liquid" => "LiquidGlass",
            _ => "Solid"
        };
    }

    public static string NormalizeHex(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length == 7 && TryParseRgb(s, out _, out _, out _))
            return s.ToUpperInvariant();
        return fallback;
    }

    public static bool TryParseRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return false;
        return byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    private static double RelativeLuminance(byte r, byte g, byte b) =>
        (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;

    private static string BlendHex(byte r1, byte g1, byte b1, byte r2, byte g2, byte b2, double amount)
    {
        double a = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Clamp(Math.Round(r1 + (r2 - r1) * a), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(g1 + (g2 - g1) * a), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(b1 + (b2 - b1) * a), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static string ShiftBrightness(byte r, byte g, byte b, double factor)
    {
        if (factor >= 0)
            return BlendHex(r, g, b, 255, 255, 255, factor);
        return BlendHex(r, g, b, 0, 0, 0, -factor);
    }

    public static void AttachWindow(Window window)
    {
        if (window == null) return;
        lock (TrackedLock)
        {
            TrackedWindows.RemoveAll(wr => !wr.TryGetTarget(out _));
            TrackedWindows.Add(new WeakReference<Window>(window));
        }

        ApplyBackdropToWindow(window, CurrentEffect, CurrentSolidWindowBg);
    }

    private static void ApplyBackdropToWindow(Window window, string effect, string solidWindowBgHex)
    {
        try
        {
            window.TransparencyLevelHint = effect switch
            {
                "Mica" => new[] { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None },
                "Acrylic" => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None },
                "Frosted" => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None },
                "LiquidGlass" => new[] { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None },
                _ => new[] { WindowTransparencyLevel.None }
            };

            if (Color.TryParse(solidWindowBgHex, out var fallbackColor))
            {
                window.TransparencyBackgroundFallback = new SolidColorBrush(fallbackColor);
            }
        }
        catch { }
    }

    private static void UpdateAllTrackedWindows(string effect, string solidWindowBgHex)
    {
        List<Window> alive = new();
        lock (TrackedLock)
        {
            for (int i = TrackedWindows.Count - 1; i >= 0; i--)
            {
                if (TrackedWindows[i].TryGetTarget(out var w))
                    alive.Add(w);
                else
                    TrackedWindows.RemoveAt(i);
            }
        }

        foreach (var w in alive)
        {
            ApplyBackdropToWindow(w, effect, solidWindowBgHex);
        }
    }

    public static ThemePaletteDto BuildPalette(AppSettingsData? settings)
    {
        string mode = string.Equals(settings?.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        string bgDefault = mode == "Light" ? DefaultLightBg : DefaultDarkBg;
        string bgHex = NormalizeHex(settings?.BackgroundColor, bgDefault);
        string accentHex = NormalizeHex(settings?.AccentColor, DefaultAccent);
        string effect = NormalizeEffect(settings?.TransparencyEffect);

        return BuildPalette(mode, bgHex, accentHex, effect);
    }

    public static ThemePaletteDto BuildPalette(string mode, string bgHex, string accentHex, string effect = "Solid")
    {
        bool light = string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase);
        bgHex = NormalizeHex(bgHex, light ? DefaultLightBg : DefaultDarkBg);
        accentHex = NormalizeHex(accentHex, DefaultAccent);
        effect = NormalizeEffect(effect);

        TryParseRgb(bgHex, out byte br, out byte bg, out byte bb);
        TryParseRgb(accentHex, out byte ar, out byte ag, out byte ab);

        double bgLum = RelativeLuminance(br, bg, bb);
        bool effectiveLight = bgLum > 0.52;

        double accLum = RelativeLuminance(ar, ag, ab);
        string accentFg = accLum > 0.62 ? "#0F172A" : "#FFFFFF";

        if (effectiveLight)
        {
            string titleBg = ShiftBrightness(br, bg, bb, -0.045);
            string surfaceBg = ShiftBrightness(br, bg, bb, -0.025);
            string border = ShiftBrightness(br, bg, bb, -0.14);
            string rowBorder = ShiftBrightness(br, bg, bb, -0.08);
            string btnBg = ShiftBrightness(br, bg, bb, -0.055);
            string btnHover = ShiftBrightness(br, bg, bb, -0.105);
            string accentHover = ShiftBrightness(ar, ag, ab, -0.14);
            string accentSoft = BlendHex(br, bg, bb, ar, ag, ab, 0.14);
            string accentText = accLum > 0.45 ? ShiftBrightness(ar, ag, ab, -0.25) : accentHex;

            return new ThemePaletteDto
            {
                Mode = "Light",
                Effect = effect,
                WindowBg = bgHex,
                TitleBarBg = titleBg,
                SurfaceBg = surfaceBg,
                Border = border,
                RowBorder = rowBorder,
                ButtonBg = btnBg,
                ButtonHover = btnHover,
                Accent = accentHex,
                AccentHover = accentHover,
                AccentSoft = accentSoft,
                AccentText = accentText,
                AccentFg = accentFg,
                TextPrimary = "#0F172A",
                TextSecondary = "#334155",
                TextMuted = "#64748B"
            };
        }
        else
        {
            string titleBg = ShiftBrightness(br, bg, bb, -0.22);
            string surfaceBg = ShiftBrightness(br, bg, bb, 0.045);
            string border = ShiftBrightness(br, bg, bb, 0.13);
            string rowBorder = ShiftBrightness(br, bg, bb, 0.06);
            string btnBg = ShiftBrightness(br, bg, bb, 0.085);
            string btnHover = ShiftBrightness(br, bg, bb, 0.145);
            string accentHover = ShiftBrightness(ar, ag, ab, -0.14);
            string accentSoft = BlendHex(br, bg, bb, ar, ag, ab, 0.22);
            string accentText = accLum < 0.42 ? ShiftBrightness(ar, ag, ab, 0.32) : accentHex;

            return new ThemePaletteDto
            {
                Mode = "Dark",
                Effect = effect,
                WindowBg = bgHex,
                TitleBarBg = titleBg,
                SurfaceBg = surfaceBg,
                Border = border,
                RowBorder = rowBorder,
                ButtonBg = btnBg,
                ButtonHover = btnHover,
                Accent = accentHex,
                AccentHover = accentHover,
                AccentSoft = accentSoft,
                AccentText = accentText,
                AccentFg = accentFg,
                TextPrimary = "#F1F5F9",
                TextSecondary = "#CBD5E1",
                TextMuted = "#94A3B8"
            };
        }
    }

    public static void ApplyToApplication(AppSettingsData settings)
    {
        var p = BuildPalette(settings);
        ApplyPalette(p);
    }

    public static void ApplyPalette(ThemePaletteDto p)
    {
        bool light = string.Equals(p.Mode, "Light", StringComparison.OrdinalIgnoreCase);
        string effect = NormalizeEffect(p.Effect);
        IsLightMode = light;
        CurrentEffect = effect;
        CurrentSolidWindowBg = p.WindowBg;

        StatusActiveBrush = new SolidColorBrush(Color.Parse(p.AccentText));
        StatusCompletedBrush = new SolidColorBrush(Color.Parse(light ? "#15803D" : "#4ADE80"));
        StatusWarningBrush = new SolidColorBrush(Color.Parse(light ? "#B45309" : "#FBBF24"));
        StatusErrorBrush = new SolidColorBrush(Color.Parse(light ? "#DC2626" : "#F87171"));
        StatusMutedBrush = new SolidColorBrush(Color.Parse(p.TextMuted));

        TryParseRgb(p.Accent, out byte ar, out byte ag, out byte ab);
        string activeStart = ShiftBrightness(ar, ag, ab, light ? -0.22 : -0.18);
        string activeEnd = ShiftBrightness(ar, ag, ab, light ? 0.16 : 0.36);

        ProgressActiveBrush = BuildProgressGradient(activeStart, p.Accent, activeEnd);
        ProgressPausedBrush = light
            ? BuildProgressGradient("#B45309", "#D97706", "#F59E0B")
            : BuildProgressGradient("#B45309", "#F59E0B", "#FDE047");
        ProgressCompletedBrush = light
            ? BuildProgressGradient("#15803D", "#16A34A", "#22C55E")
            : BuildProgressGradient("#047857", "#10B981", "#4ADE80");
        ProgressErrorBrush = light
            ? BuildProgressGradient("#B91C1C", "#DC2626", "#EF4444")
            : BuildProgressGradient("#991B1B", "#DC2626", "#F87171");

        ProgressActiveGlowBrush = new SolidColorBrush(Color.Parse(activeEnd));
        ProgressPausedGlowBrush = new SolidColorBrush(Color.Parse(light ? "#D97706" : "#F59E0B"));
        ProgressCompletedGlowBrush = new SolidColorBrush(Color.Parse(light ? "#16A34A" : "#22C55E"));
        ProgressErrorGlowBrush = new SolidColorBrush(Color.Parse(light ? "#DC2626" : "#EF4444"));

        var app = Application.Current;
        if (app == null) return;

        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        TryParseRgb(p.WindowBg, out byte wr, out byte wg, out byte wb);
        string sidebarBg = light ? ShiftBrightness(wr, wg, wb, -0.03) : ShiftBrightness(wr, wg, wb, 0.025);
        string inputBg = light ? "#FFFFFF" : ShiftBrightness(wr, wg, wb, -0.18);
        string disabledBg = light ? ShiftBrightness(wr, wg, wb, -0.02) : ShiftBrightness(wr, wg, wb, 0.03);
        string progressTrack = light ? ShiftBrightness(wr, wg, wb, -0.11) : ShiftBrightness(wr, wg, wb, 0.10);

        // Compute alpha levels so Windows Mica / Acrylic / Frosted Glass visibly shine through
        byte winAlpha = 255;
        byte chromeAlpha = 255;
        byte surfaceAlpha = 255;
        byte btnAlpha = 255;
        byte inputAlpha = 255;
        string borderHex = p.Border;

        if (effect == "Mica")
        {
            winAlpha = light ? (byte)220 : (byte)210;
            chromeAlpha = light ? (byte)202 : (byte)192;
            surfaceAlpha = light ? (byte)212 : (byte)202;
            btnAlpha = light ? (byte)228 : (byte)218;
            inputAlpha = light ? (byte)236 : (byte)218;
        }
        else if (effect == "Acrylic")
        {
            // Boosted tint opacity so secondary/muted text stays sharp over bright white windows
            winAlpha = light ? (byte)214 : (byte)204;
            chromeAlpha = light ? (byte)196 : (byte)184;
            surfaceAlpha = light ? (byte)208 : (byte)196;
            btnAlpha = light ? (byte)224 : (byte)214;
            inputAlpha = light ? (byte)232 : (byte)212;
        }
        else if (effect == "Frosted")
        {
            // Balanced frosted translucency with higher legibility over bright backgrounds
            winAlpha = light ? (byte)196 : (byte)178;
            chromeAlpha = light ? (byte)178 : (byte)162;
            surfaceAlpha = light ? (byte)190 : (byte)174;
            btnAlpha = light ? (byte)214 : (byte)198;
            inputAlpha = light ? (byte)224 : (byte)202;
            borderHex = light ? ShiftBrightness(wr, wg, wb, -0.20) : ShiftBrightness(wr, wg, wb, 0.26);
        }
        else if (effect == "LiquidGlass")
        {
            // Authentic glossy Liquid Glass: clear tinted depth, refractive sheen & crisp specular rim
            winAlpha = light ? (byte)162 : (byte)138;
            chromeAlpha = light ? (byte)136 : (byte)112;
            surfaceAlpha = light ? (byte)154 : (byte)128;
            btnAlpha = light ? (byte)186 : (byte)156;
            inputAlpha = light ? (byte)216 : (byte)176;
            borderHex = light ? ShiftBrightness(wr, wg, wb, -0.14) : ShiftBrightness(wr, wg, wb, 0.34);
        }

        // Specular card border for Liquid Glass (bright diagonal glass-rim sheen + subtle depth bevel)
        IBrush cardBorderBrush;
        if (effect == "LiquidGlass")
        {
            if (!TryParseRgb(borderHex, out byte bdrR, out byte bdrG, out byte bdrB))
            {
                bdrR = 100;
                bdrG = 116;
                bdrB = 139;
            }
            Color rimTop = light ? Color.FromArgb(245, 255, 255, 255) : Color.FromArgb(175, 255, 255, 255);
            Color rimMid = Color.FromArgb(light ? (byte)115 : (byte)55, bdrR, bdrG, bdrB);
            Color rimBot = light ? Color.FromArgb(145, 148, 163, 184) : Color.FromArgb(120, 255, 255, 255);
            cardBorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(rimTop, 0.0),
                    new GradientStop(rimMid, 0.45),
                    new GradientStop(rimBot, 1.0)
                }
            };
        }
        else
        {
            byte ba = effect == "Frosted" ? (byte)195 : (byte)255;
            TryParseRgb(borderHex, out byte br2, out byte bg2, out byte bb2);
            cardBorderBrush = new SolidColorBrush(Color.FromArgb(ba, br2, bg2, bb2));
        }
        app.Resources["BrushGlassCardBorder"] = cardBorderBrush;

        static IBrush BuildLiquidSheenBrush(string hex, byte baseAlpha, bool isLight, bool strongSheen)
        {
            if (!TryParseRgb(hex, out byte r, out byte g, out byte b))
                return new SolidColorBrush(Color.Parse(hex));
            byte topAlpha = (byte)Math.Min(255, baseAlpha + (isLight ? 42 : (strongSheen ? 38 : 26)));
            byte midAlpha = (byte)Math.Max(60, baseAlpha - (strongSheen ? 22 : 14));
            byte botAlpha = (byte)Math.Min(255, baseAlpha + 16);
            Color top = isLight
                ? Color.FromArgb(topAlpha, (byte)Math.Min(255, r + 28), (byte)Math.Min(255, g + 28), (byte)Math.Min(255, b + 32))
                : Color.FromArgb(topAlpha, (byte)Math.Min(255, r + 52), (byte)Math.Min(255, g + 56), (byte)Math.Min(255, b + 66));
            Color mid = Color.FromArgb(midAlpha, r, g, b);
            Color bot = isLight
                ? Color.FromArgb(botAlpha, r, g, b)
                : Color.FromArgb(botAlpha, (byte)Math.Max(0, r - 6), (byte)Math.Max(0, g - 6), (byte)Math.Max(0, b - 4));
            return new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.2, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.8, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(top, 0.0),
                    new GradientStop(mid, 0.42),
                    new GradientStop(bot, 1.0)
                }
            };
        }

        SetBrush(app, "BrushSolidWindowBg", p.WindowBg, 255);
        if (effect == "LiquidGlass")
        {
            app.Resources["BrushWindowBg"] = BuildLiquidSheenBrush(p.WindowBg, winAlpha, light, strongSheen: false);
            app.Resources["BrushTitleBarBg"] = BuildLiquidSheenBrush(p.TitleBarBg, chromeAlpha, light, strongSheen: true);
            app.Resources["BrushToolbarBg"] = BuildLiquidSheenBrush(p.SurfaceBg, surfaceAlpha, light, strongSheen: true);
            app.Resources["BrushSidebarBg"] = BuildLiquidSheenBrush(sidebarBg, chromeAlpha, light, strongSheen: false);
            app.Resources["BrushSurfaceBg"] = BuildLiquidSheenBrush(p.SurfaceBg, surfaceAlpha, light, strongSheen: true);
            app.Resources["BrushHeaderBg"] = BuildLiquidSheenBrush(p.SurfaceBg, surfaceAlpha, light, strongSheen: true);
            app.Resources["BrushButtonBg"] = BuildLiquidSheenBrush(p.ButtonBg, btnAlpha, light, strongSheen: true);
            app.Resources["BrushButtonHover"] = BuildLiquidSheenBrush(p.ButtonHover, (byte)Math.Min(255, btnAlpha + 28), light, strongSheen: true);
            app.Resources["BrushInputBg"] = BuildLiquidSheenBrush(inputBg, inputAlpha, light, strongSheen: false);
        }
        else
        {
            SetBrush(app, "BrushWindowBg", p.WindowBg, winAlpha);
            SetBrush(app, "BrushTitleBarBg", p.TitleBarBg, chromeAlpha);
            SetBrush(app, "BrushToolbarBg", p.SurfaceBg, surfaceAlpha);
            SetBrush(app, "BrushSidebarBg", sidebarBg, chromeAlpha);
            SetBrush(app, "BrushSurfaceBg", p.SurfaceBg, surfaceAlpha);
            SetBrush(app, "BrushHeaderBg", p.SurfaceBg, surfaceAlpha);
            SetBrush(app, "BrushButtonBg", p.ButtonBg, btnAlpha);
            SetBrush(app, "BrushButtonHover", p.ButtonHover, (byte)Math.Min(255, btnAlpha + 25));
            SetBrush(app, "BrushInputBg", inputBg, inputAlpha);
        }
        // Popups / ContextMenus / ComboBox dropdowns have no DWM backdrop blur — keep them crisp & fully opaque
        SetBrush(app, "BrushPopupBg", p.SurfaceBg, 255);
        SetBrush(app, "BrushPopupBorder", borderHex, 255);
        if (app.Resources["BrushPopupBg"] is IBrush popupBg)
        {
            app.Resources["MenuFlyoutPresenterBackground"] = popupBg;
            app.Resources["ComboBoxDropDownBackground"] = popupBg;
            app.Resources["ToolTipBackground"] = popupBg;
        }
        if (app.Resources["BrushPopupBorder"] is IBrush popupBorder)
        {
            app.Resources["MenuFlyoutPresenterBorderBrush"] = popupBorder;
            app.Resources["ComboBoxDropDownBorderBrush"] = popupBorder;
            app.Resources["ToolTipBorderBrush"] = popupBorder;
        }
        SetBrush(app, "BrushBorder", borderHex, effect is "Frosted" or "LiquidGlass" ? (byte)185 : (byte)255);
        SetBrush(app, "BrushRowBorder", p.RowBorder, effect == "Solid" ? (byte)255 : (byte)135);
        SetBrush(app, "BrushButtonDisabledBg", disabledBg, surfaceAlpha);
        SetBrush(app, "BrushProgressTrack", progressTrack, btnAlpha);
        app.Resources["BrushProgressActive"] = ProgressActiveBrush;
        app.Resources["BrushProgressPaused"] = ProgressPausedBrush;
        app.Resources["BrushProgressCompleted"] = ProgressCompletedBrush;
        app.Resources["BrushProgressError"] = ProgressErrorBrush;

        SetBrush(app, "BrushAccent", p.Accent, 255);
        SetBrush(app, "BrushAccentHover", p.AccentHover, 255);
        SetBrush(app, "BrushAccentSoft", p.AccentSoft, effect == "Solid" ? (byte)255 : (byte)215);
        SetBrush(app, "BrushAccentText", p.AccentText, 255);
        SetBrush(app, "BrushAccentFg", p.AccentFg, 255);

        // Sync FluentTheme built-in Accent palette & CheckBox / RadioButton / ListBoxItem accent brushes
        ApplyFluentAccentOverrides(app, p, light);

        bool isGlass = effect is "Acrylic" or "Frosted" or "LiquidGlass";
        string secText = isGlass ? (light ? "#1E293B" : "#E2E8F0") : p.TextSecondary;
        string mutText = isGlass ? (light ? "#475569" : "#BCC9DA") : p.TextMuted;
        SetBrush(app, "BrushTextPrimary", p.TextPrimary, 255);
        SetBrush(app, "BrushTextSecondary", secText, 255);
        SetBrush(app, "BrushTextMuted", mutText, 255);
        StatusMutedBrush = new SolidColorBrush(Color.Parse(mutText));

        SetBrush(app, "BrushDangerBg", light ? "#DC2626" : "#991B1B", 255);
        SetBrush(app, "BrushDangerHover", "#B91C1C", 255);
        SetBrush(app, "BrushDangerText", light ? "#DC2626" : "#FCA5A5", 255);

        UpdateAllTrackedWindows(effect, p.WindowBg);
        ThemeChanged?.Invoke();
    }

    private static void ApplyFluentAccentOverrides(Application app, ThemePaletteDto p, bool light)
    {
        if (!Color.TryParse(p.Accent, out var accentColor)) return;
        Color.TryParse(p.AccentHover, out var accentHoverColor);
        Color.TryParse(p.AccentFg, out var accentFgColor);

        try
        {
            var fluent = app.Styles.OfType<FluentTheme>().FirstOrDefault();
            if (fluent != null)
            {
                if (!fluent.Palettes.TryGetValue(ThemeVariant.Dark, out var darkPal) || darkPal == null)
                {
                    darkPal = new ColorPaletteResources();
                    fluent.Palettes[ThemeVariant.Dark] = darkPal;
                }
                darkPal.Accent = accentColor;

                if (!fluent.Palettes.TryGetValue(ThemeVariant.Light, out var lightPal) || lightPal == null)
                {
                    lightPal = new ColorPaletteResources();
                    fluent.Palettes[ThemeVariant.Light] = lightPal;
                }
                lightPal.Accent = accentColor;
            }
        }
        catch { }

        var accentBrush = new SolidColorBrush(accentColor);
        var hoverBrush = new SolidColorBrush(accentHoverColor);
        var fgBrush = new SolidColorBrush(accentFgColor);

        app.Resources["SystemAccentColor"] = accentColor;
        app.Resources["SystemAccentColorDark1"] = accentHoverColor;
        app.Resources["SystemAccentColorLight1"] = accentColor;

        // CheckBox checked & indeterminate states
        app.Resources["CheckBoxCheckBackgroundFillChecked"] = accentBrush;
        app.Resources["CheckBoxCheckBackgroundFillCheckedPointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundFillCheckedPressed"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeChecked"] = accentBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeCheckedPressed"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundFillIndeterminate"] = accentBrush;
        app.Resources["CheckBoxCheckBackgroundFillIndeterminatePointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundFillIndeterminatePressed"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeIndeterminate"] = accentBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeIndeterminatePointerOver"] = hoverBrush;
        app.Resources["CheckBoxCheckBackgroundStrokeIndeterminatePressed"] = hoverBrush;
        app.Resources["CheckBoxCheckGlyphForegroundChecked"] = fgBrush;
        app.Resources["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = fgBrush;
        app.Resources["CheckBoxCheckGlyphForegroundCheckedPressed"] = fgBrush;
        app.Resources["CheckBoxCheckGlyphForegroundIndeterminate"] = fgBrush;
        app.Resources["CheckBoxCheckGlyphForegroundIndeterminatePointerOver"] = fgBrush;
        app.Resources["CheckBoxCheckGlyphForegroundIndeterminatePressed"] = fgBrush;

        // RadioButton checked states
        app.Resources["RadioButtonOuterEllipseCheckedFill"] = accentBrush;
        app.Resources["RadioButtonOuterEllipseCheckedFillPointerOver"] = hoverBrush;
        app.Resources["RadioButtonOuterEllipseCheckedStroke"] = accentBrush;
        app.Resources["RadioButtonOuterEllipseCheckedStrokePointerOver"] = hoverBrush;
        app.Resources["RadioButtonCheckGlyphFill"] = fgBrush;
        app.Resources["RadioButtonCheckGlyphFillPointerOver"] = fgBrush;

        // ListBoxItem / ComboBoxItem selection highlight brushes
        byte lowAlpha = light ? (byte)46 : (byte)64;
        byte medAlpha = light ? (byte)72 : (byte)96;
        byte highAlpha = light ? (byte)96 : (byte)128;
        app.Resources["SystemControlHighlightListAccentLowBrush"] = new SolidColorBrush(Color.FromArgb(lowAlpha, accentColor.R, accentColor.G, accentColor.B));
        app.Resources["SystemControlHighlightListAccentMediumBrush"] = new SolidColorBrush(Color.FromArgb(medAlpha, accentColor.R, accentColor.G, accentColor.B));
        app.Resources["SystemControlHighlightListAccentHighBrush"] = new SolidColorBrush(Color.FromArgb(highAlpha, accentColor.R, accentColor.G, accentColor.B));
        app.Resources["SystemControlHighlightAccentBrush"] = accentBrush;
    }

    private static void SetBrush(Application app, string key, string hex, byte alpha)
    {
        if (Color.TryParse(hex, out var c))
        {
            app.Resources[key] = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }
    }
}
