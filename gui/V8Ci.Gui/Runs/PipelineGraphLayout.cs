using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record PipelineGraphNode(string Id, string Name, IReadOnlyList<string> SourceIds, int Layer, int Row);
public sealed record PipelineGraphEdge(string SourceId, string TargetId);
public sealed record PipelineGraphModel(IReadOnlyList<PipelineGraphNode> Nodes, IReadOnlyList<PipelineGraphEdge> Edges);

public static class PipelineGraphLayout
{
    public static PipelineGraphModel Build(IReadOnlyList<PlannedStage> stages, bool expandedVa)
    {
        var groups = stages.Where(s => s.VaGroupIndex is not null || s.IsVaBarrier).ToArray();
        var collapsed = !expandedVa && groups.Length > 0;
        string Map(string id) => collapsed && groups.Any(s => s.Id == id) ? "v8.test.va" : id;
        var source = stages.GroupBy(s => Map(s.Id)).Select(g => new {
            Id = g.Key, Name = collapsed && g.Key == "v8.test.va" ? "Vanessa Automation" : g.First().Name,
            Sources = g.Select(s => s.Id).ToArray(), Order = g.Min(s => s.Order)
        }).OrderBy(s => s.Order).ToArray();
        var ids = source.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var edges = stages.SelectMany(s => s.PredecessorIds.Select(p => new PipelineGraphEdge(Map(p), Map(s.Id))))
            .Where(e => e.SourceId != e.TargetId && ids.Contains(e.SourceId) && ids.Contains(e.TargetId)).Distinct().ToList();
        var incoming = ids.ToDictionary(id => id, id => edges.Where(e => e.TargetId == id).Select(e => e.SourceId).ToArray());
        var layers = new Dictionary<string, int>(StringComparer.Ordinal);
        while (layers.Count < source.Length)
        {
            var ready = source.Where(s => !layers.ContainsKey(s.Id) && incoming[s.Id].All(layers.ContainsKey)).ToArray();
            if (ready.Length == 0) throw new ArgumentException("Цикл зависимостей в плане CLI.");
            foreach (var node in ready) layers[node.Id] = incoming[node.Id].Select(p => layers[p] + 1).DefaultIfEmpty(0).Max();
        }
        // Hide redundant edges, while retaining every constraint in the original plan.
        bool AlternatePath(PipelineGraphEdge edge)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(edges.Where(e => e.SourceId == edge.SourceId && e != edge).Select(e => e.TargetId));
            while (pending.TryPop(out var id))
            {
                if (id == edge.TargetId) return true;
                if (visited.Add(id)) foreach (var next in edges.Where(e => e.SourceId == id)) pending.Push(next.TargetId);
            }
            return false;
        }
        var visibleEdges = edges.Where(e => !AlternatePath(e)).ToArray();
        var nodes = new List<PipelineGraphNode>();
        foreach (var column in source.GroupBy(s => layers[s.Id]).OrderBy(g => g.Key))
        {
            var occupied = new HashSet<int>();
            foreach (var node in column)
            {
                // Keep a branch aligned with its visible parent, not a redundant prepare edge.
                var row = visibleEdges.Where(e => e.TargetId == node.Id)
                    .Select(e => nodes.FirstOrDefault(n => n.Id == e.SourceId)?.Row ?? 0).DefaultIfEmpty(0).Min();
                while (!occupied.Add(row)) row++;
                nodes.Add(new(node.Id, node.Name, node.Sources, column.Key, row));
            }
        }
        return new(nodes, visibleEdges);
    }

    public static string AggregateState(PipelineGraphNode node, IEnumerable<StageNode> observed, IReadOnlyList<string>? selectedIds = null)
    {
        var expected = node.SourceIds.Where(id => selectedIds is null || selectedIds.Contains(id) || id == "v8.test.va.barrier" && selectedIds.Any(value => value.StartsWith("v8.test.va.", StringComparison.Ordinal))).ToArray();
        if (expected.Length == 0) return "not-selected";
        var states = observed.Where(s => expected.Contains(s.Id)).Select(s => s.State).ToArray();
        if (states.Length > 0 && states.All(state => state == "not-selected")) return "not-selected";
        states = states.Where(state => state != "not-selected").ToArray();
        foreach (var state in new[] { "infra-failed", "test-failed", "interrupted", "running", "cancelled", "ready" })
            if (states.Contains(state)) return state;
        return states.Length == expected.Length && states.All(s => s == "succeeded") ? "succeeded" :
            states.Length > 0 && states.All(s => s is "succeeded" or "skipped") ? "skipped" : "waiting";
    }
}
