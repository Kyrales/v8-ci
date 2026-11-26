namespace V8Ci.Gui.Servers;

internal static class RemoteRunSelection
{
    internal static bool Terminal(string status) => status.ToLowerInvariant() is "success" or "failed" or "canceled" or "skipped" or "warning";
    internal static IReadOnlyList<CiPipeline> Visible(IEnumerable<CiPipeline> pipelines,bool history,bool unknown,string? pinned) =>
        pipelines.Where(item=>unknown || history && Terminal(item.Status) || !history && (!Terminal(item.Status) || item.Id==pinned))
            .OrderByDescending(item=>item.CreatedAt).ThenByDescending(item=>long.TryParse(item.LocalId,out var id)?id:0).ToArray();
    internal static IReadOnlyList<CiJob> Chronological(IEnumerable<CiJob> jobs) => jobs
        .OrderBy(item=>item.StartedAt is null ? 1 : 0).ThenBy(item=>item.StartedAt)
        .ThenBy(item=>item.CreatedAt).ThenBy(item=>long.TryParse(item.LocalId,out var id)?id:0).ToArray();
    internal static CiJob? ConsoleJob(IEnumerable<CiJob> jobs,string? selected) =>
        jobs.FirstOrDefault(job=>job.Id==selected) ?? jobs.FirstOrDefault(job=>job.Status.Equals("running",StringComparison.OrdinalIgnoreCase)) ??
        Chronological(jobs).FirstOrDefault(job=>job.Status.Equals("failed",StringComparison.OrdinalIgnoreCase)) ??
        Chronological(jobs).LastOrDefault(job=>job.StartedAt is not null || Terminal(job.Status));
}
