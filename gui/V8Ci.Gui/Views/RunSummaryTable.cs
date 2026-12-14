using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace V8Ci.Gui.Views;

public sealed class RunTestDetailEventArgs(string id, string category) : EventArgs
{
    public string Id { get; } = id;
    public string Category { get; } = category;
}

public sealed class RunSummaryTable : UserControl
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows),
        typeof(IReadOnlyList<RunTestRow>), typeof(RunSummaryTable), new PropertyMetadata(null, RowsChanged));

    public IReadOnlyList<RunTestRow>? Rows
    {
        get => (IReadOnlyList<RunTestRow>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public event EventHandler<RunTestDetailEventArgs>? DetailRequested;

    private static void RowsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((RunSummaryTable)source).Render();

    private void Render()
    {
        var focused = IsKeyboardFocusWithin ? (KeyboardFocus() as FrameworkElement)?.Tag : null;
        var list = new StackPanel();
        Content = list;
        var rows = Rows ?? [];
        foreach (var syntax in rows.Where(row => row.IsSyntax))
        {
            var line = new WrapPanel { Margin = new Thickness(12, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(RunAppearance.Icon(this, "v8.syntax"));
            line.Children.Add(Text(syntax.Name, true));
            if (syntax.State == "infra-failed")
                line.Children.Add(Link(syntax, syntax.Status, "infrastructure", focused));
            line.Children.Add(Text("Ошибок", ink: RunAppearance.Muted));
            line.Children.Add(Count(syntax, syntax.Errors, "errors", focused));
            line.Children.Add(Text("Пропущено", ink: RunAppearance.Muted));
            line.Children.Add(Text(Label(syntax.Skipped), true));
            list.Children.Add(new Border { Background = RunAppearance.Panel, BorderBrush = RunAppearance.Line,
                BorderThickness = new Thickness(0, 1, 0, 0), Child = line });
        }
        var tests = rows.Where(row => !row.IsSyntax).ToArray();
        if (tests.Length == 0) return;
        var grid = new Grid();
        foreach (var width in new[] { new GridLength(3, GridUnitType.Star), new(1, GridUnitType.Star), new(57), new(60), new(57), new(85), new(69) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        AddRow(grid, ["Тесты", "Статус", "Всего", "Прошли", "Упали", "Пропущены", "Ошибки"], 0);
        for (var index = 0; index < tests.Length; index++)
        {
            var row = tests[index];
            var name = new DockPanel { Margin = new Thickness(12, 0, 4, 0) };
            name.Children.Add(RunAppearance.Icon(this, row.Name.Contains("YAxUnit", StringComparison.OrdinalIgnoreCase) ? "v8.test.yaxunit" : "v8.test.va"));
            var caption = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            caption.Children.Add(Text(row.Name, true));
            foreach (var detail in row.Details.Split(" · ", StringSplitOptions.RemoveEmptyEntries))
            {
                var label = Text(detail, ink: RunAppearance.Muted);
                if (detail.StartsWith("Теги: ", StringComparison.Ordinal) || detail.StartsWith("Исключить: ", StringComparison.Ordinal))
                    caption.Children.Add(new Border { Background = RunAppearance.ActiveFill, CornerRadius = new(5),
                        Margin = new(6, 1, 0, 1), Child = label });
                else
                    caption.Children.Add(label);
            }
            name.Children.Add(caption);
            var (ink, mark) = RunAppearance.Status(row.State);
            FrameworkElement status = row.State == "infra-failed" ? Link(row, mark + "  " + row.Status, "infrastructure", focused) : Text(mark + "  " + row.Status, ink: ink);
            AddRow(grid, [name, status, Text(Label(row.Total), true), Text(Label(row.Passed), row.Passed > 0, row.Passed > 0 ? RunAppearance.Good : RunAppearance.Muted),
                Count(row, row.Failed, "failed", focused), Text(Label(row.Skipped), row.Skipped > 0, row.Skipped > 0 ? RunAppearance.Amber : RunAppearance.Muted),
                Count(row, row.Errors, "errors", focused)], index + 1, row.State);
        }
        list.Children.Add(grid);
    }

    private static IInputElement? KeyboardFocus() => System.Windows.Input.Keyboard.FocusedElement;

    private static void AddRow(Grid grid, IEnumerable<object> cells, int index, string? state = null)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = index == 0 ? 32 : 41 });
        var failed = state is "test-failed" or "infra-failed";
        var background = new Border
        {
            Background = state == "infra-failed" ? RunAppearance.InfraFill : failed ? RunAppearance.FailureFill : RunAppearance.Panel, BorderBrush = RunAppearance.Line,
            BorderThickness = new Thickness(0, 1, 0, 0),
        };
        Grid.SetRow(background, index);
        Grid.SetColumnSpan(background, grid.ColumnDefinitions.Count);
        grid.Children.Add(background);
        if (failed)
        {
            var stripe = new Border { Background = RunAppearance.Status(state!).Ink, Width = 3, HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetRow(stripe, index);
            grid.Children.Add(stripe);
        }
        var column = 0;
        foreach (var cell in cells)
        {
            var element = cell as FrameworkElement ?? Text(cell.ToString() ?? "", ink: RunAppearance.Muted);
            if (index == 0 && column == 0) element.Margin = new Thickness(16, 3, 5, 3);
            element.VerticalAlignment = VerticalAlignment.Center;
            if (column > 0) element.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetRow(element, index);
            Grid.SetColumn(element, column++);
            grid.Children.Add(element);
        }
    }

    private FrameworkElement Count(RunTestRow row, long? count, string category, object? focused) =>
        count > 0 ? Link(row, Label(count), category, focused) : Text(Label(count), ink: RunAppearance.Muted);

    private Button Link(RunTestRow row, string label, string category, object? focused)
    {
        var tag = row.Id + "/" + category;
        var caption = Text(label, true, category == "infrastructure" ? RunAppearance.Amber : RunAppearance.Bad);
        caption.TextDecorations = TextDecorations.Underline;
        var button = new Button { Content = caption, Padding = new Thickness(0), BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, HorizontalContentAlignment = HorizontalAlignment.Left, Tag = tag, MinHeight = 18, MinWidth = 0 };
        var template = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        template.VisualTree = presenter;
        button.Template = template;
        System.Windows.Automation.AutomationProperties.SetName(button, row.Name + " · " + label);
        button.Click += (_, _) => DetailRequested?.Invoke(this, new(row.Id, category));
        if (Equals(focused, tag)) button.Loaded += (_, _) => button.Focus();
        return button;
    }

    private static string Label(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
    private static TextBlock Text(string text, bool strong = false, Brush? ink = null)
    {
        var block = new TextBlock
    {
        Text = text, FontSize = 12, Margin = new Thickness(4, 3, 5, 3), TextWrapping = TextWrapping.Wrap,
        FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
        };
        if (ink is not null) block.Foreground = ink;
        return block;
    }
}
