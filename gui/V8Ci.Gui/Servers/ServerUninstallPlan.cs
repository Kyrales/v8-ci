using System.Security.Cryptography;
using System.Text.Json;

namespace V8Ci.Gui.Servers;

internal static class ServerUninstallPlan
{
    internal sealed record Resource(string Kind, string Id, string Evidence, string[] Dependencies, string? KeepReason);
    internal sealed record Inventory(string HostKey, string EngineId, bool Local, string[] Roots, Resource[] Items, string[] Errors)
    {
        internal ServerUninstallDocker.Container[] Containers { get; init; } = [];
        internal Dictionary<string, string> ManagedRoots { get; init; } = [];
        internal IReadOnlyDictionary<string, ServerUninstallDocker.Volume> Volumes { get; init; } =
            new Dictionary<string, ServerUninstallDocker.Volume>();
    }
    internal sealed record UninstallPlan(Inventory Source, Resource[] Remove, Resource[] Keep, string[] Blockers, string Fingerprint);

    internal static UninstallPlan Build(Inventory source)
    {
        var blockers = source.Errors.ToList();
        if (string.IsNullOrWhiteSpace(source.HostKey))
            blockers.Add("Ключ выбранного SSH-сервера не подтверждён.");
        if (!source.Local || string.IsNullOrWhiteSpace(source.EngineId))
            blockers.Add("Локальный Docker Engine выбранного сервера не подтверждён.");
        if (source.Containers.Any(container => container.Running && !string.IsNullOrWhiteSpace(container.Evidence)))
            blockers.Add("На сервере ещё работает контейнер v8-ci. Дождитесь завершения запуска.");

        var items = source.Items
            .GroupBy(item => (item.Kind, item.Id))
            .Select(group => new Resource(group.Key.Kind, group.Key.Id,
                string.Join("; ", Sorted(group.Select(item => item.Evidence))),
                Sorted(group.SelectMany(item => item.Dependencies)),
                JoinReasons(group.Select(item => string.IsNullOrWhiteSpace(item.KeepReason)
                    ? string.IsNullOrWhiteSpace(item.Evidence) ? "Принадлежность v8-ci не подтверждена." : null
                    : item.KeepReason))))
            .OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();

        var byId = items.ToLookup(item => item.Id, StringComparer.Ordinal);
        var protectedIds = items.Where(item => item.KeepReason is not null).ToDictionary(item => (item.Kind, item.Id));
        var pending = new Queue<Resource>(protectedIds.Values);
        while (pending.TryDequeue(out var resource))
        {
            var dependencies = resource.Dependencies.SelectMany(id => byId[id]);
            if (resource.Kind == "path")
                dependencies = dependencies.Concat(items.Where(item => item.Kind == "path"
                    && resource.Id.StartsWith(item.Id.TrimEnd('/') + "/", StringComparison.Ordinal)));
            foreach (var dependency in dependencies)
            {
                var kept = dependency with { KeepReason = $"Используется сохраняемым ресурсом {resource.Id}." };
                if (protectedIds.TryAdd((dependency.Kind, dependency.Id), kept))
                    pending.Enqueue(kept);
            }
        }

        var remove = blockers.Count == 0
            ? items.Where(item => !protectedIds.ContainsKey((item.Kind, item.Id))).ToArray()
            : [];
        var keep = items.Select(item => protectedIds.GetValueOrDefault((item.Kind, item.Id)))
            .OfType<Resource>().ToArray();
        var orderedBlockers = Sorted(blockers);
        var fingerprintInput = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.HostKey,
            source.EngineId,
            source.Local,
            Roots = Sorted(source.Roots),
            Items = items,
            Remove = remove,
            Keep = keep,
            Blockers = orderedBlockers
        });
        return new(source, remove, keep, orderedBlockers, Convert.ToHexString(SHA256.HashData(fingerprintInput)));
    }

    private static string[] Sorted(IEnumerable<string> values) =>
        values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static string? JoinReasons(IEnumerable<string?> values)
    {
        var reasons = Sorted(values.OfType<string>().Where(reason => !string.IsNullOrWhiteSpace(reason)));
        return reasons.Length == 0 ? null : string.Join(" ", reasons);
    }
}
