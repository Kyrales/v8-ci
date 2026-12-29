using V8Ci.Gui.Servers;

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
}
