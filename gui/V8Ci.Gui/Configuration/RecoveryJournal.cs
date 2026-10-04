using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V8Ci.Gui.Configuration;

internal sealed record RecoveryEntry(string Path, DocumentRole Role, byte[]? Before, byte[] Desired);
internal sealed record RecoveryPackage(int Version, string ProjectId, string ConfigurationPath, RecoveryEntry[] Files);

internal static class RecoveryJournal
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "backups");
    private const int MaximumPacketBytes = 64 * 1024 * 1024;

    public static string PathFor(DocumentSet documents, string root)
    {
        var projectKey = ConfigurationDocument.Hash(Encoding.UTF8.GetBytes(documents.Project.Id));
        var configKey = ConfigurationDocument.Hash(Encoding.UTF8.GetBytes(documents.ConfigurationPath.ToUpperInvariant()));
        return Path.Combine(Path.GetFullPath(root), projectKey, "pending-" + configKey + ".bin");
    }

    private static byte[] Entropy(DocumentSet documents) => SHA256.HashData(Encoding.UTF8.GetBytes(
        documents.Project.Id + "\0" + documents.ConfigurationPath.ToUpperInvariant()));

    public static async Task WriteAsync(DocumentSet documents, RecoveryPackage package, string root, CancellationToken ct)
    {
        if (package.Files.Length > 64 || package.Files.Sum(f => (long)(f.Before?.Length ?? 0) + f.Desired.Length) > 32 * 1024 * 1024)
            throw new IOException("Пакет восстановления превышает допустимый размер.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(package);
        var encrypted = ProtectedData.Protect(payload, Entropy(documents), DataProtectionScope.CurrentUser);
        var path = PathFor(documents, root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            { await file.WriteAsync(encrypted, ct).ConfigureAwait(false); file.Flush(true); }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            documents.Recovery = package;
            documents.RecoveryPath = path;
            documents.HasUnresolvedWrites = true;
            documents.Notify();
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static async Task LoadAsync(DocumentSet documents, string root, CancellationToken ct)
    {
        var path = PathFor(documents, root);
        if (!File.Exists(path)) return;
        documents.RecoveryPath = path;
        documents.HasUnresolvedWrites = true;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (stream.Length > MaximumPacketBytes) throw new IOException();
            var encrypted = new byte[checked((int)stream.Length)];
            await stream.ReadExactlyAsync(encrypted, ct).ConfigureAwait(false);
            var payload = ProtectedData.Unprotect(encrypted, Entropy(documents), DataProtectionScope.CurrentUser);
            var package = JsonSerializer.Deserialize<RecoveryPackage>(payload) ?? throw new InvalidDataException();
            if (package.Version != 1 || package.ProjectId != documents.Project.Id ||
                !string.Equals(package.ConfigurationPath, documents.ConfigurationPath, StringComparison.OrdinalIgnoreCase) ||
                package.Files is null || package.Files.Length > 64 ||
                package.Files.Any(f => f is null || f.Desired is null || f.Path is null) ||
                package.Files.Sum(f => (long)(f.Before?.Length ?? 0) + f.Desired.Length) > 32 * 1024 * 1024 ||
                package.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != package.Files.Length)
                throw new InvalidDataException();
            foreach (var file in package.Files)
                if (!Path.IsPathFullyQualified(file.Path) || !Enum.IsDefined(file.Role) ||
                    !string.Equals(DocumentPaths.Canonical(file.Path), file.Path, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            foreach (var file in package.Files)
            {
                var document = await documents.AddDocumentAsync(file.Path, file.Role, ct).ConfigureAwait(false);
                var actualHash = document.OriginalHash;
                if (actualHash != Hash(file.Before) && actualHash != Hash(file.Desired)) document.MarkConflict();
                document.SetRecoveredDraft(file.Desired);
            }
            documents.Recovery = package;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException or ArgumentException)
        { documents.RecoveryDiagnostic = "Не удалось прочитать состояние незавершённого сохранения."; }
        documents.Notify();
    }

    public static void Archive(DocumentSet documents)
    {
        if (documents.RecoveryPath is { } path && File.Exists(path))
            File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, "backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid() + ".bin"));
        documents.Recovery = null; documents.RecoveryPath = null;
        documents.RecoveryDiagnostic = null; documents.HasUnresolvedWrites = false; documents.Notify();
    }
    public static string? Hash(byte[]? bytes) => bytes is null ? null : ConfigurationDocument.Hash(bytes);
}
