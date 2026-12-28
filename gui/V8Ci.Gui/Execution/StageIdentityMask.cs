namespace V8Ci.Gui.Execution;

internal sealed class StageIdentityMask
{
    private readonly string[] secrets;
    private readonly Dictionary<string, string> ids = new(StringComparer.Ordinal);

    internal StageIdentityMask(IEnumerable<string> sourceIds, IEnumerable<string> sensitiveValues)
    {
        secrets = sensitiveValues.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        if (secrets.Length == 0) return;
        var candidates = sourceIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(id => (Id: id, Masked: Text(id))).ToArray();
        var reserved = candidates.Select(item => item.Masked).ToHashSet(StringComparer.Ordinal);
        foreach (var group in candidates.GroupBy(item => item.Masked, StringComparer.Ordinal))
        {
            var suffix = 1;
            foreach (var item in group.OrderByDescending(item => item.Id == item.Masked))
            {
                var alias = item.Masked;
                if (suffix == 1) suffix++;
                else
                {
                    do { alias = $"{item.Masked} ({suffix++})"; }
                    while (!reserved.Add(alias));
                }
                ids.Add(item.Id, alias);
            }
        }
    }

    internal string Text(string value)
    {
        foreach (var secret in secrets) value = value.Replace(secret, "[скрыто]", StringComparison.Ordinal);
        return value;
    }

    internal string Id(string value) => ids.TryGetValue(value, out var alias) ? alias : Text(value);

    internal GatewayInfo? Gateway(GatewayInfo? gate) => gate is null || secrets.Length == 0 ? gate : gate with
    {
        Name = gate.Name is { } name ? Text(name) : null,
        Inputs = gate.Inputs.Select(Id).ToArray(),
        Checked = gate.Checked.Select(Id).ToArray(),
        Yes = gate.Yes.Select(Id).ToArray(),
        No = gate.No.Select(Id).ToArray()
    };

    internal GatewayResult? Decision(GatewayResult? result) => result is null || secrets.Length == 0 ? result : result with
    {
        Inputs = result.Inputs.ToDictionary(input => Id(input.Key), input => input.Value, StringComparer.Ordinal),
        Targets = result.Targets.Select(Id).ToArray()
    };

    internal PlannedStage Stage(PlannedStage stage) => secrets.Length == 0 ? stage : stage with
    {
        Id = Id(stage.Id),
        Name = stage.Gateway is { Name: null } ? Id(stage.Id) : Text(stage.Name),
        Dependencies = Text(stage.Dependencies),
        PredecessorIds = stage.PredecessorIds.Select(Id).ToArray(),
        RequiredIds = stage.RequiredIds.Select(Id).ToArray(),
        Gateway = Gateway(stage.Gateway),
        Route = stage.Route is { } route ? route with { Controller = Id(route.Controller) } : null,
        Database = stage.Database is { } database ? Text(database) : null,
        IncludeTags = stage.IncludeTags.Select(Text).ToArray(),
        ExcludeTags = stage.ExcludeTags.Select(Text).ToArray()
    };
}
