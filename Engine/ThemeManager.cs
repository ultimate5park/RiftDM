using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace RiftDM.Engine;

public static class ThemeManager
{
    public const string DefaultDarkBg = "#0D1119";
    public const string DefaultDarkBgEnd = "#1E1B4B";
    public const string DefaultLightBg = "#F8FAFC";
    public const string DefaultLightBgEnd = "#DBEAFE";
    public const string DefaultAccent = "#0284C7";
    public const string DefaultEffect = "Solid";
    public const string DefaultBackgroundStyle = "Single";
    public const string DefaultGradientDirection = "Diagonal";

    private static readonly object TrackedLock = new();
    private static readonly List<WeakReference<Window>> TrackedWindows = new();
    private static readonly WindowTransparencyLevel[] HintMica =
        { WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None };
    private static readonly WindowTransparencyLevel[] HintAcrylic =
        { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None };
    private static readonly WindowTransparencyLevel[] HintNone =
        { WindowTransparencyLevel.None };

    public static bool IsLightMode { get; private set; }
    public static string CurrentEffect { get; private set; } = DefaultEffect;
    public static string CurrentSolidWindowBg { get; private set; } = DefaultDarkBg;

    private static readonly SolidColorBrush MutableStatusActive = new(Color.Parse("#38BDF8"));
    private static readonly SolidColorBrush MutableStatusCompleted = new(Color.Parse("#4ADE80"));
    private static readonly SolidColorBrush MutableStatusWarning = new(Color.Parse("#FBBF24"));
    private static readonly SolidColorBrush MutableStatusError = new(Color.Parse("#F87171"));
    private static readonly SolidColorBrush MutableStatusMuted = new(Color.Parse("#94A3B8"));

    private static readonly LinearGradientBrush MutableProgressActive = BuildProgressGradient("#0369A1", "#0284C7", "#38BDF8");
    private static readonly LinearGradientBrush MutableProgressPaused = BuildProgressGradient("#B45309", "#F59E0B", "#FDE047");
    private static readonly LinearGradientBrush MutableProgressCompleted = BuildProgressGradient("#047857", "#10B981", "#4ADE80");
    private static readonly LinearGradientBrush MutableProgressError = BuildProgressGradient("#991B1B", "#DC2626", "#F87171");

    private static readonly SolidColorBrush MutableGlowActive = new(Color.Parse("#38BDF8"));
    private static readonly SolidColorBrush MutableGlowPaused = new(Color.Parse("#F59E0B"));
    private static readonly SolidColorBrush MutableGlowCompleted = new(Color.Parse("#22C55E"));
    private static readonly SolidColorBrush MutableGlowError = new(Color.Parse("#EF4444"));

    // Persistent mutable Fluent 2 accent brushes to avoid 38 ResourcesChanged broadcasts per drag tick
    private static readonly SolidColorBrush FluentAccentBrush = new(Color.Parse(DefaultAccent));
    private static readonly SolidColorBrush FluentHoverBrush = new(Color.Parse("#0369A1"));
    private static readonly SolidColorBrush FluentFgBrush = new(Colors.White);
    private static readonly SolidColorBrush FluentListLowBrush = new(Color.FromArgb(64, 2, 132, 199));
    private static readonly SolidColorBrush FluentListMedBrush = new(Color.FromArgb(96, 2, 132, 199));
    private static readonly SolidColorBrush FluentListHighBrush = new(Color.FromArgb(128, 2, 132, 199));
    private static bool _fluentAccentRegistered;
    private static string _lastFluentAccentKey = string.Empty;

    public static IBrush StatusActiveBrush => MutableStatusActive;
    public static IBrush StatusCompletedBrush => MutableStatusCompleted;
    public static IBrush StatusWarningBrush => MutableStatusWarning;
    public static IBrush StatusErrorBrush => MutableStatusError;
    public static IBrush StatusMutedBrush => MutableStatusMuted;

    public static IBrush ProgressActiveBrush => MutableProgressActive;
    public static IBrush ProgressPausedBrush => MutableProgressPaused;
    public static IBrush ProgressCompletedBrush => MutableProgressCompleted;
    public static IBrush ProgressErrorBrush => MutableProgressError;

