using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed record SharedLockRepairDirectoryView(
    string Path,
    bool Exists,
    string CurrentStateText,
    string TargetStateText,
    string[] SegmentsToCreate);

internal sealed record SharedLockGroupOption(string Name, int Gid, string Label);

internal sealed record SharedLockRepairDialogModel(
    string ServerEndpoint,
    string SshUser,
    string PolicyPath,
    string[] DiagnosticLines,
    string[] ApprovedRootsToAdd,
    SharedLockRepairDirectoryView[] Directories,
    string PolicyReadSummary,
    string PrivilegeEscalationSummary,
    string ForeignLockFilesWarning,
    string? SingleUserWarning,
    SharedLockGroupCandidate[] GroupCandidates,
    bool RequiresGroupSelection,
    string? InitialSelectedGroupName,
    bool CanConfirmWithoutUserSelection)
{
    internal static SharedLockRepairDialogModel Build(
        ServerProfile profile,
        SharedLockRepairPlan plan,
        string? selectedGroupName = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(plan);

        var serverEndpoint = string.IsNullOrWhiteSpace(profile.Host)
            ? $"порт {profile.Port}"
            : $"{profile.Host}:{profile.Port}";
        var sshUser = !string.IsNullOrWhiteSpace(plan.SshUser) ? plan.SshUser : profile.Username;

        var candidates = plan.GroupCandidates ?? [];
        var requiresGroupSelection = candidates.Length > 1;
        string? initialGroup;
        if (requiresGroupSelection)
        {
            initialGroup = plan.RecommendedGroup is { Length: > 0 } recommended &&
                           candidates.Any(c => string.Equals(c.Name, recommended, StringComparison.Ordinal))
                ? recommended
                : null;
        }
        else if (candidates.Length == 1)
        {
            initialGroup = plan.RecommendedGroup ?? candidates[0].Name;
        }
        else
        {
            initialGroup = plan.RecommendedGroup;
        }

        var effectiveGroup = selectedGroupName ?? initialGroup;

        var diagnosticLines = (plan.Diagnostics ?? [])
            .Select(d => string.IsNullOrWhiteSpace(d.PathDisplay)
                ? $"{d.FieldPath}: {d.Reason}"
                : $"{d.FieldPath} ({d.PathDisplay}): {d.Reason}")
            .ToArray();
        if (diagnosticLines.Length == 0)
            diagnosticLines = ["Требуется подготовка политики или каталогов общих блокировок."];

        var approvedRootsToAdd = (plan.ApprovedRootsToAdd ?? []).ToArray();

        var rawDirectories = plan.DirectoriesToPrepare ?? [];
        var directories = rawDirectories.Select(dir =>
        {
            var currentState = dir.Exists
                ? $"существует · режим: {dir.CurrentMode ?? "—"}, владелец: {dir.CurrentOwner ?? "—"}, группа: {dir.CurrentGroup ?? "—"}"
                : "отсутствует (будет создан)";

            var targetState = string.Equals(dir.TargetMode, "0700", StringComparison.Ordinal)
                ? $"режим: 0700, владелец: {sshUser} (только текущий пользователь)"
                : $"режим: {dir.TargetMode}, группа: {effectiveGroup ?? dir.TargetGroup ?? "<требуется выбор группы>"}";

            return new SharedLockRepairDirectoryView(
                dir.Path,
                dir.Exists,
                currentState,
                targetState,
                dir.SegmentsToCreate ?? []);
        }).ToArray();

        var policyReadSummary = plan.GrantPolicyRead
            ? "Чтение файла политики (только чтение, без права записи и без доступа others) будет предоставлено обычному SSH-пользователю / общей группе."
            : "Файл политики уже доступен для чтения обычному SSH-пользователю; право записи в политику не предоставляется.";

        var privilegeSummary = plan.RequiresPrivilegeEscalation
            ? "Требуется повышение привилегий (root или беспарольный sudo -n) для применения согласованного плана, затем повторная проверка от обычного SSH-пользователя."
            : "Повышение привилегий (root / sudo -n) не требуется; после настройки выполняется повторная проверка от обычного SSH-пользователя.";

        const string foreignWarning =
            "Предупреждение: существующие чужие lock-файлы и маркеры с правами 0600 не изменяются, не исправляются и не удаляются автоматически (рекурсивный chmod содержимого не выполняется).";

        var singleUserWarning = rawDirectories.Any(d => string.Equals(d.TargetMode, "0700", StringComparison.Ordinal))
            ? "Внимание: выбран однопользовательский режим 0700 — доступ к каталогу блокировок будет открыт только текущему SSH-пользователю. Для совместной работы с GitLab Runner или другими Linux-пользователями требуется общая группа (2770)."
            : null;

        return new SharedLockRepairDialogModel(
            serverEndpoint,
            sshUser,
            plan.PolicyPath,
            diagnosticLines,
            approvedRootsToAdd,
            directories,
            policyReadSummary,
            privilegeSummary,
            foreignWarning,
            singleUserWarning,
            candidates,
            requiresGroupSelection,
            initialGroup,
            !requiresGroupSelection || initialGroup is not null);
    }
}

