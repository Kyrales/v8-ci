using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace V8Ci.Gui.Views;

internal static class RunAppearance
{
    internal static readonly Brush Panel = Brush("#1B2733");
    internal static readonly Brush Header = Brush("#23303E");
    internal static readonly Brush Line = Brush("#314657");
    internal static readonly Brush Muted = Brush("#ADC7DE");
    internal static readonly Brush Good = Brush("#62DFBC");
    internal static readonly Brush Bad = Brush("#FF8791");
    internal static readonly Brush Amber = Brush("#FFC672");
    internal static readonly Brush Active = Brush("#88CCFF");
    internal static readonly Brush FailureFill = Brush("#322A34");
    internal static readonly Brush InfraFill = Brush("#382E27");
    internal static readonly Brush ActiveFill = Brush("#21394B");

    internal static Brush Brush(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    internal static (Brush Ink, string Mark) Status(string state) => state switch
    {
        "succeeded" => (Good, "✓"),
        "test-failed" => (Bad, "×"),
        "infra-failed" => (Amber, "⚠"),
        "running" => (Active, "▶"),
        _ => (Muted, "○"),
    };

    internal static FrameworkElement Icon(FrameworkElement scope, string kind)
    {
        var (key, tint) = kind switch
        {
            "v8.prepare" => ("prep", "#254053"),
            "v8.syntax" => ("syntax", "#37354D"),
            "v8.test.yaxunit" => ("unit", "#234345"),
            "v8.test.va" or "va-end" => ("va", "#483C36"),
            "sonar.scan" => ("sonar", "#254053"),
            "v8.make.cf" => ("cf", "#254053"),
            "v8.make.cfe" => ("cfe", "#254053"),
            "report.publish" => ("report", "#37354D"),
            "v8.cleanup" => ("cleanup", "#254053"),
            "release.publish" => ("pub", "#234345"),
            "notify.send" => ("notify", "#234345"),
            _ => ("exec", "#37354D"),
        };
        return new Border
        {
            Background = Brush(tint), Width = 27, Height = 27, CornerRadius = new(6),
            Margin = new(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = kind == "va-end"
                ? new TextBlock { Text = "⇉", FontSize = 17, Foreground = Amber, HorizontalAlignment = HorizontalAlignment.Center }
                : new Image { Width = 18, Height = 18, Source = scope.TryFindResource("PipelineIcon." + key) as ImageSource },
        };
    }

    internal static DrawingBrush GridBackground()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brush("#111C27"), null, new RectangleGeometry(new Rect(0, 0, 13, 13))));
        drawing.Children.Add(new GeometryDrawing(Brush("#344D61"), null, new EllipseGeometry(new Point(6, 6), .75, .75)));
        return new DrawingBrush(drawing) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 13, 13), ViewportUnits = BrushMappingMode.Absolute };
    }
}
