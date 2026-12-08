using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Mason;

/// <summary>Lays its children out left to right and starts a new line when the next one does not fit (the result card's chips).</summary>
public sealed class WrapRow : Panel
{
    public double Spacing { get; set; } = 6;
    public double LineSpacing { get; set; } = 6;
    // Layout rounding can hand back a width a fraction of a pixel under what was asked for; that is not a reason to wrap.
    const double Slack = 1;

    protected override Size MeasureOverride(Size available)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(available.Width, double.PositiveInfinity));
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > available.Width + Slack) { y += line + LineSpacing; x = 0; line = 0; }
            x += size.Width + Spacing; line = Math.Max(line, size.Height); widest = Math.Max(widest, x - Spacing);
        }
        return new Size(double.IsInfinity(available.Width) ? widest : Math.Min(widest, available.Width), y + line);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0, y = 0, line = 0;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > final.Width + Slack) { y += line + LineSpacing; x = 0; line = 0; }
            line = Math.Max(line, size.Height);
            child.Arrange(new Rect(x, y, Math.Min(size.Width, final.Width), size.Height));
            x += size.Width + Spacing;
        }
        return final;
    }
}
