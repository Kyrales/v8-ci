using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner : UserControl
{
    private static readonly (string Kind, string Label, string Icon, string Category)[] Palette =
    [
        ("gateway", "Шлюз", "gateway", ""),
        ("v8.prepare", "Подготовка базы", "prep", "Подготовка"),
        ("v8.syntax", "Синтаксис", "syntax", "Проверки"),
        ("v8.test.yaxunit", "YAxUnit", "unit", "Проверки"),
        ("v8.test.va", "Vanessa", "va", "Проверки"),
        ("sonar.scan", "SonarQube", "sonar", "Проверки"),
        ("v8.make.cf", "Сборка CF", "cf", "Результат"),
        ("v8.make.cfe", "Сборка CFE", "cfe", "Результат"),
        ("report.publish", "Отчеты Allure", "report", "Результат"),
        ("release.publish", "Публикация", "pub", "Результат"),
        ("notify.send", "Уведомление", "notify", "Результат"),
        ("exec", "Внешняя команда", "exec", "Результат"),
        ("v8.cleanup", "Очистка", "cleanup", "Завершение"),
    ];

    private const string PaletteDrag = "V8Ci.Pipeline.Kind";
    private const string StageDrag = "V8Ci.Pipeline.Stage";
    private const string DefaultHelp = "Этот конвейер выбирается автоматически в разделе «Запуск». В CI он используется, если команда v8-ci run вызвана без имени конвейера. Если CI передаёт имя через V8_CI_PIPELINE, запускается конвейер, указанный в этой переменной.";
    private static readonly string[] PhaseNames = ["Подготовка", "Проверки", "Результат", "Завершение"];
    private sealed record Card(string Id, string Kind, IReadOnlyList<string> Parents, PipelineDraftStep[] Steps);
    private ConfigurationForm? form;
    private readonly Dictionary<string, PipelineDraft> drafts = new(StringComparer.Ordinal);
    private PipelineDraft? draft;
    private string? selected;
    private string? databaseProfile;
    private string? insertion;
    private string? moving;
    private bool draggingFromScheme;
    private string? error;
    private readonly GraphViewport graphViewport = new(minimumHeight: 260) { FillAvailableHeight = true };
    private Grid? page;
    private ScrollContentPresenter? pageViewport;
    private RowDefinition? graphRow;
    private RowDefinition? propertiesRow;
    private ContentControl? propertiesContent;
    private ScrollViewer? propertiesScroll;
    private readonly Dictionary<string, Button> stageTiles = new(StringComparer.Ordinal);
    private GridLength graphShare = new(3, GridUnitType.Star);
    private GridLength propertiesShare = new(1, GridUnitType.Star);
    private Border? graphSurface;
    private PipelineDraft? shownGraph;
    private DispatcherTimer? pointerRefreshTimer;
    internal Func<bool> IsPointerPressed { get; set; } = () => Mouse.LeftButton == MouseButtonState.Pressed;

    internal void AfterPointerRelease(Action refresh)
    {
        if (!IsPointerPressed())
        {
            refresh();
            return;
        }

        // A button takes focus on mouse down but normally raises Click on mouse up.
        // Run below input priority so the click can use the existing controls.
        var timer = pointerRefreshTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };
        timer.Tick += OnTick;
        timer.Start();

        void OnTick(object? sender, EventArgs args)
        {
            if (IsPointerPressed()) return;
            timer.Tick -= OnTick;
            timer.Stop();
            refresh();
        }
    }

    public PipelineDesigner()
    {
        InitializeComponent();
        InitializeSchemeCheck();
        LayoutUpdated += FitWorkspaceToPage;
        Unloaded += (_, _) => pageViewport = null;
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && (insertion is not null || moving is not null || armedGateway is not null))
            {
                insertion = moving = null;
                armedGateway = null;
                Render();
                args.Handled = true;
            }
            if (Keyboard.Modifiers != ModifierKeys.Control || draft is null ||
                Keyboard.FocusedElement is TextBoxBase) return;
            if (args.Key == Key.Z) { Change(draft.Undo); args.Handled = true; }
            if (args.Key == Key.Y) { Change(draft.Redo); args.Handled = true; }
        };
    }

    public PipelineDesigner(ConfigurationForm configuration) : this() => Open(configuration);
    internal Func<string, string?, bool, string?>? PathPicker { get; set; }
    internal EnvironmentWorkspace? EnvironmentSettings { get; set; }

    public void Open(ConfigurationForm configuration)
    {
        var target = Keyboard.FocusedElement is FrameworkElement focused
            ? System.Windows.Automation.AutomationProperties.GetAutomationId(focused) : "";
        if (form is null || !ReferenceEquals(form.Document, configuration.Document))
        {
            schemeCheck = null;
            drafts.Clear();
            selected = null;
            databaseProfile = null;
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
        RestoreEditorFocusLater(target);
    }

    private void RestoreEditorFocusLater(string target)
    {
        if (!(target.StartsWith("vanessa-", StringComparison.Ordinal) ||
            target.StartsWith("exec-", StringComparison.Ordinal) ||
            target.StartsWith("check-", StringComparison.Ordinal))) return;
        var current = draft;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded && ReferenceEquals(draft, current))
                RestoreEditorFocus(target);
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void RestoreEditorFocus(string id)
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

    private void Render()
    {
        if (propertiesRow is not null && graphRow is not null)
        {
            graphShare = graphRow.Height;
            propertiesShare = propertiesRow.Height;
        }
        graphRow = propertiesRow = null;
        propertiesContent = null;
        propertiesScroll = null;
        stageTiles.Clear();
        Workspace.Children.Clear();
        if (form is null) return;
        UpdateSchemeCheck();
        page = new Grid();
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition());
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Workspace.Children.Add(page);
        page.Children.Add(Header());
        if (draft is null)
        {
            AddToRow(page, new TextBlock { Text = "Конвейеров пока нет", Margin = new Thickness(12) }, 1);
            return;
        }

        Card[] cards;
        try
        {
            var steps = draft.Steps;
            if (steps.Any(step => string.IsNullOrWhiteSpace(step.Id)))
                throw new InvalidOperationException("У каждого этапа конвейера должен быть указан идентификатор id. Исправьте YAML в файлах настроек.");
            cards = steps.GroupBy(step => step.Block ?? step.Id)
                .Select(group => new Card(group.Key, group.First().Kind, group.First().Needs, group.ToArray())).ToArray();
            var referenced = cards.SelectMany(card => card.Parents).ToHashSet(StringComparer.Ordinal);
            var terminals = cards.Where(card => card.Kind != "v8.cleanup" && !referenced.Contains(card.Id))
                .Select(card => card.Id).ToArray();
            cards = cards.Select(card => card.Kind == "v8.cleanup" && card.Parents.Count == 0
                ? card with { Parents = terminals } : card).ToArray();
        }
        catch (InvalidOperationException failure)
        {
            AddToRow(page, new TextBlock { Text = failure.Message, TextWrapping = TextWrapping.Wrap }, 1);
            return;
        }
        if (selected is null || !cards.Any(card => card.Id == selected)) selected = cards.FirstOrDefault()?.Id;

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(184) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var palette = new ScrollViewer
        {
            Content = BuildPalette(cards), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        content.Children.Add(palette);
        var main = new Grid();
        Grid.SetColumn(main, 1);
        content.Children.Add(main);
        main.RowDefinitions.Add(graphRow = new RowDefinition { Height = graphShare, MinHeight = 120 });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(propertiesRow = new RowDefinition { Height = new GridLength(0) });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.Children.Add(Scheme(cards));
        if (cards.FirstOrDefault(card => card.Id == selected) is { } stage)
        {
            propertiesRow.Height = propertiesShare;
            propertiesRow.MinHeight = 100;
            var handle = new GridSplitter
            {
                Height = 8, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center,
                ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                Cursor = Cursors.SizeNS, ToolTip = "Перетащите, чтобы изменить высоту схемы и свойств"
            };
            handle.SetResourceReference(StyleProperty, "PropertiesSplitter");
            System.Windows.Automation.AutomationProperties.SetName(handle, "Размер панели свойств этапа");
            AddToRow(main, handle, 1);
            propertiesContent = new ContentControl
            {
                Content = StageSettings(stage, cards), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            AddToRow(main, propertiesContent, 2);
        }
        else propertiesRow = null;
        AddToRow(main, Footer(), 3);
        AddToRow(page, content, 1);
        if (error is not null)
        {
            var problem = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 8, 8, 0) };
            problem.SetResourceReference(ForegroundProperty, "ErrorBrush");
            AddToRow(page, problem, 2);
        }
    }

    private static void AddToRow(Grid grid, UIElement element, int row)
    {
        Grid.SetRow(element, row);
        grid.Children.Add(element);
    }

    private void FitWorkspaceToPage(object? sender, EventArgs args)
    {
        if (page is null) return;
        if (pageViewport is null)
            for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                if (ancestor is ScrollContentPresenter { TemplatedParent: ScrollViewer } viewport)
                {
                    pageViewport = viewport;
                    break;
                }
        if (pageViewport is not { ActualHeight: > 0, TemplatedParent: ScrollViewer outer }) return;
        var top = TranslatePoint(new Point(), pageViewport).Y + outer.VerticalOffset;
        var height = Math.Max(340, pageViewport.ActualHeight - top);
        if (double.IsNaN(page.Height) || Math.Abs(page.Height - height) >= 1) page.Height = height;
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
        var picker = PipelinePicker();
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
        defaultAction.ToolTip = new ToolTip { Content = new TextBlock { Text = DefaultHelp, TextWrapping = TextWrapping.Wrap, MaxWidth = 350 } };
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

    private FrameworkElement PipelinePicker()
    {
        var list = new StackPanel { MinWidth = 184, Margin = new Thickness(4) };
        var popup = new Popup { Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true };
        var picker = Button((draft?.Name ?? "Выбрать") + "  ⌄", () =>
        {
            popup.IsOpen = !popup.IsOpen;
            if (popup.IsOpen)
                (list.Children.OfType<DockPanel>().SelectMany(row => row.Children.OfType<Button>()).FirstOrDefault(button => Equals(button.Tag, draft?.Name))
                    ?? list.Children.OfType<Button>().FirstOrDefault())?.Focus();
        });
        picker.Margin = new Thickness(0, 0, 8, 0);
        System.Windows.Automation.AutomationProperties.SetName(picker, "Выбрать конвейер");
        var favorite = form!.ReadValue(["default_pipeline"])?.ToString();
        foreach (var name in Names())
        {
            var row = new DockPanel();
            var actions = new StackPanel { Visibility = Visibility.Collapsed };
            if (name == draft?.Name)
            {
                var more = Button("⋯", () => actions.Visibility = actions.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible);
                System.Windows.Automation.AutomationProperties.SetName(more, "Действия с конвейером " + name);
                DockPanel.SetDock(more, Dock.Right);
                row.Children.Add(more);
                actions.Children.Add(Button("Копировать…", () => { popup.IsOpen = false; PipelineName(false, copyFrom: name); }));
                actions.Children.Add(Button("Переименовать…", () => { popup.IsOpen = false; PipelineName(true); }));
                var remove = Button("Удалить конвейер…", () => { popup.IsOpen = false; DeletePipeline(); });
                remove.SetResourceReference(ForegroundProperty, "ErrorBrush");
                actions.Children.Add(remove);
            }
            var body = new DockPanel();
            if (name == favorite)
            {
                var star = new TextBlock { Text = "★", Margin = new Thickness(12, 0, 0, 0), ToolTip = "По умолчанию" };
                star.SetResourceReference(ForegroundProperty, "AccentBrush");
                DockPanel.SetDock(star, Dock.Right);
                body.Children.Add(star);
            }
            body.Children.Add(new TextBlock { Text = name });
            var option = Button(body, () => { popup.IsOpen = false; ChoosePipeline(name); });
            option.Tag = name;
            option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            if (name == draft?.Name) option.SetResourceReference(BackgroundProperty, "RaisedBrush");
            else option.Background = Brushes.Transparent;
            System.Windows.Automation.AutomationProperties.SetName(option, name == favorite ? name + " · по умолчанию" : name);
            row.Children.Add(option);
            list.Children.Add(row);
            if (name == draft?.Name) list.Children.Add(actions);
        }
        list.Children.Add(new Separator());
        list.Children.Add(Button("＋ По шаблону", () => { popup.IsOpen = false; PipelineName(false, template: true); }));
        popup.PlacementTarget = picker;
        var options = Chrome(new ScrollViewer { Content = list, MaxHeight = 340, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "SurfaceBrush");
        popup.Child = options;
        popup.Closed += (_, _) => { if (picker.IsLoaded) picker.Focus(); };
        list.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            popup.IsOpen = false;
            picker.Focus();
            args.Handled = true;
        };
        var host = new Grid();
        host.Children.Add(picker);
        host.Children.Add(popup);
        return host;
    }

    internal void ChoosePipeline(string? name)
    {
        draft = name is null ? null : GetDraft(name);
        selected = insertion = moving = null;
        armedGateway = null;
        Render();
    }

    private Border BuildPalette(Card[] cards)
    {
        var list = new StackPanel { Margin = new Thickness(10, 12, 12, 10) };
        var contents = new Grid();
        contents.Children.Add(list);
        var panel = Chrome(contents, "SurfaceBrush");
        var heading = new TextBlock { Text = draggingFromScheme ? "Убрать со схемы" : "Блоки", FontWeight = FontWeights.SemiBold };
        list.Children.Add(heading);
        if (draggingFromScheme)
        {
            heading.Foreground = new SolidColorBrush(Color.FromRgb(255, 214, 155));
            panel.Background = new SolidColorBrush(Color.FromRgb(48, 39, 33));
            contents.Children.Add(new Rectangle
            {
                Stroke = new SolidColorBrush(Color.FromRgb(226, 162, 96)), StrokeThickness = 2,
                StrokeDashArray = [3, 2], RadiusX = 7, RadiusY = 7, IsHitTestVisible = false
            });
        }
        string? group = null;
        foreach (var (kind, label, icon, category) in Palette)
        {
            var isGateway = kind == "gateway";
            if (isGateway && draft?.CanEdit != true) continue;
            if (category.Length > 0 && group != category)
            {
                group = category;
                var caption = new TextBlock { Text = category, Margin = new Thickness(0, 14, 0, 5), FontSize = 12 };
                caption.SetResourceReference(ForegroundProperty, "MutedBrush");
                list.Children.Add(caption);
            }
            var exists = cards.Any(card => card.Kind == kind);
            var canAdd = !exists || kind is "gateway" or "v8.test.va" or "exec";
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
                    armedGateway = null;
                    moving = null;
                    insertion = insertion == kind ? null : kind;
                    error = CanPlace(kind, cards) ? null : "Сначала добавьте необходимые этапы.";
                    Render();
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
        panel.DragOver += (_, args) =>
        {
            var allowed = args.Data.GetData(StageDrag) is string id && cards.Any(card => card.Id == id && CanRemove(card, cards));
            if (allowed) panel.Background = new SolidColorBrush(Color.FromRgb(83, 53, 40));
            DropEffects(args, allowed);
        };
        panel.DragLeave += (_, _) =>
        {
            if (draggingFromScheme) panel.Background = new SolidColorBrush(Color.FromRgb(48, 39, 33));
        };
        panel.Drop += (_, args) =>
        {
            if (args.Data.GetData(StageDrag) is string id && cards.Any(card => card.Id == id && CanRemove(card, cards)))
            {
                Change(() => draft!.Remove(id));
                args.Handled = true;
            }
        };
        return panel;
    }

    private FrameworkElement Scheme(Card[] cards)
    {
        var gatewayMode = cards.Any(card => card.Kind == "gateway");
        var routes = new Dictionary<string, (string Source, bool Yes)>(StringComparer.Ordinal);
        foreach (var gate in cards.Where(card => card.Steps[0].Gateway is not null))
        {
            foreach (var target in gate.Steps[0].Gateway!.Yes) routes.TryAdd(target, (gate.Id, true));
            foreach (var target in gate.Steps[0].Gateway!.No) routes.TryAdd(target, (gate.Id, false));
        }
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
                Parents = card.Parents.Concat(required).Concat(routes.TryGetValue(card.Id, out var route) ? [route.Source] : []).Concat(preceding.Where(item => item.Kind == "exec").Select(item => item.Id))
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
            return card with { Parents = card.Parents.Where(parent =>
            {
                if (!indirect.Contains(parent)) return true;
                if (!routes.TryGetValue(card.Id, out var route) || route.Source != parent) return false;
                var gate = effective.First(item => item.Id == parent).Steps[0].Gateway!;
                var siblings = route.Yes ? gate.Yes : gate.No;
                return !siblings.Any(sibling => sibling != card.Id &&
                    (card.Parents.Contains(sibling) || indirect.Contains(sibling)));
            }).ToArray() };
        }).ToArray();
        var movingCard = cards.FirstOrDefault(card => card.Id == moving);
        var movingGateway = movingCard?.Steps[0].Gateway;
        var placingGateway = insertion == "gateway" || movingGateway is not null;
        var activeKind = insertion ?? movingCard?.Kind;
        var activePhase = activeKind is not null && CanPlace(activeKind, cards) ? PipelineDraft.Phase(activeKind) : -1;
        var singleWorker = form!.ReadValue(["scheduling", "max_parallel"])?.ToString() == "1";
        // The CLI runs result stages one at a time, picking the earliest ready stage.
        bool IsSequential(int phase) => !gatewayMode && (phase == 2 || phase == 1 && singleWorker);
        const double nodeWidth = 176, nodeHeight = 54, phaseLeft = 32, phaseGap = 18;
        var zones = PhaseNames.Select((_, phase) =>
        {
            var remaining = cards.Where(card => StagePhase(card) == phase).ToList();
            var ids = remaining.Select(card => card.Id).ToHashSet(StringComparer.Ordinal);
            var drawn = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<Card[]>();
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(card => card.Parents.All(parent => !ids.Contains(parent) || drawn.Contains(parent))).ToArray();
                if (ready.Length == 0) ready = remaining.ToArray();
                if (IsSequential(phase)) ready = [ready[0]];
                foreach (var card in ready) { drawn.Add(card.Id); remaining.Remove(card); }
                rows.Add(ready);
            }
            return rows;
        }).ToArray();
        var columns = zones.SelectMany(rows => rows).Select(row => row.Length).DefaultIfEmpty(1).Max();
        var width = Math.Max(960d, columns * 220 + phaseLeft * 2);
        var drawing = new Canvas { Width = width };
        var connector = new SolidColorBrush(Color.FromRgb(104, 134, 155));
        var cloneIcon = new TextBlock { Text = "\uE72E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Foreground = connector };
        var cloneContent = new StackPanel { Orientation = Orientation.Horizontal };
        cloneContent.Children.Add(cloneIcon);
        cloneContent.Children.Add(new TextBlock { Text = "Клонирование репозитория", FontSize = 12 });
        var clone = Chrome(cloneContent, "RaisedBrush");
        clone.Width = 214;
        clone.CornerRadius = new CornerRadius(14);
        clone.Padding = new Thickness(10, 5, 10, 5);
        Put(clone, (width - clone.Width) / 2, 8);

        var graphPoints = new Dictionary<string, Point>(StringComparer.Ordinal);
        var y = 55d;
        Line(new Point(width / 2, 36), new Point(width / 2, y));
        for (var phase = 0; phase < zones.Length; phase++)
        {
            var rows = zones[phase];
            var zoneCards = rows.SelectMany(row => row).ToArray();
            var armed = movingGateway is not null ? GatewayCanMoveTo(movingCard!, phase, cards)
                : placingGateway ? phase < 3 : activePhase == phase;
            var pitch = armed ? 92 : 73;
            var headSlot = armed && (phase == 2 || placingGateway) ? 35 : 0;
            var height = rows.Count == 0 ? 56 + headSlot : 16 + headSlot + rows.Count * pitch;
            var outline = new Border
            {
                Width = width - phaseLeft * 2, Height = height, CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(78, 28, 48, 65)),
                BorderThickness = new Thickness(1)
            };
            outline.SetResourceReference(Border.BorderBrushProperty, armed ? "AccentBrush" : "BorderBrush");
            Put(outline, phaseLeft, y);
            var label = new TextBlock { Text = PhaseNames[phase], Padding = new Thickness(7, 0, 7, 0),
                FontSize = 12, FontWeight = FontWeights.SemiBold };
            label.SetResourceReference(BackgroundProperty, "BackgroundBrush");
            label.Foreground = new SolidColorBrush(Color.FromRgb(168, 201, 230));
            Put(label, phaseLeft + 18, y - 9);

            var points = new Dictionary<string, Point>(StringComparer.Ordinal);
            var zoneIds = zoneCards.Select(card => card.Id).ToHashSet(StringComparer.Ordinal);
            var localLinks = new Dictionary<string, string[]>(StringComparer.Ordinal);
            var zoneWidth = width - phaseLeft * 2;
            for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
            {
                var row = rows[rowIndex];
                for (var i = 0; i < row.Length; i++)
                {
                    var card = row[i];
                    var x = phaseLeft + zoneWidth * (i + .5) / row.Length;
                    var localParents = IsSequential(phase)
                        ? rowIndex == 0 ? [] : new[] { rows[rowIndex - 1][0].Id }
                        : card.Parents.Where(zoneIds.Contains).ToArray();
                    localLinks[card.Id] = localParents;
                    var parent = localParents.Length == 1 ? points.GetValueOrDefault(localParents[0]) : default;
                    if (row.Length == 1 && parent != default) x = parent.X;
                    points[card.Id] = new Point(x, y + 18 + headSlot + rowIndex * pitch);
                }
            }

            var rootY = y + 10 + headSlot;
            var tailY = y + height - 11;
            if (zoneCards.Length > 0)
            {
                if (!gatewayMode || phase == 0) Line(new Point(width / 2, y), new Point(width / 2, rootY));
                if (!gatewayMode && phase < zones.Length - 1)
                    Line(new Point(width / 2, tailY), new Point(width / 2, y + height));
            }
            var internalParents = localLinks.Values.SelectMany(parents => parents).ToHashSet(StringComparer.Ordinal);
            foreach (var card in zoneCards)
            {
                var end = points[card.Id];
                graphPoints[card.Id] = end;
                if (gatewayMode)
                {
                    if (card.Parents.Count == 0 && card.Kind == "v8.prepare")
                        Line(new Point(width / 2, rootY), new Point(end.X, rootY), end);
                    continue;
                }
                var parents = localLinks[card.Id].Select(id => points[id]).Where(parent => parent.Y < end.Y).ToArray();
                if (parents.Length == 0) Line(new Point(width / 2, rootY), new Point(end.X, rootY), end);
                foreach (var parent in parents)
                    Line(new Point(parent.X, parent.Y + nodeHeight), new Point(parent.X, end.Y - 10), new Point(end.X, end.Y - 10), end);
                if (phase < zones.Length - 1 && !internalParents.Contains(card.Id))
                    Line(new Point(end.X, end.Y + nodeHeight), new Point(end.X, tailY), new Point(width / 2, tailY));
            }

            foreach (var card in zoneCards)
            {
                var (_, _, icon, _) = Palette.FirstOrDefault(item => item.Kind == card.Kind);
                var title = StageLabel(card, cards);
                if (phase == 3) title = form!.ReadValue(["cleanup", "enabled"])?.GetValue<bool>() != false ? "Очистка после сборки" : "Сохранить ресурсы";
                var count = card.Steps.Length;
                var timeout = HasStepTimeout(card.Kind) ? TimeoutText(card.Steps[0].Id) : null;
                var caption = card.Kind == "v8.test.va" ? $"{count} {(count == 1 ? "поток" : count < 5 ? "потока" : "потоков")}" :
                    phase == 3 ? null : timeout is { Length: > 1 } && timeout.EndsWith('m') && int.TryParse(timeout[..^1], out _)
                        ? timeout[..^1] + " мин" : timeout;
                var tile = Button(card.Kind == "gateway" ? GatewayTile(card) : CardBody(icon, title, caption),
                    () => ChooseGatewayTarget(card, cards));
                if (gatewayMode)
                {
                    tile.AllowDrop = true;
                    tile.DragOver += (_, args) =>
                    {
                        if (args.Data.GetData(GatewayPort) is ValueTuple<string, bool> port)
                        {
                            args.Effects = CanConnectGateway(port.Item1, card, cards) ? DragDropEffects.Link : DragDropEffects.None;
                            args.Handled = true;
                        }
                        else if (args.Data.GetData(GatewayContinuation) is string)
                        {
                            args.Effects = card.Kind is "notify.send" or "v8.cleanup" ? DragDropEffects.Link : DragDropEffects.None;
                            args.Handled = true;
                        }
                    };
                    tile.Drop += (_, args) =>
                    {
                        if (args.Data.GetData(GatewayPort) is ValueTuple<string, bool> port)
                        {
                            var allowed = CanConnectGateway(port.Item1, card, cards);
                            args.Effects = allowed ? DragDropEffects.Link : DragDropEffects.None;
                            args.Handled = true;
                            if (allowed) Change(() => ConnectGateway(port.Item1, port.Item2, card.Id));
                        }
                        else if (args.Data.GetData(GatewayContinuation) is string controller &&
                            cards.FirstOrDefault(item => item.Kind == "notify.send") is { } notify &&
                            card.Kind is "notify.send" or "v8.cleanup")
                        {
                            Change(() => draft!.SetCommonContinuation(controller, notify.Id, card.Kind == "notify.send"));
                            args.Handled = true;
                        }
                    };
                    if (card.Kind == "notify.send")
                    {
                        var menu = new ContextMenu();
                        foreach (var gate in cards.Where(item => item.Steps[0].Gateway is { Yes.Length: > 0 } value && !value.Yes.Contains(card.Id)))
                        {
                            var current = gate.Steps[0].Gateway!;
                            var shared = current.No.Contains(card.Id);
                            var item = new MenuItem { Header = (shared ? "Сделать общим после " : "Только выход «Нет» от ") + StageLabel(gate, cards) };
                            item.Click += (_, _) => Change(() => draft!.SetCommonContinuation(gate.Id, card.Id, shared));
                            menu.Items.Add(item);
                        }
                        if (menu.Items.Count > 0) tile.ContextMenu = menu;
                    }
                }
                System.Windows.Automation.AutomationProperties.SetName(tile, title);
                tile.Width = phase == 3 ? 198 : nodeWidth;
                tile.Height = nodeHeight;
                tile.Tag = card.Id;
                tile.HorizontalContentAlignment = HorizontalAlignment.Left;
                if (card.Kind == "gateway")
                {
                    tile.Padding = new Thickness(5, 2, 5, 2);
                    tile.HorizontalContentAlignment = HorizontalAlignment.Center;
                    tile.Cursor = Cursors.SizeAll;
                }
                if (armedGateway is { } armedPort && card.Id != armedPort.Id)
                    tile.Cursor = CanConnectGateway(armedPort.Id, card, cards) ? Cursors.Hand : Cursors.No;
                stageTiles[card.Id] = tile;
                UpdateStageTile(tile, card.Id, card.Kind == "gateway");
                if (cards.FirstOrDefault(item => item.Id == selected)?.Steps[0].Gateway?.Checked.Contains(card.Id) == true)
                    tile.BorderBrush = Brushes.SkyBlue;
                if (phase is 1 or 2 || card.Kind == "gateway")
                {
                    var menu = tile.ContextMenu ?? new ContextMenu();
                    var move = new MenuItem { Header = "Переместить…" };
                    move.Click += (_, _) => PreviewInsertion(StageDrag, card.Id, dragging: false);
                    menu.Items.Add(move);
                    tile.ContextMenu = menu;
                }
                if (phase is 1 or 2 || CanRemove(card, cards)) EnableDrag(tile, StageDrag, card.Id);
                var point = points[card.Id];
                Put(tile, point.X - tile.Width / 2, point.Y);
                if (armed && (phase is 1 or 2 || placingGateway) && card.Id != moving)
                    AddTarget("↓ После " + title, card.Id, phase, point.X, point.Y + nodeHeight + 3);
            }

            if (armed)
            {
                if (placingGateway)
                {
                    if (phase > 0 || !zoneCards.Any(card => card.Kind == "v8.prepare"))
                        AddTarget("В начало группы", null, phase, width / 2, y + 15);
                }
                else if (phase == 1 && rows.Count > 0)
                {
                    var first = rows[0].Where(card => card.Id != moving).ToArray();
                    for (var i = 0; i <= first.Length; i++)
                    {
                        var next = i < first.Length ? first[i].Id : "";
                        var x = first.Length == 0 ? width / 2 : i == 0 ? points[first[0].Id].X - nodeWidth / 2 - 22
                            : i == first.Length ? points[first[^1].Id].X + nodeWidth / 2 + 22
                            : (points[first[i - 1].Id].X + points[first[i].Id].X) / 2;
                        AddTarget("+", PipelineDraft.BranchBefore + next, phase, x, y + 22, side: true);
                    }
                }
                else if (phase == 2 || rows.Count == 0)
                {
                    var (title, target) = phase switch
                    {
                        0 => ("Подготовка базы", (string?)null),
                        1 => ("Добавить проверку", PipelineDraft.BranchBefore),
                        2 => ("В начало результата", PipelineDraft.ResultStart),
                        _ => ("Очистка после сборки", PipelineDraft.JoinTarget)
                    };
                    AddTarget(title, target, phase, width / 2, y + 15);
                }
            }
            else if (rows.Count == 0)
            {
                var empty = new TextBlock { Text = "Нет блоков", FontSize = 12, Width = 160, TextAlignment = TextAlignment.Center };
                empty.SetResourceReference(ForegroundProperty, "MutedBrush");
                Put(empty, (width - empty.Width) / 2, y + 20);
            }

            if (!gatewayMode && phase < zones.Length - 1)
                Line(new Point(width / 2, y + height), new Point(width / 2, y + height + phaseGap));
            y += height + phaseGap;
        }
        if (gatewayMode)
        {
            foreach (var card in cards)
            {
                var end = graphPoints[card.Id];
                foreach (var parent in card.Parents.Where(graphPoints.ContainsKey))
                {
                    var point = graphPoints[parent];
                    var branch = routes.TryGetValue(card.Id, out var route) && route.Source == parent;
                    var start = new Point(point.X + (branch ? (route.Yes ? -GatewayPortOffset : GatewayPortOffset) : 0),
                        point.Y + nodeHeight);
                    if (branch)
                    {
                        DrawBranch(start, end, route.Yes);
                        continue;
                    }
                    var bend = end.Y - 7;
                    var line = new Polyline { Points = new PointCollection([start, new Point(start.X, bend), new Point(end.X, bend), end]),
                        Stroke = connector, StrokeThickness = 1.5, IsHitTestVisible = false };
                    drawing.Children.Add(line);
                    Panel.SetZIndex(line, 1);
                    var arrow = new Polygon { Points = new PointCollection([end, new Point(end.X - 4, end.Y - 7), new Point(end.X + 4, end.Y - 7)]),
                        Fill = connector, IsHitTestVisible = false };
                    drawing.Children.Add(arrow);
                    Panel.SetZIndex(arrow, 1);
                }
            }
            foreach (var gateCard in cards.Where(card => card.Steps[0].Gateway is not null))
            {
                var gate = gateCard.Steps[0].Gateway!;
                if (gate.Yes.Length > 0 && gate.No.Length > 0) continue;
                var yes = gate.Yes.Length == 0;
                var target = V8Ci.Gui.Execution.GatewayContinuationDrawing.Find(gateCard.Id, yes ? gate.No : gate.Yes,
                    cards.Select(card => card.Id), parentsById, id => !routes.ContainsKey(id));
                if (target is null || graphPoints[target].Y <= graphPoints[gateCard.Id].Y) continue;
                var port = graphPoints[gateCard.Id];
                var end = graphPoints[target];
                var start = new Point(port.X + (yes ? -GatewayPortOffset : GatewayPortOffset), port.Y + nodeHeight);
                DrawBranch(start, end, yes);
            }
            foreach (var card in stageTiles.Values) Panel.SetZIndex(card, 2);
            var notification = cards.FirstOrDefault(card => card.Kind == "notify.send");
            var cleanup = cards.FirstOrDefault(card => card.Kind == "v8.cleanup");
            if (notification is not null)
            {
                foreach (var card in cards.Where(card => card.Steps[0].Gateway is { Yes.Length: > 0 } gate &&
                    !gate.Yes.Contains(notification.Id) &&
                    gate.Yes.All(id => cards.Any(target => target.Id == id && target.Kind is "v8.make.cf" or "v8.make.cfe"))))
                {
                    var gate = card.Steps[0].Gateway!;
                    var target = gate.No.Contains(notification.Id) ? cleanup : notification;
                    if (target is null || !gate.Yes.Any(target.Parents.Contains)) continue;
                    var point = graphPoints[target.Id];
                    var handle = ContinuationHandle(card.Id);
                    Put(handle, point.X - 6, point.Y - 16);
                    Panel.SetZIndex(handle, 3);
                }
            }
        }
        drawing.Height = y;
        if (graphSurface is not null) graphSurface.Child = null;
        graphViewport.Show(drawing, reset: !ReferenceEquals(shownGraph, draft));
        shownGraph = draft;
        graphSurface = Chrome(graphViewport, "BackgroundBrush");
        graphSurface.Background = DotBackground();
        return graphSurface;

        void DrawBranch(Point start, Point end, bool yes)
        {
            end.X += yes ? -13 : 13;
            var bend = end.Y - (yes ? 8 : 13);
            var points = new PointCollection { start };
            if (stageTiles.Values.Any(tile => Canvas.GetTop(tile) > start.Y &&
                Canvas.GetTop(tile) < bend && start.X >= Canvas.GetLeft(tile) - 4 &&
                start.X <= Canvas.GetLeft(tile) + tile.Width + 4))
            {
                var lane = yes ? phaseLeft - 7 : width - phaseLeft + 7;
                points.Add(new Point(start.X, start.Y + 5));
                points.Add(new Point(lane, start.Y + 5));
                points.Add(new Point(lane, bend));
            }
            else points.Add(new Point(start.X, bend));
            points.Add(new Point(end.X, bend));
            points.Add(end);

            var ink = yes ? Brushes.MediumAquamarine : Brushes.LightCoral;
            var line = new Polyline { Points = points, Stroke = ink, StrokeThickness = 1.5, IsHitTestVisible = false };
            var arrow = new Polygon { Points = new PointCollection([end, new Point(end.X - 4, end.Y - 7),
                new Point(end.X + 4, end.Y - 7)]), Fill = ink, IsHitTestVisible = false };
            drawing.Children.Add(line); Panel.SetZIndex(line, 1);
            drawing.Children.Add(arrow); Panel.SetZIndex(arrow, 1);
        }

        void Put(UIElement element, double x, double top)
        {
            Canvas.SetLeft(element, x);
            Canvas.SetTop(element, top);
            drawing.Children.Add(element);
        }

        void Line(params Point[] points) => drawing.Children.Add(new Polyline
        {
            Points = new PointCollection(points), Stroke = connector, StrokeThickness = 1.4, IsHitTestVisible = false
        });

        void AddTarget(string label, string? target, int phase, double x, double top, bool side = false)
        {
            if (activeKind is null || !CanPlaceAt(activeKind, moving, target, cards)) return;
            if (movingGateway is not null && !GatewayCanMoveAfter(movingCard!, target, phase, cards)) return;
            object content = placingGateway ? new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis } : label;
            var drop = Button(content, () => ApplyInsertion(target, phase));
            drop.Width = side ? 30 : placingGateway ? 190 : 170;
            drop.Height = side ? 54 : 26;
            drop.ToolTip = side ? "Вставить рядом как параллельную проверку" : label;
            System.Windows.Automation.AutomationProperties.SetName(drop, side ? "Вставить рядом как параллельную проверку" : label);
            drop.Background = new SolidColorBrush(Color.FromRgb(24, 49, 69));
            drop.BorderBrush = new SolidColorBrush(Color.FromRgb(107, 170, 225));
            SetDrop(drop, target, phase, cards);
            Put(drop, x - drop.Width / 2, top);
            if (placingGateway) Panel.SetZIndex(drop, 3);
        }
    }

    private static bool CanPlace(string kind, Card[] cards) => kind switch
    {
        "v8.syntax" or "v8.test.yaxunit" or "v8.test.va" => cards.Any(card => card.Kind == "v8.prepare"),
        "report.publish" => cards.Any(card => card.Kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va"),
        "release.publish" => cards.Any(card => card.Kind is "v8.make.cf" or "v8.make.cfe"),
        _ => true
    };

    private static bool CanRemove(Card card, Card[] cards) => card.Kind switch
    {
        "v8.prepare" => !cards.Any(item => item.Kind is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va"),
        "v8.make.cf" => !cards.Any(item => item.Kind == "release.publish") || cards.Any(item => item.Kind == "v8.make.cfe"),
        "v8.make.cfe" => !cards.Any(item => item.Kind == "release.publish") || cards.Any(item => item.Kind == "v8.make.cf"),
        _ => true
    };

    private static bool CanPlaceAt(string kind, string? movingId, string? after, Card[] cards)
    {
        if (kind is not ("release.publish" or "v8.make.cf" or "v8.make.cfe")) return true;
        var results = cards.Where(card => PipelineDraft.Phase(card.Kind) == 2 && card.Id != movingId).ToArray();
        var next = after == PipelineDraft.ResultStart ? 0 : Array.FindIndex(results, card => card.Id == after) + 1;
        var publication = Array.FindIndex(results, card => card.Kind == "release.publish");
        if (kind == "release.publish") return results.Take(next).Any(IsBuild) && !results.Skip(next).Any(IsBuild);
        return publication < 0 || next <= publication;

        static bool IsBuild(Card card) => card.Kind is "v8.make.cf" or "v8.make.cfe";
    }

    private static bool HasStepTimeout(string kind) => kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit"
        or "v8.test.va" or "sonar.scan" or "v8.make.cf" or "v8.make.cfe" or "exec";

    private void UpdateStageTile(Button tile, string id, bool isGateway)
    {
        var invalid = CurrentIssues.Any(issue => !issue.Warning && issue.Stage == id);
        if (invalid) tile.SetResourceReference(BorderBrushProperty, "ErrorBrush");
        else if (id == selected) tile.SetResourceReference(BorderBrushProperty, "AccentBrush");
        else if (isGateway)
            tile.BorderBrush = Brushes.SandyBrown;
        else tile.ClearValue(BorderBrushProperty);
        if (invalid) tile.BorderThickness = new Thickness(2);
        else tile.ClearValue(BorderThicknessProperty);
    }

    private FrameworkElement StageSettings(Card stage, Card[] cards, double scrollOffset = 0)
    {
        var panel = new StackPanel { Margin = new Thickness(12, 0, 12, 10) };
        var (_, _, icon, _) = Palette.FirstOrDefault(item => item.Kind == stage.Kind);
        var line = new DockPanel { Margin = new Thickness(12, 10, 12, 0) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(line, "PipelineStageHeader");
        var remove = Button("Удалить этап", () => Change(() => draft!.Remove(stage.Id)));
        remove.IsEnabled = CanRemove(stage, cards);
        remove.VerticalAlignment = VerticalAlignment.Center;
        remove.SetResourceReference(ForegroundProperty, "ErrorBrush");
        DockPanel.SetDock(remove, Dock.Right);
        line.Children.Add(remove);
        var identity = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(CardBody(icon, StageLabel(stage, cards), null, stage.Kind == "gateway" ? 205 : null));
        var code = new TextBlock { Text = stage.Kind, FontFamily = new FontFamily("Consolas"),
            FontSize = 12, Margin = new Thickness(10, 0, 4, 0), Padding = new Thickness(5, 2, 5, 2),
            VerticalAlignment = VerticalAlignment.Center, ToolTip = "Имя этапа в YAML" };
        code.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        code.SetResourceReference(ForegroundProperty, "MutedBrush");
        identity.Children.Add(code);
        var feedback = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(6, 0, 0, 0) };
        feedback.SetResourceReference(ForegroundProperty, "MutedBrush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(feedback, System.Windows.Automation.AutomationLiveSetting.Polite);
        var glyph = new System.Windows.Shapes.Path { Data = Geometry.Parse("M5,5 H13 V13 H5 Z M10,3 V2 H2 V10 H3"), StrokeThickness = 1.2 };
        glyph.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        var copy = Button(glyph, () =>
        {
            try { Clipboard.SetText(stage.Kind); feedback.Text = "Скопировано"; }
            catch (ExternalException) { feedback.Text = "Не удалось скопировать"; }
        });
        copy.ToolTip = "Копировать имя этапа";
        copy.Background = copy.BorderBrush = Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetName(copy, "Копировать " + stage.Kind);
        identity.Children.Add(copy);
        if (StageSettingsDraft.Supports(stage.Kind))
        {
            var gear = Button(new TextBlock { Text = "\uE713", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 16 },
                () => OpenCommonSettings(stage.Kind, icon));
            gear.ToolTip = "Общие настройки";
            System.Windows.Automation.AutomationProperties.SetName(gear, "Общие настройки");
            gear.Margin = new Thickness(5, 0, 0, 0);
            identity.Children.Add(gear);
        }
        identity.Children.Add(feedback);
        line.Children.Add(identity);
        if (stage.Kind == "gateway")
        {
            panel.Children.Add(GatewayEditor(cards, stage.Id, value =>
            {
                draft!.SetGateway(stage.Id, value);
                armedGateway = null;
                error = null;
                Render();
            }, out var actions));
            actions.Margin = new Thickness(12, 4, 12, 8);
            return FinishSettings(actions);
        }
        var profiles = draft!.ServerProfiles();
        var preferredProfile = form!.ReadValue(["default_profile"])?.ToString() ?? "";
        var profile = databaseProfile is { } current && profiles.Contains(current) ? current :
            profiles.Contains(preferredProfile) ? preferredProfile : profiles.FirstOrDefault();
        var server = profile is not null;
        var databaseToolbar = new WrapPanel { Margin = new Thickness(0, 7, 0, 9) };
        if (PipelineDraft.Phase(stage.Kind) == 1)
        {
            var choices = cards.Where(card => card.Id != stage.Id && PipelineDraft.Phase(card.Kind) <= 1)
                .Select(card => new KeyValuePair<string, string>(card.Id, StageLabel(card, cards))).ToList();
            var root = cards.FirstOrDefault(card => card.Kind == "v8.prepare")?.Id;
            if (stage.Kind == "sonar.scan" || root is null)
            {
                root = PipelineDraft.CloneRoot;
                choices.Insert(0, new(root, "Клонирование репозитория"));
            }
            var parent = stage.Parents.Count switch { 0 => root, 1 => stage.Parents[0], _ => null };
            if (parent is null)
                choices.Insert(0, new("", string.Join(", ", choices.Where(item => stage.Parents.Contains(item.Key)).Select(item => item.Value))));
            var after = new ComboBox
            {
                ItemsSource = choices,
                DisplayMemberPath = "Value", SelectedValuePath = "Key",
                SelectedValue = parent ?? "",
                MinWidth = 180, MaxWidth = 480, HorizontalAlignment = HorizontalAlignment.Left,
            };
            System.Windows.Automation.AutomationProperties.SetName(after, "Запускать блок после");
            System.Windows.Automation.AutomationProperties.SetAutomationId(after, (stage.Kind == "v8.test.va" ? "vanessa-" : "check-") + stage.Id + "-parent");
            after.SelectionChanged += (_, _) =>
            {
                if (after.SelectedValue is not string { Length: > 0 } id || id == parent) return;
                var target = cards.Any(card => card.Id == id && card.Kind == "v8.prepare") ? PipelineDraft.BranchBefore : id;
                Change(() => draft!.Move(stage.Id, target));
            };
            var dependency = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 24, 0) };
            dependency.Children.Add(new TextBlock { Text = "Запускать блок после", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) });
            dependency.Children.Add(after);
            databaseToolbar.Children.Add(dependency);
        }
        if (profile is not null && stage.Kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit" or "v8.test.va")
        {
            var profilePicker = new ComboBox
            {
                ItemsSource = profiles.Select(key => new KeyValuePair<string, string>(key, key.Length == 0 ? "Проект" : key)),
                DisplayMemberPath = "Value", SelectedValuePath = "Key", SelectedValue = profile, MinWidth = 160
            };
            System.Windows.Automation.AutomationProperties.SetName(profilePicker, "Серверный профиль");
            System.Windows.Automation.AutomationProperties.SetAutomationId(profilePicker, "check-database-profile");
            profilePicker.SelectionChanged += (_, _) =>
            {
                if (profilePicker.SelectedValue is not string key || key == profile) return;
                databaseProfile = key;
                if (propertiesContent is not { } host) return;
                host.Content = StageSettings(stage, cards, propertiesScroll?.VerticalOffset ?? 0);
                UpdateSchemeCheck();
                foreach (var (id, tile) in stageTiles)
                    UpdateStageTile(tile, id, cards.Any(card => card.Id == id && card.Kind == "gateway"));
                RestoreEditorFocusLater("check-database-profile");
            };
            var profileRow = new StackPanel { Orientation = Orientation.Horizontal };
            profileRow.Children.Add(new TextBlock { Text = "Серверный профиль", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) });
            profileRow.Children.Add(profilePicker);
            var assigned = stage.Steps.Count(step => !string.IsNullOrWhiteSpace(draft.DatabaseForProfile(step, profile)));
            if (stage.Kind == "v8.test.va")
            {
                var count = new TextBlock { Text = $"Назначено баз: {assigned} из {stage.Steps.Length}",
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
                count.SetResourceReference(ForegroundProperty, assigned == stage.Steps.Length ? "MutedBrush" : "AccentBrush");
                profileRow.Children.Add(count);
            }
            databaseToolbar.Children.Add(profileRow);
        }
        if (databaseToolbar.Children.Count > 0) panel.Children.Add(databaseToolbar);
        if (stage.Kind == "v8.test.va")
        {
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
                if (profile is not null) fields.Add(Database(stream, profile, $"VA {streamNumber} · Серверная база"));
                fields.Add(TimeoutEditor(stream.Id));
                fields.Add(RetryEditor(stream.Id));
                foreach (var input in fields.OfType<TextBox>())
                {
                    var field = System.Windows.Automation.AutomationProperties.GetName(input);
                    System.Windows.Automation.AutomationProperties.SetAutomationId(input, $"vanessa-{stream.Id}-{field}");
                    System.Windows.Automation.AutomationProperties.SetName(input, $"VA {streamNumber} · {field}");
                }
                var removeStream = Button("×", () => Change(() => selected = draft!.RemoveStream(stage.Id, stream.Id)));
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
        else if (stage.Kind == "exec")
        {
            var id = stage.Steps[0].Id;
            var firstRow = new DockPanel();
            var timeout = TimeoutEditor(id);
            SetExecEditorId(timeout, id, "timeout");
            timeout.Width = 76;
            var timeoutField = Field("Таймаут, мин", timeout);
            DockPanel.SetDock(timeoutField, Dock.Left);
            firstRow.Children.Add(timeoutField);
            firstRow.Children.Add(PathField(id, "command", "Программа", folder: false));
            panel.Children.Add(firstRow);
            panel.Children.Add(PathField(id, "cwd", "Рабочая папка", folder: true));

            var arguments = ListSetting(id, "args", "Аргументы", true);
            SetExecEditorId(arguments, id, "args");
            arguments.MinLines = 3;
            arguments.MinHeight = 72;
            arguments.ToolTip = "Каждая строка передаётся программе как отдельный аргумент.";
            panel.Children.Add(Field("Аргументы по одному на строку", ExecHint(arguments, "Например:\n--output\nbuild/result.json", multiline: true)));
            var variables = ListSetting(id, "env", "Переменные окружения", true);
            SetExecEditorId(variables, id, "env");
            variables.MinHeight = 60;
            panel.Children.Add(Field("Переменные окружения по одной на строку", ExecHint(variables, "Например: CI_PROJECT_DIR", multiline: true)));
        }
        else
        {
            var step = stage.Steps[0];
            var inputs = new WrapPanel();
            if (HasStepTimeout(stage.Kind)) inputs.Children.Add(Field("Таймаут, мин", TimeoutEditor(step.Id)));
            if (profile is not null && stage.Kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit")
            {
                var database = Database(step, profile, "Серверная база");
                database.MinWidth = 280;
                inputs.Children.Add(Field("Серверная база", database));
            }
            if (PipelineEditor.CanRetry(stage.Kind))
                inputs.Children.Add(Field("Повторы", RetryEditor(step.Id)));
            panel.Children.Add(inputs);
            if (stage.Kind == "v8.make.cfe")
                panel.Children.Add(Field("Расширения через запятую", ListSetting(step.Id, "extensions", "Расширения")));
        }
        return FinishSettings();

        FrameworkElement FinishSettings(DockPanel? footer = null)
        {
            var scroll = new ScrollViewer
            {
                Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            System.Windows.Automation.AutomationProperties.SetName(scroll, "Свойства этапа");
            propertiesScroll = scroll;
            if (scrollOffset > 0) scroll.ScrollToVerticalOffset(scrollOffset);
            var settings = new DockPanel();
            DockPanel.SetDock(line, Dock.Top);
            settings.Children.Add(line);
            if (footer is not null)
            {
                DockPanel.SetDock(footer, Dock.Bottom);
                settings.Children.Add(footer);
            }
            settings.Children.Add(scroll);
            return Chrome(settings, "SurfaceBrush");
        }
    }

    private static string StageLabel(Card card, Card[] cards) => card.Steps[0].Gateway is { } gate ? gate.Name ?? card.Id : card.Kind == "v8.test.va"
        ? "Vanessa " + (Array.IndexOf(cards.Where(candidate => candidate.Kind == card.Kind).ToArray(), card) + 1)
        : Palette.FirstOrDefault(item => item.Kind == card.Kind).Label ?? card.Kind;

    private FrameworkElement Footer()
    {
        var row = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
        var limit = new StackPanel { Orientation = Orientation.Horizontal };
        limit.Children.Add(new TextBlock { Text = "Лимит параллельных задач", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0) });
        var count = TextEditor("Лимит параллельных задач", form!.ReadValue(["scheduling", "max_parallel"])?.ToString() ?? "", value =>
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

    private FrameworkElement Database(PipelineDraftStep step, string profile, string label)
    {
        var currentDraft = draft!;
        var value = currentDraft.DatabaseForProfile(step, profile);
        var input = TextEditor(label, value ?? "", name => currentDraft.SetProfileDatabase(step.Id, profile, name));
        System.Windows.Automation.AutomationProperties.SetAutomationId(input, $"check-{step.Id}-database");
        if (string.IsNullOrWhiteSpace(value))
        {
            input.ToolTip = "Выберите или введите имя базы для этого профиля.";
            input.SetResourceReference(BorderBrushProperty, "AccentBrush");
        }
        var clear = new MenuItem { Header = "Очистить назначение" };
        clear.Click += (_, _) => Change(() => currentDraft.SetProfileDatabase(step.Id, profile, null));
        input.ContextMenu = new ContextMenu();
        input.ContextMenu.Items.Add(clear);
        var picker = new Button { Content = "⌄", Width = 32, Padding = new Thickness(0) };
        var menu = new ContextMenu { PlacementTarget = input, Placement = PlacementMode.Bottom, MaxHeight = 320 };
        foreach (var name in currentDraft.KnownDatabases())
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) =>
            {
                if (!string.Equals(value, name, StringComparison.Ordinal))
                    Change(() => currentDraft.SetProfileDatabase(step.Id, profile, name));
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "Нет сохранённых имён баз", IsEnabled = false });
        picker.ContextMenu = menu;
        picker.Click += (_, _) => menu.IsOpen = true;
        System.Windows.Automation.AutomationProperties.SetName(picker, label + " · выбрать из списка");
        var row = new DockPanel();
        DockPanel.SetDock(picker, Dock.Right);
        row.Children.Add(picker);
        var field = new Grid();
        field.Children.Add(input);
        if (string.IsNullOrWhiteSpace(value))
        {
            var hint = new TextBlock { Text = "Выберите базу", Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            hint.SetResourceReference(ForegroundProperty, "MutedBrush");
            field.Children.Add(hint);
            void RefreshHint() => hint.Visibility = input.Text.Length == 0 && !input.IsKeyboardFocusWithin
                ? Visibility.Visible : Visibility.Collapsed;
            input.TextChanged += (_, _) => RefreshHint();
            input.IsKeyboardFocusWithinChanged += (_, _) => RefreshHint();
        }
        row.Children.Add(field);
        return row;
    }
    private TextBox Setting(string id, string key, string label) =>
        TextEditor(label, draft!.ReadSetting(id, key)?.ToString() ?? "", value => draft!.SetSetting(id, key, value.Length == 0 ? null : JsonValue.Create(value)));

    private FrameworkElement PathField(string id, string key, string label, bool folder)
    {
        var input = Setting(id, key, label);
        SetExecEditorId(input, id, key);
        var caption = folder ? "Выбрать рабочую папку" : "Выбрать программу";
        var browse = Button("…", () =>
        {
            var documentPath = form!.Document.Path;
            var selectedPath = PathPicker is { } picker
                ? picker(documentPath, input.Text, folder)
                : PathEditor.Pick(Window.GetWindow(this), documentPath, input.Text, folder);
            if (selectedPath is not null)
                Change(() => draft!.SetSetting(id, key, JsonValue.Create(PathEditor.SelectedValue(documentPath, input.Text, selectedPath))));
        });
        browse.ToolTip = caption;
        browse.Margin = new Thickness(6, 0, 0, 0);
        System.Windows.Automation.AutomationProperties.SetName(browse, caption);
        SetExecEditorId(browse, id, key + "-browse");
        var row = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        input.ToolTip = folder
            ? "Если не указана, используется папка v8ci.yaml. Относительный путь отсчитывается от этой папки."
            : "Путь к исполняемому файлу из проекта. Относительный путь отсчитывается от папки v8ci.yaml.";
        row.Children.Add(ExecHint(input, folder
            ? "По умолчанию — папка v8ci.yaml. Например: tools"
            : "Например: tools/check.exe", multiline: false));
        return Field(label, row);
    }

    private static FrameworkElement ExecHint(TextBox input, string text, bool multiline)
    {
        var field = new Grid();
        field.Children.Add(input);
        var hint = new TextBlock
        {
            Text = text, Margin = new Thickness(7, multiline ? 5 : 0, 0, 0),
            VerticalAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
            IsHitTestVisible = false, TextTrimming = TextTrimming.CharacterEllipsis
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        field.Children.Add(hint);
        void Refresh() => hint.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        input.TextChanged += (_, _) => Refresh();
        Refresh();
        return field;
    }

    private static void SetExecEditorId(FrameworkElement element, string step, string field) =>
        System.Windows.Automation.AutomationProperties.SetAutomationId(element, $"exec-{step}-{field}");

    private TextBox ListSetting(string id, string key, string label, bool lines = false)
    {
        var values = (draft!.ReadSetting(id, key) as JsonArray)?.Select(value => value?.ToString()) ?? [];
        return TextEditor(label, string.Join(lines ? "\n" : ", ", values), value =>
        {
            var items = key == "args"
                ? value.Length == 0 ? [] : value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
                : value.Split(lines ? '\n' : ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (key == "env" && items.Any(item => !EnvDocument.ValidName(item)))
                throw new InvalidOperationException("Укажите только имена переменных, по одному на строку.");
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
            var editedPage = page;
            Change(() => change(text), refresh: false);
            AfterPointerRelease(() =>
            {
                if (!ReferenceEquals(page, editedPage)) return;
                Render();
                RestoreEditorFocusLater(target);
            });
        };
        return box;
    }

    private void ApplyInsertion(string? after, int phase)
    {
        if (moving is { } id) Change(() => { draft!.Move(id, after, phase); selected = id; });
        else if (insertion is { } kind) InsertStage(kind, after, phase);
    }

    private void InsertStage(string kind, string? after, int phase) => Change(() =>
        selected = kind == "gateway" ? draft!.InsertGateway(after, phase) : draft!.Insert(kind, after));

    private void SetDrop(UIElement surface, string? after, int phase, Card[] cards)
    {
        bool Allowed(IDataObject data)
        {
            var id = data.GetData(StageDrag) as string;
            var source = cards.FirstOrDefault(card => card.Id == id);
            if (source?.Kind == "gateway") return GatewayCanMoveAfter(source, after, phase, cards);
            var kind = data.GetData(PaletteDrag) as string ?? source?.Kind;
            if (kind == "gateway")
                return phase is >= 0 and < 3 && (after is null || cards.Any(card => card.Id == after && StagePhase(card) == phase));
            return kind is not null && (id is null || id != after)
                && PipelineDraft.Phase(kind) == phase && CanPlace(kind, cards) && CanPlaceAt(kind, id, after, cards);
        }

        surface.AllowDrop = true;
        surface.DragOver += (_, args) =>
        {
            var allowed = Allowed(args.Data);
            if (allowed && surface is Control target) target.SetResourceReference(BorderBrushProperty, "AccentBrush");
            DropEffects(args, allowed);
        };
        surface.DragLeave += (_, _) =>
        {
            if (surface is Control target) target.SetResourceReference(BorderBrushProperty, "BorderBrush");
        };
        surface.Drop += (_, args) =>
        {
            if (!Allowed(args.Data)) { DropEffects(args, false); return; }
            if (args.Data.GetData(PaletteDrag) is string kind)
                InsertStage(kind, after, phase);
            else if (args.Data.GetData(StageDrag) is string id)
                Change(() => { draft!.Move(id, after, phase); selected = id; });
            args.Handled = true;
        };
    }

    private static void DropEffects(DragEventArgs args, bool enabled)
    {
        args.Effects = enabled ? DragDropEffects.Move : DragDropEffects.None;
        args.Handled = true;
    }

    private void PreviewInsertion(string format, string value, bool dragging)
    {
        armedGateway = null;
        insertion = format == PaletteDrag ? value : null;
        moving = format == StageDrag ? value : null;
        draggingFromScheme = dragging && format == StageDrag;
        Render();
    }

    private void EnableDrag(Button element, string format, string value)
    {
        Point? start = null;
        element.PreviewMouseLeftButtonDown += (_, args) => start = args.GetPosition(element);
        element.PreviewMouseLeftButtonUp += (_, _) => start = null;
        element.PreviewMouseMove += (_, args) =>
        {
            if (args.LeftButton != MouseButtonState.Pressed || start is not { } origin) return;
            if (format == StageDrag)
            {
                var source = args.OriginalSource as DependencyObject;
                while (source is not null && source != element)
                {
                    if (source is Button button && Equals(button.Tag, GatewayPort)) return;
                    source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
                }
            }
            var delta = args.GetPosition(element) - origin;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            start = null;
            PreviewInsertion(format, value, dragging: true);
            try { DragDrop.DoDragDrop(this, new DataObject(format, value), DragDropEffects.Move); }
            finally
            {
                insertion = moving = null;
                draggingFromScheme = false;
                Render();
            }
        };
    }

    private void Change(Action change, bool refresh = true)
    {
        armedGateway = null;
        try { change(); error = null; insertion = moving = null; }
        catch (Exception failure) when (failure is InvalidOperationException or ArgumentException or FormatException)
        { error = failure.Message; }
        if (refresh) Render();
    }

    private void PipelineName(bool rename, bool template = false, string? copyFrom = null)
    {
        if (rename && draft is null) return;
        var baseName = copyFrom is null ? "ci-template" : copyFrom + "-copy";
        var suggestion = baseName;
        for (var index = 2; Names().Contains(suggestion); index++) suggestion = $"{baseName}-{index}";
        var entry = new TextBox { Text = rename ? draft!.Name : template || copyFrom is not null ? suggestion : "", Margin = new Thickness(10) };
        var panel = new StackPanel();
        panel.Children.Add(entry);
        var dialog = new Window { Owner = Window.GetWindow(this), Content = panel, Title = rename ? "Имя конвейера" : copyFrom is not null ? "Копирование конвейера" : template ? "Конвейер по шаблону" : "Новый конвейер", Width = 320, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(10) };
        var cancel = Button("Отменить", () => dialog.Close());
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var apply = Button(copyFrom is not null ? "Копировать" : template ? "Создать" : "Применить", () =>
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
                else
                {
                    if (copyFrom is not null) CopyPipeline(copyFrom, name);
                    else if (template) CreatePipelineFromTemplate(name);
                    else form!.SetValue(["pipelines", name], new JsonArray());
                }
                draft = GetDraft(name);
                selected = template ? "vanessa-1" : null;
            });
            dialog.Close();
        });
        apply.IsDefault = true;
        apply.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(apply);
        panel.Children.Add(actions);
        dialog.ShowInTaskbar = false;
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        dialog.Loaded += (_, _) => { entry.Focus(); entry.SelectAll(); };
        dialog.ShowDialog();
    }

    internal void CreatePipelineFromTemplate(string name)
    {
        var first = Names().Length == 0;
        form!.SetValue(["pipelines", name], PipelineDraft.SimpleTemplate());
        if (first) form.SetValue(["default_pipeline"], JsonValue.Create(name));
        form.Documents.PutSchemaVersionFirst();
    }

    internal void CopyPipeline(string source, string name)
    {
        if (Names().Contains(name)) throw new InvalidOperationException("Конвейер с таким именем уже есть.");
        var content = form!.ReadValue(["pipelines", source])
            ?? throw new InvalidOperationException("Исходный конвейер отсутствует.");
        form.SetValue(["pipelines", name], content);
    }

    private void DeletePipeline()
    {
        if (draft is null) return;
        var name = draft.Name;
        var next = Names().FirstOrDefault(candidate => candidate != name);
        var isDefault = form!.ReadValue(["default_pipeline"])?.ToString() == name;
        var detail = next is null ? "Это последний конвейер. Список останется пустым."
            : isDefault ? $"«{next}» станет конвейером по умолчанию." : $"Откроется «{next}».";
        if (ConfirmPipelineRemoval(name, detail)) Change(() => RemovePipeline(name));
    }

    private bool ConfirmPipelineRemoval(string name, string detail)
    {
        var panel = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Owner = Window.GetWindow(this), Content = panel, Title = "Удаление конвейера", Width = 430,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextBrush");
        panel.Children.Add(new TextBlock { Text = $"Удалить конвейер «{name}»?", FontWeight = FontWeights.SemiBold,
            FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var info = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap };
        info.SetResourceReference(ForegroundProperty, "MutedBrush");
        panel.Children.Add(info);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var cancel = Button("Отменить", () => dialog.DialogResult = false);
        cancel.IsCancel = cancel.IsDefault = true;
        actions.Children.Add(cancel);
        var delete = Button("Удалить", () => dialog.DialogResult = true);
        delete.SetResourceReference(BackgroundProperty, "BrandBrush");
        delete.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(delete);
        panel.Children.Add(actions);
        dialog.Loaded += (_, _) => cancel.Focus();
        return dialog.ShowDialog() == true;
    }

    internal void RemovePipeline(string name)
    {
        form!.Remove(["pipelines", name]);
        var next = Names().FirstOrDefault();
        if (form.ReadValue(["default_pipeline"])?.ToString() == name)
        {
            if (next is null) form.Remove(["default_pipeline"]);
            else form.SetValue(["default_pipeline"], JsonValue.Create(next));
        }
        drafts.Remove(name);
        draft = next is null ? null : GetDraft(next);
        selected = null;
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

    private FrameworkElement CardBody(string? icon, string label, string? caption, double? titleWidth = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Icon(icon));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold };
        if (titleWidth is { } maximum)
        {
            title.MaxWidth = maximum;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.ToolTip = label;
        }
        text.Children.Add(title);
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
