using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Data;

namespace Mason;

public sealed partial class MainWindow
{
    Action<int>? selectResources;
    Action? refreshAiConnectionList; Action<Guid>? selectManagedAiConnection;
    string currentRoute = "Home";
    long pageShown; // since when that page is on screen, as Environment.TickCount64
    Func<bool>? modelScanBusy;
    Action? modelScanCancel;
    static Border SurfaceCard(FrameworkElement child) => new() { Child = child, Style = Token("MasonCard") };
    static ScrollViewer ScrollPage(FrameworkElement child)=>new() { Content=child,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
    static FrameworkElement InspectorLayout(FrameworkElement main,FrameworkElement inspector,string title="Inspector",Action<bool>? focusChanged=null,Action<Action<string>>? titleReady=null)
    {
        var grid=new Grid {ColumnSpacing=12,RowSpacing=10};
        grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new(){Width=new GridLength(400)});
        grid.RowDefinitions.Add(new(){Height=new GridLength(1,GridUnitType.Star)});grid.RowDefinitions.Add(new(){Height=GridLength.Auto});
        var caption=Text(title,20);titleReady?.Invoke(next=>caption.Text=next);
        var card=SurfaceCard(Vertical(caption,inspector));card.Padding=new Thickness(16,12,16,12);
        grid.Children.Add(main);grid.Children.Add(card);Grid.SetColumn(card,1);
        bool compact=false,focused=false;
        var toggle=Button("Show "+title,(_,_)=>{});Grid.SetRow(toggle,1);Grid.SetColumnSpan(toggle,2);grid.Children.Add(toggle);
        void Arrange(){compact=grid.ActualWidth<880;grid.ColumnDefinitions[1].Width=compact?new GridLength(0):new GridLength(Math.Clamp(grid.ActualWidth*.30,340,410));Grid.SetColumn(card,compact?0:1);card.Visibility=!compact||focused?Visibility.Visible:Visibility.Collapsed;main.Visibility=compact&&focused?Visibility.Collapsed:Visibility.Visible;toggle.Visibility=compact?Visibility.Visible:Visibility.Collapsed;toggle.Content=focused?"Back to work":"Show "+title;focusChanged?.Invoke(compact&&focused);}
        toggle.Click+=(_,_)=>{focused=!focused;Arrange();};grid.SizeChanged+=(_,_)=>Arrange();
        return grid;
    }
    static Grid FormGrid(params FrameworkElement[] elements)
        => FormGrid(680,elements);
    static Grid FormGrid(double narrowWidth,params FrameworkElement[] elements)
    {
        var grid=new Grid{ColumnSpacing=16,RowSpacing=16};grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        foreach(var element in elements)grid.Children.Add(element);
        void Arrange(){bool narrow=grid.ActualWidth<narrowWidth;grid.RowDefinitions.Clear();for(int i=0;i<(narrow?elements.Length:(elements.Length+1)/2);i++)grid.RowDefinitions.Add(new(){Height=GridLength.Auto});for(int i=0;i<elements.Length;i++){Grid.SetRow(elements[i],narrow?i:i/2);Grid.SetColumn(elements[i],narrow?0:i%2);Grid.SetColumnSpan(elements[i],narrow?2:1);}}
        grid.SizeChanged+=(_,_)=>Arrange();Arrange();return grid;
    }
    static ViewSwitcher ModeSwitcher(params (string Label,FrameworkElement Page)[] items)
    {
        var views=new ViewSwitcher {UseSegments=true};foreach(var item in items)views.Items.Add(new(){Header=item.Label,Content=item.Page});return views;
    }
}
