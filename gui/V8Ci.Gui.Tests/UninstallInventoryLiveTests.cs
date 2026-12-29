using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class UninstallInventoryLiveTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ScannerRemovalPreservesOtherResourcesOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var service = new ServerUninstall(profile, ssh);
        var before = await service.PreviewAsync(ct);
        Assert.Empty(before.Blockers);
        var scanner = Assert.Single(before.Remove);
        Assert.StartsWith(ServerUninstall.ScannerEvidencePrefix, scanner.Evidence);
        Assert.Contains(before.Keep, item => item.Kind == "timer");
        var result = await service.ExecuteAsync(before, ct);
        Assert.True(result.Verified);
        Assert.Equal(scanner.Id, Assert.Single(result.Removed));
        Assert.All(before.Keep, item => Assert.Contains(result.Preserved,
            kept => kept.Kind == item.Kind && kept.Id == item.Id));
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ConfirmsScannerRemovalThroughBothPromptsOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var fixture = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test "$(id -u)" = 0
            test -z "$(docker image ls --quiet --filter reference=sonarsource/sonar-scanner-cli:latest)"
            test -f /run/v8-ci-maintenance.lock
            test -f /srv/v8-ci/locks/scanners/sonarsource/sonar-scanner-cli/latest.lock
            target=$(mktemp -d /srv/v8-ci/ci-image-builds/.uninstall-acceptance-XXXXXXXX)
            id=$(tar -c --files-from /dev/null | docker image import - sonarsource/sonar-scanner-cli:latest)
            printf '{"Reference":"sonarsource/sonar-scanner-cli:latest","ImageId":"%s","ManifestDigest":"%s"}\n' "$id" "$id" >"$target/scanner-installed.json"
            printf '%s\n' "$target"
            """, ct);
        Assert.Equal(0, fixture.ExitCode);
        var service = new ServerUninstall(profile, ssh);
        var before = await service.PreviewAsync(ct);
        var scanner = Assert.Single(before.Remove);
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var type = typeof(ServersView);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                type.GetField("selected", flags)!.SetValue(view, profile);
                type.GetField("ssh", flags)!.SetValue(view, ssh);
                var open = type.GetMethod("UninstallAsync", flags)!;
                var observer = ObserveAsync();
                await (Task)open.Invoke(view, [profile, ssh, ct])!;
                await observer;

                async Task ObserveAsync()
                {
                    var first = false;
                    var second = false;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                            is { Content: ScrollViewer { Content: StackPanel panel } } modal)
                        {
                            var buttons = panel.Children.OfType<Panel>()
                                .SelectMany(row => row.Children.OfType<Button>()).ToArray();
                            if (!first && buttons.FirstOrDefault(b => Equals(b.Content, "Удалить подтверждённое")) is { } preview)
                            {
                                first = true;
                                Assert.Contains(panel.Children.OfType<TextBlock>(), item => item.Text.Contains(scanner.Id));
                                Assert.False(preview.IsDefault);
                                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (first && !second && buttons.FirstOrDefault(b => Equals(b.Content, "Да, удалить")) is { } confirm)
                            {
                                var stillPresent = await service.PreviewAsync(ct);
                                Assert.Contains(stillPresent.Remove, item => item.Id == scanner.Id);
                                Assert.False(confirm.IsDefault);
                                second = true;
                                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (buttons.Any(button => Equals(button.Content, "Закрыть")))
                            {
                                modal.Close();
                                Assert.True(first && second);
                                Assert.Contains(panel.Children.OfType<TextBlock>(),
                                    item => item.Text.StartsWith("Подтверждённое удаление проверено.", StringComparison.Ordinal));
                                return;
                            }
                        }
                        await Task.Delay(50, ct);
                    }
                }
            }
            finally { owner.Close(); }
        });
        var after = await service.PreviewAsync(ct);
        Assert.True(ServerUninstallVerification.Verify(before, after.Source).Complete);
        Assert.All(before.Keep, item => Assert.Contains(after.Keep,
            kept => kept.Kind == item.Kind && kept.Id == item.Id));
        var path = fixture.Output.Trim();
        Assert.StartsWith("/srv/v8-ci/ci-image-builds/.uninstall-acceptance-", path);
        var clean = await ssh.RunAsync("rm -- " + ServerSsh.Quote(path + "/scanner-installed.json")
            + " && rmdir -- " + ServerSsh.Quote(path), ct);
        Assert.Equal(0, clean.ExitCode);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ReadInventoryThroughPinnedSsh()
    {
        var (profile, ssh) = OpenProfile();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var inventory = await new ServerUninstallInventory(profile, ssh).ReadAsync(timeout.Token);
        Assert.Empty(inventory.Errors);
        Assert.True(inventory.Local);
        Assert.False(string.IsNullOrWhiteSpace(inventory.EngineId));
        Assert.Contains(inventory.Items, item => item.Kind == "timer" && item.Id == "v8-ci-clean.timer");
        Assert.Contains(inventory.Items, item => item.Kind == "timer" && item.Id == "v8-ci-direct-clean.timer");
        Assert.Contains(inventory.Items, item => item.Kind == "image");
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DiscoversCurrentAndUnsavedInstallationThroughPinnedSsh()
    {
        var (profile, ssh) = OpenProfile();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var found = await ServerInstallationDiscovery.DiscoverAsync(profile, ssh, timeout.Token);
        Assert.NotNull(found.Current);
        var changed = profile with { BinaryPath = "/opt/v8-ci-test-missing/v8-ci" };
        var offer = await ServerInstallationDiscovery.DiscoverAsync(changed, ssh, timeout.Token);
        Assert.Null(offer.Current);
        Assert.Contains(found.Current, offer.Alternatives);

        var directory = Directory.CreateTempSubdirectory("v8ci-discovery-live-");
        try
        {
            var copy = new ServerProfileStore(directory.FullName);
            copy.Save([changed]);
            copy.SaveDiscoveredPaths(changed, found.Current);
            var saved = Assert.Single(copy.Load());
            var after = await ServerInstallationDiscovery.DiscoverAsync(saved, ssh, timeout.Token);
            Assert.Equal(found.Current, after.Current);
            Assert.Equal(profile.BinaryPath, Assert.Single(new ServerProfileStore().Load(),
                item => item.Id == profile.Id).BinaryPath);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static (ServerProfile, ServerSsh) OpenProfile()
    {
        var host = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_HOST")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_HOST to the test server.");
        var fingerprint = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_FINGERPRINT")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_FINGERPRINT from the trusted host.");
        Assert.False(string.IsNullOrWhiteSpace(host));
        Assert.False(string.IsNullOrWhiteSpace(fingerprint));

        var store = new ServerProfileStore();
        var profile = Assert.Single(store.Load(), item => item.Host == host);
        Assert.Equal(fingerprint, profile.HostKeyFingerprint);
        return (profile, new ServerSsh(profile, store));
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DiscoveryWindowShowsCurrentAndAllowsClosingAlternative()
    {
        var (profile, ssh) = OpenProfile();
        await Sta.RunAsync(async () =>
        {
            using var storage = new TemporaryProfileStorage();
            var alternative = profile with { BinaryPath = "/opt/v8-ci-test-missing/v8-ci" };
            storage.Store.Save([alternative]);
            var view = new ServersView { DataContext = new ShellViewModel(environmentRoot: storage.Root.FullName) };
            SetField("store", storage.Store);
            var owner = new Window { Content = view, Width = 480, Height = 420, ShowInTaskbar = false };
            owner.Show();
            SetField("selected", alternative);
            SetField("ssh", ssh);
            try
            {
                var open = typeof(ServersView).GetMethod("DiscoverInstallationAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await CheckWindow(profile, "Установка v8-ci уже настроена.");
                await CheckWindow(alternative, "Найдена установка v8-ci.");
                Assert.Equal(alternative.BinaryPath, Assert.Single(storage.Store.Load()).BinaryPath);
                await CheckWindow(alternative, "Пути установки сохранены в профиле.", save: true);
                Assert.Equal(profile.BinaryPath, Assert.Single(storage.Store.Load()).BinaryPath);
                Assert.Equal(profile.BinaryPath, Assert.Single(new ServerProfileStore().Load(),
                    item => item.Id == profile.Id).BinaryPath);

                async Task CheckWindow(ServerProfile candidate, string expected, bool save = false)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    var observer = ObserveWindowAsync(expected, save, timeout.Token);
                    await (Task)open.Invoke(view, [candidate, ssh, timeout.Token, (Func<bool>)(() => false)])!;
                    await observer;
                }

                async Task ObserveWindowAsync(string expected, bool save, CancellationToken ct)
                {
                    var clicked = false;
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var modal = owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible);
                            if (modal?.Content is ScrollViewer { Content: StackPanel panel } &&
                                panel.Children.OfType<TextBlock>().Any(label => label.Text == expected))
                                return;
                            if (save && !clicked && modal?.Content is ScrollViewer { Content: StackPanel content })
                            {
                                var button = content.Children.OfType<Panel>().SelectMany(row => row.Children.OfType<Button>())
                                    .FirstOrDefault(item => Equals(item.Content, "Сохранить пути в профиле"));
                                if (button is not null)
                                {
                                    Assert.True(button.IsEnabled);
                                    clicked = true;
                                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                }
                            }
                            await Task.Delay(50, ct);
                        }
                        ct.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        foreach (var modal in owner.OwnedWindows.OfType<Window>().ToArray())
                            modal.Close();
                    }
                }
            }
            finally { owner.Close(); }

            void SetField(string name, object value) => typeof(ServersView)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, value);
        });
    }

    private sealed class TemporaryProfileStorage : IDisposable
    {
        internal DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("v8ci-discovery-window-");
        internal ServerProfileStore Store => new(Root.FullName);
        public void Dispose() => Root.Delete(recursive: true);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ConfirmPackageUpdateAndRebootOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");

        const string sessionProbe = "awk '$1 == \"btime\" {print $2}' /proc/stat; sed 's/^.*) //' /proc/1/stat | awk '{print $20}'";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(50));
        var ct = limit.Token;
        var before = await SnapshotAsync();
        var binary = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_BINARY")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_BINARY to the candidate Linux release.");
        var stage = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test "$(id -u)" = 0
            containers=$(docker ps -q)
            test -z "$containers"
            test -z "$(ps -C v8-ci,apt,apt-get,dpkg -o comm=)"
            """, ct);
        Assert.Equal(0, stage.ExitCode);
        var install = await new ServerMaintenance(ssh, profile.BinaryPath).InstallV8CiAsync(binary, ct);
        Assert.True(install.Succeeded, install.Error);
        var provision = await ssh.RunAsync("""
            set -eu
            path=/etc/tmpfiles.d/v8-ci-maintenance.conf
            definition='f /run/v8-ci-maintenance.lock 0644 root root -'
            test ! -L "$path"
            test "$(cat "$path")" = "$definition"
            test "$(stat -c '%u:%a:%h' /run/v8-ci-maintenance.lock)" = 0:644:1
            """, ct);
        Assert.Equal(0, provision.ExitCode);
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var type = typeof(ServersView);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                type.GetField("selected", flags)!.SetValue(view, profile);
                type.GetField("ssh", flags)!.SetValue(view, ssh);
                var open = type.GetMethod("RunSystemMaintenanceAsync", flags)!;
                await ExecuteAsync(update: true);
                Assert.Equal(before.Session, (await SnapshotAsync()).Session);
                await ExecuteAsync(update: false);

                async Task ExecuteAsync(bool update)
                {
                    var observer = ObserveAsync(update);
                    await (Task)open.Invoke(view, [profile, ssh, ct, update])!;
                    await observer;
                }

                async Task ObserveAsync(bool update)
                {
                    var confirmed = false;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                            is { Content: StackPanel panel } dialog)
                        {
                            var buttons = panel.Children.OfType<Panel>()
                                .SelectMany(row => row.Children.OfType<Button>()).ToArray();
                            var labels = panel.Children.OfType<TextBlock>().Select(label => label.Text).ToArray();
                            if (!confirmed && buttons.FirstOrDefault(button => Equals(button.Content,
                                    update ? "Продолжить" : "Перезагрузить сервер")) is { } confirm)
                            {
                                confirmed = true;
                                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (confirmed && labels.Contains("Требуется перезагрузка сервера"))
                            {
                                Assert.True(update);
                                dialog.Close();
                                return;
                            }
                            else if (confirmed && labels.Contains("Результат операции"))
                            {
                                dialog.Close();
                                Assert.Contains(labels, label => label.StartsWith(update ? "Пакеты обновлены."
                                    : "Новая загрузка сервера и работа Docker подтверждены.", StringComparison.Ordinal));
                                return;
                            }
                        }
                        await Task.Delay(100, ct);
                    }
                }
            }
            finally { owner.Close(); }
        }, TimeSpan.FromMinutes(52));
        var after = await SnapshotAsync();
        Assert.NotEqual(before.Session, after.Session);
        Assert.False(string.IsNullOrWhiteSpace(after.Packages));

        async Task<(string Session, string Packages)> SnapshotAsync()
        {
            var result = await ssh.RunAsync("set -e; " + sessionProbe +
                "; dpkg-query -W | sha256sum; docker version --format '{{.Server.Version}}'", ct);
            Assert.Equal(0, result.ExitCode);
            var lines = result.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(4, lines.Length);
            return (lines[0] + "." + lines[1], lines[2]);
        }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task CanCancelSystemMaintenanceOnPinnedServer()
    {
        var (profile, ssh) = OpenProfile();
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var open = typeof(ServersView).GetMethod("RunSystemMaintenanceAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (var update in new[] { true, false })
                {
                    var observer = CancelDialogAsync(update);
                    await (Task)open.Invoke(view, [profile, ssh, CancellationToken.None, update])!;
                    await observer;
                }

                async Task CancelDialogAsync(bool update)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try
                    {
                        while (true)
                        {
                            if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                                is { Content: StackPanel panel } dialog
                                && panel.Children.OfType<Panel>().SelectMany(row => row.Children.OfType<Button>())
                                    .FirstOrDefault(button => button.IsCancel) is { } cancel)
                            {
                                Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text ==
                                    (update ? "Обновить пакеты на сервере?" : "Перезагрузить сервер?"));
                                Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text.Contains(profile.Host));
                                Assert.Empty(panel.Children.OfType<ProgressBar>());
                                Assert.True(cancel.IsCancel);
                                dialog.Close();
                                return;
                            }
                            await Task.Delay(50, timeout.Token);
                        }
                    }
                    finally
                    {
                        foreach (var dialog in owner.OwnedWindows.OfType<Window>().ToArray())
                            dialog.Close();
                    }
                }
            }
            finally { owner.Close(); }
        });
    }
}
