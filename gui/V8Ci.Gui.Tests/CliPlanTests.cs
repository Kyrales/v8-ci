using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Tests;

public sealed class CliPlanTests
{
    [Fact]
    public void PlanPresentationMasksOperationSecrets()
    {
        const string secret = "private-canary";
        var plan = CliPlan.Parse("""
            {"nodes":[{"id":"private-canary","ordinal":0,"step":{"type":"built-in","kind":"private-canary"},
            "dependencies":[{"artifact":{"producer":"private-canary"}}]}]}
            """, [secret]);
        var stage = Assert.Single(plan);
        Assert.DoesNotContain(secret, stage.Id + stage.Name + stage.Dependencies);
        Assert.Contains("[скрыто]", stage.Id);
    }
}
