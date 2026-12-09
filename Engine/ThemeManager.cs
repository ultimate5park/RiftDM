using System;
using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace FluxDM.Engine;

public static class ThemeManager
{
    public const string DefaultDarkBg = "#0D1119";
    public const string DefaultLightBg = "#F8FAFC";
    public const string DefaultAccent = "#0284C7";

    public static bool IsLightMode { get; private set; }
    public static IBrush StatusActiveBrush { get; private set; } = new SolidColorBrush(Color.Parse("#38BDF8"));
    public static IBrush StatusCompletedBrush { get; private set; } = new SolidColorBrush(Color.Parse("#4ADE80"));
    public static IBrush StatusWarningBrush { get; private set; } = new SolidColorBrush(Color.Parse("#FBBF24"));
    public static IBrush StatusErrorBrush { get; private set; } = new SolidColorBrush(Color.Parse("#F87171"));
    public static IBrush StatusMutedBrush { get; private set; } = new SolidColorBrush(Color.Parse("#94A3B8"));

    public static event Action? ThemeChanged;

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

    public static ThemePaletteDto BuildPalette(AppSettingsData? settings)
    {
        string mode = string.Equals(settings?.ThemeMode, "Light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        string bgDefault = mode == "Light" ? DefaultLightBg : DefaultDarkBg;
        string bgHex = NormalizeHex(settings?.BackgroundColor, bgDefault);
        string accentHex = NormalizeHex(settings?.AccentColor, DefaultAccent);

        return BuildPalette(mode, bgHex, accentHex);
    }

    public static ThemePaletteDto BuildPalette(string mode, string bgHex, string accentHex)
    {
        bool light = string.Equals(mode, "Light", StringComparison.OrdinalIgnoreCase);
        bgHex = NormalizeHex(bgHex, light ? DefaultLightBg : DefaultDarkBg);
        accentHex = NormalizeHex(accentHex, DefaultAccent);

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
        IsLightMode = light;

        StatusActiveBrush = new SolidColorBrush(Color.Parse(p.AccentText));
        StatusCompletedBrush = new SolidColorBrush(Color.Parse(light ? "#15803D" : "#4ADE80"));
        StatusWarningBrush = new SolidColorBrush(Color.Parse(light ? "#B45309" : "#FBBF24"));
        StatusErrorBrush = new SolidColorBrush(Color.Parse(light ? "#DC2626" : "#F87171"));
        StatusMutedBrush = new SolidColorBrush(Color.Parse(p.TextMuted));

        var app = Application.Current;
        if (app == null) return;

        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        TryParseRgb(p.WindowBg, out byte wr, out byte wg, out byte wb);
        string sidebarBg = light ? ShiftBrightness(wr, wg, wb, -0.03) : ShiftBrightness(wr, wg, wb, 0.025);
        string inputBg = light ? "#FFFFFF" : ShiftBrightness(wr, wg, wb, -0.18);
        string disabledBg = light ? ShiftBrightness(wr, wg, wb, -0.02) : ShiftBrightness(wr, wg, wb, 0.03);
        string progressTrack = light ? ShiftBrightness(wr, wg, wb, -0.11) : ShiftBrightness(wr, wg, wb, 0.10);

        SetBrush(app, "BrushWindowBg", p.WindowBg);
        SetBrush(app, "BrushTitleBarBg", p.TitleBarBg);
        SetBrush(app, "BrushToolbarBg", p.SurfaceBg);
        SetBrush(app, "BrushSidebarBg", sidebarBg);
        SetBrush(app, "BrushSurfaceBg", p.SurfaceBg);
        SetBrush(app, "BrushHeaderBg", p.SurfaceBg);
        SetBrush(app, "BrushInputBg", inputBg);
        SetBrush(app, "BrushBorder", p.Border);
        SetBrush(app, "BrushRowBorder", p.RowBorder);
        SetBrush(app, "BrushButtonBg", p.ButtonBg);
        SetBrush(app, "BrushButtonHover", p.ButtonHover);
        SetBrush(app, "BrushButtonDisabledBg", disabledBg);
        SetBrush(app, "BrushProgressTrack", progressTrack);

        SetBrush(app, "BrushAccent", p.Accent);
        SetBrush(app, "BrushAccentHover", p.AccentHover);
        SetBrush(app, "BrushAccentSoft", p.AccentSoft);
        SetBrush(app, "BrushAccentText", p.AccentText);
        SetBrush(app, "BrushAccentFg", p.AccentFg);

        SetBrush(app, "BrushTextPrimary", p.TextPrimary);
        SetBrush(app, "BrushTextSecondary", p.TextSecondary);
        SetBrush(app, "BrushTextMuted", p.TextMuted);

        SetBrush(app, "BrushDangerBg", light ? "#DC2626" : "#991B1B");
        SetBrush(app, "BrushDangerHover", "#B91C1C");
        SetBrush(app, "BrushDangerText", light ? "#DC2626" : "#FCA5A5");

        ThemeChanged?.Invoke();
    }

    private static void SetBrush(Application app, string key, string hex)
    {
        if (Color.TryParse(hex, out var color))
        {
            app.Resources[key] = new SolidColorBrush(color);
        }
    }
}
