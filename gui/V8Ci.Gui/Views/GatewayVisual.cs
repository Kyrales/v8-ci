using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

internal static class GatewayVisual
{
    internal const double DiamondTip = 23;
    private const double NameHeight = 19, DiamondSize = 48;

    internal static FrameworkElement Create(StageNode stage, double connectorHeight = NameHeight + DiamondSize / 2)
    {
        var (outline, fill, mark, status) = Appearance(stage);
        var diamond = new Grid { Width = DiamondSize, Height = DiamondSize };
        diamond.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M24,2 L46,24 24,46 2,24 Z"),
            Stroke = RunAppearance.Brush(outline), Fill = RunAppearance.Brush(fill), StrokeThickness = 2.4
        });
        diamond.Children.Add(new TextBlock { Text = mark, FontSize = 21, FontWeight = FontWeights.SemiBold,
            Foreground = RunAppearance.Brush(outline), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center });
        var panel = new StackPanel
        {
            RenderTransform = new TranslateTransform(0, connectorHeight - NameHeight - DiamondSize / 2)
        };
        panel.Children.Add(new TextBlock { Text = stage.Name, Height = NameHeight, FontSize = 15, FontWeight = FontWeights.SemiBold,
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
