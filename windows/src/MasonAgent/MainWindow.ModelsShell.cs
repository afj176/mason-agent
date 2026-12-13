using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Mason;

/// <summary>Status colours for the Models page. Each tone has a light and a dark value; high contrast uses system colours.</summary>
public enum Tone { Neutral, Accent, Good, Warn, Bad, Search }

public static class ModelTones
{
    public static Color Ink(Tone tone, bool dark) => tone switch
    {
        Tone.Accent => ThemePalette.Accent(dark),
        Tone.Good => ThemePalette.Success(dark),
        Tone.Warn => ThemePalette.Caution(dark),
        Tone.Bad => ThemePalette.Critical(dark),
        Tone.Search => ThemePalette.Search(dark),
        _ => ThemePalette.Muted(dark)
    };
    public static Color Fill(Tone tone, bool dark) { var c = Ink(tone, dark); return Color.FromArgb(dark ? (byte)38 : (byte)26, c.R, c.G, c.B); }
    public static SolidColorBrush InkBrush(Tone tone, bool dark) => Contrast ? new(System(Windows.UI.ViewManagement.UIElementType.WindowText)) : new(Ink(tone, dark));
    public static SolidColorBrush FillBrush(Tone tone, bool dark) => Contrast ? new(System(Windows.UI.ViewManagement.UIElementType.Window)) : new(Fill(tone, dark));
    static bool Contrast => new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
    static Color System(Windows.UI.ViewManagement.UIElementType type) => new Windows.UI.ViewManagement.UISettings().UIElementColor(type);
}

public sealed partial class MainWindow
{
    static string ToneKey(Tone tone) => tone switch { Tone.Good => "Success", Tone.Warn => "Caution", Tone.Bad => "Critical", Tone.Accent or Tone.Search => "Attention", _ => "" };

    /// <summary>A status pill on the system status colour pairs (success, caution, critical, attention, neutral).</summary>
    static Border Pill(string text, Tone tone, double size = 11)
    {
        var label = new TextBlock { Text = text, Style = Token("MasonPillText" + ToneKey(tone)), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        var pill = new Border { Child = label, Style = Token("MasonPill" + ToneKey(tone)), HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(pill, text);
        return pill;
    }

    /// <summary>A small status dot.</summary>
    static Border Dot(Tone tone) => new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        Child = new Microsoft.UI.Xaml.Shapes.Ellipse { Style = Token(tone switch { Tone.Good => "MasonDotSuccess", Tone.Warn => "MasonDotCaution", Tone.Bad => "MasonDotCritical", Tone.Accent or Tone.Search => "MasonDotAccent", _ => "MasonDotNeutral" }) }
    };
}
