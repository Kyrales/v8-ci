using System.Windows;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    internal void ShowResult(string message,bool success=true,bool showBanner=true)
    {
        StatusText.Text=showBanner?message:"";
        StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,success?"TextBrush":"ErrorBrush");
        StatusBanner.Background=null;
        StatusBanner.BorderThickness=new Thickness(0);
        StatusBanner.Padding=new Thickness(0);
        StatusIcon.Visibility=Visibility.Collapsed;
    }

    private void ResetFeedback()
    {
        StatusText.Text="";
        StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,"TextBrush");
        StatusBanner.Background=null;
        StatusBanner.BorderThickness=new Thickness(0);
        StatusBanner.Padding=new Thickness(0);
        StatusIcon.Visibility=Visibility.Collapsed;
    }
}