internal sealed class SharedLockRepairDialog : Window
{
    private readonly ServerProfile profile;
    private readonly SharedLockRepairPlan plan;
    private readonly StackPanel directoriesPanel;

    internal SharedLockRepairDialogModel Model { get; private set; }
    internal ComboBox GroupSelector { get; }
    internal Button ConfirmButton { get; }
    internal Button CancelButton { get; }
    internal SharedLockRepairApproval Result { get; private set; } = new(Approved: false, SelectedGroupName: null);

    public SharedLockRepairDialog(ServerProfile profile, SharedLockRepairPlan plan)
    {
        this.profile = profile ?? throw new ArgumentNullException(nameof(profile));
        this.plan = plan ?? throw new ArgumentNullException(nameof(plan));

        Model = SharedLockRepairDialogModel.Build(profile, plan);

        Title = "Настройка общих блокировок на сервере";
        Width = 700;
        MinWidth = 540;
        MaxHeight = 720;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;
        if (Application.Current?.Resources is { } appResources)
            Resources = appResources;
        SetResourceReference(BackgroundProperty, "BackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var contentStack = new StackPanel();
        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = contentStack
        };
        root.Children.Add(scrollViewer);

        contentStack.Children.Add(CreateHeading("Перед запуском требуется подтвердить настройку общих блокировок"));
        contentStack.Children.Add(CreateBodyText(
            "До подтверждения сервер не изменялся. После применения согласованного плана будет выполнена повторная проверка без sudo от обычного SSH-пользователя.",
            muted: true,
            bottomMargin: 12));

        var connectionCard = CreateCard();
        var connectionStack = (StackPanel)connectionCard.Child;
        connectionStack.Children.Add(CreateFieldLine("Сервер и порт", Model.ServerEndpoint));
        connectionStack.Children.Add(CreateFieldLine("SSH-пользователь", Model.SshUser));
        connectionStack.Children.Add(CreateFieldLine("Файл политики", Model.PolicyPath, monospace: true));
        contentStack.Children.Add(connectionCard);

        contentStack.Children.Add(CreateSectionTitle("Причины по запросам"));
        foreach (var line in Model.DiagnosticLines)
            contentStack.Children.Add(CreateBullet(line));

        contentStack.Children.Add(CreateSectionTitle("Добавляемые в политику корни"));
        if (Model.ApprovedRootsToAdd.Length == 0)
        {
            contentStack.Children.Add(CreateBodyText("Новые записи в approved_shared_lock_roots добавлять не требуется.", muted: true));
        }
        else
        {
            foreach (var rootPath in Model.ApprovedRootsToAdd)
                contentStack.Children.Add(CreateBullet(rootPath, monospace: true));
        }

        contentStack.Children.Add(CreateSectionTitle("Создаваемые и изменяемые каталоги"));
        directoriesPanel = new StackPanel();
        RenderDirectories(Model);
        contentStack.Children.Add(directoriesPanel);

        contentStack.Children.Add(CreateSectionTitle("Политика и привилегии"));
        contentStack.Children.Add(CreateBullet(Model.PolicyReadSummary));
        contentStack.Children.Add(CreateBullet(Model.PrivilegeEscalationSummary));

        contentStack.Children.Add(CreateWarningBox(Model.ForeignLockFilesWarning, isErrorTone: false));
        if (!string.IsNullOrWhiteSpace(Model.SingleUserWarning))
            contentStack.Children.Add(CreateWarningBox(Model.SingleUserWarning, isErrorTone: true));

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        var groupOptions = Model.GroupCandidates
            .Select(c => new SharedLockGroupOption(c.Name, c.Gid, $"{c.Name} (gid {c.Gid})"))
            .ToArray();

        GroupSelector = new ComboBox
        {
            ItemsSource = groupOptions,
            DisplayMemberPath = nameof(SharedLockGroupOption.Label),
            Margin = new Thickness(0, 4, 0, 12),
            Visibility = Model.RequiresGroupSelection ? Visibility.Visible : Visibility.Collapsed
        };
        AutomationProperties.SetName(GroupSelector, "Общая группа каталога блокировок");

        if (Model.RequiresGroupSelection)
        {
            footer.Children.Add(CreateSectionTitle("Общая группа Linux для каталогов (2770)", topMargin: 0));
            footer.Children.Add(CreateBodyText(
                "Выберите существующую общую группу Linux, в которой состоят участники блокировки (например, SSH-пользователь и GitLab Runner).",
                muted: true,
                bottomMargin: 4));
            if (Model.InitialSelectedGroupName is { Length: > 0 } initialName)
            {
                GroupSelector.SelectedItem = groupOptions.FirstOrDefault(o =>
                    string.Equals(o.Name, initialName, StringComparison.Ordinal));
            }
            footer.Children.Add(GroupSelector);
        }
        else
        {
            footer.Children.Add(GroupSelector);
        }

        ConfirmButton = new Button
        {
            Content = "Настроить и запустить",
            IsDefault = true,
            IsEnabled = Model.CanConfirmWithoutUserSelection,
            Margin = new Thickness(0, 0, 8, 0)
        };
        if (TryFindResource("PrimaryButton") is Style primaryStyle)
            ConfirmButton.Style = primaryStyle;
        AutomationProperties.SetName(ConfirmButton, "Настроить и запустить");

        CancelButton = new Button
        {
            Content = "Отмена",
            IsCancel = true
        };
        AutomationProperties.SetName(CancelButton, "Отмена");

        GroupSelector.SelectionChanged += (_, _) =>
        {
            var selectedName = (GroupSelector.SelectedItem as SharedLockGroupOption)?.Name;
            Model = SharedLockRepairDialogModel.Build(this.profile, this.plan, selectedName);
            RenderDirectories(Model);
            ConfirmButton.IsEnabled = !Model.RequiresGroupSelection || selectedName is not null;
        };

        ConfirmButton.Click += (_, _) =>
        {
            string? selectedGroup;
            if (Model.RequiresGroupSelection)
            {
                if (GroupSelector.SelectedItem is not SharedLockGroupOption chosen)
                    return;
                selectedGroup = chosen.Name;
            }
            else
            {
                selectedGroup = Model.InitialSelectedGroupName;
            }

            Result = new SharedLockRepairApproval(Approved: true, SelectedGroupName: selectedGroup);
            DialogResult = true;
        };

        CancelButton.Click += (_, _) =>
        {
            Result = new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);
            DialogResult = false;
        };

