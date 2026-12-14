using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace V8Ci.Gui.Views;

internal sealed class GraphViewport : DockPanel
{
    private readonly ScrollViewer scroll = new();
    private readonly ScaleTransform scale = new(1, 1);
    private readonly Button zoomOut;
    private readonly Button zoomIn;
    private readonly StackPanel tools;
    private Canvas? graph;
    private double? manualScale;
    private double heightBudget = 540;
    private readonly bool fillAvailableHeight;
    private ScrollViewer? page;
    private ScrollContentPresenter? pageViewport;

    public FrameworkElement? ContentBelow { get; set; }

    public GraphViewport(double minimumHeight, bool fillAvailableHeight = false)
    {
        this.fillAvailableHeight = fillAvailableHeight;
        tools = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(4)
        };
        const string lens = "M10,6 A4,4 0 1 1 2,6 A4,4 0 1 1 10,6 M9,9 L13,13 ";
        zoomOut = AddButton("Уменьшить масштаб", lens + "M4,6 H8", () => Zoom(1 / 1.25));
        zoomIn = AddButton("Увеличить масштаб", lens + "M4,6 H8 M6,4 V8", () => Zoom(1.25));
        AddButton("Вписать схему", "M6,2 H2 V6 M10,2 H14 V6 M14,10 V14 H10 M6,14 H2 V10 M6,6 H10 V10 H6 Z", Fit);
        SetDock(tools, Dock.Top);
        Children.Add(tools);
        Children.Add(scroll);
        scroll.PreviewMouseWheel += PassWheelAtEdge;
        LayoutUpdated += UpdateLayoutSize;
        Unloaded += (_, _) => { page = null; pageViewport = null; };

        Button AddButton(string label, string geometry, Action action)
        {
            var icon = new Path
            {
                Data = Geometry.Parse(geometry),
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
            var button = new Button { Content = icon, ToolTip = label, Width = 32, Height = 28, Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0) };
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => action();
            tools.Children.Add(button);
            return button;
        }

        void UpdateLayoutSize(object? sender, EventArgs args)
        {
            if (graph is null || graph.Width <= 0 || graph.Height <= 0) return;
            if (pageViewport is null)
            {
                for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                {
                    if (ancestor is not ScrollContentPresenter { TemplatedParent: ScrollViewer owner } viewport) continue;
                    pageViewport = viewport;
                    page = owner;
                    break;
                }
            }
            var budget = 540d;
            if (pageViewport is { ActualHeight: > 0 } viewportHost && page is { } outer)
            {
                var top = TranslatePoint(new Point(), viewportHost).Y + outer.VerticalOffset;
                // On a short page, leave room to read the graph after scrolling past the summary.
                var reservedBelow = ContentBelow?.ActualHeight ?? 0;
                var available = viewportHost.ActualHeight - top - tools.ActualHeight - 18 - reservedBelow;
                budget = fillAvailableHeight ? Math.Max(minimumHeight, available) : Math.Clamp(available, minimumHeight, budget);
            }
            if (Math.Abs(budget - heightBudget) < 1) return;
            heightBudget = budget;
            InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (graph is { Width: > 0, Height: > 0 })
        {
            tools.Measure(constraint);
            var space = Math.Max(0, constraint.Height - tools.DesiredSize.Height);
            var idealHeight = fillAvailableHeight && pageViewport is not null ? heightBudget : graph.Height + 2;
            scroll.Height = Math.Min(Math.Min(space, idealHeight), heightBudget);
            var fitted = Math.Min(1, Math.Min((constraint.Width - 2) / graph.Width, (scroll.Height - 2) / graph.Height));
            var scrollBars = manualScale > fitted ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility = scrollBars;
            ApplyScale(manualScale ?? Math.Max(.001, fitted));
        }
        return base.MeasureOverride(constraint);
    }

    public void Show(Canvas canvas, bool reset = false)
    {
        if (reset) Fit();
        graph = canvas;
        graph.LayoutTransform = scale;
        graph.HorizontalAlignment = HorizontalAlignment.Center;
        graph.VerticalAlignment = VerticalAlignment.Top;
        scroll.Content = graph;
    }

    private void Fit()
    {
        manualScale = null;
        scroll.ScrollToHome();
        InvalidateMeasure();
    }

    private void Zoom(double factor)
    {
        manualScale = Math.Clamp(scale.ScaleX * factor, Math.Min(.15, scale.ScaleX), 2);
        InvalidateMeasure();
    }

    private void ApplyScale(double value)
    {
        if (Math.Abs(scale.ScaleX - value) > .0001) scale.ScaleX = scale.ScaleY = value;
        zoomOut.IsEnabled = value > .1501;
        zoomIn.IsEnabled = value < 1.9999;
    }

    private void PassWheelAtEdge(object sender, MouseWheelEventArgs args)
    {
        if (page is null || (args.Delta > 0 ? scroll.VerticalOffset > 0 : scroll.VerticalOffset < scroll.ScrollableHeight)) return;
        args.Handled = true;
        page.RaiseEvent(new MouseWheelEventArgs(args.MouseDevice, args.Timestamp, args.Delta) { RoutedEvent = MouseWheelEvent });
    }
}
