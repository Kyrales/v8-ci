using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerMaintenanceScreenTests
{
    [Fact]
    public void EmptyBinarySelectionResolvesExistingReleaseButKeepsUserSelection()
    {
        var root=Directory.CreateTempSubdirectory("server-binary-path-").FullName;
        try
        {
            var windows=Path.Combine(root,"windows");Directory.CreateDirectory(windows);
            var binary=Path.Combine(root,"linux","musl","v8-ci");Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            File.WriteAllText(binary,"fixture");
            Assert.Equal(binary,ServersView.LocalUpdateBinaryPath("",windows));
            Assert.Equal("chosen-file",ServersView.LocalUpdateBinaryPath("chosen-file",windows));
        }
        finally{Directory.Delete(root,true);}
    }
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ExistingCleanupReflectsItsStateAndKeepsItsScheduleLocked(bool enabled, bool active)
    {
        await Sta.RunAsync(async () =>
        {
            var status = new ServerAutoCleanStatus("existing.timer", enabled, active, "168h", "original-calendar", "next-run");
            var ssh = new InspectSsh(status);
            var view = new ServersView();
            var show = typeof(ServersView).GetMethod("ShowBinaryUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)show.Invoke(view, [new ServerProfile(), ssh, CancellationToken.None])!;
            var panel = Assert.IsType<StackPanel>(view.FindName("ContentPanel"));
            var checkbox = Assert.Single(panel.Children.OfType<CheckBox>());
            Assert.Equal(enabled && active, checkbox.IsChecked);
            Assert.False(checkbox.IsEnabled);
            var retention = panel.Children.OfType<TextBox>().Single(box => box.Text == "7");
            Assert.False(retention.IsEnabled);
            Assert.Contains(panel.Children.OfType<TextBlock>(), text => text.Text.Contains(status.Description));
            Assert.Equal(1, ssh.Calls);
        });
    }

    [Fact]
    public async Task BinaryUpdateWithAutoCleanDisabledSucceedsEvenWhenInitialInspectFailed()
    {
        await RunWithBinaryUpdateViewAsync(
            inspectErrorOnOpen: "systemctl failed",
            autoCleanEnsureResult: null,
            configureForm: panel =>
            {
                var checkbox = Assert.Single(panel.Children.OfType<CheckBox>());
                checkbox.IsChecked = false;
            },
            assertOutcome: (view, ssh, statusText, v8CiDetail) =>
            {
                Assert.Contains("v8-ci установлен. На сервере v8-ci ", statusText.Text);
                Assert.Same(view.FindResource("TextBrush"), statusText.Foreground);
                Assert.Equal(1, ssh.AutoCleanInspectCalls);
                Assert.Equal(0, ssh.AutoCleanSetupCalls);
                var detailText = string.Concat(v8CiDetail.Inlines.OfType<Run>().Select(r => r.Text));
                Assert.Contains("v8-ci 0.1.24", detailText);
                Assert.DoesNotContain("Автоочистка", detailText);
                Assert.DoesNotContain("Автоматическую очистку", detailText);
            });
    }

    [Fact]
    public async Task BinaryUpdateWithAutoCleanEnabledShowsSeparateSuccessStatusInV8CiRow()
    {
        var expectedClean = new ServerAutoCleanStatus("v8-ci-clean.timer", true, true, "72h", "*-*-* 06,18:00:00 Europe/Moscow", "2026-12-08 18:00:00");
        await RunWithBinaryUpdateViewAsync(
            inspectErrorOnOpen: null,
            autoCleanEnsureResult: expectedClean,
            configureForm: _ => { },
            assertOutcome: (view, _, statusText, v8CiDetail) =>
            {
                Assert.Contains("v8-ci установлен. На сервере v8-ci ", statusText.Text);
                Assert.DoesNotContain("Автоматическая очистка:", statusText.Text);
                Assert.DoesNotContain("Автоочистка", statusText.Text);
                Assert.Same(view.FindResource("TextBrush"), statusText.Foreground);

                var runs = v8CiDetail.Inlines.OfType<Run>().ToArray();
                Assert.Contains(runs, r => r.Text.Contains("v8-ci 0.1.24"));
                var cleanRun = Assert.Single(runs, r => r.Text.Contains(expectedClean.Description));
                Assert.Same(view.FindResource("MutedBrush"), cleanRun.Foreground);
            });
    }

    [Fact]
    public async Task BinaryUpdateWithAutoCleanFailureKeepsInstallSuccessAndShowsErrorInV8CiRow()
    {
        await RunWithBinaryUpdateViewAsync(
            inspectErrorOnOpen: null,
            autoCleanEnsureResult: null,
            configureForm: _ => { },
            assertOutcome: (view, _, statusText, v8CiDetail) =>
            {
                Assert.Contains("v8-ci установлен. На сервере v8-ci ", statusText.Text);
                Assert.DoesNotContain("Автоматическую очистку", statusText.Text);
                Assert.Same(view.FindResource("TextBrush"), statusText.Foreground);

                var runs = v8CiDetail.Inlines.OfType<Run>().ToArray();
                var errorRun = Assert.Single(runs, r => r.Text.Contains("Автоматическую очистку настроить не удалось:"));
                Assert.Same(view.FindResource("ErrorBrush"), errorRun.Foreground);
            });
    }

    [Fact]
    public async Task DisconnectCoreClearsAutoCleanStatusFromV8CiRow()
    {
        var expectedClean = new ServerAutoCleanStatus("v8-ci-clean.timer", true, true, "72h", "*-*-* 06,18:00:00 Europe/Moscow", "2026-12-08 18:00:00");
        await RunWithBinaryUpdateViewAsync(
            inspectErrorOnOpen: null,
            autoCleanEnsureResult: expectedClean,
            configureForm: _ => { },
            assertOutcome: (view, _, _, v8CiDetail) =>
            {
                Assert.Contains(expectedClean.Description, string.Concat(v8CiDetail.Inlines.OfType<Run>().Select(r => r.Text)));

                typeof(ServersView).GetMethod("DisconnectCore", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, null);
                var profile = new ServerProfile { Name = "srv", Host = "127.0.0.1", Port = 22, Username = "ci" };
                typeof(ServersView).GetField("ssh", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, new ServerSsh(profile));
                typeof(ServersView).GetField("inspection", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(view, new ServerInspection(ServerDockerStatus.Running, "28.2.2", "v8-ci 0.1.24", "Ubuntu 24.04", false, null));
                typeof(ServersView).GetMethod("ShowCard", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(view, null);

                var panel = Assert.IsType<StackPanel>(view.FindName("ContentPanel"));
                var refreshedDetail = FindV8CiDetail(panel);
                Assert.DoesNotContain(expectedClean.Description, refreshedDetail.Text);
                Assert.DoesNotContain(refreshedDetail.Inlines.OfType<Run>(), r => r.Text.Contains("Автоочистка"));
            });
    }

    private static async Task RunWithBinaryUpdateViewAsync(
        string? inspectErrorOnOpen,
        ServerAutoCleanStatus? autoCleanEnsureResult,
        Action<StackPanel> configureForm,
        Action<ServersView, BinaryUpdateFixtureSsh, TextBlock, TextBlock> assertOutcome)
    {
        var root = Directory.CreateTempSubdirectory("server-maint-view-").FullName;
        try
        {
            await Sta.RunAsync(async () =>
            {
                var repoDir = Path.Combine(root, "repo");
                Directory.CreateDirectory(repoDir);
                await File.WriteAllTextAsync(Path.Combine(repoDir, "v8ci.yaml"), "version: 2\npipelines: {ci: []}\n");
                using var binary = new LocalBinary(Path.Combine(root, "bin"));
                binary.WriteChecksum();

                var shell = new ShellViewModel(environmentRoot: Path.Combine(root, "env"));
                try
                {
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(repoDir), default));
                    var store = new ServerProfileStore(Path.Combine(root, "servers"));
                    var baseProfile = new ServerProfile { Name = "srv", Host = "127.0.0.1", Port = 22, Username = "ci" };
                    store.Save([baseProfile]);
                    var profile = store.Load(LocalProjectKey.From(shell.Documents!)).Single();

                    var view = new ServersView { DataContext = shell };
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/v8-ci_gui;component/Theme/Colors.xaml", UriKind.Relative) });
                    typeof(ServersView).GetField("store", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, store);
                    typeof(ServersView).GetField("selected", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, profile);
                    typeof(ServersView).GetField("ssh", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, new ServerSsh(profile));
                    typeof(ServersView).GetField("inspection", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(view, new ServerInspection(ServerDockerStatus.Running, "28.2.2", "v8-ci 0.1.23", "Ubuntu 24.04", false, null));

                    var ssh = new BinaryUpdateFixtureSsh(inspectErrorOnOpen, autoCleanEnsureResult);
                    var show = typeof(ServersView).GetMethod("ShowBinaryUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    await (Task)show.Invoke(view, [profile, ssh, CancellationToken.None])!;

                    var panel = Assert.IsType<StackPanel>(view.FindName("ContentPanel"));
                    var fileBox = panel.Children.OfType<DockPanel>().SelectMany(d => d.Children.OfType<TextBox>()).First();
                    fileBox.Text = binary.Path;
                    configureForm(panel);

                    var installButton = CurrentPcServersViewTests.Walk(panel).OfType<Button>().Single(b => Equals(b.Content, "Установить и проверить"));
                    installButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    while (!view.IsEnabled)
                        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                    var statusText = Assert.IsType<TextBlock>(view.FindName("StatusText"));
                    var v8CiDetail = FindV8CiDetail(panel);
                    assertOutcome(view, ssh, statusText, v8CiDetail);
                }
                finally { shell.DisposeOperations(); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private static TextBlock FindV8CiDetail(StackPanel contentPanel)
    {
        var heading = CurrentPcServersViewTests.Walk(contentPanel).OfType<TextBlock>().Single(t => t.Text == "v8-ci");
        var stack = Assert.IsType<StackPanel>(heading.Parent);
        return stack.Children.OfType<TextBlock>().ElementAt(1);
    }

    private sealed class LocalBinary : IDisposable
    {
        private readonly string directory;
        public LocalBinary(string directory)
        {
            this.directory = directory;
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, "v8-ci");
            var elf = new byte[64];
            new byte[] { 0x7f, 0x45, 0x4c, 0x46, 2, 1, 1 }.CopyTo(elf, 0);
            elf[16] = 2;
            elf[18] = 62;
            File.WriteAllBytes(Path, elf);
        }
        public string Path { get; }
        public void WriteChecksum() => File.WriteAllText(Path + ".sha256",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path))) + "  v8-ci\n");
        public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private sealed class BinaryUpdateFixtureSsh(string? inspectErrorOnOpen, ServerAutoCleanStatus? autoCleanEnsureResult) : IServerSsh
    {
        private bool deployed;
        public int AutoCleanInspectCalls { get; private set; }
        public int AutoCleanSetupCalls { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            if (standardInput?.Contains("# inspect-auto-clean") == true)
            {
                AutoCleanInspectCalls++;
                if (AutoCleanInspectCalls == 1 && inspectErrorOnOpen is not null)
                    return Task.FromResult(new ServerCommandResult(1, "", inspectErrorOnOpen));
                return Task.FromResult(new ServerCommandResult(0, "[]", ""));
            }
            if (standardInput?.Contains("# read-auto-clean-policy") == true)
            {
                AutoCleanSetupCalls++;
                return autoCleanEnsureResult is not null
                    ? Task.FromResult(new ServerCommandResult(44, "", ""))
                    : Task.FromResult(new ServerCommandResult(1, "", "permission denied"));
            }
            if (standardInput?.Contains("worker=") == true)
            {
                AutoCleanSetupCalls++;
                return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(autoCleanEnsureResult), ""));
            }
            if (command.Contains("uname -s")) return Task.FromResult(new ServerCommandResult(0, "Linux x86_64", ""));
            if (command.Contains("docker version")) return Task.FromResult(new ServerCommandResult(0, "28.2.2", ""));
            if (command.Contains("--version")) return Task.FromResult(new ServerCommandResult(0, deployed ? "v8-ci 0.1.24" : "v8-ci 0.1.23", ""));
            if (command.Contains("VERSION_CODENAME")) return Task.FromResult(new ServerCommandResult(0, "ubuntu\nnoble\nUbuntu 24.04", ""));
            if (command.Contains("mktemp -d")) return Task.FromResult(new ServerCommandResult(0, "/usr/local/bin/.v8-ci-install.test", ""));
            if (standardInput?.StartsWith("bin=") == true)
            {
                deployed = true;
                return Task.FromResult(new ServerCommandResult(0, "v8-ci 0.1.24", ""));
            }
            if (command.Contains("rm -f")) return Task.FromResult(new ServerCommandResult(0, "", ""));
            throw new InvalidOperationException("Unexpected command: " + command);
        }

        public Task UploadAsync(Stream source, string path, CancellationToken ct) => Task.CompletedTask;
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class InspectSsh(ServerAutoCleanStatus status) : IServerSsh
    {
        public int Calls { get; private set; }
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null, TimeSpan? timeout = null)
        {
            Assert.Contains("# inspect-auto-clean", standardInput);
            Calls++;
            return Task.FromResult(new ServerCommandResult(0, JsonSerializer.Serialize(new[] { status }), ""));
        }
        public Task UploadAsync(Stream source, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
