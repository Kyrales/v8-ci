using System.IO;
using System.Text.Json;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Servers;

internal sealed record RegistryLoginEntry(string Host, string Username);

internal sealed class RegistryLoginHistory(string? root = null)
{
    private readonly string directory = root ?? UserStorage.Root;

    internal IReadOnlyList<RegistryLoginEntry> List(string connectionKey)
    {
        using var lease = Acquire();
        return Read().GetValueOrDefault(connectionKey) ?? [];
    }

    internal void Remember(string connectionKey, string host, string username)
    {
        host = ServerRegistry.NormalizeHost(host);
        using var lease = Acquire();
        var records = Read();
        var previous = records.GetValueOrDefault(connectionKey) ?? [];
        records[connectionKey] = [new(host, username), ..previous.Where(entry => entry.Host != host)];
        var path = Path.Combine(directory, "registry-logins.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(records));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private Dictionary<string, RegistryLoginEntry[]> Read()
    {
        var path = Path.Combine(directory, "registry-logins.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, RegistryLoginEntry[]>>(File.ReadAllText(path))
                ?? throw new IOException("Не удалось прочитать список registry.")
            : [];
    }

    private FileStream Acquire()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "registry-logins.lock");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && DateTime.UtcNow < deadline)
            { Thread.Sleep(20); }
        }
    }
}
