using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace V8Ci.Gui.Storage;

internal sealed record MigrationFile(string Source, string Target, string Backup, string Prepared, string SourceHash, string? PreviousHash, string? DesiredHash = null);
internal sealed record MigrationManifest(int Version, MigrationFile[] Files, string[]? Directories = null);

internal static class StorageMigration
{
    internal static void Migrate(string profile, string localAppData, Action<int>? afterPublish = null, string? destination = null)
    {
        var sourceHome = Path.GetFullPath(Path.Combine(profile, ".v8-ci"));
        var home = Path.GetFullPath(destination ?? sourceHome);
        var work = Path.Combine(home, "service", "migration-v1");
        RequirePhysicalPath(home);
        PrivateDirectory(home);
        PrivateDirectory(work);
        using var lease = new FileStream(Path.Combine(work, "migration.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(Path.Combine(work, "complete.json"))) return;
        // Never stop another window. Old releases do not know the new migration lock.
        foreach (var process in Process.GetProcessesByName("v8-ci_gui"))
        {
            using (process)
                if (process.Id != Environment.ProcessId)
                    throw new IOException("Для переноса настроек закройте другие окна v8-ci GUI и повторите запуск.");
        }
        var map = new StoragePathMap(home, localAppData, sourceHome);
        var manifestPath = Path.Combine(work, "manifest.json");
        MigrationManifest manifest;
        if (File.Exists(manifestPath))
            manifest = JsonSerializer.Deserialize<MigrationManifest>(File.ReadAllText(manifestPath)) ?? throw new IOException("Повреждён журнал переноса настроек.");
        else
        {
            var files = new List<MigrationFile>();
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (sourceRoot, targetRoot) in map.Roots)
            {
                if (File.Exists(sourceRoot)) Add(sourceRoot, targetRoot);
                else if (Directory.Exists(sourceRoot)) Visit(sourceRoot, targetRoot);
            }
            void Visit(string source, string target)
            {
                RequirePhysicalPath(source);
                directories.Add(target);
                foreach (var entry in Directory.EnumerateFileSystemEntries(source))
                {
                    RequirePhysicalPath(entry);
                    if (Directory.Exists(entry)) Visit(entry, Path.Combine(target, Path.GetFileName(entry)));
                    else Add(entry, Path.Combine(target, Path.GetFileName(entry)));
                }
            }
            void Add(string source, string target)
            {
                RequirePhysicalPath(source); RequirePhysicalPath(target);
                if (files.Any(f => f.Target.Equals(target, StringComparison.OrdinalIgnoreCase))) throw new IOException("Конфликт источников переноса настроек.");
                var hash = FileHash(source);
                var previous = File.Exists(target) ? FileHash(target) : null;
                if (!source.Equals(target, StringComparison.OrdinalIgnoreCase) && previous is not null && previous != hash)
                    throw new IOException("Конфликт переноса настроек: " + target + ". Существующие данные сохранены.");
                var id = files.Count.ToString("D6");
                var backup = Path.Combine(work, "original", id);
                var prepared = Path.Combine(work, "prepared", id);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(source, backup, true);
                if (FileHash(backup) != hash) throw new IOException("Файл изменился во время резервирования настроек.");
                files.Add(new(source, target, backup, prepared, hash, previous));
            }
            var transformer = new StorageMigrationTransform(map, files);
            for (var index = 0; index < files.Count; index++)
            {
                var file = files[index];
                Directory.CreateDirectory(Path.GetDirectoryName(file.Prepared)!);
                transformer.Prepare(file);
                files[index] = file with { DesiredHash = FileHash(file.Prepared) };
            }
            manifest = new(1, files.ToArray(), directories.ToArray());
            WriteAtomic(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, SettingsJson.Options));
        }
        if (manifest.Version != 1) throw new IOException("Неподдерживаемый журнал переноса настроек.");
        // Check the whole transaction before publishing any file. Resume accepts only our own output.
        foreach (var file in manifest.Files)
        {
            ValidateEntry(file, home, work, map);
            if (FileHash(file.Backup) != file.SourceHash || FileHash(file.Prepared) != file.DesiredHash)
                throw new IOException("Повреждена резервная копия переноса настроек.");
            var current = File.Exists(file.Target) ? FileHash(file.Target) : null;
            if (current != file.PreviousHash && current != file.DesiredHash)
                throw new IOException("Настройки изменились во время переноса: " + file.Target);
            var sourceHash = FileHash(file.Source);
            if (sourceHash != file.SourceHash && !(file.Source.Equals(file.Target, StringComparison.OrdinalIgnoreCase) && sourceHash == file.DesiredHash))
                throw new IOException("Исходные настройки изменились во время переноса: " + file.Source);
        }
        foreach (var directory in manifest.Directories ?? [])
        {
            if (!Within(directory, home)) throw new IOException("Недопустимый каталог в журнале переноса.");
            RequirePhysicalPath(directory);
            Directory.CreateDirectory(directory);
        }
        for (var index = 0; index < manifest.Files.Length; index++)
        {
            var file = manifest.Files[index];
            if (!File.Exists(file.Target) || FileHash(file.Target) != file.DesiredHash)
            {
                RequirePhysicalPath(file.Target);
                Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                var temporary = file.Target + ".migration-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(file.Prepared, temporary);
                    File.Move(temporary, file.Target, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            afterPublish?.Invoke(index);
        }
        WriteAtomic(Path.Combine(work, "complete.json"), JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, CompletedUtc = DateTimeOffset.UtcNow, FileCount = manifest.Files.Length }, SettingsJson.Options));
    }

