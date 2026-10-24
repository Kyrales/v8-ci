using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Tests;

public sealed class DockerRecoveryAcceptanceTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DetachVerifiedStoppedOperationWithRealDocker()
    {
        // Explicit opt-in only after checking Docker's background build and processes.
        if (Environment.GetEnvironmentVariable("V8CI_VERIFIED_STOPPED_OPERATION") is not { } value) return;
        var id = Guid.Parse(value);
        using var registry = new OperationRegistry();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        Assert.True(await new ComponentBuildRecovery(registry).RestorePreviousTargetAsync(id,
            _ => throw new InvalidOperationException("This check must not change the target image."), deadline.Token));
        registry.Detach(id);
        Assert.DoesNotContain(registry.Active, operation => operation.Id == id);
        Assert.Equal(OperationState.Detached, registry.Records.Single(operation => operation.Id == id).State);
    }
}
