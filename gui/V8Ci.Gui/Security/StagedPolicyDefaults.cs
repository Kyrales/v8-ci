using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Security;

public static class StagedPolicyDefaults
{
    public static IReadOnlyList<string> FindTools(string cli, IReadOnlyDictionary<string, string> environment)
    {
        string? Resolve(string name)
        {
            if (Path.IsPathFullyQualified(name)) return File.Exists(name) ? ProjectCatalog.FinalPath(name) : null;
            if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar)) return null;
            foreach (var directory in environment.GetValueOrDefault("PATH", "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim('"'), name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe");
                if (File.Exists(candidate)) return ProjectCatalog.FinalPath(candidate);
            }
            return null;
        }
        return new[] { Resolve(cli), Resolve(environment.GetValueOrDefault("V8_CI_RUNNER", "v8-runner")) }
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void PrepareDirectories(ContinuationPolicySettings settings)
    {
        if (settings.ManagedStateRoots.Count == 0 || settings.CiExportRoots.Length == 0 || settings.ToolPaths.Length == 0 ||
            string.IsNullOrWhiteSpace(settings.RunnerInstanceId) || settings.RunnerInstanceId.Length > 256 || settings.RunnerInstanceId.Any(char.IsControl) ||
            settings.MaxHandoffBytes is 0 or > 64 * 1024 * 1024 || settings.MaxHandoffFiles is 0 or > 2048 ||
            settings.MaxHandoffFileBytes is 0 or > 16 * 1024 * 1024 || settings.MaxHandoffFileBytes > settings.MaxHandoffBytes ||
            !Regex.IsMatch(settings.ProcessLease, @"\A[1-9][0-9]*(ms|s|m|h|d)\z", RegexOptions.CultureInvariant) ||
            settings.ManagedStateRoots.Keys.Any(key => string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(char.IsControl)))
            throw new ArgumentException("Проверьте параметры продолжения CI и лимиты передачи.");
        var directories = settings.ManagedStateRoots.Values.Concat(settings.CiExportRoots).Append(settings.DurableLockRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var directory in directories)
        {
            if (!Path.IsPathFullyQualified(directory) || directory.Any(char.IsControl)) throw new ArgumentException("Укажите полный путь каталога staged CI.");
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (path.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(path)!), StringComparison.OrdinalIgnoreCase) || path.Equals(profile, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Выберите отдельный каталог staged CI.");
            if (File.Exists(path)) throw new ArgumentException("Вместо каталога указан файл.");
        }
        foreach (var tool in settings.ToolPaths)
            if (!Path.IsPathFullyQualified(tool) || !File.Exists(tool) || !Path.GetExtension(tool).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Выберите существующий exe инструмента.");
        foreach (var directory in directories) Directory.CreateDirectory(directory);
    }
    public static ContinuationPolicySettings Create(ProjectIdentity project, ContinuationPolicySettings existing,
        string? root = null, IReadOnlyList<string>? tools = null)
    {
        root ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "continuation");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.Id)));
        var directory = Path.Combine(Path.GetFullPath(root), key);
        return existing with
        {
            ManagedStateRoots = existing.ManagedStateRoots.Count != 0 ? new(existing.ManagedStateRoots, StringComparer.Ordinal) : new() { ["default"] = Path.Combine(directory, "state") },
            CiExportRoots = existing.CiExportRoots.Length != 0 ? existing.CiExportRoots.ToArray() : [Path.Combine(directory, "handoffs")],
            DurableLockRoot = existing.DurableLockRoot.Length != 0 ? existing.DurableLockRoot : Path.Combine(directory, "locks"),
            RunnerInstanceId = existing.RunnerInstanceId.Length != 0 ? existing.RunnerInstanceId : "gui-" + key[..24].ToLowerInvariant(),
            ToolPaths = existing.ToolPaths.Length != 0 ? existing.ToolPaths.ToArray() : (tools ?? []).Where(File.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }
}
