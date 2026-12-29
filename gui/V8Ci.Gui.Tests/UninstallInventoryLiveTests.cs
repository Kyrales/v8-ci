using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class UninstallInventoryLiveTests
{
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
            var view = new ServersView();
            var owner = new Window { Content = view, Width = 480, Height = 420, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var open = typeof(ServersView).GetMethod("DiscoverInstallationAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await CheckWindow(profile, "Установка v8-ci уже настроена.");
                await CheckWindow(profile with { BinaryPath = "/opt/v8-ci-test-missing/v8-ci" },
                    "Найдена установка v8-ci.");

                async Task CheckWindow(ServerProfile candidate, string expected)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    var observer = ObserveWindowAsync(expected, timeout.Token);
                    await (Task)open.Invoke(view, [candidate, ssh, timeout.Token, (Func<bool>)(() => false)])!;
                    await observer;
                }

                async Task ObserveWindowAsync(string expected, CancellationToken ct)
                {
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var modal = owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible);
                            if (modal?.Content is ScrollViewer { Content: StackPanel panel } &&
                                panel.Children.OfType<TextBlock>().Any(label => label.Text == expected))
                                return;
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
        });
    }
}
