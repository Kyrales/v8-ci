using V8Ci.Gui.Servers;
using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Tests;

public sealed class UninstallPlanTests
{
    private static Resource Owned(string id, params string[] dependencies) =>
        new("image", id, "confirmed-id:" + id, dependencies, null);

    private static Inventory Scan(params Resource[] items) =>
        new("pinned-host", "docker-engine", true, ["/srv/v8-ci", "/opt/ci"], items, []);

    [Fact]
    public void RejectRemoteOrIncomplete()
    {
        var scan = Scan(Owned("image-a"));
        foreach (var invalid in new[]
        {
            scan with { Local = false },
            scan with { Errors = ["Permission denied"] },
            scan with { EngineId = "" },
            scan with { HostKey = "" }
        })
        {
            var plan = Build(invalid);
            Assert.NotEmpty(plan.Blockers);
            Assert.Empty(plan.Remove);
        }
    }

    [Fact]
    public void ProtectionWinsForDuplicateAndItsDependencies()
    {
        var original = Owned("image-a");
        var protectedCopy = original with { KeepReason = "Used by another application", Dependencies = ["layer-b"] };
        var plan = Build(Scan(original, protectedCopy, Owned("layer-b", "layer-c"), Owned("layer-c"), Owned("independent")));
        Assert.Equal("independent", Assert.Single(plan.Remove).Id);
        Assert.Equal(3, plan.Keep.Length);
        Assert.Equal("Used by another application", plan.Keep.Single(item => item.Id == "image-a").KeepReason);
    }

    [Fact]
    public void StablePreviewDetectsReplacedObject()
    {
        var a = Owned("image-a", "layer-b", "layer-c");
        var b = Owned("image-b");
        var scan = Scan(a, b);
        var original = Build(scan);
        Assert.Equal(original.Fingerprint, Build(scan with
        {
            Roots = ["/opt/ci", "/srv/v8-ci"],
            Items = [b, a with { Dependencies = ["layer-c", "layer-b"] }]
        }).Fingerprint);
        Assert.NotEqual(original.Fingerprint, Build(Scan(a, Owned("replacement"))).Fingerprint);
        Assert.NotEqual(original.Fingerprint, Build(scan with { EngineId = "different-engine" }).Fingerprint);
        Assert.NotEqual(original.Fingerprint, Build(Scan(a, b with { Evidence = "replaced-at-same-path" })).Fingerprint);
    }

    [Fact]
    public void UnconfirmedResourcesArePreserved()
    {
        var plan = Build(Scan(Owned("unproven") with { Evidence = "", KeepReason = " " }));
        Assert.Empty(plan.Remove);
        Assert.NotNull(Assert.Single(plan.Keep).KeepReason);
    }

    [Fact]
    public void ProtectedChildAlsoProtectsItsParent()
    {
        var parent = new Resource("path", "/srv/v8-ci/data", "managed", [], null);
        var child = new Resource("path", "/srv/v8-ci/data/foreign", "", [], "Other application");
        var sibling = new Resource("path", "/srv/v8-ci/data-other", "managed", [], null);
        var plan = Build(Scan(parent, child, sibling));
        Assert.Equal(sibling.Id, Assert.Single(plan.Remove).Id);
        Assert.Contains(plan.Keep, item => item.Id == parent.Id);
    }
}
