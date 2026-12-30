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
        var grid = new Grid();
        foreach (var width in new[] { new GridLength(3, GridUnitType.Star), new(1, GridUnitType.Star), new(57), new(60), new(57), new(85), new(69) })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        Content = grid;
        var rows = Rows ?? [];
        foreach (var syntax in rows.Where(row => row.IsSyntax))
        {
            var line = new WrapPanel { Margin = new Thickness(12, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
            line.Children.Add(RunAppearance.Icon(this, "v8.syntax"));
            line.Children.Add(Text(syntax.Name, true));
            line.Children.Add(Text("Ошибок", ink: RunAppearance.Muted));
            line.Children.Add(Count(syntax, syntax.Errors, "errors", focused));
            line.Children.Add(Text("Пропущено", ink: RunAppearance.Muted));
            line.Children.Add(Text(Label(syntax.Skipped), true));
            AddRow(grid, [line, Status(syntax, focused)]);
        }
        var tests = rows.Where(row => !row.IsSyntax).ToArray();
        if (tests.Length == 0) return;
        AddRow(grid, ["Тесты", "", "Всего", "Прошли", "Упали", "Пропущены", "Ошибки"], header: true);
        foreach (var row in tests)
        {
            var nested = row.VanessaGroupNumber is not null;
            var name = new DockPanel { Margin = new Thickness(12, 0, 4, 0) };
            name.Children.Add(nested ? GroupBranch(row.IsLastVanessaGroup) :
                RunAppearance.Icon(this, row.Name.Contains("YAxUnit", StringComparison.OrdinalIgnoreCase) ? "v8.test.yaxunit" : "v8.test.va"));
            var caption = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            caption.Children.Add(Text(nested ? $"Группа {row.VanessaGroupNumber}" : row.Name, !nested));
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
            AddRow(grid, [name, Status(row, focused), Text(Label(row.Total), true), Text(Label(row.Passed), row.Passed > 0, row.Passed > 0 ? RunAppearance.Good : RunAppearance.Muted),
                Count(row, row.Failed, "failed", focused), Text(Label(row.Skipped), row.Skipped > 0, row.Skipped > 0 ? RunAppearance.Amber : RunAppearance.Muted),
                Count(row, row.Errors, "errors", focused)], row.IsVanessaTotal ? null : row.State, nested: nested);
        }
    }

    private static Grid GroupBranch(bool last)
    {
        var branch = new Grid { Width = 36, Margin = new Thickness(13, 0, 0, 0) };
        branch.RowDefinitions.Add(new RowDefinition());
        branch.RowDefinitions.Add(new RowDefinition());
        var stem = new Border { Width = 1, Background = RunAppearance.Line, HorizontalAlignment = HorizontalAlignment.Left };
        Grid.SetRowSpan(stem, last ? 1 : 2);
        branch.Children.Add(stem);
        branch.Children.Add(new Border { Width = 16, Height = 1, Background = RunAppearance.Line,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom });
        return branch;
    }

    private FrameworkElement Status(RunTestRow row, object? focused)
    {
        var (ink, mark) = RunAppearance.Status(row.State);
        var caption = mark + "  " + row.Status;
        return row.State == "infra-failed" && !row.IsVanessaTotal
            ? Link(row, caption, "infrastructure", focused)
            : Text(caption, ink: ink);
    }

    private static IInputElement? KeyboardFocus() => System.Windows.Input.Keyboard.FocusedElement;

    private static void AddRow(Grid grid, IEnumerable<object> cells, string? state = null, bool header = false, bool nested = false)
    {
        var index = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = header ? 32 : 41 });
        var failed = state is "test-failed" or "infra-failed";
        var background = new Border
        {
            Background = state == "infra-failed" ? RunAppearance.InfraFill : failed ? RunAppearance.FailureFill : RunAppearance.Panel, BorderBrush = RunAppearance.Line,
            BorderThickness = new Thickness(0, nested ? 0 : 1, 0, 0),
        };
        Grid.SetRow(background, index);
        Grid.SetColumnSpan(background, grid.ColumnDefinitions.Count);
        grid.Children.Add(background);
        if (nested)
        {
            var rule = new Border { Background = RunAppearance.Line, Height = 1,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(64, 0, 0, 0) };
            Grid.SetRow(rule, index);
            Grid.SetColumnSpan(rule, grid.ColumnDefinitions.Count);
            grid.Children.Add(rule);
        }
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
            if (header && column == 0) element.Margin = new Thickness(16, 3, 5, 3);
            element.VerticalAlignment = nested && column == 0 ? VerticalAlignment.Stretch : VerticalAlignment.Center;
            if (column == 1) element.HorizontalAlignment = HorizontalAlignment.Left;
            else if (column > 1) element.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetRow(element, index);
            Grid.SetColumn(element, column++);
            grid.Children.Add(element);
        }
    }

    private FrameworkElement Count(RunTestRow row, long? count, string category, object? focused) =>
        (count > 0 || row.HasSyntaxRemarks && category == "errors") && !row.IsVanessaTotal
            ? Link(row, Label(count), category, focused) :
            Text(Label(count), count > 0, count > 0 ? RunAppearance.Bad : RunAppearance.Muted);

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
