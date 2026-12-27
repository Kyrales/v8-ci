using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

internal static class GatewayVisual
{
    internal static FrameworkElement Create(StageNode stage)
    {
        var (outline, fill, mark, status) = Appearance(stage);
        var diamond = new Grid { Width = 48, Height = 48 };
        diamond.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M24,2 L46,24 24,46 2,24 Z"),
            Stroke = RunAppearance.Brush(outline), Fill = RunAppearance.Brush(fill), StrokeThickness = 2.4
        });
        diamond.Children.Add(new TextBlock { Text = mark, FontSize = 21, FontWeight = FontWeights.SemiBold,
            Foreground = RunAppearance.Brush(outline), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center });
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = stage.Name, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160 });
        panel.Children.Add(diamond);
        AutomationProperties.SetName(panel, stage.Name + " · " + status);
        return panel;
    }

    private static (string Outline, string Fill, string Mark, string Status) Appearance(StageNode stage) =>
        stage.GatewayDecision?.Branch switch
        {
            "yes" => ("#58EFBB", "#123F37", "×", "Да"),
            "no" => ("#FFBD59", "#48331C", "×", "Нет"),
            _ when stage.State is "skipped" or "not-selected" or "cancelled" => ("#849AAD", "#1A2936", "↷", stage.StatusText),
            _ => ("#98C9EF", "#203649", "…", stage.StatusText)
        };
}
