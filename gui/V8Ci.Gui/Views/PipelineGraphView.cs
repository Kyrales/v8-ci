using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed class PipelineStageSelectedEventArgs(string stageId) : EventArgs
{
    public string StageId { get; } = stageId;
}

public sealed class PipelineGraphView : UserControl
{
    public static readonly DependencyProperty SelectedStageIdsProperty = DependencyProperty.Register(nameof(SelectedStageIds), typeof(IReadOnlyList<string>), typeof(PipelineGraphView), new PropertyMetadata(null, InputsChanged));
    public IReadOnlyList<string>? SelectedStageIds { get => (IReadOnlyList<string>?)GetValue(SelectedStageIdsProperty); set => SetValue(SelectedStageIdsProperty, value); }
    public static readonly DependencyProperty SelectionProperty = DependencyProperty.Register(nameof(Selection), typeof(StageSelectionState), typeof(PipelineGraphView), new PropertyMetadata(null, SelectionInputChanged));
    public static readonly DependencyProperty SelectionEditableProperty = DependencyProperty.Register(nameof(SelectionEditable), typeof(bool), typeof(PipelineGraphView), new PropertyMetadata(true, InputsChanged));
    public StageSelectionState? Selection { get => (StageSelectionState?)GetValue(SelectionProperty); set => SetValue(SelectionProperty, value); }
    public bool SelectionEditable { get => (bool)GetValue(SelectionEditableProperty); set => SetValue(SelectionEditableProperty, value); }
    private static void SelectionInputChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var view = (PipelineGraphView)sender;
        if (args.OldValue is StageSelectionState old) old.Changed -= view.SelectionUpdated;
        if (args.NewValue is StageSelectionState current) current.Changed += view.SelectionUpdated;
        view.Refresh();
    }
    private void SelectionUpdated(object? sender, EventArgs args) => UpdateStates();
    private readonly Dictionary<string, CheckBox> checks = new(StringComparer.Ordinal);
    private bool updatingChecks;
    public static readonly DependencyProperty PlanProperty = DependencyProperty.Register(nameof(Plan), typeof(IEnumerable<PlannedStage>), typeof(PipelineGraphView), new PropertyMetadata(null, InputsChanged));
    public static readonly DependencyProperty StagesProperty = DependencyProperty.Register(nameof(Stages), typeof(IEnumerable<StageNode>), typeof(PipelineGraphView), new PropertyMetadata(null, InputsChanged));
    public IEnumerable<PlannedStage>? Plan { get => (IEnumerable<PlannedStage>?)GetValue(PlanProperty); set => SetValue(PlanProperty, value); }
    public IEnumerable<StageNode>? Stages { get => (IEnumerable<StageNode>?)GetValue(StagesProperty); set => SetValue(StagesProperty, value); }
    public event EventHandler<PipelineStageSelectedEventArgs>? StageSelected;
    public event EventHandler<RunTestDetailEventArgs>? FailureRequested;
    private readonly HashSet<string> expandedBarriers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> failureLinks = new(StringComparer.Ordinal);
    public string? SelectedStageId { get; private set; }
    public bool ExpandedVa { get; private set; }
    private const double CardHeight = 74, RowPitch = 99;
    private readonly Canvas canvas = new();
    private readonly GraphViewport viewport = new(minimumHeight: 350);
    private readonly List<(PipelineGraphEdge Edge, System.Windows.Shapes.Path Line, System.Windows.Shapes.Polygon Arrow, TextBlock? Label)> routeLines = [];
    private readonly Dictionary<string, (string State, string? Branch)> gatewayVersions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Point> positions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> buttons = new(StringComparer.Ordinal);
    private PipelineGraphModel model = new([], []);
    private string signature = "";
    private readonly List<INotifyCollectionChanged> collections = [];
    private readonly List<StageNode> watched = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    public PipelineGraphView()
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/PipelineIcons.xaml", UriKind.Relative) });
        viewport.Show(canvas);
        Content = new Border { Child = viewport, CornerRadius = new(8), BorderThickness = new(1), Padding = new(4) };
        ((Border)Content).Background = RunAppearance.GridBackground();
        ((Border)Content).SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        AutomationProperties.SetName(this, "Граф этапов конвейера");
        clock.Tick += (_, _) => UpdateStates();
        Unloaded += (_, _) => { clock.Stop(); Unsubscribe(); };
        Loaded += (_, _) => { Refresh(); clock.Start(); };
    }

    internal void FillAbove(FrameworkElement footer)
    {
        viewport.ContentBelow = footer;
        viewport.EnlargeOnWideViewport = true;
    }

    internal void CollapseGroups()
    {
        if (expandedBarriers.Count == 0) return;
        expandedBarriers.Clear();
        Refresh();
    }

    private static void InputsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) => ((PipelineGraphView)source).Refresh();
    private void Unsubscribe()
    {
        foreach (var collection in collections) collection.CollectionChanged -= CollectionChanged;
        foreach (var stage in watched) stage.PropertyChanged -= StateChanged;
        collections.Clear(); watched.Clear();
    }
    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (Dispatcher.CheckAccess()) Refresh();
        else Dispatcher.BeginInvoke(Refresh);
    }
    private void StateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (Dispatcher.CheckAccess()) UpdateStates();
        else Dispatcher.BeginInvoke(UpdateStates);
    }
    private void Refresh()
    {
        Unsubscribe();
        foreach (var collection in new object?[] { Plan, Stages }.OfType<INotifyCollectionChanged>())
        { collection.CollectionChanged += CollectionChanged; collections.Add(collection); }
        foreach (var stage in Stages ?? []) { stage.PropertyChanged += StateChanged; watched.Add(stage); }
        var plan = Plan?.ToArray() ?? [];
        expandedBarriers.IntersectWith(plan.Where(stage => stage.IsVaBarrier).Select(stage => stage.Id));
        ExpandedVa = expandedBarriers.Count > 0;
        Visibility = plan.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var next = System.Text.Json.JsonSerializer.Serialize(new { Expanded = expandedBarriers.Order().ToArray(), Selecting = Selection is not null, Plan = plan.Select(s => new { s.Id, s.Name, s.Order, s.PredecessorIds, s.VaGroupIndex, s.IsVaBarrier, s.Kind, s.Gateway, s.Route }) });
        if (signature != next)
        {
            signature = next;
            try { model = PipelineGraphLayout.Build(plan, expandedBarriers); }
            catch (ArgumentException) { canvas.Children.Clear(); canvas.Children.Add(new TextBlock { Text = "Не удалось отобразить граф зависимостей." }); return; }
            Draw();
        }
        UpdateStates();
    }
    private void Draw()
    {
        var focused = IsKeyboardFocusWithin;
        canvas.Children.Clear(); buttons.Clear(); checks.Clear(); failureLinks.Clear();
        var planned = Plan?.ToArray() ?? [];
        positions.Clear(); routeLines.Clear(); gatewayVersions.Clear();
        var gateways = planned.Where(stage => stage.Gateway is not null).Select(stage => stage.Id).ToHashSet(StringComparer.Ordinal);
        bool IsGateway(PipelineGraphNode node) => gateways.Contains(node.Id);
        const double top = 16;
        var rowPitch = gateways.Count == 0 ? RowPitch : RowPitch + 24;
        const double bypassClearance = 25;
        double CardWidth(PipelineGraphNode node) => IsGateway(node) ? 164 : node.Layer == 1 ||
            planned.Any(stage => stage.Id == node.Id && StageKind(stage) == "v8.syntax") ? 226 : 177;
        var left = 15d;
        var lastRow = model.Nodes.Select(node => node.Row).DefaultIfEmpty(0).Max();
        foreach (var column in model.Nodes.GroupBy(node => node.Layer).OrderBy(column => column.Key))
        {
            foreach (var node in column)
            {
                var parents = model.Edges.Where(edge => edge.TargetId == node.Id)
                    .Select(edge => model.Nodes.Single(source => source.Id == edge.SourceId)).ToArray();
                var row = node.Row;
                if (column.Count() == 1 && parents.Length > 0)
                    row = (int)Math.Round(parents.Average(parent => (positions[parent.Id].Y - top) / rowPitch));
                if (column.Key == 0 && node.Id != "v8.prepare" && model.Edges.Any(edge =>
                    edge.SourceId == node.Id && model.Nodes.Any(target => target.Id == edge.TargetId && target.Layer > 1)))
                    row = ++lastRow;
                positions.Add(node.Id, new Point(left, row * rowPitch + top));
            }
            left += column.Max(CardWidth) + 35;
        }
        canvas.Width = Math.Max(0, left - 20);
        canvas.Height = model.Nodes.Select(node => positions[node.Id].Y + CardHeight + (gateways.Count == 0 ? 16 : bypassClearance + 12) +
            (planned.Any(stage => stage.IsVaBarrier && node.SourceIds.Contains(stage.Id)) ? 20 : 0)).DefaultIfEmpty(0).Max();
        viewport.UpdateGraphSize(ExpandedVa);
        var labeledBranches = new HashSet<(string Source, string Branch)>();
        foreach (var edge in model.Edges)
        {
            var source = positions[edge.SourceId]; var target = positions[edge.TargetId];
            var sourceNode = model.Nodes.Single(node => node.Id == edge.SourceId);
            var targetNode = model.Nodes.Single(node => node.Id == edge.TargetId);
            var fromGateway = IsGateway(sourceNode);
            var toGateway = IsGateway(targetNode);
            var bypass = (fromGateway || toGateway) && targetNode.Layer > sourceNode.Layer + 1;
            var lowerBypass = fromGateway && edge.Branch == "no";
            var start = new Point(source.X + (fromGateway ? CardWidth(sourceNode) / 2 + GatewayVisual.DiamondTip : CardWidth(sourceNode)),
                source.Y + CardHeight / 2);
            if (lowerBypass)
                start.Offset(-GatewayVisual.DiamondTip, GatewayVisual.DiamondTip);
            var end = new Point(target.X + (toGateway ? CardWidth(targetNode) / 2 - GatewayVisual.DiamondTip : 0),
                target.Y + CardHeight / 2);
            var sharedTarget = model.Edges.Any(other => other.TargetId == edge.TargetId && other != edge);
            if (!toGateway && edge.Branch is not null && sharedTarget)
                end.Y += edge.Branch == "yes" ? -16 : 16;
            var bend = target.X - (lowerBypass && !bypass ? 26 : 17);
            var figure = new PathFigure { StartPoint = start };
            var radius = Math.Min(8, Math.Abs(end.Y - start.Y) / 2);
            var direction = Math.Sign(end.Y - start.Y);
            var labelPosition = new Point(end.X - 30, end.Y - 19);
            if (fromGateway && !bypass && edge.Branch == "yes")
                labelPosition = new Point(start.X + 12, start.Y - 19);
            if (lowerBypass)
            {
                var lane = source.Y + CardHeight + bypassClearance;
                RoundCorners(figure, [start, new(start.X, lane), new(bend, lane), new(bend, end.Y), end]);
                labelPosition = new Point(start.X + 12, lane - 20);
            }
            else if (bypass)
            {
                // Cross intermediate columns in the space above the source row.
                var exit = fromGateway ? start.X + 26 : source.X + CardWidth(sourceNode) + 10;
                var lane = source.Y - 4;
                RoundCorners(figure, [start, new(exit, start.Y), new(exit, lane), new(bend, lane), new(bend, end.Y), end]);
                labelPosition = fromGateway ? new Point(start.X + 5, start.Y - 19) : labelPosition;
            }
            else if (radius > 0)
            {
                figure.Segments.Add(new LineSegment(new(bend - radius, start.Y), true));
                figure.Segments.Add(new QuadraticBezierSegment(new(bend, start.Y), new(bend, start.Y + direction * radius), true));
                figure.Segments.Add(new LineSegment(new(bend, end.Y - direction * radius), true));
                figure.Segments.Add(new QuadraticBezierSegment(new(bend, end.Y), new(bend + radius, end.Y), true));
            }
            figure.Segments.Add(new LineSegment(end, true));
            var line = new System.Windows.Shapes.Path
            {
                Data = new PathGeometry([figure]), StrokeThickness = 1.5, Stroke = RunAppearance.Brush("#62839A"),
                IsHitTestVisible = false,
            };
            canvas.Children.Add(line);
            if (edge.Branch is not null || toGateway)
            {
                var arrow = new System.Windows.Shapes.Polygon
                {
                    Fill = line.Stroke, IsHitTestVisible = false,
                    Points = new PointCollection([end, new Point(end.X - 7, end.Y - 4), new Point(end.X - 7, end.Y + 4)])
                };
                canvas.Children.Add(arrow);
                if (edge.Branch is null) continue;
                TextBlock? branchLabel = null;
                if (labeledBranches.Add((edge.SourceId, edge.Branch)))
                {
                    branchLabel = new TextBlock { Text = edge.Branch == "yes" ? "Да" : "Нет",
                        FontSize = 12, FontWeight = FontWeights.SemiBold, IsHitTestVisible = false,
                        Background = RunAppearance.Brush("#131F29"), Padding = new Thickness(5, 1, 5, 1) };
                    Canvas.SetLeft(branchLabel, labelPosition.X);
                    Canvas.SetTop(branchLabel, labelPosition.Y);
                    canvas.Children.Add(branchLabel);
                }
                routeLines.Add((edge, line, arrow, branchLabel));
            }
        }
        foreach (var node in model.Nodes)
        {
            var point = positions[node.Id];
            var barrier = planned.FirstOrDefault(stage => stage.IsVaBarrier && node.SourceIds.Contains(stage.Id));
            var kind = barrier is not null ? node.SourceIds.Count > 1 ? "v8.test.va" : "va-end"
                : planned.FirstOrDefault(stage => stage.Id == node.Id) is { } stage ? StageKind(stage) : node.Id;
            var button = new Button { Width = CardWidth(node), Height = CardHeight, Padding = new(7, 5, 5, 3), VerticalContentAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = node.Id };
            if (IsGateway(node))
            {
                var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
                presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
                presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
                button.Template = new ControlTemplate(typeof(Button)) { VisualTree = presenter };
                button.Background = Brushes.Transparent;
            }
            var content = new StackPanel();
            var name = new TextBlock { Text = node.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxHeight = 32 };
            var details = new TextBlock { FontSize = 10.5, Margin = new(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
            name.SizeChanged += (_, _) =>
            {
                if (failureLinks.TryGetValue(node.Id, out var link))
                    Canvas.SetTop(link, point.Y + button.Padding.Top + name.ActualHeight + 4);
            };
            content.Children.Add(name); content.Children.Add(details);
            var card = new DockPanel();
            if (Selection is null) card.Children.Add(RunAppearance.Icon(this, kind));
            else content.Margin = new Thickness(22, 0, 0, 0);
            card.Children.Add(content);
            button.Content = card;
            button.Click += (_, _) => SelectStage(node.Id);
            Canvas.SetLeft(button, point.X); Canvas.SetTop(button, point.Y);
            buttons[node.Id] = button; canvas.Children.Add(button);
            var aggregate = node.SourceIds.Count > 1;
            var technical = (Plan ?? []).Any(stage => stage.Id == node.Id && stage.IsVaBarrier);
            if (Selection is not null && (!technical || aggregate))
            {
                var check = new CheckBox { Tag = node.Id, IsThreeState = aggregate, Width = 20, Height = 24, VerticalContentAlignment = VerticalAlignment.Top };
                AutomationProperties.SetName(check, "Выполнить: " + node.Name);
                check.Click += (_, args) => {
                    args.Handled = true;
                    if (updatingChecks || !SelectionEditable || Selection is not { } selection) return;
                    if (node.SourceIds.Count > 1) selection.SetVaChecked(node.Id, selection.GetVaSelection(node.Id) != true);
                    else selection.SetChecked(node.Id, check.IsChecked == true);
                };
                checks[node.Id] = check; Canvas.SetLeft(check, point.X + 8); Canvas.SetTop(check, point.Y + 12); canvas.Children.Add(check);
            }
            if (barrier is not null)
            {
                var expanded = expandedBarriers.Contains(barrier.Id);
                var expand = new Button { Content = expanded ? "Свернуть группы" : "Показать группы", FontSize = 11, Padding = new(2), Height = 22, Width = CardWidth(node), Background = RunAppearance.Header, Tag = "toggle-va" };
                AutomationProperties.SetName(expand, "Группы Vanessa Automation");
                AutomationProperties.SetAutomationId(expand, "groups-" + barrier.Id);
                expand.Click += (_, _) =>
                {
                    var restoreFocus = expand.IsKeyboardFocused;
                    if (!expandedBarriers.Add(barrier.Id)) expandedBarriers.Remove(barrier.Id);
                    else if (!ExpandedVa) viewport.PreserveScaleOnExpansion();
                    ExpandedVa = expandedBarriers.Count > 0;
                    Refresh();
                    if (restoreFocus)
                        canvas.Children.OfType<Button>().FirstOrDefault(candidate =>
                            AutomationProperties.GetAutomationId(candidate) == "groups-" + barrier.Id)?.Focus();
                };
                Canvas.SetLeft(expand, point.X); Canvas.SetTop(expand, point.Y + CardHeight - 2);
                canvas.Children.Add(expand);
            }

        }
        if (focused && SelectedStageId is { } selected) buttons.Values.FirstOrDefault(b => model.Nodes.Single(n => n.Id == (string)b.Tag).SourceIds.Contains(selected))?.Focus();
    }

    private static void RoundCorners(PathFigure figure, Point[] points)
    {
        for (var index = 1; index < points.Length - 1; index++)
        {
            var corner = points[index];
            var incoming = points[index - 1] - corner;
            var outgoing = points[index + 1] - corner;
            var radius = Math.Min(8, Math.Min(incoming.Length, outgoing.Length) / 2);
            if (radius == 0) continue;
            incoming.Normalize();
            outgoing.Normalize();
            figure.Segments.Add(new LineSegment(corner + incoming * radius, true));
            figure.Segments.Add(new QuadraticBezierSegment(corner, corner + outgoing * radius, true));
        }
    }

    private static string StageKind(PlannedStage stage) => stage.Kind ??
        (stage.VaGroupIndex is not null ? "v8.test.va" : stage.Id);

    private Button CreateFailureLink(PipelineGraphNode node)
    {
        var failure = new Button
        {
            Content = new TextBlock { Text = "Ошибка инфраструктуры", TextDecorations = TextDecorations.Underline },
            Padding = new(0), BorderThickness = new(0), Background = Brushes.Transparent, FontSize = 10.5, MinHeight = 16,
        };
        failure.Foreground = RunAppearance.Amber;
        failure.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        failure.Click += (_, args) =>
        {
            args.Handled = true;
            var sourceIds = node.SourceIds.Concat((Plan ?? [])
                .Where(stage => stage.IsVaBarrier && node.SourceIds.Contains(stage.Id))
                .SelectMany(stage => stage.PredecessorIds)).ToHashSet(StringComparer.Ordinal);
            var source = (Stages ?? []).FirstOrDefault(stage => stage.State == "infra-failed" && sourceIds.Contains(stage.Id));
            if (source is not null) FailureRequested?.Invoke(this, new(source.SourceId, "infrastructure"));
        };
        Canvas.SetLeft(failure, positions[node.Id].X + (Selection is null ? 42 : 29));
        return failure;
    }

    public void SelectStage(string id)
    {
        var node = model.Nodes.FirstOrDefault(n => n.Id == id || n.SourceIds.Contains(id));
        if (node is null) return;
        var observed = (Stages ?? []).Where(s => node.SourceIds.Contains(s.Id)).ToArray();
        var selected = observed.FirstOrDefault(s => s.State == "running") ?? observed.FirstOrDefault(s => s.State is "test-failed" or "infra-failed") ?? observed.FirstOrDefault();
        SelectedStageId = selected?.Id ?? node.SourceIds[0];
        var sourceId = selected?.SourceId ?? Plan?.FirstOrDefault(stage => stage.Id == SelectedStageId)?.SourceId ?? SelectedStageId;
        UpdateStates(); StageSelected?.Invoke(this, new(sourceId));
    }
    private void UpdateStates()
    {
        var stages = Stages?.ToArray() ?? [];
        foreach (var route in routeLines)
        {
            var source = stages.FirstOrDefault(stage => stage.Id == route.Edge.SourceId);
            var chosen = source?.GatewayDecision?.Branch;
            var excluded = chosen is not null ? chosen != route.Edge.Branch : source?.State is "skipped" or "not-selected" or "cancelled";
            var yes = route.Edge.Branch == "yes";
            var brush = RunAppearance.Brush(excluded ? "#607587" : chosen == "yes" ? "#58EFBB" :
                chosen == "no" ? "#FFBD59" : yes ? "#659D9C" : "#AA906C");
            route.Line.Stroke = route.Arrow.Fill = brush;
            if (route.Label is { } label)
                label.Foreground = RunAppearance.Brush(excluded ? "#899CAB" : chosen is not null ?
                    yes ? "#58EFBB" : "#FFBD59" : yes ? "#ABD5D0" : "#D4BC98");
            route.Line.StrokeThickness = chosen is not null && !excluded ? 2.25 : 1.5;
            route.Line.StrokeDashArray = excluded ? [3, 3] : null;
        }
        foreach (var node in model.Nodes)
        {
            if (!buttons.TryGetValue(node.Id, out var button)) continue;
            var selectedIds = SelectedStageIds ?? Selection?.SelectedIds;
            var observed = stages.Where(s => node.SourceIds.Contains(s.Id) && (selectedIds is null || selectedIds.Contains(s.Id) || (Plan ?? []).Any(plan => plan.Id == s.Id && plan.IsVaBarrier && plan.PredecessorIds.Any(selectedIds.Contains)))).ToArray();
            var expected = selectedIds is null ? null : selectedIds.Concat((Plan ?? [])
                .Where(plan => plan.IsVaBarrier && plan.PredecessorIds.Any(selectedIds.Contains)).Select(plan => plan.Id)).Distinct().ToArray();
            var state = PipelineGraphLayout.AggregateState(node, stages, expected, Plan?.ToArray());
            var status = new StageNode(node.Id, null, node.Name, state, observed.Select(s => s.Attempt).DefaultIfEmpty(0).Max(), StageGraph.ElapsedMilliseconds(observed, DateTimeOffset.UtcNow));
            if ((Plan ?? []).FirstOrDefault(stage => stage.Id == node.Id)?.Gateway is not null)
            {
                var gateway = observed.FirstOrDefault();
                status.GatewayDecision = gateway?.GatewayDecision;
                status.SkipReason = gateway?.SkipReason;
                var version = (state, status.GatewayDecision?.Branch);
                if (!gatewayVersions.TryGetValue(node.Id, out var previous) || previous != version)
                {
                    gatewayVersions[node.Id] = version;
                    button.Content = GatewayVisual.Create(status, CardHeight / 2);
                }
                button.ToolTip = status.GatewayDetails;
                button.Background = System.Windows.Media.Brushes.Transparent;
                button.BorderBrush = System.Windows.Media.Brushes.Transparent;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.Padding = new Thickness(0);
                if (checks.TryGetValue(node.Id, out var gatewayCheck))
                {
                    gatewayCheck.IsEnabled = SelectionEditable;
                    gatewayCheck.IsChecked = Selection?.SelectedIds.Contains(node.Id) == true;
                }
                continue;
            }
            var card = (DockPanel)button.Content;
            var panel = (StackPanel)card.Children[^1];
            var (ink, mark) = RunAppearance.Status(state);
            var details = (TextBlock)panel.Children[1];
            details.Foreground = ink;
            details.Text = state == "infra-failed" && FailureRequested is not null
                ? "\n" + status.TimingText
                : string.Join(" · ", new[] { mark + " " + status.StatusText, status.TimingText, status.AttemptText }.Where(value => value.Length > 0));
            button.Background = state switch
            {
                "test-failed" or "interrupted" => RunAppearance.FailureFill,
                "infra-failed" => RunAppearance.InfraFill,
                "running" => RunAppearance.ActiveFill,
                _ => RunAppearance.Panel,
            };
            if (state == "infra-failed" && FailureRequested is not null)
            {
                if (!failureLinks.ContainsKey(node.Id))
                {
                    var failure = CreateFailureLink(node);
                    Canvas.SetTop(failure, positions[node.Id].Y + button.Padding.Top + Math.Max(14, ((TextBlock)panel.Children[0]).ActualHeight) + 4);
                    failureLinks.Add(node.Id, failure);
                    canvas.Children.Add(failure);
                }
                failureLinks[node.Id].ToolTip = status.TimingText;
            }
            else if (failureLinks.Remove(node.Id, out var oldFailure)) canvas.Children.Remove(oldFailure);
            button.Opacity = state == "not-selected" ? 0.45 : state == "waiting" ? 0.72 : 1;
            if (checks.TryGetValue(node.Id, out var check))
            {
                updatingChecks = true;
                check.IsChecked = node.SourceIds.Count > 1 ? Selection?.GetVaSelection(node.Id) : Selection?.IsChecked(node.Id);
                check.IsEnabled = SelectionEditable; updatingChecks = false;
            }
            button.ToolTip = string.Join("\n", observed.Select(s =>
                s.DetailsText + " · " + s.StatusText + " · " + s.AttemptText +
                (s.SkipReason is { Length: > 0 } reason ? "\n" + reason : "")));
            button.BorderBrush = state is "infra-failed" or "test-failed" or "interrupted" or "running" ? ink
                : node.SourceIds.Contains(SelectedStageId ?? "") ? RunAppearance.Active : RunAppearance.Line;
            AutomationProperties.SetName(button, node.Name + ": " + status.StatusText + ", " + status.TimingText);
        }
    }
}
