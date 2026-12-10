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
    internal Button ProjectFilesButton(bool currentPc, Action open)
    {
        var title = currentPc ? "Менеджер файлов на текущем ПК по проекту" : "Менеджер файлов на сервере по проекту";
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,10) };
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new System.Windows.Shapes.Path
        {
            Width = 28, Height = 24, Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            Data = Geometry.Parse(currentPc
                ? "M1,3 H8 L10,5 H19 V13 H1 Z M5,13 V18 H10 M10,15 H27 V25 H10 Z M18,25 V28 M14,28 H23"
                : "M1,3 H8 L10,5 H19 V13 H1 Z M5,13 V18 H10 M11,15 H27 V21 H11 Z M11,23 H27 V29 H11 Z M14,18 H15 M14,26 H15")
        };
        icon.SetResourceReference(Shape.StrokeProperty, "SuccessBrush");
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9,0,0,0) });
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
        var source = new ServerProjectFiles(saved, LocalProjectKey.From(documents), transport);
        var snapshot = source.KnownPaths() with { Notice = unsaved ? "Показаны сохранённые пути сервера" : "" };
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var update in source.ReadAsync(ct)) yield return update with { Notice = snapshot.Notice };
        }
        OpenProjectFilesDialog("Менеджер файлов на сервере по проекту", $"Сервер · {saved.Name} · {saved.Host}     Проект · {documents.Project.Name}",
            documents, snapshot, Read, token);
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
        var directories = profiles.Select(profile => profile.ImageFilesDirectory).Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var desktop = localDesktop;
        var store = Shell.LocalImages;
        async Task Images(Action<ProjectFileNode> progress, CancellationToken ct)
        {
            if (desktop is null) throw new IOException("Docker Desktop недоступен");
            await LocalProjectFiles.ReadImagesAsync(DockerExecutable(), LocalOwner(documents), desktop, all, documents.Project.Id, store, ct, progress);
        }
        var source = new LocalProjectFiles(current, others, UserStorage.Root, directories, readImageProgress: Images);
        OpenProjectFilesDialog("Менеджер файлов на текущем ПК по проекту", "Текущий ПК     Проект · " + documents.Project.Name,
            documents, source.KnownPaths(), source.ReadAsync, ConnectionToken);
    }

    private void OpenProjectFilesDialog(string title, string context, DocumentSet documents, ProjectFilesSnapshot snapshot,
        Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read, CancellationToken connectionToken)
    {
        var shell = Shell;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(connectionToken);
        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ShellViewModel.Documents) && shell.Documents != documents) lifetime.Cancel();
        }
        shell.PropertyChanged += Changed;
        var dialog = new ProjectFilesDialog(title, context, snapshot, read, lifetime.Token) { Owner = Window.GetWindow(this) };
        try { dialog.ShowDialog(); }
        finally { lifetime.Cancel(); shell.PropertyChanged -= Changed; }
    }
}