    public static IBrush ProgressActiveGlowBrush => MutableGlowActive;
    public static IBrush ProgressPausedGlowBrush => MutableGlowPaused;
    public static IBrush ProgressCompletedGlowBrush => MutableGlowCompleted;
    public static IBrush ProgressErrorGlowBrush => MutableGlowError;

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

    public static string NormalizeEffect(string? effect) =>
        AppSettings.NormalizeTransparencyEffect(effect);

    public static string NormalizeHex(string? hex, string fallback) =>
        AppSettings.NormalizeHexColor(hex, fallback);

    public static bool TryParseRgb(string? hex, out byte r, out byte g, out byte b) =>
        AppSettings.TryParseHexRgb(hex, out r, out g, out b);

    private static double RelativeLuminance(byte r, byte g, byte b) =>
        AppSettings.ComputeRelativeLuminance(r, g, b);

    public static double GetEffectiveBackgroundLuminance(string? bgHex, string? bgEndHex = null, string? backgroundStyle = "Single")
    {
        string style = AppSettings.NormalizeBackgroundStyle(backgroundStyle);
        string startHex = NormalizeHex(bgHex, DefaultDarkBg);
        TryParseRgb(startHex, out byte sr, out byte sg, out byte sb);
        double startLum = RelativeLuminance(sr, sg, sb);
        if (style != "Gradient")
            return startLum;

        string endHex = NormalizeHex(bgEndHex, startLum > 0.52 ? DefaultLightBgEnd : DefaultDarkBgEnd);
        TryParseRgb(endHex, out byte er, out byte eg, out byte eb);
        double endLum = RelativeLuminance(er, eg, eb);
        return (startLum + endLum) * 0.5;
    }

    public static bool IsLowContrastBackground(string? bgHex, string? bgEndHex = null, string? backgroundStyle = "Single") =>
        AppSettings.IsMidToneLowContrastLuminance(GetEffectiveBackgroundLuminance(bgHex, bgEndHex, backgroundStyle));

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
            WindowTransparencyLevel[] desiredHint = effect switch
            {
                "Mica" => HintMica,
                "Acrylic" or "Frosted" => HintAcrylic,
                _ => HintNone
            };

            if (!ReferenceEquals(window.TransparencyLevelHint, desiredHint))
            {
                window.TransparencyLevelHint = desiredHint;
            }

            if (Color.TryParse(solidWindowBgHex, out var fallbackColor))
            {
                if (window.TransparencyBackgroundFallback is not SolidColorBrush existing || existing.Color != fallbackColor)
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
        string bgEndDefault = mode == "Light" ? DefaultLightBgEnd : DefaultDarkBgEnd;
        string bgStyle = AppSettings.NormalizeBackgroundStyle(settings?.BackgroundStyle);
        string bgHex = NormalizeHex(settings?.BackgroundColor, bgDefault);
        string bgEndHex = NormalizeHex(settings?.BackgroundGradientEndColor, bgEndDefault);
        string gradDir = AppSettings.NormalizeGradientDirection(settings?.BackgroundGradientDirection);
        string accentHex = NormalizeHex(settings?.AccentColor, DefaultAccent);
        string effect = NormalizeEffect(settings?.TransparencyEffect);

        return BuildPalette(mode, bgHex, accentHex, effect, bgStyle, bgEndHex, gradDir);
    }

    public static ThemePaletteDto BuildPalette(
        string mode,
        string bgHex,
        string accentHex,
        string effect = "Solid",
        string backgroundStyle = "Single",
        string? bgEndHex = null,
        string gradientDirection = "Diagonal")
    {
        bool light = string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase);
        bgHex = NormalizeHex(bgHex, light ? DefaultLightBg : DefaultDarkBg);
        string bgStyle = AppSettings.NormalizeBackgroundStyle(backgroundStyle);
        string resolvedEndHex = NormalizeHex(bgEndHex, light ? DefaultLightBgEnd : DefaultDarkBgEnd);
        string gradDir = AppSettings.NormalizeGradientDirection(gradientDirection);
        accentHex = NormalizeHex(accentHex, DefaultAccent);
        effect = NormalizeEffect(effect);

