using System.Globalization;

namespace V8Ci.Gui.ProjectFiles;

public enum ProjectFileKind { Directory, File, Image, Images, Group }
public enum ProjectFileMeasurement { Pending, Complete, Partial, Unavailable, Missing, Unknown }
public enum ProjectFileCleanup { None, Directory, Contents, File }

public sealed record ProjectFileNode(string Name, string? Path, ProjectFileKind Kind)
{
    public string? Owner { get; init; }
    public string Description { get; init; } = "";
    public IReadOnlyList<ProjectFileNode> Children { get; init; } = [];
    public long? Bytes { get; init; }
    public bool HasDirectMeasurement { get; init; }
    public bool ChildrenComplete { get; init; } = true;
    public ProjectFileMeasurement Measurement { get; init; } = ProjectFileMeasurement.Pending;
    public DateTimeOffset? Modified { get; init; }
    public string DateSource { get; init; } = "";
    public bool IsWorkingImage { get; init; }
    public bool IsOtherProject { get; init; }
    public bool IsUntaggedImage { get; init; }
    public ProjectFileCleanup Cleanup { get; init; }
    public string CleanupRule { get; init; } = "";
    public string? RetentionRoot { get; init; }
    public DateTimeOffset? RetentionTimestamp { get; init; }
    public string? CopyValue => Path;
    public string DescriptionSuffix => Kind == ProjectFileKind.Images && Measurement != ProjectFileMeasurement.Complete
        ? Measurement == ProjectFileMeasurement.Pending ? " · Проверяем…" : " · Часть сведений недоступна"
        : Description.Length == 0 ? "" : " · " + Description;
    public string OtherProjectText => IsOtherProject ? " · Другой проект" : "";
    public string CleanupAccessibleLabel => Cleanup switch
    {
        ProjectFileCleanup.Directory => "Папка целиком. " + CleanupRule,
        ProjectFileCleanup.Contents => "Отдельные файлы внутри папки. " + CleanupRule,
        ProjectFileCleanup.File => "Этот файл. " + CleanupRule, _ => "Автоочистка не подтверждена"
    };
    public string AccessibleLabel => Name + DescriptionSuffix + OtherProjectText + ". " + CleanupAccessibleLabel;
    public string SizeText => Kind == ProjectFileKind.Images ? "" : Measurement == ProjectFileMeasurement.Missing
        ? Kind == ProjectFileKind.File ? "Файл отсутствует" : "Каталог отсутствует"
        : ProjectFilesTree.FormatMeasurement(Bytes, Measurement);
    public string DateText => Kind == ProjectFileKind.Images ? "" : Modified?.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("ru-RU"))
        ?? (Measurement == ProjectFileMeasurement.Pending ? "Проверяем…" : "—");
}

public sealed record ProjectFilesSnapshot(string CurrentProject, IReadOnlyList<ProjectFileNode> Roots)
{
    public IReadOnlyList<string> CleanupRules { get; init; } = [];
    public IReadOnlyList<ProjectCleanupPath> CleanupPaths { get; init; } = [];
    public string Notice { get; init; } = "";
}

public sealed record ProjectCleanupPath(string Label, string Path, string Explanation);

public sealed record ProjectFilesView(IReadOnlyList<ProjectFileNode> Roots, long? TotalBytes, ProjectFileMeasurement Measurement);

public static class ProjectFilesTree
{
    internal static IReadOnlyList<ProjectFileNode> ReplaceBranch(IReadOnlyList<ProjectFileNode> nodes, ProjectFileNode branch) =>
        nodes.Select(node => node.Path == branch.Path ? branch : node with { Children = ReplaceBranch(node.Children, branch) }).ToArray();

    public static ProjectFilesView Build(ProjectFilesSnapshot snapshot, bool showOtherProjects)
    {
        var scoped = Scope(snapshot.Roots, snapshot.CurrentProject, showOtherProjects, null);
        var roots = scoped.Select(Measure).ToArray();
        var total = Sum(scoped);
        return new(roots, total.Bytes, total.Measurement);
    }

    private static IReadOnlyList<ProjectFileNode> Scope(IReadOnlyList<ProjectFileNode> nodes, string current, bool others, string? parentOwner)
    {
        var result = new List<ProjectFileNode>();
        foreach (var node in nodes)
        {
            var owner = node.Owner ?? parentOwner;
            var other = owner is not null && owner != current;
            if (other && !others) continue;
            var children = Scope(node.Children, current, others, owner);
            if (node.Kind == ProjectFileKind.Images)
                children = children.OrderByDescending(child => child.IsWorkingImage && !child.IsOtherProject)
                    .ThenByDescending(child => child.Modified).ThenBy(child => child.Name, StringComparer.Ordinal).ToArray();
            result.Add(node with { Owner = owner, IsOtherProject = other, Children = children });
        }
        return result;
    }

