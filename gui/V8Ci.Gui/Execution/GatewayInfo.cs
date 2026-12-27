using System.Text.Json;

namespace V8Ci.Gui.Execution;

public sealed record GatewayInfo(string Phase, string? Name, IReadOnlyList<string> Inputs, IReadOnlyList<string> Checked,
    IReadOnlyList<string> Yes, IReadOnlyList<string> No)
{
    internal static GatewayInfo Read(JsonElement step)
    {
        var phase = step.GetProperty("phase").GetString();
        if (phase is not ("prepare" or "checks" or "result")) throw new JsonException();
        var name = step.TryGetProperty("name", out var label) ? label.GetString() : null;
        if (name is not null && (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))) throw new JsonException();
        var inputs = Ids(step.GetProperty("inputs")); var selected = Ids(step.GetProperty("checked"));
        var yes = Ids(step.GetProperty("yes")); var no = Ids(step.GetProperty("no"));
        if (inputs.Length == 0 || selected.Length == 0 || selected.Except(inputs).Any() ||
            yes.Length + no.Length == 0 || yes.Intersect(no).Any()) throw new JsonException();
        return new(phase, name, inputs, selected, yes, no);
    }

    internal static string Id(string? id) => id is { Length: > 0 and <= 256 } &&
        id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_') ? id : throw new JsonException();

    internal static string[] Ids(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 4096) throw new JsonException();
        var ids = array.EnumerateArray().Select(value => Id(value.GetString())).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw new JsonException();
        return ids;
    }
}

public sealed record GatewayRoute(string Controller, string Branch);

public sealed record GatewayResult(string Branch, IReadOnlyDictionary<string, string> Inputs, IReadOnlyList<string> Targets)
{
    internal static GatewayResult? Read(JsonElement run, string id, string state)
    {
        if (state != "succeeded" || !run.TryGetProperty("gateway_decisions", out var decisions) ||
            !decisions.TryGetProperty(id, out var decision)) return null;
        var branch = decision.GetProperty("branch").GetString();
        if (branch is not ("yes" or "no")) throw new JsonException();
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in decision.GetProperty("inputs").EnumerateObject())
        {
            var outcome = item.Value.GetString();
            if (inputs.Count >= 4096 || outcome is not ("succeeded" or "test-failed" or "infra-failed" or "skipped" or "cancelled"))
                throw new JsonException();
            inputs.Add(GatewayInfo.Id(item.Name), outcome);
        }
        if (inputs.Count == 0) throw new JsonException();
        return new(branch, inputs, GatewayInfo.Ids(decision.GetProperty("targets")));
    }

    internal void Validate(GatewayInfo gate)
    {
        var expected = gate.Checked.All(id => Inputs.GetValueOrDefault(id) == "succeeded") ? "yes" : "no";
        if (!Inputs.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(gate.Inputs) ||
            Branch != expected || !Targets.SequenceEqual(Branch == "yes" ? gate.Yes : gate.No)) throw new JsonException();
    }
}

internal static class GatewayContinuationDrawing
{
    internal static string? Find(
        string controller, IReadOnlyList<string> targets, IEnumerable<string> ordered,
        IReadOnlyDictionary<string, IReadOnlyList<string>> dependencies, Func<string, bool> isCommon)
    {
        if (targets.Count == 0) return null;
        var children = dependencies.SelectMany(item => item.Value.Select(parent => (Parent: parent, Child: item.Key)))
            .ToLookup(edge => edge.Parent, edge => edge.Child, StringComparer.Ordinal);
        var visited = targets.ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(targets);
        while (pending.TryDequeue(out var id))
            foreach (var child in children[id])
                if (visited.Add(child)) pending.Enqueue(child);
        return ordered.FirstOrDefault(id => id != controller && visited.Contains(id) &&
            !targets.Contains(id) && isCommon(id));
    }
}
