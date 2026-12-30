using V8Ci.Gui.Servers;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Tests;

public sealed class UninstallVerificationTests
{
    private static readonly Resource Installed = new("timer", "v8-ci-clean.timer", "evidence", [], null);
    private static Inventory Inventory(params Resource[] items) => new("host", "engine", true, ["/srv/v8-ci"], items, []);

    [Fact]
    public void SuccessfulCommandRequiresFreshCompleteInventory()
    {
        var before = Build(Inventory(Installed));
        Assert.False(ServerUninstallVerification.Verify(before, null).Complete);
        Assert.False(ServerUninstallVerification.Verify(before, Inventory() with { Local = false }).Complete);
        Assert.False(ServerUninstallVerification.Verify(before, Inventory() with { Errors = ["lost page"] }).Complete);
        Assert.False(ServerUninstallVerification.Verify(before, Inventory() with { EngineId = "other" }).Complete);
        Assert.True(ServerUninstallVerification.Verify(before, Inventory()).Complete);
        Assert.False(ServerUninstallVerification.Verify(Build(Inventory()), Inventory()).Complete);
    }

    [Fact]
    public void RemainingOrReplacedResourceIsReported()
    {
        var before = Build(Inventory(Installed));
        var after = Inventory(Installed with { Evidence = "other", KeepReason = "changed" });
        var result = ServerUninstallVerification.Verify(before, after);
        Assert.False(result.Complete);
        Assert.Equal(Installed.Id, Assert.Single(result.Remaining).Id);
    }
}
