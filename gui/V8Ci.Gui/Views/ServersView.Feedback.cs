using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly Popup resultPopup=new() { StaysOpen=true,AllowsTransparency=true,Placement=PlacementMode.Relative };
    private readonly DispatcherTimer resultTimer=new() { Interval=TimeSpan.FromSeconds(6) };
    private string? lastResult;

    internal void ShowResult(string message,bool success=true,bool showBanner=true)
    {
        StatusText.Text=showBanner?message:"";
        var brush=(Brush)FindResource(success?"SuccessBrush":"ErrorBrush");
        if(showBanner)
        {
        StatusBanner.BorderBrush=brush;
        StatusBanner.BorderThickness=new Thickness(1);
        StatusBanner.Padding=new Thickness(12);
        StatusBanner.Background=new SolidColorBrush(Color.FromArgb(24,((SolidColorBrush)brush).Color.R,((SolidColorBrush)brush).Color.G,((SolidColorBrush)brush).Color.B));
        StatusIcon.Text=success?"✓":"!";StatusIcon.Foreground=brush;StatusIcon.Visibility=Visibility.Visible;
        }
        else
        {
            StatusBanner.Background=null;StatusBanner.BorderThickness=new Thickness(0);StatusBanner.Padding=new Thickness(0);
            StatusIcon.Visibility=Visibility.Collapsed;
        }
        if(lastResult==message)return; // Polling must not repeat completion notifications.
        lastResult=message;
        resultTimer.Stop();resultPopup.IsOpen=false;
        if(!IsLoaded)return;
        var text=new TextBlock { Text=message,TextWrapping=TextWrapping.Wrap,MaxWidth=Math.Min(340,Math.Max(120,ActualWidth-90)),Margin=new Thickness(0,0,12,0) };
        var close=new Button { Content="×",VerticalAlignment=VerticalAlignment.Top,Padding=new Thickness(6,0,6,0) };
        close.Click+=(_,_)=>{resultTimer.Stop();resultPopup.IsOpen=false;};
        var row=new DockPanel();DockPanel.SetDock(close,Dock.Right);row.Children.Add(close);row.Children.Add(text);
        var toast=new Border { Child=row,Padding=new Thickness(14),CornerRadius=new CornerRadius(8),BorderThickness=new Thickness(1),BorderBrush=brush };
        toast.SetResourceReference(TextElement.ForegroundProperty,"TextBrush");
        toast.SetResourceReference(BackgroundProperty,"SurfaceBrush");
        resultPopup.Child=toast;resultPopup.PlacementTarget=this;
        resultPopup.HorizontalOffset=Math.Max(0,ActualWidth-400);resultPopup.VerticalOffset=8;
        resultPopup.IsOpen=true;
        if(success)resultTimer.Start();
    }

    private void ResetFeedback()
    {
        resultTimer.Stop();resultPopup.IsOpen=false;lastResult=null;
        StatusBanner.Background=null;StatusBanner.BorderThickness=new Thickness(0);StatusBanner.Padding=new Thickness(0);
        StatusIcon.Visibility=Visibility.Collapsed;
    }
}
