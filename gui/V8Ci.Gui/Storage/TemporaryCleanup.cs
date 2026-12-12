using System.Collections.Concurrent;
using System.IO;
using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Storage;

// Registration belongs to a live creator with an existing cleanup finally/Dispose.
// Abandoned files from previous processes therefore stay unmarked.
internal static class TemporaryCleanup
{
    private sealed record Entry(string Path, ProjectFileCleanup Kind, string Rule);
    private static readonly ConcurrentDictionary<Guid, Entry> entries = new();

    internal static IDisposable Track(string path, ProjectFileCleanup kind, string rule)
    {
        var id = Guid.NewGuid();
        entries[id] = new(Path.GetFullPath(path), kind, rule);
        return new Registration(id);
    }

    internal static ProjectFileNode Annotate(ProjectFileNode node)
    {
        if (node.Path is null) return node;
        var matches = entries.Values.Where(entry => entry.Path.Equals(node.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length > 0) return node with { Cleanup = matches[0].Kind, CleanupRule = string.Join(" ", matches.Select(entry => entry.Rule).Distinct()) };
        if (node.Kind == ProjectFileKind.Directory)
        {
            var prefix = Path.TrimEndingDirectorySeparator(node.Path) + Path.DirectorySeparatorChar;
            var children = entries.Values.Where(entry => entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (children.Length > 0) return node with { Cleanup = ProjectFileCleanup.Contents, CleanupRule = string.Join(" ", children.Select(entry => entry.Rule).Distinct()) };
        }
        return node;
    }

    private sealed class Registration(Guid id) : IDisposable
    {
        public void Dispose() => entries.TryRemove(id, out _);
    }
}
