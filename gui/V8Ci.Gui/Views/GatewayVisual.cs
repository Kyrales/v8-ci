using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Runs;
using Path = System.Windows.Shapes.Path;

namespace V8Ci.Gui.Views;

internal static class GatewayVisual
{
    internal const double DiamondTip = 23;
    private const double NameHeight = 19, DiamondSize = 48;
    private const string DefaultOutline = "#98C9EF", DefaultFill = "#203649";
    private static readonly Geometry Diamond = (Geometry)Geometry.Parse("M24,2 L46,24 24,46 2,24 Z").GetAsFrozen();
    private static readonly Geometry Cross = (Geometry)Geometry.Parse("M17.5,17.5 L30.5,30.5 M30.5,17.5 L17.5,30.5").GetAsFrozen();

    internal static FrameworkElement Create(StageNode stage, double connectorHeight = NameHeight + DiamondSize / 2)
    {
        var (outline, fill, status) = Appearance(stage);
        var panel = new StackPanel
        {
            RenderTransform = new TranslateTransform(0, connectorHeight - NameHeight - DiamondSize / 2)
        };
        panel.Children.Add(new TextBlock { Text = stage.Name, Height = NameHeight, FontSize = 15, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160 });
        panel.Children.Add(Symbol(outline, fill));
        AutomationProperties.SetName(panel, stage.Name + " · " + status);
        return panel;
    }

    internal static Viewbox Icon(double size) => new()
    {
        Width = size, Height = size, Child = Symbol(DefaultOutline, DefaultFill)
    };

    private static Grid Symbol(string outline, string fill)
    {
        var stroke = RunAppearance.Brush(outline);
        var symbol = new Grid { Width = DiamondSize, Height = DiamondSize };
        symbol.Children.Add(new Path
        {
            Data = Diamond, Stroke = stroke, Fill = RunAppearance.Brush(fill), StrokeThickness = 2.4,
            StrokeLineJoin = PenLineJoin.Round
        });
        symbol.Children.Add(new Path
        {
            Data = Cross, Stroke = stroke, StrokeThickness = 2.8,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        });
        return symbol;
    }

    private static (string Outline, string Fill, string Status) Appearance(StageNode stage) =>
        stage.GatewayDecision?.Branch switch
        {
            "yes" => ("#58EFBB", "#123F37", "Да"),
            "no" => ("#FFBD59", "#48331C", "Нет"),
            _ when stage.State is "skipped" or "not-selected" or "cancelled" => ("#849AAD", "#1A2936", stage.StatusText),
            _ => (DefaultOutline, DefaultFill, stage.StatusText)
        };
}
