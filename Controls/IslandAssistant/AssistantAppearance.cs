using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using ClassIsland.Core.Abstractions.Services;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Reads resolved host resources, including custom accents and inherited font settings.</summary>
internal static class AssistantAppearance
{
    public static bool Animate => IThemeService.AnimationLevel > 0 && !IThemeService.IsTransientDisabled;
    public static IBrush Brush(Control owner, string key, IBrush fallback)
        => owner.TryFindResource(key, owner.ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;
    public static Color Color(Control owner, string key, Color fallback)
        => Brush(owner, key, new SolidColorBrush(fallback)) is ISolidColorBrush brush ? brush.Color : fallback;

    public static Dictionary<string, string> Read(Control owner, FontFamily family, double size, FontWeight weight)
    {
        var dark = owner.ActualThemeVariant == ThemeVariant.Dark;
        var foreground = dark ? Colors.White : Colors.Black;
        var resources = new Dictionary<string, string>
        {
            ["fg"] = "TextFillColorPrimaryBrush", ["muted"] = "TextFillColorSecondaryBrush",
            ["disabled"] = "TextFillColorDisabledBrush", ["accent"] = "AccentFillColorDefaultBrush",
            ["link"] = "AccentTextFillColorPrimaryBrush", ["on-accent"] = "TextOnAccentFillColorPrimaryBrush",
            ["surface"] = "SolidBackgroundFillColorBaseBrush", ["card"] = "CardBackgroundFillColorDefaultBrush",
            ["subtle"] = "ControlFillColorSecondaryBrush", ["line"] = "DividerStrokeColorDefaultBrush",
            ["hover"] = "SubtleFillColorSecondaryBrush", ["pressed"] = "SubtleFillColorTertiaryBrush",
            ["selection"] = "AccentFillColorSelectedTextBackgroundBrush", ["danger"] = "SystemFillColorCriticalBrush"
        };
        var result = resources.ToDictionary(pair => "--" + pair.Key,
            pair => Css(Brush(owner, pair.Value, pair.Key switch
            {
                "surface" or "card" or "subtle" => new SolidColorBrush(dark ? Avalonia.Media.Color.FromRgb(32, 32, 32) : Colors.White),
                "danger" => new SolidColorBrush(dark ? Avalonia.Media.Color.FromRgb(255, 153, 164) : Avalonia.Media.Color.FromRgb(196, 43, 28)),
                _ => new SolidColorBrush(foreground)
            })));
        // Avalonia font sources can contain avares URIs. Browsers need the actual family names only.
        var names = FontSpecification(family).Split(',').Select(name => name.Trim())
            .Select(name => name.Contains('#') ? name[(name.LastIndexOf('#') + 1)..] : name)
            .Where(name => !string.IsNullOrWhiteSpace(name) && !name.Contains("://"));
        result["--font"] = string.Join(",", names.Select(name => "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"")) + ",sans-serif";
        result["--size"] = Math.Clamp(size, 8, 72).ToString(CultureInfo.InvariantCulture) + "px";
        result["--weight"] = ((int)weight).ToString(CultureInfo.InvariantCulture);
        result["--motion"] = Animate ? "160ms" : "0ms";
        result["color-scheme"] = dark ? "dark" : "light";
        return result;
    }

    internal static string FontSpecification(FontFamily family)
    {
        var source = family.Key?.Source;
        // CompositeFontFamily.ToString appends the family list again after '#'.
        // The compositefont URI contains the original complete fallback list.
        if (source?.Scheme == "compositefont") return source.OriginalString["compositefont:".Length..];
        return source == null ? family.Name : source + "#" + family.Name;
    }

    private static string Css(IBrush brush)
    {
        if (brush is not ISolidColorBrush solid) return "transparent";
        var c = solid.Color;
        return FormattableString.Invariant($"rgba({c.R},{c.G},{c.B},{c.A / 255d * solid.Opacity:0.###})");
    }
}
