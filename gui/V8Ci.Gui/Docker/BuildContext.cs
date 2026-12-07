using System.IO;
using System.Formats.Tar;
using System.IO.Compression;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Docker;

public static class BuildContext
{
    public static Task ClearPreparedAsync(string path, IReadOnlySet<string> lockedPaths, CancellationToken ct) => Task.Run(() =>
    {
        var root = Path.GetFullPath(path);
        if (!System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(root), @"\Av8-ci-docker-context-[a-f0-9]{32}\z") ||
            !Directory.Exists(root) || !ProjectCatalog.FinalPath(root).Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Можно удалить только подготовленный контекст GUI.");
        var prefix = root + Path.DirectorySeparatorChar;
        if (lockedPaths.Any(locked => locked.Equals(root, StringComparison.OrdinalIgnoreCase) || locked.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(Path.TrimEndingDirectorySeparator(locked) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Контекст используется активной или неизвестной операцией.");
        void Validate(string entry)
        {
            if (entry != root && !entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь выходит за каталог контекста.");
            for (var current = entry; current is not null; current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Контекст проходит через ссылку или junction.");
            if (!ProjectCatalog.FinalPath(entry).Equals(entry, StringComparison.OrdinalIgnoreCase)) throw new IOException("Каталог контекста изменился.");
        }
        var files = new List<string>(); var directories = new List<string>(); var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested(); Validate(directory); directories.Add(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                Validate(entry);
                if (files.Count + directories.Count + pending.Count >= 4096) throw new IOException("В контексте слишком много файлов.");
                if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0) pending.Push(entry); else files.Add(entry);
            }
        }
        foreach (var file in files) { ct.ThrowIfCancellationRequested(); Validate(file); File.Delete(file); }
        foreach (var directory in directories.OrderByDescending(directory => directory.Length)) { ct.ThrowIfCancellationRequested(); Validate(directory); Directory.Delete(directory); }
    }, ct);
    public static async Task<string> PrepareExistingAsync(ProjectIdentity project, DockerBuildSettings settings, IReadOnlyDictionary<string, string> recipe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ProjectCatalog.Resolve(project.RepositoryPath).Id != project.Id || settings.Method != "dockerfile" || settings.ContextInputs.Count > 256 ||
            !recipe.ContainsKey("Dockerfile") || recipe.Keys.Any(key => key is not ("Dockerfile" or ".dockerignore")))
            throw new InvalidOperationException("Проверьте выбранный Dockerfile и список файлов контекста.");
        var targets = new HashSet<string>(["Dockerfile", ".dockerignore", ".gitignore"], StringComparer.OrdinalIgnoreCase);
        var sources = new List<(string Path, string Target)>();
        foreach (var input in settings.ContextInputs)
        {
            var target = input.TargetPath.Replace('\\', '/');
            if (target.Length is 0 or > 4096 || target.StartsWith('/') || target.Contains(':') || target.Any(char.IsControl) ||
                target.Split('/').Any(part => part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.') || part.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || part.EndsWith(".lic", StringComparison.OrdinalIgnoreCase)) ||
                !targets.Add(target)) throw new InvalidOperationException("Проверьте относительные пути файлов в контексте.");
            var source = ValidateInput(project, input.SourcePath, "");
            if (Path.GetFileName(source).StartsWith(".env", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".lic", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Секреты и лицензии нельзя добавлять в контекст.");
            sources.Add((source, target));
        }
        foreach (var target in targets)
            if (targets.Any(other => other != target && other.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Пути файлов и каталогов в контексте пересекаются.");
        var directory = CreateDirectory(project, settings, ct);
        try
        {
            foreach (var pair in recipe) await File.WriteAllTextAsync(Path.Combine(directory, pair.Key), pair.Value, new System.Text.UTF8Encoding(false), ct);
            if (!recipe.ContainsKey(".dockerignore")) await File.WriteAllTextAsync(Path.Combine(directory, ".dockerignore"), "**/.env*\n**/*.lic\n", ct);
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(directory, source.Target.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length > 16L * 1024 * 1024 * 1024 || ProjectCatalog.FinalPath(source.Path) != source.Path) throw new IOException("Входной файл изменился или слишком большой.");
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                await input.CopyToAsync(output, 128 * 1024, ct).ConfigureAwait(false);
            }
            return directory;
        }
        catch { Directory.Delete(directory, true); throw; }
    }
    public static async Task<string> PrepareAsync(ProjectIdentity project, DockerBuildSettings settings, CancellationToken ct)
    {
        if (ProjectCatalog.Resolve(project.RepositoryPath).Id != project.Id) throw new IOException("Каталог проекта изменился.");
        if (settings.SeedMode is not ("file" or "server")) throw new InvalidOperationException("Выберите файловую или серверную seed-базу.");
        var inputs = new List<(string Path, string Name, string Suffix)> {
            (settings.PlatformDistribution, "platform.run", settings.PlatformDistribution.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".run"),
            (settings.RunnerDistribution, "v8-runner", "v8-runner"),
            (settings.SeedPath, settings.SeedMode == "server" ? "base.dt" : "1Cv8.1CD", settings.SeedMode == "server" ? ".dt" : "1Cv8.1CD") };
        if (settings.RequiresEdt) inputs.Add((settings.EdtDistribution, "edt.tar.gz", ".tar.gz"));
        // Validate every input before creating the operation directory. Never copy a source directory.
        var checkedInputs = inputs.Select(input => (Path: ValidateInput(project, input.Item1, input.Item3), Name: input.Item2)).ToArray();
        ct.ThrowIfCancellationRequested();
        var directory = CreateDirectory(project, settings, ct);
        try
        {
            var destination = Path.Combine(directory, "inputs"); Directory.CreateDirectory(destination);
            await CiImageRuntime.StageAsync(directory, ct).ConfigureAwait(false);
            foreach (var input in checkedInputs)
            {
                ct.ThrowIfCancellationRequested();
                using var source = new FileStream(input.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (source.Length is <= 0 or > 16L * 1024 * 1024 * 1024 || ProjectCatalog.FinalPath(input.Path) != input.Path)
                    throw new IOException("Файл дистрибутива изменился или имеет неподдерживаемый размер.");
                if (input.Name == "edt.tar.gz") { await ValidateArchiveAsync(source, ct).ConfigureAwait(false); source.Position = 0; }
                using var target = new FileStream(Path.Combine(destination, input.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
                if (input.Name == "platform.run" && input.Path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    await CopyZipInstallerAsync(source, target, ct).ConfigureAwait(false);
                else await source.CopyToAsync(target, 128 * 1024, ct).ConfigureAwait(false);
                await target.FlushAsync(ct).ConfigureAwait(false);
            }
            return directory;
        }
        catch
        {
            // Only files created above are present in this unique GUI-owned directory.
            Directory.Delete(directory, true);
            throw;
        }
    }
    public static async Task ValidateEdtDistributionAsync(ProjectIdentity project, string path, CancellationToken ct)
    {
        var input = ValidateInput(project, path, ".tar.gz");
        using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (source.Length is <= 0 or > 16L * 1024 * 1024 * 1024) throw new IOException("Неподдерживаемый размер дистрибутива EDT.");
        await ValidateArchiveAsync(source, ct).ConfigureAwait(false);
    }
    internal static async Task CopyZipInstallerAsync(Stream source, Stream target, CancellationToken ct)
    {
        using var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        var installer = ZipInstaller(archive);
        using var input = installer.Open(); var buffer = new byte[128 * 1024]; long copied = 0; int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
        {
            copied = checked(copied + read);
            if (copied > installer.Length) throw new InvalidOperationException("Размер установщика не совпадает с ZIP.");
            await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (copied != installer.Length) throw new IOException("Установщик в ZIP неполный.");
    }
    internal static ZipArchiveEntry ZipInstaller(ZipArchive archive)
    {
        if (archive.Entries.Count > 4096) throw new InvalidOperationException("В архиве платформы слишком много файлов.");
        var installers = archive.Entries.Where(entry => entry.Name.EndsWith(".run", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (installers.Length != 1) throw new InvalidOperationException("ZIP должен содержать один Linux-установщик .run.");
        var installer = installers[0]; ValidateArchivePath(installer.FullName);
        var unixType = (installer.ExternalAttributes >> 16) & 0xf000;
        if (installer.Length is <= 0 or > 16L * 1024 * 1024 * 1024 || unixType is not (0 or 0x8000))
            throw new InvalidOperationException("Неподдерживаемый файл установщика в ZIP.");
        return installer;
    }
    internal static async Task ValidateArchiveAsync(Stream source, CancellationToken ct)
    {
        using var compressed = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new TarReader(compressed, leaveOpen: true);
        var count = 0; long size = 0;
        var names = new HashSet<string>(StringComparer.Ordinal); var links = new HashSet<string>(StringComparer.Ordinal); var targets = new List<string>();
        while (await reader.GetNextEntryAsync(cancellationToken: ct).ConfigureAwait(false) is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            size = checked(size + entry.Length);
            if (++count > 100_000 || size > 64L * 1024 * 1024 * 1024 || entry.Length > 16L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("Архив EDT превышает допустимый размер.");
            ValidateArchivePath(entry.Name);
            var normalizedName = NormalizeArchivePath(entry.Name);
            if (!names.Add(normalizedName) && entry.EntryType != TarEntryType.Directory) throw new InvalidOperationException("Архив EDT содержит повторяющийся путь.");
            if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
            {
                var prefix = entry.EntryType == TarEntryType.SymbolicLink ? entry.Name[..(entry.Name.LastIndexOf('/') + 1)] : "";
                if (entry.LinkName.StartsWith('/') || entry.LinkName.Contains('\\') || entry.LinkName.Contains(':'))
                    throw new InvalidOperationException("Архив EDT содержит внешнюю ссылку.");
                var parts = new List<string>();
                foreach (var part in (prefix + entry.LinkName).Split('/'))
                {
                    if (part is "" or ".") continue;
                    if (part == "..") { if (parts.Count == 0) throw new InvalidOperationException("Ссылка архива EDT выходит за его границы."); parts.RemoveAt(parts.Count - 1); }
                    else parts.Add(part);
                }
                var target = string.Join('/', parts); ValidateArchivePath(target);
                links.Add(normalizedName); targets.Add(target);
            }
            else if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                throw new InvalidOperationException("Архив EDT содержит неподдерживаемый тип файла.");
        }
        if (count == 0) throw new InvalidOperationException("Архив EDT пуст.");
        foreach (var name in names.Concat(targets))
        {
            var parts = NormalizeArchivePath(name).Split('/');
            for (var index = 1; index < parts.Length; index++)
                if (links.Contains(string.Join('/', parts[..index]))) throw new InvalidOperationException("Архив EDT содержит вложенный путь через ссылку.");
        }
    }
    private static string NormalizeArchivePath(string path) => string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != "."));
    private static void ValidateArchivePath(string path)
    {
        var parts = path.Split('/');
        if (path.Length is 0 or > 4096 || path.StartsWith('/') || path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl) || parts.Contains("..") ||
            parts.Any(part => part.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || part.EndsWith(".lic", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Архив EDT содержит секреты, лицензии или недопустимый путь.");
    }
    private static string CreateDirectory(ProjectIdentity project, DockerBuildSettings settings, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.ContextDirectory) || settings.ContextDirectory.Any(char.IsControl))
            throw new InvalidOperationException("Укажите каталог контекста сборки.");
        var root = Path.GetFullPath(settings.ContextDirectory, project.RepositoryPath);
        if (Path.GetPathRoot(root) == root) throw new InvalidOperationException("Контекст нельзя создавать в корне диска.");
        for (var current = root; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current)) throw new IOException("Путь контекста занят файлом.");
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Каталог контекста проходит через ссылку или junction.");
        }
        ct.ThrowIfCancellationRequested(); Directory.CreateDirectory(root);
        if (!ProjectCatalog.FinalPath(root).Equals(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Каталог контекста изменился.");
        var directory = Path.Combine(root, "v8-ci-docker-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".gitignore"), "*\n", new System.Text.UTF8Encoding(false));
        return directory;
    }
    private static string ValidateInput(ProjectIdentity project, string path, string suffix)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) ||
            !Path.GetFileName(path).EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Укажите Linux-дистрибутив 1С (.run или ZIP с .run), EDT (.tar.gz), v8-runner и seed-базу (.dt / 1Cv8.1CD).");
        var full = Path.GetFullPath(path, project.RepositoryPath);
        if (!File.Exists(full)) throw new IOException("Не найден входной файл сборки.");
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("Входной файл сборки проходит через ссылку или junction.");
        return ProjectCatalog.FinalPath(full);
    }
}
