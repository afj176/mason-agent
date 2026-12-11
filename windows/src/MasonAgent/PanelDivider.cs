using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mason;

/// <summary>
/// The seam between the thread and the side panel. Dragging it, or Left/Right while it has focus, moves the seam;
/// a double-click puts it back where it starts. <see cref="Moved"/> reports each change in pixels (positive = right),
/// <see cref="Finished"/> the end of a drag, <see cref="Reset"/> a double-click.
/// </summary>
public sealed class PanelDivider : Grid
{
    public event Action<double>? Moved;
    public event Action? Finished;
    public event Action? Reset;
    readonly Border line = new() { Width = 1, HorizontalAlignment = HorizontalAlignment.Center, Style = (Style)Application.Current.Resources["MasonDivider"], Height = double.NaN };
    double? last;

    public PanelDivider()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        IsTabStop = true; UseSystemFocusVisuals = true;
        AutomationProperties.SetName(this, "Resize side panel");
        AutomationProperties.SetHelpText(this, "Drag, or press Left and Right, to change the width. Double-click to reset.");
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Children.Add(line);
        PointerEntered += (_, _) => line.Width = 3;
        PointerExited += (_, _) => { if (last == null) line.Width = 1; };
        PointerPressed += (_, e) => { last = e.GetCurrentPoint(null).Position.X; CapturePointer(e.Pointer); e.Handled = true; };
        PointerMoved += (_, e) =>
        {
            if (last is not { } from) return;
            double x = e.GetCurrentPoint(null).Position.X;
            if (x != from) { last = x; Moved?.Invoke(x - from); }
            e.Handled = true;
        };
        void End(PointerRoutedEventArgs e) { if (last == null) return; last = null; line.Width = 1; ReleasePointerCapture(e.Pointer); Finished?.Invoke(); }
        PointerReleased += (_, e) => End(e);
        PointerCaptureLost += (_, _) => { if (last != null) { last = null; line.Width = 1; Finished?.Invoke(); } };
        DoubleTapped += (_, e) => { Reset?.Invoke(); e.Handled = true; };
        KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
            Moved?.Invoke(e.Key == VirtualKey.Left ? -16 : 16); Finished?.Invoke(); e.Handled = true;
        };
    }
}
