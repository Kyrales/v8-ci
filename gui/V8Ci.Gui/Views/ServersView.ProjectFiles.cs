using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.ProjectFiles;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly Dictionary<string, (string Signature, ProjectFilesSession Session)> fileSessions = [];

    private ProjectFilesSession FileSession(string key, DocumentSet documents, object settings, CancellationToken token,
        Func<ProjectFilesSession> create)
    {
        var signature = System.Text.Json.JsonSerializer.Serialize(new
        {
            Settings = settings, Connection = token.GetHashCode(),
            Documents = documents.Documents.Select(document => new { document.Path, document.DraftHash }).ToArray()
        });
        if (fileSessions.TryGetValue(key, out var saved))
        {
            if (saved.Signature == signature) return saved.Session;
            saved.Session.Dispose();
        }
        var session = create();
        fileSessions[key] = (signature, session);
        return session;
    }
    internal Button ProjectFilesButton(bool currentPc, Action open)
    {
        var title = currentPc ? "Файлы проекта" : "Менеджер файлов на сервере по проекту";
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = currentPc ? new Thickness(0,0,8,4) : new Thickness(0,4,0,10) };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new System.Windows.Shapes.Path
        {
            Width = currentPc ? 16 : 28, Height = currentPc ? 16 : 24, Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            Data = Geometry.Parse(currentPc
                ? "M1,3 H6 L8,5 H15 V13 H1 Z"
                : "M1,3 H8 L10,5 H19 V13 H1 Z M5,13 V18 H10 M11,15 H27 V21 H11 Z M11,23 H27 V29 H11 Z M14,18 H15 M14,26 H15")
        };
        icon.SetResourceReference(Shape.StrokeProperty, currentPc ? "TextBrush" : "SuccessBrush");
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(currentPc ? 6 : 9,0,0,0) });
        button.Content = content;
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) =>
        {
            try { open(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { ShowResult(error.Message, false); }
            Dispatcher.BeginInvoke(new Action(() => button.Focus()));
        };
        return button;
    }

    private void OpenServerProjectFiles(ServerProfile profile, IServerSsh transport, CancellationToken token, bool unsaved)
    {
        if (Shell.Documents is not { } documents) return;
        var saved = CurrentProfile(profile);
        var source = new ServerProjectFiles(saved, LocalProjectKey.From(documents), transport, projectName: documents.Project.Name);
        var directory = saved.ServerWithoutInternet && System.IO.Path.IsPathFullyQualified(saved.ImageFilesDirectory)
            ? System.IO.Path.GetFullPath(saved.ImageFilesDirectory) : null;
        var localDistributions = directory is null ? null : new LocalProjectFiles(
            new(documents.Project, documents.ConfigurationPath), [], UserStorage.Root, [directory]);
        var snapshot = source.KnownPaths() with { Notice = unsaved ? "Показаны сохранённые пути сервера" : "" };
        async Task<ProjectFileNode> ReadDistributions(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var token = timeout.Token;
            try
            {
                return await Task.Run(() => localDistributions!.ReadDistributionRoot(directory!, token), token)
                    .WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new(directory!, directory, ProjectFileKind.Directory)
                { Description = "Дистрибутивы для выбранного сервера на текущем ПК", Measurement = ProjectFileMeasurement.Unavailable };
            }
        }
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var local = directory is null ? null : ReadDistributions(ct);
            var latest = snapshot;
            await foreach (var update in source.ReadAsync(ct)) yield return latest = update with { Notice = snapshot.Notice };
            if (local is not null)
            {
                var root = await local;
                yield return latest with { Roots = latest.Roots.Where(node => node.Kind != ProjectFileKind.Images).Append(root)
                    .Concat(latest.Roots.Where(node => node.Kind == ProjectFileKind.Images)).ToArray() };
            }
        }
        async Task<ProjectFilesSnapshot> Refresh(ProjectFilesSnapshot current, ProjectFileNode node, CancellationToken ct)
        {
            if (directory is null || node.Path is null || !System.IO.Path.IsPathFullyQualified(node.Path))
                return await source.RefreshDirectoryAsync(current, node, ct);
            if (node.Path.Equals(directory, StringComparison.OrdinalIgnoreCase))
                return current with { Roots = ProjectFilesTree.ReplaceBranch(current.Roots, await ReadDistributions(ct)) };
            var updated = await localDistributions!.RefreshDirectoryAsync(current, node, ct);
            return updated with { CleanupPaths = current.CleanupPaths };
        }
        var session = FileSession("server:" + saved.Id + ":" + documents.Project.Id + ":" + documents.ConfigurationPath,
            documents, saved, token, () => new(snapshot, Read, Refresh, token));
        OpenProjectFilesDialog("Менеджер файлов на сервере по проекту", $"Сервер · {saved.Name} · {saved.Host}     Проект · {documents.Project.Name}",
            documents, session, token);
    }

    private void OpenLocalProjectFiles()
    {
        if (Shell.Documents is not { } documents) return;
        var current = new LocalProjectFilesProject(documents.Project, documents.ConfigurationPath)
        {
            AdditionalSettings = documents.Documents.Where(document => document.Role is DocumentRole.Environment or DocumentRole.HostPolicy)
                .ToDictionary(document => document.Path, document => document.Role == DocumentRole.Environment
                    ? "Выбранный файл окружения, только метаданные" : "Действующая политика v8-ci", StringComparer.OrdinalIgnoreCase)
        };
        var others = new List<LocalProjectFilesProject>();
        var known = Window.GetWindow(this) is MainWindow main ? main.Projects.ToArray() : new ProjectCatalog().Projects.ToArray();
        foreach (var project in known.Where(project => project.Id != documents.Project.Id))
        {
            try { others.Add(new(project, new ProjectConfigurationPaths(null).Get(project))); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        var all = new[] { current }.Concat(others).ToArray();
        var desktop = localDesktop;
        var store = Shell.LocalImages;
        var configuredImage = Shell.Run?.RunImageReference;
        async Task Images(Action<ProjectFileNode> progress, CancellationToken ct)
        {
            if (desktop is null) throw new IOException("Docker Desktop недоступен");
            await LocalProjectFiles.ReadImagesAsync(DockerExecutable(), LocalOwner(documents), desktop, all, documents.Project.Id, store, ct, progress,
                configuredImage: configuredImage);
        }
        var excludedDirectories = profiles.Select(profile => profile.ImageFilesDirectory).Where(System.IO.Path.IsPathFullyQualified).ToArray();
        var source = new LocalProjectFiles(current, others, UserStorage.Root, [], readImageProgress: Images,
            excludedDistributionRoots: excludedDirectories);
        var session = FileSession("local:" + documents.Project.Id + ":" + documents.ConfigurationPath, documents,
            new { UserStorage.Root, Desktop = desktop, Projects = all, ExcludedDirectories = excludedDirectories,
                Images = all.Select(project => store.Read(new(project.Project.Id, project.ConfigurationPath))).ToArray(), ConfiguredImage = configuredImage }, ConnectionToken,
            () => new(source.KnownPaths(), source.ReadAsync, source.RefreshDirectoryAsync, ConnectionToken));
        OpenProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "Текущий ПК     Проект · " + documents.Project.Name,
            documents, session, ConnectionToken);
    }

    private void OpenProjectFilesDialog(string title, string context, DocumentSet documents, ProjectFilesSession session, CancellationToken connectionToken)
    {
        var shell = Shell;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ShellViewModel.Documents) && shell.Documents != documents) lifetime.Cancel();
        }
        shell.PropertyChanged += Changed;
        var dialog = new ProjectFilesDialog(title, context, session.Snapshot, session.Observe, lifetime.Token,
            refreshAll: session.Refresh, refreshDirectory: session.RefreshDirectory, showInitialProgress: session.NeedsRead) { Owner = Window.GetWindow(this) };
        try { dialog.ShowDialog(); }
        finally { lifetime.Cancel(); shell.PropertyChanged -= Changed; }
    }
}
