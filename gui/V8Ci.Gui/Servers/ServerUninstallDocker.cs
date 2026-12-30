using static V8Ci.Gui.Servers.ServerUninstallPlan;

namespace V8Ci.Gui.Servers;

internal static class ServerUninstallDocker
{
    internal sealed record Container(string Id, string ImageId, bool Running, string[] Volumes,
        string[] BindSources, string[] Networks, string? Evidence);
    internal sealed record Volume(string? Proof, string Mountpoint);

    internal static Resource[] Merge(Resource[] resources, IEnumerable<Container> containers,
        IReadOnlyDictionary<string, Volume>? volumes = null)
    {
        var paths = resources.Where(resource => resource.Kind == "path").Select(resource => resource.Id).ToArray();
        return resources.Concat(containers.Select(container => DescribeContainer(container, paths, volumes))).ToArray();
    }

    private static Resource DescribeContainer(Container container, string[] paths,
        IReadOnlyDictionary<string, Volume>? volumes)
    {
        var dependencies = container.Volumes.Concat(container.Networks).Append(container.ImageId)
            .Concat(paths.Where(path => container.BindSources.Any(source => Overlap(source, path))))
            .Concat(volumes?.Where(volume => container.BindSources.Any(source => Overlap(source, volume.Value.Mountpoint)))
                .Select(volume => volume.Key) ?? [])
            .Distinct(StringComparer.Ordinal).ToArray();

        var reason = string.IsNullOrWhiteSpace(container.Evidence)
            ? "Принадлежность контейнера v8-ci не подтверждена."
            : container.Running ? "Контейнер v8-ci ещё работает." : null;
        return new("container", container.Id, container.Evidence is { } proof
            ? ServerUninstall.DockerResourceEvidencePrefix + proof : "", dependencies, reason);
    }

    internal static bool Overlap(string first, string second)
    {
        first = first.TrimEnd('/');
        second = second.TrimEnd('/');
        return first.Equals(second, StringComparison.Ordinal)
            || first.StartsWith(second + "/", StringComparison.Ordinal)
            || second.StartsWith(first + "/", StringComparison.Ordinal);
    }
}