        TryParseRgb(bgHex, out byte sr, out byte sg, out byte sb);
        TryParseRgb(resolvedEndHex, out byte er, out byte eg, out byte eb);
        TryParseRgb(accentHex, out byte ar, out byte ag, out byte ab);

        // When Gradient mode is active, harmonize surfaces around the midpoint color of both stops
        byte br = bgStyle == "Gradient" ? (byte)Math.Round((sr + er) * 0.5) : sr;
        byte bg = bgStyle == "Gradient" ? (byte)Math.Round((sg + eg) * 0.5) : sg;
        byte bb = bgStyle == "Gradient" ? (byte)Math.Round((sb + eb) * 0.5) : sb;

        double bgLum = bgStyle == "Gradient"
            ? (RelativeLuminance(sr, sg, sb) + RelativeLuminance(er, eg, eb)) * 0.5
            : RelativeLuminance(sr, sg, sb);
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
            string accentText = (effect is "Acrylic" or "Frosted") ? ShiftBrightness(ar, ag, ab, -0.28) : (accLum > 0.45 ? ShiftBrightness(ar, ag, ab, -0.25) : accentHex);

            return new ThemePaletteDto
            {
                Mode = "Light",
                Effect = effect,
                BackgroundStyle = bgStyle,
                WindowBg = bgHex,
                WindowBgEnd = resolvedEndHex,
                GradientDirection = gradDir,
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
            string accentText = (effect is "Acrylic" or "Frosted") ? (accLum < 0.68 ? ShiftBrightness(ar, ag, ab, 0.48) : accentHex) : (accLum < 0.54 ? ShiftBrightness(ar, ag, ab, 0.36) : accentHex);

            return new ThemePaletteDto
            {
                Mode = "Dark",
                Effect = effect,
                BackgroundStyle = bgStyle,
                WindowBg = bgHex,
                WindowBgEnd = resolvedEndHex,
                GradientDirection = gradDir,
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

    public static void ApplyPalette(ThemePaletteDto p, bool isLivePreview = false)
    {
        bool light = string.Equals(p.Mode, "Light", StringComparison.OrdinalIgnoreCase);
        string effect = NormalizeEffect(p.Effect);
        IsLightMode = light;
        CurrentEffect = effect;
        CurrentSolidWindowBg = p.WindowBg;

        UpdateSolidColor(MutableStatusActive, p.AccentText);
        UpdateSolidColor(MutableStatusCompleted, light ? "#15803D" : "#4ADE80");
        UpdateSolidColor(MutableStatusWarning, light ? "#B45309" : "#FBBF24");
        UpdateSolidColor(MutableStatusError, light ? "#DC2626" : "#F87171");
        UpdateSolidColor(MutableStatusMuted, p.TextMuted);

        TryParseRgb(p.Accent, out byte ar, out byte ag, out byte ab);
        string activeStart = ShiftBrightness(ar, ag, ab, light ? -0.22 : -0.18);
        string activeEnd = ShiftBrightness(ar, ag, ab, light ? 0.16 : 0.36);

        UpdateProgressGradient(MutableProgressActive, activeStart, p.Accent, activeEnd);
        UpdateProgressGradient(MutableProgressPaused, "#B45309", light ? "#D97706" : "#F59E0B", light ? "#F59E0B" : "#FDE047");
        UpdateProgressGradient(MutableProgressCompleted, light ? "#15803D" : "#047857", light ? "#16A34A" : "#10B981", light ? "#22C55E" : "#4ADE80");
        UpdateProgressGradient(MutableProgressError, light ? "#B91C1C" : "#991B1B", "#DC2626", light ? "#EF4444" : "#F87171");

        UpdateSolidColor(MutableGlowActive, activeEnd);
        UpdateSolidColor(MutableGlowPaused, light ? "#D97706" : "#F59E0B");
        UpdateSolidColor(MutableGlowCompleted, light ? "#16A34A" : "#22C55E");
        UpdateSolidColor(MutableGlowError, light ? "#DC2626" : "#EF4444");

        var app = Application.Current;
        if (app == null) return;

        var desiredVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;
        if (app.RequestedThemeVariant != desiredVariant)
            app.RequestedThemeVariant = desiredVariant;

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
            // Clean translucent Windows 11 Acrylic with high readability over bright wallpapers
            winAlpha = light ? (byte)222 : (byte)212;
            chromeAlpha = light ? (byte)208 : (byte)196;
            surfaceAlpha = light ? (byte)218 : (byte)206;
            btnAlpha = light ? (byte)230 : (byte)220;
            inputAlpha = light ? (byte)238 : (byte)222;
        }
        else if (effect == "Frosted")
        {
            // Modern airy Frosted Glass without milky gradients: crisp deep tint + subtle 1px glass rim
            winAlpha = light ? (byte)206 : (byte)188;
            chromeAlpha = light ? (byte)190 : (byte)170;
            surfaceAlpha = light ? (byte)202 : (byte)184;
            btnAlpha = light ? (byte)222 : (byte)206;
            inputAlpha = light ? (byte)232 : (byte)212;
            borderHex = light ? ShiftBrightness(wr, wg, wb, -0.18) : ShiftBrightness(wr, wg, wb, 0.24);
        }

        // Restrained 1px glass rim for Frosted/Acrylic cards (mutated in-place to avoid resource churn)
        if (effect is "Frosted" or "Acrylic")
        {
            if (!TryParseRgb(borderHex, out byte bdrR, out byte bdrG, out byte bdrB))
            {
                bdrR = 100;
                bdrG = 116;
                bdrB = 139;
            }
            Color rimTop = light
                ? Color.FromArgb(effect == "Frosted" ? (byte)215 : (byte)175, 255, 255, 255)
                : Color.FromArgb(effect == "Frosted" ? (byte)78 : (byte)54, 255, 255, 255);
            Color rimBot = Color.FromArgb(effect == "Frosted" ? (byte)170 : (byte)190, bdrR, bdrG, bdrB);
            SetLinearGradient2(app, "BrushGlassCardBorder",
                new RelativePoint(0, 0, RelativeUnit.Relative),
                new RelativePoint(0, 1, RelativeUnit.Relative),
                rimTop, rimBot);
        }
        else
        {
            SetBrush(app, "BrushGlassCardBorder", borderHex, 255);
        }

        // Translucent floating glass pill resources for Avalonia 12.2 GPU BackdropEffect overlays
        byte floatBgAlpha = light ? (byte)192 : (byte)168;
        SetBrush(app, "BrushFloatingGlassBg", p.SurfaceBg, floatBgAlpha);
        TryParseRgb(borderHex, out byte fbr, out byte fbg, out byte fbb);
        SetLinearGradient2(app, "BrushFloatingGlassBorder",
            new RelativePoint(0, 0, RelativeUnit.Relative),
            new RelativePoint(1, 1, RelativeUnit.Relative),
            light ? Color.FromArgb(225, 255, 255, 255) : Color.FromArgb(88, 255, 255, 255),
            Color.FromArgb(light ? (byte)175 : (byte)150, fbr, fbg, fbb));

        if (AppSettings.NormalizeBackgroundStyle(p.BackgroundStyle) == "Gradient" &&
            TryParseRgb(p.WindowBg, out byte gsr, out byte gsg, out byte gsb) &&
            TryParseRgb(p.WindowBgEnd, out byte ger, out byte geg, out byte geb))
        {
            string gDir = AppSettings.NormalizeGradientDirection(p.GradientDirection);
            RelativePoint sp = gDir switch
            {
                "Vertical" => new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
                "Horizontal" => new RelativePoint(0.0, 0.5, RelativeUnit.Relative),
                _ => new RelativePoint(0.0, 0.0, RelativeUnit.Relative)
            };
            RelativePoint ep = gDir switch
            {
                "Vertical" => new RelativePoint(0.5, 1.0, RelativeUnit.Relative),
                "Horizontal" => new RelativePoint(1.0, 0.5, RelativeUnit.Relative),
                _ => new RelativePoint(1.0, 1.0, RelativeUnit.Relative)
            };

            SetLinearGradient2(app, "BrushSolidWindowBg", sp, ep,
                Color.FromArgb(255, gsr, gsg, gsb),
                Color.FromArgb(255, ger, geg, geb));
            SetLinearGradient2(app, "BrushWindowBg", sp, ep,
                Color.FromArgb(winAlpha, gsr, gsg, gsb),
                Color.FromArgb(winAlpha, ger, geg, geb));

            // Let the window gradient canvas softly breathe behind chrome/surfaces without Aero per-bar gradients
            if (effect == "Solid")
            {
                chromeAlpha = light ? (byte)222 : (byte)204;
                surfaceAlpha = light ? (byte)230 : (byte)214;
            }
        }
        else
        {
            SetBrush(app, "BrushSolidWindowBg", p.WindowBg, 255);
            SetBrush(app, "BrushWindowBg", p.WindowBg, winAlpha);
        }

        SetBrush(app, "BrushTitleBarBg", p.TitleBarBg, chromeAlpha);
        SetBrush(app, "BrushToolbarBg", p.SurfaceBg, surfaceAlpha);
        SetBrush(app, "BrushSidebarBg", sidebarBg, chromeAlpha);
        SetBrush(app, "BrushSurfaceBg", p.SurfaceBg, surfaceAlpha);
        SetBrush(app, "BrushHeaderBg", p.SurfaceBg, surfaceAlpha);
        SetBrush(app, "BrushButtonBg", p.ButtonBg, btnAlpha);
        SetBrush(app, "BrushButtonHover", p.ButtonHover, (byte)Math.Min(255, btnAlpha + 24));
        SetBrush(app, "BrushInputBg", inputBg, inputAlpha);

        // Popups / ContextMenus / ComboBox dropdowns have no DWM backdrop blur — keep them crisp & fully opaque
        SetBrush(app, "BrushPopupBg", p.SurfaceBg, 255);
        SetBrush(app, "BrushPopupBorder", borderHex, 255);
        if (app.Resources.TryGetValue("BrushPopupBg", out var popupBgObj) && popupBgObj is IBrush popupBg)
        {
            SetResourceIfDifferent(app, "MenuFlyoutPresenterBackground", popupBg);
            SetResourceIfDifferent(app, "ComboBoxDropDownBackground", popupBg);
            SetResourceIfDifferent(app, "ToolTipBackground", popupBg);
        }
        if (app.Resources.TryGetValue("BrushPopupBorder", out var popupBorderObj) && popupBorderObj is IBrush popupBorder)
        {
            SetResourceIfDifferent(app, "MenuFlyoutPresenterBorderBrush", popupBorder);
            SetResourceIfDifferent(app, "ComboBoxDropDownBorderBrush", popupBorder);
            SetResourceIfDifferent(app, "ToolTipBorderBrush", popupBorder);
        }
        SetBrush(app, "BrushBorder", borderHex, effect == "Frosted" ? (byte)185 : (byte)255);
        SetBrush(app, "BrushRowBorder", p.RowBorder, effect == "Solid" ? (byte)255 : (byte)125);
        SetBrush(app, "BrushButtonDisabledBg", disabledBg, surfaceAlpha);
        SetBrush(app, "BrushProgressTrack", progressTrack, btnAlpha);
        SetResourceIfDifferent(app, "BrushProgressActive", ProgressActiveBrush);
        SetResourceIfDifferent(app, "BrushProgressPaused", ProgressPausedBrush);
        SetResourceIfDifferent(app, "BrushProgressCompleted", ProgressCompletedBrush);
        SetResourceIfDifferent(app, "BrushProgressError", ProgressErrorBrush);

        SetBrush(app, "BrushAccent", p.Accent, 255);
        SetBrush(app, "BrushAccentHover", p.AccentHover, 255);
        SetBrush(app, "BrushAccentSoft", p.AccentSoft, effect == "Solid" ? (byte)255 : (byte)220);
        SetBrush(app, "BrushAccentText", p.AccentText, 255);
        SetBrush(app, "BrushAccentFg", p.AccentFg, 255);

        // Sync Fluent 2 accent tokens only when accent or light/dark actually changes
        ApplyFluentAccentOverrides(app, p, light);

        bool isGlass = effect is "Acrylic" or "Frosted";
        string secText = isGlass ? (light ? "#1E293B" : "#E8EFF8") : p.TextSecondary;
        string mutText = isGlass ? (light ? "#334155" : "#C4D1E0") : p.TextMuted;
        SetBrush(app, "BrushTextPrimary", p.TextPrimary, 255);
        SetBrush(app, "BrushTextSecondary", secText, 255);
        SetBrush(app, "BrushTextMuted", mutText, 255);
        UpdateSolidColor(MutableStatusMuted, mutText);

        SetBrush(app, "BrushDangerBg", light ? "#DC2626" : "#991B1B", 255);
        SetBrush(app, "BrushDangerHover", "#B91C1C", 255);
        SetBrush(app, "BrushDangerText", light ? "#DC2626" : "#FCA5A5", 255);

        UpdateAllTrackedWindows(effect, p.WindowBg);
        if (!isLivePreview)
            ThemeChanged?.Invoke();
    }

    private static void ApplyFluentAccentOverrides(Application app, ThemePaletteDto p, bool light)
    {
        string accentKey = $"{p.Accent}|{p.AccentHover}|{p.AccentFg}|{light}";
        if (_fluentAccentRegistered && string.Equals(_lastFluentAccentKey, accentKey, StringComparison.Ordinal))
            return;

        if (!Color.TryParse(p.Accent, out var accentColor)) return;
        Color.TryParse(p.AccentHover, out var accentHoverColor);
        Color.TryParse(p.AccentFg, out var accentFgColor);

        if (FluentAccentBrush.Color != accentColor) FluentAccentBrush.Color = accentColor;
        if (FluentHoverBrush.Color != accentHoverColor) FluentHoverBrush.Color = accentHoverColor;
        if (FluentFgBrush.Color != accentFgColor) FluentFgBrush.Color = accentFgColor;

        byte lowAlpha = light ? (byte)46 : (byte)64;
        byte medAlpha = light ? (byte)72 : (byte)96;
        byte highAlpha = light ? (byte)96 : (byte)128;
        FluentListLowBrush.Color = Color.FromArgb(lowAlpha, accentColor.R, accentColor.G, accentColor.B);
        FluentListMedBrush.Color = Color.FromArgb(medAlpha, accentColor.R, accentColor.G, accentColor.B);
        FluentListHighBrush.Color = Color.FromArgb(highAlpha, accentColor.R, accentColor.G, accentColor.B);

        // Update Color value tokens only when accent color changes
        if (!app.Resources.TryGetValue("SystemAccentColor", out var curAcc) || curAcc is not Color c1 || c1 != accentColor)
        {
            app.Resources["SystemAccentColor"] = accentColor;
            app.Resources["SystemAccentColorLight1"] = accentColor;
        }
        if (!app.Resources.TryGetValue("SystemAccentColorDark1", out var curHov) || curHov is not Color c2 || c2 != accentHoverColor)
        {
            app.Resources["SystemAccentColorDark1"] = accentHoverColor;
        }

        if (!_fluentAccentRegistered)
        {
            _fluentAccentRegistered = true;
            app.Resources["SystemControlBackgroundAccentBrush"] = FluentAccentBrush;
            app.Resources["AccentFillColorDefaultBrush"] = FluentAccentBrush;
            app.Resources["AccentFillColorSecondaryBrush"] = FluentHoverBrush;
            app.Resources["AccentFillColorTertiaryBrush"] = FluentHoverBrush;
            app.Resources["TextOnAccentFillColorPrimaryBrush"] = FluentFgBrush;

            // CheckBox checked & indeterminate states
            app.Resources["CheckBoxCheckBackgroundFillChecked"] = FluentAccentBrush;
            app.Resources["CheckBoxCheckBackgroundFillCheckedPointerOver"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundFillCheckedPressed"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeChecked"] = FluentAccentBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeCheckedPointerOver"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeCheckedPressed"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundFillIndeterminate"] = FluentAccentBrush;
            app.Resources["CheckBoxCheckBackgroundFillIndeterminatePointerOver"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundFillIndeterminatePressed"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeIndeterminate"] = FluentAccentBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeIndeterminatePointerOver"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckBackgroundStrokeIndeterminatePressed"] = FluentHoverBrush;
            app.Resources["CheckBoxCheckGlyphForegroundChecked"] = FluentFgBrush;
            app.Resources["CheckBoxCheckGlyphForegroundCheckedPointerOver"] = FluentFgBrush;
            app.Resources["CheckBoxCheckGlyphForegroundCheckedPressed"] = FluentFgBrush;
            app.Resources["CheckBoxCheckGlyphForegroundIndeterminate"] = FluentFgBrush;
            app.Resources["CheckBoxCheckGlyphForegroundIndeterminatePointerOver"] = FluentFgBrush;
            app.Resources["CheckBoxCheckGlyphForegroundIndeterminatePressed"] = FluentFgBrush;

            // RadioButton checked states
            app.Resources["RadioButtonOuterEllipseCheckedFill"] = FluentAccentBrush;
            app.Resources["RadioButtonOuterEllipseCheckedFillPointerOver"] = FluentHoverBrush;
            app.Resources["RadioButtonOuterEllipseCheckedStroke"] = FluentAccentBrush;
            app.Resources["RadioButtonOuterEllipseCheckedStrokePointerOver"] = FluentHoverBrush;
            app.Resources["RadioButtonCheckGlyphFill"] = FluentFgBrush;
            app.Resources["RadioButtonCheckGlyphFillPointerOver"] = FluentFgBrush;

            // ListBoxItem / ComboBoxItem selection highlight brushes
            app.Resources["SystemControlHighlightListAccentLowBrush"] = FluentListLowBrush;
            app.Resources["SystemControlHighlightListAccentMediumBrush"] = FluentListMedBrush;
            app.Resources["SystemControlHighlightListAccentHighBrush"] = FluentListHighBrush;
            app.Resources["SystemControlHighlightAccentBrush"] = FluentAccentBrush;
        }

        _lastFluentAccentKey = accentKey;
    }

