using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal static class ServerUninstallVerification
{
    internal sealed record Result(bool Complete, Resource[] Remaining);

    internal static Result Verify(UninstallPlan before, Inventory? after)
    {
        if (after is null || !after.Local || after.Errors.Length != 0 ||
            before.Source.HostKey != after.HostKey || before.Source.EngineId != after.EngineId)
            return new(false, before.Remove);

        var expected = before.Remove.Select(item => (item.Kind, item.Id)).ToHashSet();
        var remaining = after.Items.Where(item => expected.Contains((item.Kind, item.Id))).ToArray();
        return new(before.Blockers.Length == 0 && before.Remove.Length != 0 && remaining.Length == 0, remaining);
    }
}
