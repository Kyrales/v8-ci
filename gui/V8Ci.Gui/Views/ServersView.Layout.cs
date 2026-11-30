using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    internal static void FillBuildLogViewport(TextBox log)
        => FillViewport(log, 230, 80);

    internal static void FillImageListViewport(ScrollViewer list)
        => FillViewport(list, 100, 12);

    private static void FillViewport(FrameworkElement log, double minimumHeight, double bottomMargin)
    {
        ScrollViewer? viewport = null;
        void Resize()
        {
            if (!log.IsLoaded || viewport is null || viewport.ViewportHeight <= 0) return;
            var top = log.TranslatePoint(new Point(), viewport).Y + viewport.VerticalOffset;
            log.Height = Math.Max(minimumHeight, viewport.ViewportHeight - top - bottomMargin);
        }
        void Changed(object? sender, SizeChangedEventArgs args) => log.Dispatcher.BeginInvoke(Resize, DispatcherPriority.Loaded);
        log.Loaded += (_, _) =>
        {
            DependencyObject? parent = VisualTreeHelper.GetParent(log);
            while (parent is not null && parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
            viewport = parent as ScrollViewer;
            if (viewport is not null) viewport.SizeChanged += Changed;
            log.Dispatcher.BeginInvoke(Resize, DispatcherPriority.Loaded);
        };
        log.Unloaded += (_, _) =>
        {
            if (viewport is not null) viewport.SizeChanged -= Changed;
            viewport = null;
        };
    }
}
