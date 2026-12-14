using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner : UserControl
{
    private static readonly (string Kind, string Label, string Icon, string Category)[] Palette =
    [
        ("v8.prepare", "Подготовка", "prep", "Начало"),
        ("v8.syntax", "Синтаксис", "syntax", "Проверки"),
        ("v8.test.yaxunit", "YAxUnit", "unit", "Проверки"),
        ("v8.test.va", "Vanessa", "va", "Проверки"),
        ("sonar.scan", "SonarQube", "sonar", "Проверки"),
        ("v8.make.cf", "Сборка CF", "cf", "После проверок"),
        ("v8.make.cfe", "Сборка CFE", "cfe", "После проверок"),
        ("report.publish", "Отчёт", "report", "После проверок"),
        ("release.publish", "Публикация", "pub", "После проверок"),
        ("notify.send", "Уведомление", "notify", "После проверок"),
        ("exec", "Внешняя команда", "exec", "После проверок"),
        ("v8.cleanup", "Очистка", "cleanup", "Завершение"),
    ];

    private const string PaletteDrag = "V8Ci.Pipeline.Kind";
    private const string StageDrag = "V8Ci.Pipeline.Stage";
    private sealed record Card(string Id, string Kind, IReadOnlyList<string> Parents, PipelineDraftStep[] Steps);
    private ConfigurationForm? form;
    private readonly Dictionary<string, PipelineDraft> drafts = new(StringComparer.Ordinal);
    private PipelineDraft? draft;
    private string? selected;
    private string? insertion;
    private string? moving;
    private string? error;
    private readonly GraphViewport graphViewport = new(minimumHeight: 260, reservedBelow: 155);
    private Border? graphSurface;
    private PipelineDraft? shownGraph;

    public PipelineDesigner()
    {
        InitializeComponent();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && (insertion is not null || moving is not null))
            {
                insertion = moving = null;
                Render();
                args.Handled = true;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control || draft is null) return;
            if (args.Key == Key.Z) { Change(draft.Undo); args.Handled = true; }
            if (args.Key == Key.Y) { Change(draft.Redo); args.Handled = true; }
        };
    }

    public PipelineDesigner(ConfigurationForm configuration) : this() => Open(configuration);

    public void Open(ConfigurationForm configuration)
    {
        var target = Keyboard.FocusedElement is FrameworkElement focused
            ? System.Windows.Automation.AutomationProperties.GetAutomationId(focused) : "";
        if (form is null || !ReferenceEquals(form.Document, configuration.Document))
        {
            drafts.Clear();
            selected = null;
            draft = null;
        }
        form = configuration;
        var names = Names();
        var current = draft?.Name;
        var preferred = form.ReadValue(["default_pipeline"])?.ToString();
        if (current is null || !names.Contains(current))
            current = preferred is not null && names.Contains(preferred) ? preferred : names.FirstOrDefault();
        draft = current is null ? null : GetDraft(current);
        Render();
        RestoreStreamFocusLater(target);
    }

    private void RestoreStreamFocusLater(string target)
    {
        if (!target.StartsWith("vanessa-", StringComparison.Ordinal)) return;
        var current = draft;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded && ReferenceEquals(draft, current))
                RestoreStreamFocus(target);
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void RestoreStreamFocus(string id)
    {
        foreach (var element in LogicalDescendants(this))
            if (System.Windows.Automation.AutomationProperties.GetAutomationId(element) == id)
            {
                if (element is FrameworkElement control) control.Focus();
                return;
            }

        static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject root)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                yield return child;
                foreach (var descendant in LogicalDescendants(child)) yield return descendant;
            }
        }
    }

    public void SelectStage(string id) { selected = id; Render(); }
    public void ClearHistory() { foreach (var item in drafts.Values) item.ClearHistory(); Render(); }

    private string[] Names() => (form?.ReadValue(["pipelines"]) as JsonObject)?.Select(pair => pair.Key).ToArray() ?? [];
    private PipelineDraft GetDraft(string name)
    {
        if (!drafts.TryGetValue(name, out var item))
            drafts[name] = item = new PipelineDraft(form!, name);
        return item;
    }

    private bool HasServerProfile()
    {
        if (form is null) return false;
        if (form.ReadValue(["infobase", "type"])?.ToString() == "server") return true;
        return (form.ReadValue(["profiles"]) as JsonObject)?.Any(pair =>
            pair.Value?["infobase"]?["type"]?.ToString() == "server") == true;
    }

    private void Render()
    {
        Workspace.Children.Clear();
        if (form is null) return;
        var page = new StackPanel();
        Workspace.Children.Add(page);
        page.Children.Add(Header());
        if (draft is null)
        {
            page.Children.Add(Button("+ Добавить конвейер", () => PipelineName(false)));
            return;
        }

        Card[] cards;
        try
        {
            cards = draft.Steps.GroupBy(step => step.Block ?? step.Id)
                .Select(group => new Card(group.Key, group.First().Kind, group.First().Needs, group.ToArray())).ToArray();
            var referenced = cards.SelectMany(card => card.Parents).ToHashSet(StringComparer.Ordinal);
            var terminals = cards.Where(card => card.Kind != "v8.cleanup" && !referenced.Contains(card.Id))
                .Select(card => card.Id).ToArray();
            cards = cards.Select(card => card.Kind == "v8.cleanup" && card.Parents.Count == 0
                ? card with { Parents = terminals } : card).ToArray();
        }
        catch (InvalidOperationException failure)
        {
            page.Children.Add(new TextBlock { Text = failure.Message, TextWrapping = TextWrapping.Wrap });
            return;
        }
        if (selected is null || !cards.Any(card => card.Id == selected)) selected = cards.FirstOrDefault()?.Id;

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var palette = BuildPalette(cards);
        content.Children.Add(palette);
        var main = new StackPanel();
        Grid.SetColumn(main, 1);
        content.Children.Add(main);
        main.Children.Add(Scheme(cards));
        if (cards.FirstOrDefault(card => card.Id == selected) is { } stage)
            main.Children.Add(StageSettings(stage, cards));
        main.Children.Add(Footer());
        page.Children.Add(content);
        if (error is not null)
        {
            var problem = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 8, 8, 0) };
            problem.SetResourceReference(ForegroundProperty, "ErrorBrush");
            page.Children.Add(problem);
        }
    }

    private DockPanel Header()
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var history = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (symbol, caption, enabled, action) in new (string, string, bool, Action)[]
        {
            ("↶", "Отменить (Ctrl+Z)", draft?.CanUndo == true, () => draft!.Undo()),
            ("↷", "Повторить (Ctrl+Y)", draft?.CanRedo == true, () => draft!.Redo()),
        })
        {
            var button = Button(symbol, () => Change(action));
            button.ToolTip = caption;
            button.IsEnabled = enabled;
            button.Width = 31;
            button.Opacity = enabled ? .8 : .42;
            button.Background = Brushes.Transparent;
            button.BorderBrush = Brushes.Transparent;
            System.Windows.Automation.AutomationProperties.SetName(button, caption);
            history.Children.Add(button);
        }
        DockPanel.SetDock(history, Dock.Right);
        header.Children.Add(history);
        var title = new TextBlock { Text = "Конвейер", VerticalAlignment = VerticalAlignment.Center, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(title, Dock.Left);
        header.Children.Add(title);
        var picker = new ComboBox { ItemsSource = Names(), SelectedItem = draft?.Name, MinWidth = 85, Margin = new Thickness(0, 0, 8, 0) };
        System.Windows.Automation.AutomationProperties.SetName(picker, "Конвейер");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not string name) return;
            draft = GetDraft(name);
            selected = insertion = moving = null;
            Render();
        };
        picker.ContextMenu = new ContextMenu();
        foreach (var (label, action) in new (string, Action)[]
        {
            ("Добавить…", () => PipelineName(false)),
            ("Переименовать…", () => PipelineName(true)),
            ("Удалить", DeletePipeline),
        })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            picker.ContextMenu.Items.Add(item);
        }
        DockPanel.SetDock(picker, Dock.Left);
        header.Children.Add(picker);
        if (draft is null) return header;

        var active = form!.ReadValue(["default_pipeline"])?.ToString() == draft.Name;
        var setDefault = Button("Сделать по умолчанию",
            () => Change(() => form.SetValue(["default_pipeline"], JsonValue.Create(draft.Name))));
        FrameworkElement defaultAction = setDefault;
        if (active)
        {
            var badge = new TextBlock { Text = "★  По умолчанию", VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 0, 3, 0) };
            badge.SetResourceReference(ForegroundProperty, "AccentBrush");
            defaultAction = badge;
        }
        defaultAction.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(defaultAction, Dock.Left);
        header.Children.Add(defaultAction);
        var description = TextEditor("Примечание", draft.Description, value => draft.SetDescription(value), true);
        description.ToolTip = "Примечание";
        if (draft.Description.Length == 0)
        {
            var wrapper = new Grid();
            wrapper.Children.Add(description);
            var prompt = new TextBlock { Text = "Примечание", IsHitTestVisible = false, Margin = new Thickness(8, 6, 0, 0) };
            prompt.SetResourceReference(ForegroundProperty, "MutedBrush");
            wrapper.Children.Add(prompt);
            description.GotKeyboardFocus += (_, _) => prompt.Visibility = Visibility.Collapsed;
            description.LostKeyboardFocus += (_, _) => prompt.Visibility = string.IsNullOrEmpty(description.Text) ? Visibility.Visible : Visibility.Collapsed;
            header.Children.Add(wrapper);
        }
        else header.Children.Add(description);
        return header;
    }

    private Border BuildPalette(Card[] cards)
    {
        var list = new StackPanel { Margin = new Thickness(10, 12, 12, 10) };
        var panel = Chrome(list, "SurfaceBrush");
        list.Children.Add(new TextBlock { Text = "Блоки", FontWeight = FontWeights.SemiBold });
        string? group = null;
        foreach (var (kind, label, icon, category) in Palette)
        {
            if (group != category)
            {
                group = category;
                var caption = new TextBlock { Text = category, Margin = new Thickness(0, 14, 0, 5), FontSize = 12 };
                caption.SetResourceReference(ForegroundProperty, "MutedBrush");
                list.Children.Add(caption);
            }
            var exists = cards.Any(card => card.Kind == kind);
            var canAdd = !exists || kind is "v8.test.va" or "exec";
            var row = new DockPanel();
            var sign = new TextBlock { Text = canAdd ? "+" : "✓", Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(sign, Dock.Right);
            row.Children.Add(sign);
            var symbol = Icon(icon);
            DockPanel.SetDock(symbol, Dock.Left);
            row.Children.Add(symbol);
            row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            var add = Button(row, () =>
            {
                if (canAdd)
                {
                    if (kind == "v8.prepare" || cards.Length == 0)
                        Change(() => selected = draft!.Insert(kind, null));
                    else { moving = null; insertion = kind; Render(); }
                }
                else if (cards.FirstOrDefault(card => card.Kind == kind) is { } existing) SelectStage(existing.Id);
            });
            add.Tag = kind;
            System.Windows.Automation.AutomationProperties.SetName(add, label);
            add.Margin = new Thickness(0, 2, 0, 2);
            add.MinHeight = 38;
            add.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            if (canAdd) EnableDrag(add, PaletteDrag, kind);
            list.Children.Add(add);
        }
        panel.AllowDrop = true;
        panel.DragOver += (_, args) => DropEffects(args, args.Data.GetDataPresent(StageDrag));
        panel.Drop += (_, args) =>
        {
            if (args.Data.GetData(StageDrag) is string id)
            {
                Change(() => draft!.Remove(id));
                args.Handled = true;
            }
        };
        return panel;
    }

    private FrameworkElement Scheme(Card[] cards)
    {
        var prepare = cards.FirstOrDefault(card => card.Kind == "v8.prepare");
        var tests = cards.Where(card => card.Kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va").Select(card => card.Id).ToArray();
        var effective = cards.Select((card, index) =>
        {
            var preceding = cards.Take(index).ToArray();
            IEnumerable<string> required = card.Kind switch
            {
                "v8.syntax" or "v8.test.yaxunit" or "v8.test.va" when prepare is not null => [prepare.Id],
                "report.publish" => tests,
                "v8.make.cf" or "v8.make.cfe" => tests.Concat(preceding.Where(item => item.Kind == "v8.prepare").Select(item => item.Id)),
                "release.publish" => preceding.Where(item => item.Kind is "v8.make.cf" or "v8.make.cfe").Select(item => item.Id),
                "exec" or "notify.send" or "v8.cleanup" => preceding.Select(item => item.Id),
                _ => []
            };
            return card with
            {
                Parents = card.Parents.Concat(required).Concat(preceding.Where(item => item.Kind == "exec").Select(item => item.Id))
                    .Distinct(StringComparer.Ordinal).ToArray()
            };
        }).ToArray();
        var parentsById = effective.ToDictionary(card => card.Id, card => card.Parents, StringComparer.Ordinal);
        // Show only the immediate links. The editor continues to change the original YAML dependencies.
        cards = effective.Select(card =>
        {
            var indirect = new HashSet<string>(StringComparer.Ordinal);
            var remainingParents = new Stack<string>(card.Parents
                .Where(parentsById.ContainsKey).SelectMany(parent => parentsById[parent]));
            while (remainingParents.TryPop(out var parent))
                if (indirect.Add(parent) && parentsById.TryGetValue(parent, out var ancestors))
                    foreach (var ancestor in ancestors) remainingParents.Push(ancestor);
            return card with { Parents = card.Parents.Where(parent => !indirect.Contains(parent)).ToArray() };
        }).ToArray();
        var depth = new Dictionary<string, int>();
        var levels = new List<Card[]>();
        var remaining = cards.ToList();
        while (remaining.Count > 0)
        {
            var next = remaining.Where(card => card.Parents.All(parent =>
                depth.ContainsKey(parent) || !parentsById.ContainsKey(parent))).ToArray();
            if (levels.Count == 0 && next.Any(card => card.Kind == "v8.prepare"))
                next = next.Where(card => card.Kind != "sonar.scan").ToArray();
            if (next.Length == 0) next = remaining.ToArray();
            foreach (var card in next) { depth[card.Id] = levels.Count; remaining.Remove(card); }
            levels.Add(next);
        }
        var columns = Math.Max(1, levels.Select(level => level.Length).DefaultIfEmpty().Max());
        const int nodeWidth = 176;
        var width = Math.Max(960, columns * 220 + 38);
        var height = Math.Max(312, 28 + levels.Count * 95 + (insertion is not null || moving is not null ? 38 : 0));
        var drawing = new Canvas { Width = width, Height = height };
        var points = new Dictionary<string, Point>();
        for (var level = 0; level < levels.Count; level++)
            for (var index = 0; index < levels[level].Length; index++)
                points[levels[level][index].Id] = new Point(width * (index + .5) / levels[level].Length, 16 + level * 95);
        foreach (var level in levels.Where(level => level.Length == 1))
        {
            var card = level[0];
            if (card.Parents.Count == 1 && points.TryGetValue(card.Parents[0], out var parent))
                points[card.Id] = new Point(parent.X, points[card.Id].Y);
        }
        foreach (var card in cards)
            foreach (var predecessor in card.Parents)
                if (points.TryGetValue(predecessor, out var start) && points.TryGetValue(card.Id, out var end))
                {
                    var path = new Polyline { Stroke = new SolidColorBrush(Color.FromRgb(104, 134, 155)), StrokeThickness = 1.4 };
                    var mid = end.Y - 20;
                    path.Points = new PointCollection([new(start.X, start.Y + 54), new(start.X, mid), new(end.X, mid), end]);
                    drawing.Children.Add(path);
                }

        var cleanup = form!.ReadValue(["cleanup", "enabled"])?.GetValue<bool>() != false;
        foreach (var card in cards)
        {
            var (kind, _, icon, _) = Palette.FirstOrDefault(item => item.Kind == card.Kind);
            var label = StageLabel(card, cards);
            if (kind == "v8.cleanup") label = cleanup ? "Очистка после сборки" : "Сохранить ресурсы";
            var caption = card.Kind == "v8.test.va" ? $"{card.Steps.Length} поток(а)" : TimeoutText(card.Steps[0].Id);
            var tile = Button(CardBody(icon, label, caption), () => SelectStage(card.Id));
            System.Windows.Automation.AutomationProperties.SetName(tile, label);
            tile.Width = card.Kind == "v8.cleanup" ? 198 : nodeWidth;
            tile.Height = card.Kind == "v8.cleanup" ? 33 : 54;
            tile.Tag = card.Id;
            tile.HorizontalContentAlignment = HorizontalAlignment.Left;
            if (card.Id == selected) tile.SetResourceReference(BorderBrushProperty, "AccentBrush");
            if (card.Kind is not ("v8.prepare" or "v8.cleanup"))
            {
                EnableDrag(tile, StageDrag, card.Id);
                var menu = new ContextMenu();
                var move = new MenuItem { Header = "Переместить…" };
                move.Click += (_, _) => { moving = card.Id; insertion = null; Render(); };
                menu.Items.Add(move);
                tile.ContextMenu = menu;
            }
            if (card.Kind != "v8.cleanup") SetDrop(tile, card.Id);
            Canvas.SetLeft(tile, points[card.Id].X - tile.Width / 2);
            Canvas.SetTop(tile, points[card.Id].Y);
            drawing.Children.Add(tile);

            if ((insertion is not null || moving is not null) && card.Kind != "v8.cleanup" && card.Id != moving)
                AddTarget("↓ После " + label, card.Id, points[card.Id].X, points[card.Id].Y + 58);
        }
        if (insertion is not null || moving is not null)
        {
            AddTarget("+ Параллельная ветка", null, 112, Math.Max(16, height - 33));
            AddTarget("↓ После объединения", PipelineDraft.JoinTarget, width - 113, Math.Max(16, height - 33));
        }
        if (graphSurface is not null) graphSurface.Child = null;
        graphViewport.Show(drawing, reset: !ReferenceEquals(shownGraph, draft));
        shownGraph = draft;
        graphSurface = Chrome(graphViewport, "BackgroundBrush");
        graphSurface.Background = DotBackground();
        return graphSurface;

        void AddTarget(string label, string? target, double x, double y)
        {
            var drop = Button(label, () => ApplyInsertion(target));
            drop.Width = 172;
            drop.Height = 30;
            drop.SetResourceReference(BorderBrushProperty, "AccentBrush");
            SetDrop(drop, target);
            Canvas.SetLeft(drop, x - 86);
            Canvas.SetTop(drop, y);
            drawing.Children.Add(drop);
        }
    }

    private FrameworkElement StageSettings(Card stage, Card[] cards)
    {
        var panel = new StackPanel { Margin = new Thickness(12, 10, 12, 10) };
        var (_, _, icon, _) = Palette.FirstOrDefault(item => item.Kind == stage.Kind);
        var line = new DockPanel();
        var remove = Button("Удалить этап", () => Change(() => draft!.Remove(stage.Id)));
        remove.SetResourceReference(ForegroundProperty, "ErrorBrush");
        DockPanel.SetDock(remove, Dock.Right);
        line.Children.Add(remove);
        line.Children.Add(CardBody(icon, StageLabel(stage, cards), null));
        panel.Children.Add(line);
        var server = HasServerProfile();
        if (stage.Kind == "v8.test.va")
        {
            var after = new ComboBox
            {
                ItemsSource = cards.Where(card => card.Id != stage.Id && card.Kind != "v8.cleanup")
                    .Select(card => new KeyValuePair<string, string>(card.Id, StageLabel(card, cards))).ToArray(),
                DisplayMemberPath = "Value", SelectedValuePath = "Key",
                SelectedValue = stage.Parents.Count == 1 ? stage.Parents[0] : null,
                Width = 165, HorizontalAlignment = HorizontalAlignment.Left,
            };
            System.Windows.Automation.AutomationProperties.SetName(after, "Запускать блок после");
            System.Windows.Automation.AutomationProperties.SetAutomationId(after, "vanessa-" + stage.Id + "-parent");
            after.SelectionChanged += (_, _) => { if (after.SelectedValue is string id) Change(() => draft!.Move(stage.Id, id)); };
            var dependency = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 9) };
            dependency.Children.Add(new TextBlock { Text = "Запускать блок после", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) });
            dependency.Children.Add(after);
            panel.Children.Add(dependency);
            var streams = new Grid();
            var headings = server
                ? new[] { "Поток", "Включить теги", "Исключить теги", "Серверная база", "Мин.", "Повторы", "" }
                : new[] { "Поток", "Включить теги", "Исключить теги", "Мин.", "Повторы", "" };
            for (var index = 0; index < headings.Length; index++)
                streams.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = index == 0 ? new GridLength(48) : index == headings.Length - 1 ? new GridLength(35) :
                        index >= headings.Length - 3 ? new GridLength(68) : new GridLength(1, GridUnitType.Star),
                });
            AddStreamRow(headings.Select(heading =>
            {
                var text = new TextBlock { Text = heading, FontSize = 12 };
                text.SetResourceReference(ForegroundProperty, "MutedBrush");
                return text;
            }));
            var streamNumber = 0;
            foreach (var stream in stage.Steps)
            {
                var fields = new List<FrameworkElement>
                {
                    new TextBlock { Text = $"VA {++streamNumber}", VerticalAlignment = VerticalAlignment.Center },
                    Setting(stream.Id, "tag", "Включить теги"),
                    Setting(stream.Id, "untag", "Исключить теги"),
                };
                if (server) fields.Add(Database(stream));
                fields.Add(TimeoutEditor(stream.Id));
                fields.Add(RetryEditor(stream.Id));
                foreach (var input in fields.OfType<TextBox>())
                {
                    var field = System.Windows.Automation.AutomationProperties.GetName(input);
                    System.Windows.Automation.AutomationProperties.SetAutomationId(input, $"vanessa-{stream.Id}-{field}");
                    System.Windows.Automation.AutomationProperties.SetName(input, $"VA {streamNumber} · {field}");
                }
                var removeStream = Button("×", () => Change(() => draft!.RemoveStream(stage.Id, stream.Id)));
                removeStream.Background = Brushes.Transparent;
                removeStream.BorderBrush = Brushes.Transparent;
                removeStream.SetResourceReference(ForegroundProperty, "ErrorBrush");
                System.Windows.Automation.AutomationProperties.SetName(removeStream, "Удалить поток " + stream.Id);
                fields.Add(removeStream);
                AddStreamRow(fields);
            }
            panel.Children.Add(streams);

            void AddStreamRow(IEnumerable<FrameworkElement> fields)
            {
                var row = streams.RowDefinitions.Count;
                streams.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var column = 0;
                foreach (var field in fields)
                {
                    field.Margin = new Thickness(0, 3, 7, 4);
                    Grid.SetRow(field, row);
                    Grid.SetColumn(field, column++);
                    streams.Children.Add(field);
                }
            }

            var addStream = Button("+ Добавить поток", () => Change(() => draft!.AddStream(stage.Id)));
            addStream.HorizontalAlignment = HorizontalAlignment.Left;
            addStream.BorderBrush = Brushes.Transparent;
            addStream.Background = Brushes.Transparent;
            panel.Children.Add(addStream);
        }
        else
        {
            var step = stage.Steps[0];
            var inputs = new WrapPanel();
            inputs.Children.Add(Field("Таймаут, мин", TimeoutEditor(step.Id)));
            if (server && stage.Kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit")
                inputs.Children.Add(Field("Серверная база", Database(step)));
            if (PipelineEditor.CanRetry(stage.Kind))
                inputs.Children.Add(Field("Повторы", RetryEditor(step.Id)));
            if (stage.Kind == "v8.make.cfe")
                inputs.Children.Add(Field("Расширения через запятую", ListSetting(step.Id, "extensions", "Расширения")));
            if (stage.Kind == "exec")
            {
                inputs.Children.Add(Field("Программа", Setting(step.Id, "command", "Программа")));
                inputs.Children.Add(Field("Аргументы по одному на строку", ListSetting(step.Id, "args", "Аргументы", true)));
                inputs.Children.Add(Field("Рабочая папка", Setting(step.Id, "cwd", "Рабочая папка")));
            }
            panel.Children.Add(inputs);
        }
        return Chrome(panel, "SurfaceBrush");
    }

    private static string StageLabel(Card card, Card[] cards) => card.Kind == "v8.test.va"
        ? "Vanessa " + (Array.IndexOf(cards.Where(candidate => candidate.Kind == card.Kind).ToArray(), card) + 1)
        : Palette.FirstOrDefault(item => item.Kind == card.Kind).Label ?? card.Kind;

    private FrameworkElement Footer()
    {
        var row = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
        var cleanup = new CheckBox { Content = "Очистка после сборки    Для всех конвейеров", IsChecked = form!.ReadValue(["cleanup", "enabled"])?.GetValue<bool>() ?? true, VerticalAlignment = VerticalAlignment.Center };
        cleanup.Click += (_, _) => Change(() => form.SetValue(["cleanup", "enabled"], JsonValue.Create(cleanup.IsChecked == true)));
        DockPanel.SetDock(cleanup, Dock.Right);
        row.Children.Add(cleanup);
        var limit = new StackPanel { Orientation = Orientation.Horizontal };
        limit.Children.Add(new TextBlock { Text = "Лимит параллельных задач", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0) });
        var count = TextEditor("Лимит параллельных задач", form.ReadValue(["scheduling", "max_parallel"])?.ToString() ?? "", value =>
        {
            if (value.Length == 0) form.Remove(["scheduling", "max_parallel"]);
            else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
                throw new InvalidOperationException("Введите целое положительное число.");
            else form.SetValue(["scheduling", "max_parallel"], JsonValue.Create(number));
        });
        count.Width = 54;
        limit.Children.Add(count);
        row.Children.Add(limit);
        return Chrome(row, "SurfaceBrush");
    }

    private string? TimeoutText(string id) => draft!.ReadSetting(id, "timeout")?.ToString();
    private TextBox TimeoutEditor(string id)
    {
        var text = TimeoutText(id) ?? "";
        var minutes = text.EndsWith('m') ? text[..^1] : text;
        return TextEditor("Таймаут, мин", minutes, value =>
        {
            if (value.Length == 0) draft!.SetSetting(id, "timeout", null);
            else if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count < 1)
                throw new InvalidOperationException("Введите целое число минут.");
            else draft!.SetSetting(id, "timeout", JsonValue.Create(count + "m"));
        });
    }

    private TextBox RetryEditor(string id) => TextEditor("Повторы", draft!.ReadSetting(id, "retry")?.ToString() ?? "", value =>
    {
        if (value.Length == 0) draft!.SetSetting(id, "retry", null);
        else if (!byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            throw new InvalidOperationException("Введите целое число от 0 до 255.");
        else draft!.SetSetting(id, "retry", JsonValue.Create((int)count));
    });

    private TextBox Database(PipelineDraftStep step)
    {
        var effective = draft!.EffectiveDatabase(step);
        var input = TextEditor("Серверная база", effective.Value ?? "", value => draft.SetDatabase(step.Id, value));
        input.ToolTip = effective.Tooltip;
        if (effective.Tooltip is not null)
            System.Windows.Automation.AutomationProperties.SetHelpText(input, effective.Tooltip);
        var clear = new MenuItem { Header = "Очистить назначение" };
        clear.Click += (_, _) => Change(() => draft.SetDatabase(step.Id, null));
        input.ContextMenu = new ContextMenu();
        input.ContextMenu.Items.Add(clear);
        return input;
    }
    private TextBox Setting(string id, string key, string label) =>
        TextEditor(label, draft!.ReadSetting(id, key)?.ToString() ?? "", value => draft!.SetSetting(id, key, value.Length == 0 ? null : JsonValue.Create(value)));

    private TextBox ListSetting(string id, string key, string label, bool lines = false)
    {
        var values = (draft!.ReadSetting(id, key) as JsonArray)?.Select(value => value?.ToString()) ?? [];
        return TextEditor(label, string.Join(lines ? "\n" : ", ", values), value =>
        {
            var items = value.Split(lines ? '\n' : ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            draft.SetSetting(id, key, items.Length == 0 ? null : new JsonArray(items.Select(item => (JsonNode?)JsonValue.Create(item)).ToArray()));
        }, lines);
    }

    private TextBox TextEditor(string label, string value, Action<string> change, bool multiline = false)
    {
        var box = new TextBox { Text = value, MinHeight = 32, MinWidth = 52, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        box.LostKeyboardFocus += (_, args) =>
        {
            if (string.Equals(box.Text, value, StringComparison.Ordinal)) return;
            var text = box.Text;
            var target = args.NewFocus is FrameworkElement focused
                ? System.Windows.Automation.AutomationProperties.GetAutomationId(focused) : "";
            Change(() => change(text));
            RestoreStreamFocusLater(target);
        };
        return box;
    }

    private void ApplyInsertion(string? after)
    {
        if (moving is { } id) Change(() => draft!.Move(id, after));
        else if (insertion is { } kind) Change(() => selected = draft!.Insert(kind, after));
    }

    private void SetDrop(UIElement surface, string? after)
    {
        surface.AllowDrop = true;
        surface.DragOver += (_, args) =>
        {
            var allowed = args.Data.GetDataPresent(PaletteDrag) || args.Data.GetDataPresent(StageDrag) && !Equals(args.Data.GetData(StageDrag), after);
            if (allowed && surface is Control target) target.SetResourceReference(BorderBrushProperty, "AccentBrush");
            DropEffects(args, allowed);
        };
        surface.DragLeave += (_, _) =>
        {
            if (surface is Control target) target.SetResourceReference(BorderBrushProperty, "BorderBrush");
        };
        surface.Drop += (_, args) =>
        {
            if (args.Data.GetData(PaletteDrag) is string kind)
                Change(() => selected = draft!.Insert(kind, after));
            else if (args.Data.GetData(StageDrag) is string id)
                Change(() => draft!.Move(id, after));
            args.Handled = true;
        };
    }

    private static void DropEffects(DragEventArgs args, bool enabled)
    {
        args.Effects = enabled ? DragDropEffects.Move : DragDropEffects.None;
        args.Handled = true;
    }

    private void EnableDrag(Button element, string format, string value)
    {
        Point start = default;
        element.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(element);
        element.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed) return;
            var delta = args.GetPosition(element) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            insertion = format == PaletteDrag ? value : null;
            moving = format == StageDrag ? value : null;
            Render();
            try { DragDrop.DoDragDrop(this, new DataObject(format, value), DragDropEffects.Move); }
            finally
            {
                insertion = moving = null;
                Render();
            }
        };
    }

    private void Change(Action change)
    {
        try { change(); error = null; insertion = moving = null; }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or FormatException)
        { error = failure.Message; }
        Render();
    }

    private void PipelineName(bool rename)
    {
        if (rename && draft is null) return;
        var entry = new TextBox { Text = rename ? draft!.Name : "", Margin = new Thickness(10) };
        var panel = new StackPanel();
        panel.Children.Add(entry);
        var dialog = new Window { Owner = Window.GetWindow(this), Content = panel, Title = rename ? "Имя конвейера" : "Новый конвейер", Width = 320, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        panel.Children.Add(Button("Применить", () =>
        {
            var name = entry.Text.Trim();
            if (name.Length == 0 || Names().Contains(name)) return;
            Change(() =>
            {
                if (rename)
                {
                    var previous = draft!.Name;
                    var content = form!.ReadValue(["pipelines", previous]);
                    form.SetValue(["pipelines", name], content);
                    form.Remove(["pipelines", previous]);
                    if (form.ReadValue(["default_pipeline"])?.ToString() == previous)
                        form.SetValue(["default_pipeline"], JsonValue.Create(name));
                    drafts.Remove(previous);
                }
                else form!.SetValue(["pipelines", name], new JsonArray());
                draft = GetDraft(name);
            });
            dialog.Close();
        }));
        dialog.ShowDialog();
    }

    private void DeletePipeline()
    {
        if (draft is null || MessageBox.Show(Window.GetWindow(this), $"Удалить конвейер «{draft.Name}»?", "Конвейер", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
            return;
        Change(() =>
        {
            form!.Remove(["pipelines", draft.Name]);
            if (form.ReadValue(["default_pipeline"])?.ToString() == draft.Name)
                form.Remove(["default_pipeline"]);
            drafts.Remove(draft.Name);
            draft = Names().FirstOrDefault() is { } next ? GetDraft(next) : null;
        });
    }

    private static Button Button(object content, Action click)
    {
        var button = new Button { Content = content, Padding = new Thickness(8, 4, 8, 4) };
        button.Click += (_, _) => click();
        return button;
    }

    private static FrameworkElement Field(string label, FrameworkElement input)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 3, 8, 5) };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 3) });
        panel.Children.Add(input);
        return panel;
    }

    private FrameworkElement CardBody(string? icon, string label, string? caption)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Icon(icon));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var secondary = new TextBlock { Text = caption, FontSize = 12, Margin = new Thickness(0, 3, 0, 0) };
            secondary.SetResourceReference(ForegroundProperty, "MutedBrush");
            text.Children.Add(secondary);
        }
        row.Children.Add(text);
        return row;
    }

    private FrameworkElement Icon(string? icon)
    {
        var image = new Image { Width = 19, Height = 19, Source = TryFindResource("PipelineIcon." + icon) as ImageSource };
        var holder = new Border { Background = new SolidColorBrush(Color.FromArgb(38, 126, 179, 223)), CornerRadius = new CornerRadius(5), Width = 27, Height = 27, Margin = new Thickness(0, 0, 6, 0), Child = image };
        return holder;
    }

    private static Border Chrome(UIElement child, string background)
    {
        var border = new Border { Child = child, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5) };
        border.SetResourceReference(BackgroundProperty, background);
        border.SetResourceReference(BorderBrushProperty, "BorderBrush");
        return border;
    }

    private static DrawingBrush DotBackground()
    {
        var dots = new DrawingGroup();
        dots.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(17, 26, 35)), null, new RectangleGeometry(new Rect(0, 0, 17, 17))));
        dots.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(52, 70, 87)), null, new EllipseGeometry(new Point(8, 8), .65, .65)));
        return new DrawingBrush(dots) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 17, 17), ViewportUnits = BrushMappingMode.Absolute };
    }
}