    private static void UpdateSolidColor(SolidColorBrush brush, string hex)
    {
        if (Color.TryParse(hex, out var c) && brush.Color != c)
            brush.Color = c;
    }

    private static void UpdateProgressGradient(LinearGradientBrush brush, string startHex, string midHex, string endHex)
    {
        if (brush.GradientStops.Count != 3) return;
        if (Color.TryParse(startHex, out var c0) && brush.GradientStops[0].Color != c0)
            brush.GradientStops[0].Color = c0;
        if (Color.TryParse(midHex, out var c1) && brush.GradientStops[1].Color != c1)
            brush.GradientStops[1].Color = c1;
        if (Color.TryParse(endHex, out var c2) && brush.GradientStops[2].Color != c2)
            brush.GradientStops[2].Color = c2;
    }

    private static void SetResourceIfDifferent(Application app, string key, object value)
    {
        if (!app.Resources.TryGetValue(key, out var existing) || !ReferenceEquals(existing, value))
            app.Resources[key] = value;
    }

    private static void SetBrush(Application app, string key, string hex, byte alpha)
    {
        if (!Color.TryParse(hex, out var c)) return;
        var target = Color.FromArgb(alpha, c.R, c.G, c.B);
        if (app.Resources.TryGetValue(key, out var existing) && existing is SolidColorBrush scb)
        {
            if (scb.Color != target)
                scb.Color = target;
            return;
        }
        app.Resources[key] = new SolidColorBrush(target);
    }

    private static void SetLinearGradient2(
        Application app,
        string key,
        RelativePoint startPoint,
        RelativePoint endPoint,
        Color startColor,
        Color endColor)
    {
        if (app.Resources.TryGetValue(key, out var existing) &&
            existing is LinearGradientBrush lgb &&
            lgb.GradientStops.Count == 2)
        {
            if (lgb.StartPoint != startPoint) lgb.StartPoint = startPoint;
            if (lgb.EndPoint != endPoint) lgb.EndPoint = endPoint;
            if (lgb.GradientStops[0].Color != startColor) lgb.GradientStops[0].Color = startColor;
            if (lgb.GradientStops[1].Color != endColor) lgb.GradientStops[1].Color = endColor;
            return;
        }

        app.Resources[key] = new LinearGradientBrush
        {
            StartPoint = startPoint,
            EndPoint = endPoint,
            GradientStops = new GradientStops
            {
                new GradientStop(startColor, 0.0),
                new GradientStop(endColor, 1.0)
            }
        };
    }
}
