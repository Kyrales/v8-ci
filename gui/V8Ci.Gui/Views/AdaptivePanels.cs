using System.Windows;
using System.Windows.Controls;

namespace V8Ci.Gui.Views;

// Two primary/secondary panels stack at the shell's compact breakpoint.
public static class AdaptivePanels
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(AdaptivePanels), new PropertyMetadata(false, Changed));
    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);
    private static void Changed(DependencyObject element, DependencyPropertyChangedEventArgs args)
    {
        if (element is not Grid grid) return;
        if ((bool)args.NewValue) { grid.Loaded += Loaded; grid.SizeChanged += Resize; }
        else { grid.Loaded -= Loaded; grid.SizeChanged -= Resize; }
    }
    private static void Loaded(object sender, RoutedEventArgs args) => Arrange((Grid)sender);
    private static void Resize(object sender, SizeChangedEventArgs args) => Arrange((Grid)sender);
    private static void Arrange(Grid grid)
    {
        if (grid.Children.Count != 2 || grid.ColumnDefinitions.Count != 3 || Window.GetWindow(grid) is not { } window) return;
        var compact = window.ActualWidth < 1280;
        if (grid.RowDefinitions.Count == 0)
            for (var i = 0; i < 3; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions[0].Width = new GridLength(compact ? 1 : 3, GridUnitType.Star);
        grid.ColumnDefinitions[1].Width = new GridLength(compact ? 0 : 18);
        grid.ColumnDefinitions[2].Width = compact ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        grid.RowDefinitions[1].Height = new GridLength(compact ? 18 : 0);
        Grid.SetColumn(grid.Children[1], compact ? 0 : 2);
        Grid.SetRow(grid.Children[1], compact ? 2 : 0);
    }
}