        Closing += (_, _) =>
        {
            if (DialogResult != true)
                Result = new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);
        };

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ConfirmButton);
        buttons.Children.Add(CancelButton);
        footer.Children.Add(buttons);

        Content = root;
    }

    internal SharedLockRepairApproval ShowForApproval(Window? owner = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);

        if (owner is not null && owner != this && owner.IsLoaded && PresentationSource.FromVisual(owner) is not null)
        {
            Owner = owner;
            Resources = owner.Resources ?? Resources;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        using var registration = ct.Register(() =>
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    try { Close(); }
                    catch (InvalidOperationException) { }
                }));
            }
        });

        var accepted = ShowDialog() == true && Result.Approved && !ct.IsCancellationRequested;
        return accepted
            ? Result
            : new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);
    }

    internal static async Task<SharedLockRepairApproval> ConfirmWithStalenessGuardAsync(
        SharedLockRepairPlan plan,
        Func<bool> isCurrent,
        Func<SharedLockRepairPlan, CancellationToken, Task<SharedLockRepairApproval>> promptAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(isCurrent);
        ArgumentNullException.ThrowIfNull(promptAsync);

        if (ct.IsCancellationRequested || !isCurrent())
            return new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);

        SharedLockRepairApproval approval;
        try
        {
            approval = await promptAsync(plan, ct);
        }
        catch (OperationCanceledException)
        {
            return new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);
        }

        if (ct.IsCancellationRequested || !isCurrent() || !approval.Approved)
            return new SharedLockRepairApproval(Approved: false, SelectedGroupName: null);

        return approval;
    }

    private void RenderDirectories(SharedLockRepairDialogModel model)
    {
        directoriesPanel.Children.Clear();
        if (model.Directories.Length == 0)
        {
            directoriesPanel.Children.Add(CreateBodyText("Изменение или создание каталогов блокировок не требуется.", muted: true));
            return;
        }

        foreach (var dir in model.Directories)
        {
            var card = CreateCard(bottomMargin: 8);
            var stack = (StackPanel)card.Child;
            stack.Children.Add(CreateBodyText(dir.Path, monospace: true, bold: true, bottomMargin: 3));
            stack.Children.Add(CreateBodyText("Текущее состояние: " + dir.CurrentStateText, muted: true, bottomMargin: 2));
            stack.Children.Add(CreateBodyText("Целевое состояние: " + dir.TargetStateText, bottomMargin: dir.SegmentsToCreate.Length > 0 ? 2 : 0));
            if (dir.SegmentsToCreate.Length > 0)
                stack.Children.Add(CreateBodyText("Создаваемые сегменты: " + string.Join(" -> ", dir.SegmentsToCreate), muted: true, monospace: true));
            directoriesPanel.Children.Add(card);
        }
    }

    private static TextBlock CreateHeading(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return block;
    }

    private static TextBlock CreateSectionTitle(string text, double topMargin = 10)
    {
        var block = new TextBlock
        {
            Text = text,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, topMargin, 0, 4)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return block;
    }

    private static TextBlock CreateBodyText(
        string text,
        bool muted = false,
        bool monospace = false,
        bool bold = false,
        double bottomMargin = 0)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(0, 0, 0, bottomMargin)
        };
        if (monospace)
            block.FontFamily = new FontFamily("Consolas");
        block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "MutedBrush" : "TextBrush");
        return block;
    }

    private static TextBlock CreateBullet(string text, bool monospace = false) =>
        CreateBodyText("• " + text, monospace: monospace, bottomMargin: 3);

    private static Border CreateCard(double bottomMargin = 6)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, bottomMargin),
            Child = new StackPanel()
        };
        border.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return border;
    }

    private static TextBlock CreateFieldLine(string label, string value, bool monospace = false)
    {
        var block = new TextBlock
        {
            Text = $"{label}: {value}",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 0, 1)
        };
        if (monospace)
            block.FontFamily = new FontFamily("Consolas");
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return block;
    }

    private static Border CreateWarningBox(string text, bool isErrorTone)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, isErrorTone ? "ErrorBrush" : "AccentBrush");

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 0),
            Child = block
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, isErrorTone ? "ErrorBrush" : "AccentBrush");
        return border;
    }
}