    private static void ValidateEntry(MigrationFile file, string home, string work, StoragePathMap map)
    {
        if (!Within(file.Target, home) || !Within(file.Backup, Path.Combine(work, "original")) || !Within(file.Prepared, Path.Combine(work, "prepared")) ||
            !(map.Roots.Any(pair => file.Source.Equals(pair.Source, StringComparison.OrdinalIgnoreCase) || Within(file.Source, pair.Source)) ||
              file.Source.Equals(Path.Combine(home, "servers.json"), StringComparison.OrdinalIgnoreCase) || file.Source.Equals(Path.Combine(home, "local-images.json"), StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Недопустимый путь в журнале переноса.");
        RequirePhysicalPath(file.Target); RequirePhysicalPath(file.Backup); RequirePhysicalPath(file.Prepared); RequirePhysicalPath(file.Source);
    }
    internal static bool Within(string path, string root) => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static string FileHash(string path)
    { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return Convert.ToHexString(SHA256.HashData(stream)); }
    internal static void RequirePhysicalPath(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Перенос настроек через файловую ссылку запрещён: " + current);
    }
    internal static void PrivateDirectory(string path)
    {
        RequirePhysicalPath(path);
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var id in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(id, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
    internal static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed class StoragePathMap
{
    internal IReadOnlyList<(string Source, string Target)> Roots { get; }
    internal StoragePathMap(string home, string local, string? sourceHome = null)
    {
        sourceHome ??= home;
        string Gui(string name) => Path.Combine(local, "v8-ci-gui", name);
        string Target(string name) => Path.Combine(home, name.Replace('/', Path.DirectorySeparatorChar));
        Roots = new[] {
            (Gui("projects.json"), Target("projects.json")),
            (Gui("configuration-paths"), Target("preferences/configuration-paths")),
            (Gui("formats"), Target("preferences/formats")),
            (Gui("environments"), Target("preferences/environments")),
            (Gui("build-environments"), Target("preferences/build-environments")),
            (Gui("secrets"), Target("security/secrets")),
            (Gui("policies"), Target("security/policies")),
            (Gui("policy-trust"), Target("security/policy-trust")),
            (Gui("backups"), Target("service/backups")),
            (Gui("operations"), Target("service/operations")),
            (Gui("history-mappings.json"), Target("service/history-mappings.json")),
            (Gui("continuation"), Target("service/continuation")),
            (Gui("imports"), Target("service/imports")),
            // Legacy files might have been supplied manually: retain them outside the disposable cache.
            (Gui("image-files"), Target("service/image-files")),
            (Path.Combine(local,"v8-ci","docker-operations"), Target("service/workspaces/docker-operations")),
            (Path.Combine(sourceHome,"launches"), Target("service/launches")),
            (Path.Combine(sourceHome,"servers.json"), Target("servers.json")),
            (Path.Combine(sourceHome,"local-images.json"), Target("local-images.json"))
        };
    }
    internal string Rewrite(string value)
    {
        foreach (var (source, target) in Roots)
        {
            if (value.Equals(source, StringComparison.OrdinalIgnoreCase)) return target;
            if (value.Length > source.Length && value.StartsWith(source, StringComparison.OrdinalIgnoreCase) && value[source.Length] is '\\' or '/')
                return target + value[source.Length..];
            var forward = source.Replace('\\','/');
            if (value.Equals(forward, StringComparison.OrdinalIgnoreCase)) return target.Replace('\\','/');
            if (value.StartsWith(forward + "/", StringComparison.OrdinalIgnoreCase)) return target.Replace('\\','/') + value[forward.Length..];
        }
        return value;
    }
}
