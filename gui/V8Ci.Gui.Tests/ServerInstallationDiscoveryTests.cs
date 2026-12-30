using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerInstallationDiscoveryTests
{
    [Fact]
    public async Task DiscoveryAppearsInCollapsedManagementSection()
    {
        await Sta.RunAsync(() =>
        {
            var view = new ServersView();
            foreach (var name in new[] { "Colors", "Controls" })
                view.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"/v8-ci_gui;component/Theme/{name}.xaml", UriKind.Relative)
                });
            var window = new Window { Content = view, Width = 900, Height = 600, ShowInTaskbar = false };
            window.Show();
            try
            {
                CheckManagement();
            }
            finally { window.Close(); }
            return Task.CompletedTask;

            void CheckManagement()
            {
                var ssh = new DiscoverySsh("{}");
                typeof(ServersView).GetMethod("AppendServerManagement", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(view, [new ServerProfile(), ssh, CancellationToken.None, (Func<bool>)(() => false)]);
                var panel = Assert.IsType<StackPanel>(view.FindName("ContentPanel"));
                var menu = Assert.Single(panel.Children.OfType<Expander>());
                Assert.Equal("Управление", menu.Header);
                Assert.False(menu.IsExpanded);
                var actions = Assert.IsAssignableFrom<Panel>(menu.Content);
                Assert.Equal(24, actions.Margin.Left);
                var buttons = actions.Children.OfType<Panel>()
                    .SelectMany(row => row.Children.OfType<Button>()).ToArray();
                Assert.Equal(4, buttons.Length);
                var button = buttons[0];
                Assert.Equal("Обнаружить существующую установку v8-ci", button.Content);
                Assert.Equal("Обновить пакеты на сервере", buttons[1].Content);
                Assert.Equal("Перезагрузить сервер", buttons[2].Content);
                Assert.Equal("Удалить v8-ci с сервера", buttons[3].Content);
                menu.IsExpanded = true;
                window.UpdateLayout();
                for (var i = 0; i < buttons.Length; i++)
                {
                    var label = Assert.Single(Labels(buttons[i]));
                    Assert.Equal(buttons[i].Content, label.Text);
                    var expected = (SolidColorBrush)view.FindResource(i == 0 ? "TextBrush" : "ErrorBrush");
                    Assert.Equal(expected.Color, Assert.IsType<SolidColorBrush>(label.Foreground).Color);
                }
                Assert.Equal(0, ssh.Reads);
            }
        });

        static IEnumerable<TextBlock> Labels(DependencyObject parent)
        {
            if (parent is TextBlock label)
                yield return label;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                foreach (var child in Labels(VisualTreeHelper.GetChild(parent, i)))
                    yield return child;
        }
    }

    [Fact]
    public void SavingDiscoveredPathsPreservesOtherFieldsAndRejectsStalePaths()
    {
        var root = Directory.CreateTempSubdirectory("v8ci-profile-");
        try
        {
            var store = new ServerProfileStore(root.FullName);
            var original = new ServerProfile { Host = "example.test", Name = "Initial" };
            store.Save([original]);
            store.Save([original with { Name = "Edited in another window" }]);
            var paths = new ServerInstallationDiscovery.InstallationPaths("/opt/tools/v8-ci", "/opt/state", "/opt/policy.yaml");
            store.SaveDiscoveredPaths(original, paths);
            var saved = Assert.Single(store.Load());
            Assert.Equal("Edited in another window", saved.Name);
            Assert.Equal(paths.BinaryPath, saved.BinaryPath);
            Assert.Equal(paths.StateRoot, saved.StateRoot);
            Assert.Equal(paths.PolicyPath, saved.PolicyPath);
            Assert.Throws<IOException>(() => store.SaveDiscoveredPaths(original, paths with { StateRoot = "/other" }));
            Assert.Equal(paths.StateRoot, Assert.Single(store.Load()).StateRoot);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task SeparatesCurrentAndAlternativeInstallationsWithoutWriting()
    {
        var ssh = new DiscoverySsh("""
            {"Candidates":[
              {"BinaryPath":"/usr/local/bin/v8-ci","PolicyPath":"/srv/v8-ci/policy.yaml","Policy":"continuation: { managed_state_roots: { primary: /srv/v8-ci } }"},
              {"BinaryPath":"/opt/v8-ci","PolicyPath":"/opt/ci/policy.yaml","Policy":"continuation: { managed_state_roots: { primary: /opt/ci } }"},
              {"BinaryPath":"/tmp/v8-ci","PolicyPath":"/tmp/policy.yaml","Policy":"continuation: { managed_state_roots: { a: /a, b: /b } }"}
            ],"Issues":[]}
            """);
        var result = await ServerInstallationDiscovery.DiscoverAsync(new ServerProfile(), ssh, default);
        Assert.Equal("/srv/v8-ci", result.Current?.StateRoot);
        Assert.Equal("/opt/ci", Assert.Single(result.Alternatives).StateRoot);
        Assert.NotEmpty(result.Issues);
        Assert.Equal(1, ssh.Reads);
    }

    [Fact]
    public async Task IncompleteReplyDoesNotOfferProfileChanges()
    {
        var result = await ServerInstallationDiscovery.DiscoverAsync(new ServerProfile(),
            new DiscoverySsh("""{"Candidates":null,"Issues":[]}"""), default);
        Assert.Null(result.Current);
        Assert.Empty(result.Alternatives);
        Assert.NotEmpty(result.Issues);
    }

    private sealed class DiscoverySsh(string response) : IServerSsh
    {
        public int Reads { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            Assert.StartsWith("python3 - ", command);
            Assert.NotNull(standardInput);
            Reads++;
            return Task.FromResult(new ServerCommandResult(0, response, ""));
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
