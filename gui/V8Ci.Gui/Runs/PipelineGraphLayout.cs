using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record PipelineGraphNode(string Id, string Name, IReadOnlyList<string> SourceIds, int Layer, int Row);
public sealed record PipelineGraphEdge(string SourceId, string TargetId, string? Branch = null);
public sealed record PipelineGraphModel(IReadOnlyList<PipelineGraphNode> Nodes, IReadOnlyList<PipelineGraphEdge> Edges);

public static class PipelineGraphLayout
{
    public static PipelineGraphModel Build(IReadOnlyList<PlannedStage> stages, bool expandedVa) =>
        Build(stages, expandedVa ? stages.Where(stage => stage.IsVaBarrier).Select(stage => stage.Id).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal));

    public static PipelineGraphModel Build(IReadOnlyList<PlannedStage> stages, IReadOnlySet<string> expanded)
    {
        var barriers = stages.Where(stage => stage.IsVaBarrier).ToArray();
        var collapsed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var barrier in barriers.Where(barrier => !expanded.Contains(barrier.Id)))
        {
            var id = barrier.Id == "v8.test.va.barrier" ? "v8.test.va" : barrier.Id;
            collapsed[barrier.Id] = id;
            foreach (var member in barrier.PredecessorIds)
                if (stages.Any(stage => stage.Id == member && stage.VaGroupIndex is not null))
                    collapsed[member] = id;
        }
        string Map(string id) => collapsed.GetValueOrDefault(id, id);
        var source = stages.GroupBy(stage => Map(stage.Id)).Select(group => new {
            Id = group.Key, Name = group.Count() > 1 ? "Vanessa Automation" : group.First().Name,
            Sources = group.Select(stage => stage.Id).ToArray(), Order = group.Min(stage => stage.Order)
        }).OrderBy(stage => stage.Order).ToArray();
        var ids = source.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var edges = stages.SelectMany(stage =>
        {
            IEnumerable<string> predecessors = stage.PredecessorIds;
            if (stage.Kind == "report.publish" || stage.Id == "report.publish")
            {
                // In the graph, an Allure report covering every group collects the Vanessa block as a whole.
                var collectedBlocks = barriers.Where(barrier => barrier.PredecessorIds.Count > 0 &&
                    barrier.PredecessorIds.All(stage.PredecessorIds.Contains));
                predecessors = predecessors.Concat(collectedBlocks.Select(barrier => barrier.Id));
            }
            var incoming = predecessors.Where(parent => parent != stage.Route?.Controller)
                .Select(parent => new PipelineGraphEdge(Map(parent), Map(stage.Id)));
            return stage.Route is { } route
                ? incoming.Append(new PipelineGraphEdge(Map(route.Controller), Map(stage.Id), route.Branch)) : incoming;
        })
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
            var pending = new Stack<string>(edges.Where(e => e.SourceId == edge.SourceId && e != edge &&
                (edge.Branch is null || edge.Branch == e.Branch)).Select(e => e.TargetId));
            while (pending.TryPop(out var id))
            {
                if (id == edge.TargetId) return true;
                if (visited.Add(id)) foreach (var next in edges.Where(e => e.SourceId == id)) pending.Push(next.TargetId);
            }
            return false;
        }
        var visibleEdges = edges.Where(e => !AlternatePath(e)).ToList();
        var dependencies = incoming.ToDictionary(item => item.Key, item => (IReadOnlyList<string>)item.Value, StringComparer.Ordinal);
        var controlled = stages.Where(stage => stage.Route is not null).Select(stage => Map(stage.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var stage in stages.Where(stage => stage.Gateway is not null))
        {
            var gate = stage.Gateway!;
            if (gate.Yes.Count > 0 && gate.No.Count > 0) continue;
            var yes = gate.Yes.Count == 0;
            var target = GatewayContinuationDrawing.Find(stage.Id, (yes ? gate.No : gate.Yes).Select(Map).ToArray(),
                source.Select(node => node.Id), dependencies, id => !controlled.Contains(id));
            if (target is not null && layers[target] > layers[stage.Id])
                visibleEdges.Add(new(stage.Id, target, yes ? "yes" : "no"));
        }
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

    public static string AggregateState(PipelineGraphNode node, IEnumerable<StageNode> observed, IReadOnlyList<string>? selectedIds = null,
        IReadOnlyList<PlannedStage>? plan = null)
    {
        var barrierPlan = plan?.FirstOrDefault(stage => stage.IsVaBarrier && node.SourceIds.Contains(stage.Id));
        var expandedBarrier = node.SourceIds.Count == 1 ? barrierPlan : null;
        var sources = expandedBarrier is null ? node.SourceIds : [..node.SourceIds, ..expandedBarrier.PredecessorIds];
        var expected = sources.Where(id => selectedIds is null || selectedIds.Contains(id) ||
            (barrierPlan is not null ? id == barrierPlan.Id && barrierPlan.PredecessorIds.Any(selectedIds.Contains) :
                id == "v8.test.va.barrier" && selectedIds.Any(value => value.StartsWith("v8.test.va.", StringComparison.Ordinal)))).ToArray();
        if (expected.Length == 0) return "not-selected";
        var observedStages = observed.Where(s => expected.Contains(s.Id)).ToArray();
        var states = observedStages.Select(s => s.State).ToArray();
        if (states.Length > 0 && states.All(state => state == "not-selected")) return "not-selected";
        var explicitBarrier = barrierPlan?.Id ?? node.SourceIds.FirstOrDefault(id =>
            id == "v8.test.va.barrier" || id.StartsWith("v8.test.va.barrier.", StringComparison.Ordinal));
        var barrier = observedStages.FirstOrDefault(stage => stage.Id == explicitBarrier);
        if (expandedBarrier is not null && barrier?.State is null or "waiting" or "pending" or "ready" or "running")
            return barrier?.State == "running" ? "running" : "waiting";
        states = states.Where(state => state != "not-selected").ToArray();
        foreach (var failure in new[] { "infra-failed", "test-failed", "interrupted", "running", "cancelled", "ready" })
            if (states.Contains(failure)) return failure;
        if (barrier is not null && barrier.State is not ("waiting" or "pending" or "ready"))
        {
            var members = observedStages.Where(stage => stage.Id != explicitBarrier).ToArray();
            if (barrier.State == "succeeded" && members.Length == expected.Count(id => id != explicitBarrier) &&
                members.Length > 0 && members.Any(stage => stage.State == "skipped") &&
                members.All(stage => stage.State is "succeeded" or "skipped")) return "skipped";
            return barrier.State;
        }
        return states.Length == expected.Length && states.All(s => s == "succeeded") ? "succeeded" :
            states.Length > 0 && states.All(s => s is "succeeded" or "skipped") ? "skipped" : "waiting";
    }
}
