using System.IO;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed class ResultLinks
{
    public string? ResolveArtifact(string runRoot, string candidate)
    {
        if (!RunReader.SafeRelative(candidate)) return null;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runRoot));
            if (!Directory.Exists(root) || !UnchangedPhysicalPath(root)) return null;
            var target = Path.GetFullPath(candidate, root);
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(target) && !Directory.Exists(target) || !UnchangedPhysicalPath(target)) return null;
            return target;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static bool UnchangedPhysicalPath(string path)
    {
        if (!ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) return false;
        for (var item = path; item is not null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    public Uri? ResolveAllure(string candidate)
        => candidate.Length <= 8192 && !candidate.Contains("[скрыто]", StringComparison.OrdinalIgnoreCase) && !candidate.Contains("%D1%81%D0%BA%D1%80%D1%8B%D1%82%D0%BE", StringComparison.OrdinalIgnoreCase) && !candidate.Any(char.IsControl) && Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Host.Length != 0 ? uri : null;
    public Uri? ResolveAllure(string candidate, IReadOnlyList<string> secrets)
    {
        var uri = ResolveAllure(candidate); if (uri is null) return null;
        var decoded = Uri.UnescapeDataString(candidate);
        return secrets.SelectMany(secret => new[] { secret }.Concat(secret.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
            .Any(secret => secret.Length != 0 && (candidate.Contains(secret, StringComparison.Ordinal) || decoded.Contains(secret, StringComparison.Ordinal))) ? null : uri;
    }
}
