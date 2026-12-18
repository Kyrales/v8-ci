using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Views;

internal static class UnifiedDiffView
{
    internal static TabControl CreateTabs(IEnumerable<ConfigurationDocument> files, IReadOnlyList<string>? affectedProfiles = null)
        => CreateTabs(files.Select(file => (file.Path, Content: Create(file))), affectedProfiles);

    internal static TabControl CreateTabs(ExternalComparison comparison)
        => CreateTabs([(comparison.Path, Create(comparison.DiskDiffText, comparison.DraftDiffText))]);

    internal static TabControl CreateRewriteTabs(ConfigurationDocument document, string draft)
        => CreateTabs([(document.Path, CreateDocumentDiff(document, draft))]);

    private static TabControl CreateTabs(IEnumerable<(string Path, FrameworkElement Content)> files, IReadOnlyList<string>? affectedProfiles = null)
    {
        var tabs = new TabControl();
        tabs.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/v8-ci_gui;component/Theme/UnifiedDiff.xaml", UriKind.Relative)
        });
        tabs.SetResourceReference(FrameworkElement.StyleProperty, "UnifiedDiffTabs");
        foreach (var file in files)
            tabs.Items.Add(new TabItem { Header = Path.GetFileName(file.Path), ToolTip = file.Path, Content = file.Content });
        if (affectedProfiles is { Count: > 0 })
            tabs.Items.Add(new TabItem { Header = "Затронутые профили", Content = new ListBox { ItemsSource = affectedProfiles } });
        return tabs;
    }

    internal static FrameworkElement Create(ConfigurationDocument document)
        => CreateDocumentDiff(document, document.Draft);

    private static FrameworkElement CreateDocumentDiff(ConfigurationDocument document, string draft)
        => Create(document.ReviewText(document.OriginalText), document.ReviewText(draft),
            document.IsEnvironment || document.HideReviewValues ? document.ReviewText(draft) : null);

    private static FrameworkElement Create(string before, string after, string? noChanges = null)
    {
        var hunks = UnifiedDiff.Compare(before, after);
        var panel = new DockPanel { Margin = new Thickness(12, 0, 12, 12) };
        if (hunks.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Margin = new Thickness(4, 12, 4, 0), TextWrapping = TextWrapping.Wrap,
                Text = noChanges ?? "Нет построчных изменений."
            });
            return panel;
        }

        var counts = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 4, 8) };
        var changes = hunks.SelectMany(hunk => hunk.Lines).Where(line => line.Changed).ToArray();
        AddCount("+" + changes.Count(line => line.Before is null), "SuccessBrush");
        AddCount("−" + changes.Count(line => line.After is null), "ErrorBrush");
        DockPanel.SetDock(counts, Dock.Top);
        panel.Children.Add(counts);

        var font = new FontFamily("Consolas");
        var flow = new FlowDocument { PagePadding = new Thickness(0), FontFamily = font, FontSize = 13 };
        var digits = hunks.SelectMany(hunk => hunk.Lines).Max(line => Math.Max(line.Before ?? 0, line.After ?? 0))
            .ToString(CultureInfo.InvariantCulture).Length;
        var widths = Math.Max(5, digits + 1);
        var sample = "";
        var baseBackground = Brush("#111A23");
        var hunkBackground = Brush("#1A2936");
        var plusBackground = Brush("#152E2A");
        var minusBackground = Brush("#36242A");
        foreach (var hunk in hunks)
        {
            AddRow("", "", $"@@ -{hunk.Before},{hunk.BeforeCount} +{hunk.After},{hunk.AfterCount} @@", hunkBackground, "MutedBrush", "MutedBrush");
            foreach (var line in hunk.Lines)
            {
                var beforeNumber = line.Before?.ToString(CultureInfo.InvariantCulture) ?? "";
                var afterNumber = line.After?.ToString(CultureInfo.InvariantCulture) ?? "";
                var numbers = beforeNumber.PadLeft(widths) + afterNumber.PadLeft(widths) + "  ";
                var marker = line.Before is null ? "+ " : line.After is null ? "- " : "  ";
                var background = line.Before is null ? plusBackground : line.After is null ? minusBackground : baseBackground;
                AddRow(numbers, marker, line.Text, background,
                    line.Before is null ? "SuccessBrush" : line.After is null ? "ErrorBrush" : "TextBrush");
                if (!line.EndsWithNewline)
                    AddRow(new string(' ', numbers.Length), "  ", "\\ Нет перевода строки в конце файла", background, "MutedBrush", "MutedBrush");
            }
        }
        var reader = new RichTextBox(flow)
        {
            IsReadOnly = true, Padding = new Thickness(0), BorderThickness = new Thickness(1),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = baseBackground
        };
        reader.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        reader.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        AutomationProperties.SetName(reader, "Построчные изменения");
        reader.SizeChanged += (_, _) =>
        {
            var text = new FormattedText(sample, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), flow.FontSize,
                Brushes.White, VisualTreeHelper.GetDpi(reader).PixelsPerDip);
            var size = Math.Max(text.WidthIncludingTrailingWhitespace + 30, reader.ActualWidth - SystemParameters.VerticalScrollBarWidth - 2);
            if (Math.Abs(flow.PageWidth - size) > 1 || double.IsNaN(flow.PageWidth)) flow.PageWidth = size;
        };
        panel.Children.Add(reader);
        return panel;

        void AddCount(string text, string color)
        {
            var count = new TextBlock { Text = text, Margin = new Thickness(10, 0, 0, 0) };
            count.SetResourceReference(TextBlock.ForegroundProperty, color);
            counts.Children.Add(count);
        }

        void AddRow(string numbers, string marker, string text, Brush background, string accent, string bodyBrush = "TextBrush")
        {
            var row = new Paragraph { Background = background, Margin = new Thickness(0), Padding = new Thickness(12, 0, 0, 0), LineHeight = 24 };
            var gutter = new Run(numbers);
            gutter.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
            row.Inlines.Add(gutter);
            var cue = new Run(marker);
            cue.SetResourceReference(TextElement.ForegroundProperty, accent);
            row.Inlines.Add(cue);
            var body = new Run(text);
            body.SetResourceReference(TextElement.ForegroundProperty, bodyBrush);
            row.Inlines.Add(body);
            flow.Blocks.Add(row);
            var full = numbers + marker + text;
            if (full.Length > sample.Length) sample = full;
        }

        static Brush Brush(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    internal static bool Show(Window owner, string title, TabControl tabs, string? accept = null)
    {
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(12, 0, 12, 12) };
        var content = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        content.Children.Add(tabs);
        var dialog = new Window { Owner = owner, Title = title, Width = 1050, Height = 650,
            MinWidth = 650, MinHeight = 400, Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.SetResourceReference(Control.BackgroundProperty, "BackgroundBrush");
        dialog.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        if (accept is not null)
        {
            var confirm = new Button { Content = accept, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 6, 14, 6) };
            confirm.Click += (_, _) => dialog.DialogResult = true;
            footer.Children.Add(confirm);
        }
        footer.Children.Add(new Button { Content = "Закрыть", IsCancel = true, Padding = new Thickness(14, 6, 14, 6) });
        return dialog.ShowDialog() == true;
    }
}
