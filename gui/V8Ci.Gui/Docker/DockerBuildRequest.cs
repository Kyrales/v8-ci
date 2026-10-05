using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public sealed record DockerBuildRequest(string Reference, string ContextDirectory, string DockerfilePath, bool NoCache = false, bool PullBase = false, ScriptBuildLaunch? Adapter = null,
    IReadOnlyDictionary<string, string>? BuildArguments = null)
{
    public void Validate() => ScriptAdapter.ValidateControlledBuildArguments(BuildArguments);
    internal DockerBuildRequest Freeze() => this with { BuildArguments = BuildArguments is null ? null : new System.Collections.ObjectModel.ReadOnlyDictionary<string,string>(BuildArguments.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)) };
    internal async Task<IReadOnlyDictionary<string, string?>> FreezeFilesAsync(CancellationToken ct)
    {
        Validate();
        var root = ProjectCatalog.FinalPath(Path.GetFullPath(ContextDirectory));
        if (!Directory.Exists(root) || !root.Equals(Path.GetFullPath(ContextDirectory), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Контекст сборки изменился.");
        var files = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(); pending.Push(root);
        var visited = 0;
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (++visited > 4096 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("Контекст сборки содержит ссылки или слишком много каталогов.");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Контекст сборки содержит ссылку.");
                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                var name = Path.GetFileName(path);
                if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".lic", StringComparison.OrdinalIgnoreCase) || files.Count >= 4096)
                    throw new IOException("Контекст сборки содержит секреты, лицензии или слишком много файлов.");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length > 16L * 1024 * 1024 * 1024) throw new IOException("Входной файл сборки слишком большой.");
                files[path] = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            }
        }
        var dockerfile = Path.GetFullPath(DockerfilePath);
        if (!files.ContainsKey(dockerfile)) throw new IOException("Dockerfile должен находиться в подготовленном контексте.");
        if (Adapter is not null)
        {
            var path = Path.GetFullPath(Adapter.ScriptPath);
            for (var current = path; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Путь адаптера содержит ссылку.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (stream.Length > 1024 * 1024 || !ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Файл адаптера изменился.");
            files[path] = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        }
        return files;
    }
}
