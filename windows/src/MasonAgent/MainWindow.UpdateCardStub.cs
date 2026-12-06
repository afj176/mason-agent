using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>
/// Placeholder for the models branch (tf-windows-models, PR #86): the update card at the foot of the sidebar, the
/// runtime notice and the model-ready signal (docs/design/updates-models.md, Shared contracts). That branch provides the
/// real members with these signatures; this file is dropped when the two branches merge.
/// </summary>
public sealed partial class MainWindow
{
    public FrameworkElement UpdateCard() => new Grid { Visibility = Visibility.Collapsed };
    public bool RuntimeUpdateAvailable => false;
    public bool ModelReady => true;
    public void CancelModelLoad() { }
#pragma warning disable CS0067 // raised by the real implementation
    public event Action? RuntimeNoticeChanged;
    public event Action? ModelReadyChanged;
#pragma warning restore CS0067
}