    private static ProjectFileNode Measure(ProjectFileNode node)
    {
        var children = node.Children.Select(Measure).ToArray();
        if (node.Kind == ProjectFileKind.Images) return node with { Bytes = null, Children = children };
        if (node.Kind is ProjectFileKind.File or ProjectFileKind.Image || node.HasDirectMeasurement || node.Children.Count == 0)
            return node with { Children = children };
        var sum = Sum([node]);
        return node with { Children = children, Bytes = sum.Bytes, Measurement = sum.Measurement };
    }

    private static (long? Bytes, ProjectFileMeasurement Measurement) Sum(IReadOnlyList<ProjectFileNode> nodes)
    {
        var measurements = Contributions(nodes).ToArray();
        var selected = measurements.Where(node => node.Path is null).ToList();
        string? previous = null;
        string? coveredPrefix = null;
        // Sort separators before filename characters to keep each subtree contiguous,
        // including when a sibling shares the directory's name prefix (run-backup).
        foreach (var entry in measurements.Where(node => node.Path is not null)
            .Select(node => (Node: node, Key: PathKey(node.Path!))).OrderBy(entry => entry.Key.Replace('/', '\0'), StringComparer.Ordinal)
            .ThenByDescending(entry => entry.Node.Measurement == ProjectFileMeasurement.Complete && entry.Node.Bytes.HasValue)
            .ThenByDescending(entry => entry.Node.HasDirectMeasurement))
        {
            if (entry.Key == previous) continue;
            previous = entry.Key;
            if (coveredPrefix is not null && entry.Key.StartsWith(coveredPrefix, StringComparison.Ordinal)) continue;
            selected.Add(entry.Node);
            coveredPrefix = entry.Node.Kind == ProjectFileKind.Directory && entry.Node.HasDirectMeasurement && entry.Node.Bytes.HasValue
                ? entry.Key + "/" : null;
        }
        if (selected.Count == 0) return (null, ProjectFileMeasurement.Unknown);
        var known = selected.Where(node => node.Bytes.HasValue || node.Measurement == ProjectFileMeasurement.Missing).ToArray();
        var complete = selected.All(node => node.Measurement == ProjectFileMeasurement.Missing
            || node.Measurement == ProjectFileMeasurement.Complete && node.Bytes.HasValue);
        var state = complete ? ProjectFileMeasurement.Complete
            : known.Length > 0 ? ProjectFileMeasurement.Partial
            : selected.Any(node => node.Measurement == ProjectFileMeasurement.Pending) ? ProjectFileMeasurement.Pending
            : ProjectFileMeasurement.Unavailable;
        return (known.Length > 0 ? known.Sum(node => node.Bytes ?? 0) : null, state);
    }

    private static IEnumerable<ProjectFileNode> Contributions(IEnumerable<ProjectFileNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.Kind is ProjectFileKind.Image or ProjectFileKind.Images) continue;
            if (node.Path is null && node.Measurement == ProjectFileMeasurement.Unknown) continue;
            if (node.Kind == ProjectFileKind.Group && node.Children.Count == 0) continue;
            if (node.Kind == ProjectFileKind.File || node.HasDirectMeasurement || node.Children.Count == 0)
                yield return node;
            else
            {
                foreach (var child in Contributions(node.Children)) yield return child;
                if (!node.ChildrenComplete)
                    yield return node with { Path = null, Bytes = null, Children = [] };
            }
        }
    }

    private static string PathKey(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var windows = normalized.StartsWith("//", StringComparison.Ordinal)
            || normalized.Length > 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '/';
        return windows ? normalized.ToUpperInvariant() : normalized;
    }

    public static IReadOnlyList<ProjectFileNode> Filter(IReadOnlyList<ProjectFileNode> roots, string query)
    {
        query = query.Trim();
        if (query.Length == 0) return roots;
        var result = new List<ProjectFileNode>();
        foreach (var node in roots)
        {
            if (Matches(node, query)) result.Add(node);
            else
            {
                var children = Filter(node.Children, query);
                if (children.Count > 0) result.Add(node with { Children = children });
            }
        }
        return result;
    }

    private static bool Matches(ProjectFileNode node, string query) =>
        node.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || node.Path?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
        || node.Description.Contains(query, StringComparison.OrdinalIgnoreCase);

    public static string FormatBytes(long bytes) => bytes >= 1_000_000_000
        ? (bytes / 1_000_000_000m).ToString("0.##", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ"
        : (bytes / 1_000_000m).ToString("0.##", CultureInfo.GetCultureInfo("ru-RU")) + " МБ";

    public static string FormatMeasurement(long? bytes, ProjectFileMeasurement state) => state switch
    {
        ProjectFileMeasurement.Pending => "Проверяем…",
        ProjectFileMeasurement.Missing => "Отсутствует",
        ProjectFileMeasurement.Unknown => "Путь пока не определён",
        ProjectFileMeasurement.Partial when bytes.HasValue => "≥ " + FormatBytes(bytes.Value) + " (проверка неполная)",
        _ => bytes.HasValue ? FormatBytes(bytes.Value) : "Недоступно"
    };
}
