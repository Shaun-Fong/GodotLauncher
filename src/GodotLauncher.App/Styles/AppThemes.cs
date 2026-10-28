using Avalonia.Styling;

namespace GodotLauncher.App.Styles;

/// <summary>
/// Custom theme variants shared by XAML resource dictionaries and the theme switcher.
/// XAML cannot parse custom variant names, so both sides reference these instances.
/// </summary>
public static class AppThemes
{
    /// <summary>Translucent glass surfaces; inherits the dark palette for anything it does not define.</summary>
    public static readonly ThemeVariant LiquidGlass = new("LiquidGlass", ThemeVariant.Dark);
}
