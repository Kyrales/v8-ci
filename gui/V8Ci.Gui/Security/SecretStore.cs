using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace V8Ci.Gui.Security;

public sealed class SecretStore(string? root = null)
{
    private const int MaximumBlobBytes = 1024 * 1024;
    private readonly string directory = Path.GetFullPath(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "secrets"));
    private static byte[] Entropy(string projectId, string name) => SHA256.HashData(Encoding.UTF8.GetBytes(projectId + "\0" + name.ToUpperInvariant()));
    private string PathFor(string projectId, string name)
    {
        if (string.IsNullOrWhiteSpace(projectId) || !EnvDocument.ValidName(name)) throw new ArgumentException("Некорректное имя секрета.");
        return Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId))), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant()))) + ".bin");
    }
    public async Task SetAsync(string projectId, string name, string? value)
    {
        var path = PathFor(projectId, name);
        if (value is null) { if (File.Exists(path)) File.Delete(path); return; }
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            if (plaintext.Length > MaximumBlobBytes / 2 || value.Contains('\0')) throw new ArgumentException("Недопустимое значение секрета.");
            var encrypted = ProtectedData.Protect(plaintext, Entropy(projectId, name), DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid() + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                { await stream.WriteAsync(encrypted).ConfigureAwait(false); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
    public async Task<string?> GetAsync(string projectId, string name)
    {
        var path = PathFor(projectId, name);
        if (!File.Exists(path)) return null;
        byte[]? plaintext = null;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
            if (stream.Length > MaximumBlobBytes) throw new IOException("Секрет недоступен.");
            var encrypted = new byte[checked((int)stream.Length)]; await stream.ReadExactlyAsync(encrypted).ConfigureAwait(false);
            plaintext = ProtectedData.Unprotect(encrypted, Entropy(projectId, name), DataProtectionScope.CurrentUser);
            return new UTF8Encoding(false, true).GetString(plaintext);
        }
        catch (Exception error) when (error is CryptographicException or DecoderFallbackException)
        { throw new IOException("Не удалось прочитать защищённое значение."); }
        finally { if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext); }
    }
}
