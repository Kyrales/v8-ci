using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Configuration;

public partial class PipelineDesigner
{
    private sealed record SchemeInput(ConfigurationDocument Document, string Hash, string Pipeline, string? Profile, string? Executable, string? EnvironmentHash);
    private sealed record SchemeCheck(SchemeInput Input, IReadOnlyList<SchemeIssue> Issues, bool Planned = false, string? Failure = null, bool Pending = false);
    private Button checkSchemeButton = null!;
    private SchemeCheck? schemeCheck;
    internal RunViewModel? RunContext { get; set; }

    private SchemeInput? CurrentSchemeInput() => form is { Document: { IsSyntaxValid: true, IsReadOnly: false } } && draft is not null
        ? new(form.Document, form.Document.DraftHash, draft.Name,
            databaseProfile is { } profile && draft.ServerProfiles().Contains(profile) ? profile :
                RunContext?.SelectedProfile?.Name ?? form.ReadValue(["default_profile"])?.ToString(),
            RunContext?.ExecutablePath, RunContext?.SchemeEnvironmentFingerprint)
        : null;

    private IReadOnlyList<SchemeIssue> CurrentIssues { get; set; } = [];

    private void InitializeSchemeCheck()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3,2 H13 V13 H3 Z M5,7 L7,9 L11,5"), Width = 15, Height = 15,
            StrokeThickness = 1.25, Margin = new Thickness(0, 0, 5, 0)
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = "Проверить схему", VerticalAlignment = VerticalAlignment.Center });
        checkSchemeButton = new Button { Content = content, Height = 28, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 5, 0) };
        checkSchemeButton.ToolTip = "Проверить текущий черновик с выбранным серверным профилем или профилем из раздела «Запуск».";
        AutomationProperties.SetName(checkSchemeButton, "Проверить схему");
        checkSchemeButton.Click += async (_, _) => await CheckSchemeAsync();
        graphViewport.AddToolbarAction(checkSchemeButton);
    }

    private async Task CheckSchemeAsync()
    {
        if (form is null || draft is null || RunContext is not { } run || CurrentSchemeInput() is not { } input) return;
        var text = input.Profile == "" ? PipelineSchemeChecks.UseProjectProfile(input.Document) : input.Document.Draft;
        var steps = draft.Steps;
        var databases = steps.Where(step => step.Kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit" or "v8.test.va")
            .DistinctBy(step => step.Id).ToDictionary(step => step.Id, step => draft.DatabaseForProfile(step, input.Profile ?? ""), StringComparer.Ordinal);
        var pending = new SchemeCheck(input, PipelineSchemeChecks.Inspect(form, draft), Pending: true);
        schemeCheck = pending;
        Render();
        var result = await run.CheckSchemePlanAsync(text, input.Pipeline, input.Profile, steps, databases);
        if (!ReferenceEquals(schemeCheck, pending)) return;
        schemeCheck = pending with
        {
            Pending = false, Planned = result.Planned, Failure = result.Failure,
            Issues = result.Issue is { } issue ? [..pending.Issues, issue] : pending.Issues
        };
        if (IsLoaded && CurrentSchemeInput() == input) Render();
        else if (IsLoaded) UpdateSchemeCheck();
    }

    private void UpdateSchemeCheck()
    {
        checkSchemeButton.IsEnabled = RunContext is not null &&
            (schemeCheck?.Pending != true || CurrentSchemeInput() != schemeCheck.Input);
        CurrentIssues = [];
        graphViewport.ShowHeader(null);
        if (schemeCheck is not { } result || draft?.Name != result.Input.Pipeline) return;
        var stale = CurrentSchemeInput() != result.Input;
        var issues = CurrentIssues = stale ? [] : result.Issues;
        var errors = issues.Count(issue => !issue.Warning);
        var warnings = issues.Count - errors;
        var (title, brush) = stale ? ("↻  Схема изменена. Проверьте ещё раз", "MutedBrush") :
            result.Pending ? ("Проверяем схему…", "MutedBrush") :
            errors > 0 ? ("!  Схема требует исправлений", "ErrorBrush") :
            result.Failure is not null ? ("!  Проверка не выполнена", "ErrorBrush") :
            warnings > 0 ? ("△  Схема проверена с предупреждениями", "AccentBrush") :
            ("✓  Схема корректна. План выполнения построен", "SuccessBrush");

        var rows = new StackPanel();
        var heading = new DockPanel();
        var dismiss = Button("×", () => { schemeCheck = null; Render(); });
        dismiss.Padding = new Thickness(5, 0, 5, 0);
        AutomationProperties.SetName(dismiss, "Закрыть результаты проверки");
        DockPanel.SetDock(dismiss, Dock.Right);
        heading.Children.Add(dismiss);
        var details = new TextBlock { Text = $"Профиль {(result.Input.Profile is "" ? "Проект" : result.Input.Profile ?? "по умолчанию")}",
            Margin = new Thickness(8, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        details.SetResourceReference(ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(details, Dock.Right);
        heading.Children.Add(details);
        var summary = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap };
        summary.SetResourceReference(ForegroundProperty, brush);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        heading.Children.Add(summary);
        rows.Children.Add(heading);
        if (!stale && !result.Pending)
        {
            if (issues.Count > 0)
                AddLine($"Ошибки: {errors} · Предупреждения: {warnings}", "MutedBrush");
            if (result.Failure is { } failure) AddLine(failure, "TextBrush");
            else if (!result.Planned && errors == 0) AddLine("План выполнения не построен для текущего окружения.", "MutedBrush");
            var cards = draft!.Steps.ToLookup(step => step.Block ?? step.Id);
            foreach (var issue in issues.OrderBy(issue => issue.Warning))
            {
                var stage = issue.Stage;
                var row = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
                if (stage is not null && cards.Contains(stage))
                {
                    var step = cards[stage].First();
                    var label = Palette.FirstOrDefault(item => item.Kind == step.Kind).Label ?? step.Kind;
                    var go = Button("Перейти к этапу ↗", () => SelectStage(stage));
                    go.ToolTip = label;
                    AutomationProperties.SetName(go, "Перейти к этапу " + label);
                    DockPanel.SetDock(go, Dock.Right);
                    row.Children.Add(go);
                }
                var message = new TextBlock { Text = (issue.Warning ? "Предупреждение · " : "Ошибка · ") + issue.Message,
                    VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };
                message.SetResourceReference(ForegroundProperty, issue.Warning ? "AccentBrush" : "ErrorBrush");
                row.Children.Add(message);
                rows.Children.Add(row);
            }
        }
        var panel = Chrome(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, "RaisedBrush");
        panel.Margin = new Thickness(8, 0, 8, 6);
        panel.Padding = new Thickness(10, 6, 8, 6);
        panel.MaxHeight = 210;
        graphViewport.ShowHeader(panel);

        void AddLine(string text, string color)
        {
            var line = new TextBlock { Text = text, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            line.SetResourceReference(ForegroundProperty, color);
            rows.Children.Add(line);
        }
    }

    internal void InvalidateSchemeCheckIfChanged()
    {
        if (schemeCheck is { } result && CurrentSchemeInput() != result.Input)
            UpdateSchemeCheck();
    }
}
