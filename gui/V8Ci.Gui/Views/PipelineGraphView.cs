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
    private readonly Canvas canvas = new();
    private readonly ScrollViewer scroll;
    private readonly Dictionary<string, Button> buttons = new(StringComparer.Ordinal);
    private PipelineGraphModel model = new([], []);
    private string signature = "";
    private readonly List<INotifyCollectionChanged> collections = [];
    private readonly List<StageNode> watched = [];
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    public PipelineGraphView()
    {
        scroll = new() { Content = canvas, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 520 };
        Content = new Border { Child = scroll, CornerRadius = new(8), BorderThickness = new(1), Padding = new(4) };
        ((Border)Content).SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        ((Border)Content).SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        AutomationProperties.SetName(this, "Граф этапов конвейера");
        clock.Tick += (_, _) => UpdateStates();
        Unloaded += (_, _) => { clock.Stop(); Unsubscribe(); };
        Loaded += (_, _) => { Refresh(); clock.Start(); };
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
        Visibility = plan.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var next = System.Text.Json.JsonSerializer.Serialize(new { Expanded = expandedBarriers.Order().ToArray(), Selecting = Selection is not null, Plan = plan.Select(s => new { s.Id, s.Name, s.Order, s.PredecessorIds, s.VaGroupIndex, s.IsVaBarrier }) });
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
        const double width = 184, height = 88, dx = 217, dy = 116;
        canvas.Width = model.Nodes.Select(n => n.Layer * dx + width + 32).DefaultIfEmpty(0).Max();
        canvas.Height = model.Nodes.Select(n => n.Row * dy + height + 32).DefaultIfEmpty(0).Max();
        foreach (var edge in model.Edges)
        {
            var source = model.Nodes.Single(n => n.Id == edge.SourceId); var target = model.Nodes.Single(n => n.Id == edge.TargetId);
            var start = new Point(source.Layer * dx + width + 16, source.Row * dy + height / 2 + 16);
            var end = new Point(target.Layer * dx + 16, target.Row * dy + height / 2 + 16);
            var middle = (start.X + end.X) / 2;
            var figure = new PathFigure { StartPoint = start };
            figure.Segments.Add(new BezierSegment(new(middle, start.Y), new(middle, end.Y), end, true));
            var path = new System.Windows.Shapes.Path { Data = new PathGeometry([figure]), StrokeThickness = 1.5, IsHitTestVisible = false };
            path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "MutedBrush");
            canvas.Children.Add(path);
        }
        foreach (var node in model.Nodes)
        {
            var button = new Button { Width = width, Height = height, Padding = new(10, 4, 10, 4), VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = node.Id };
            button.Click += (_, _) => SelectStage(node.Id);
            Canvas.SetLeft(button, node.Layer * dx + 16); Canvas.SetTop(button, node.Row * dy + 16);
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
                checks[node.Id] = check; Canvas.SetLeft(check, node.Layer * dx + 26); Canvas.SetTop(check, node.Row * dy + 28); canvas.Children.Add(check);
            }
            var planned = Plan?.ToArray() ?? [];
            var barrier = planned.FirstOrDefault(stage => stage.IsVaBarrier && node.SourceIds.Contains(stage.Id));
            if (barrier is not null)
            {
                var expanded = expandedBarriers.Contains(barrier.Id);
                var expand = new Button { Content = expanded ? "Свернуть группы" : "Показать группы", FontSize = 11, Padding = new(2), Height = 22, Width = width, Tag = "toggle-va" };
                AutomationProperties.SetName(expand, "Группы Vanessa Automation");
                expand.Click += (_, _) =>
                {
                    if (!expandedBarriers.Add(barrier.Id)) expandedBarriers.Remove(barrier.Id);
                    ExpandedVa = expandedBarriers.Count > 0;
                    Refresh();
                };
                Canvas.SetLeft(expand, node.Layer * dx + 16); Canvas.SetTop(expand, node.Row * dy + height + 12);
                canvas.Children.Add(expand);
            }

        }
        if (focused && SelectedStageId is { } selected) buttons.Values.FirstOrDefault(b => model.Nodes.Single(n => n.Id == (string)b.Tag).SourceIds.Contains(selected))?.Focus();
    }
    private Button CreateFailureLink(PipelineGraphNode node)
    {
        var failure = new Button
        {
            Content = new TextBlock { Text = "Ошибка инфраструктуры", TextDecorations = TextDecorations.Underline },
            Padding = new(2), BorderThickness = new(0), Background = Brushes.Transparent, FontSize = 11,
        };
        failure.SetResourceReference(ForegroundProperty, "ErrorBrush");
        failure.Click += (_, args) =>
        {
            args.Handled = true;
            var source = (Stages ?? []).FirstOrDefault(stage => stage.State == "infra-failed" && node.SourceIds.Contains(stage.Id));
            if (source is not null) FailureRequested?.Invoke(this, new(source.SourceId, "infrastructure"));
        };
        Canvas.SetLeft(failure, node.Layer * 217 + 26);
        Canvas.SetTop(failure, node.Row * 116 + 67);
        return failure;
    }

    public void SelectStage(string id)
    {
        var node = model.Nodes.FirstOrDefault(n => n.Id == id || n.SourceIds.Contains(id));
        if (node is null) return;
        var observed = (Stages ?? []).Where(s => node.SourceIds.Contains(s.Id)).ToArray();
        var selected = observed.FirstOrDefault(s => s.State == "running") ?? observed.FirstOrDefault(s => s.State is "test-failed" or "infra-failed") ?? observed.FirstOrDefault();
        SelectedStageId = selected?.SourceId ?? node.SourceIds[0];
        UpdateStates(); StageSelected?.Invoke(this, new(SelectedStageId));
    }
    private void UpdateStates()
    {
        var stages = Stages?.ToArray() ?? [];
        foreach (var node in model.Nodes)
        {
            if (!buttons.TryGetValue(node.Id, out var button)) continue;
            var selectedIds = SelectedStageIds ?? Selection?.SelectedIds;
            var observed = stages.Where(s => node.SourceIds.Contains(s.Id) && (selectedIds is null || selectedIds.Contains(s.Id) || (Plan ?? []).Any(plan => plan.Id == s.Id && plan.IsVaBarrier && plan.PredecessorIds.Any(selectedIds.Contains)))).ToArray();
            var expected = selectedIds is null ? null : selectedIds.Concat((Plan ?? [])
                .Where(plan => plan.IsVaBarrier && plan.PredecessorIds.Any(selectedIds.Contains)).Select(plan => plan.Id)).Distinct().ToArray();
            var state = PipelineGraphLayout.AggregateState(node, observed, expected);
            var status = new StageNode(node.Id, null, node.Name, state, observed.Select(s => s.Attempt).DefaultIfEmpty(0).Max(), StageGraph.ElapsedMilliseconds(observed, DateTimeOffset.UtcNow));
            if (button.Content is not StackPanel panel)
            {
                panel = new StackPanel();
                panel.Children.Add(new TextBlock { Margin = new(checks.ContainsKey(node.Id) ? 22 : 0, 0, 0, 0), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                var details = new TextBlock { FontSize = 11, Margin = new(0, 5, 0, node.SourceIds.Count > 1 ? 12 : 0), TextWrapping = TextWrapping.Wrap };
                details.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush"); panel.Children.Add(details);
                button.Content = panel;
            }
            ((TextBlock)panel.Children[0]).Text = (Selection is null ? status.Symbol + "  " : "") + node.Name;
            ((TextBlock)panel.Children[1]).Text = string.Join(" · ", new[] { state == "infra-failed" && FailureRequested is not null ? "" : status.StatusText, status.TimingText, status.AttemptText }.Where(value => value.Length > 0));
            if (state == "infra-failed" && FailureRequested is not null)
            {
                if (!failureLinks.ContainsKey(node.Id))
                {
                    var failure = CreateFailureLink(node);
                    failureLinks.Add(node.Id, failure);
                    canvas.Children.Add(failure);
                }
            }
            else if (failureLinks.Remove(node.Id, out var oldFailure)) canvas.Children.Remove(oldFailure);
            button.Opacity = state == "not-selected" ? 0.45 : state == "waiting" ? 0.72 : 1;
            if (checks.TryGetValue(node.Id, out var check))
            {
                updatingChecks = true;
                check.IsChecked = node.SourceIds.Count > 1 ? Selection?.GetVaSelection(node.Id) : Selection?.IsChecked(node.Id);
                check.IsEnabled = SelectionEditable; updatingChecks = false;
            }
            button.ToolTip = string.Join("\n", observed.Select(s => s.DetailsText + " · " + s.StatusText + " · " + s.AttemptText));
            button.SetResourceReference(BorderBrushProperty, node.SourceIds.Contains(SelectedStageId ?? "") ? "AccentBrush" : state is "infra-failed" or "test-failed" or "interrupted" ? "ErrorBrush" : "BorderBrush");
            AutomationProperties.SetName(button, node.Name + ": " + status.StatusText + ", " + status.TimingText);
        }
    }
}
