using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace V8Ci.Gui.Configuration;

public sealed record FormatPreference(string? Format, string? Diagnostic);

public sealed class FormatPreferences
{
    private const int MaximumBytes = 4096;
    private readonly string directory;
    public FormatPreferences(string projectId, string? root = null)
    {
        if (string.IsNullOrEmpty(projectId)) throw new ArgumentException("Некорректный идентификатор проекта.");
        var projectKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectId)));
        directory = Path.Combine(root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "formats"), projectKey);
    }
    private string PreferencePath(string documentPath) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(documentPath).ToUpperInvariant()))) + ".json");

    public FormatPreference Read(string documentPath)
    {
        var path = PreferencePath(documentPath);
        try
        {
            if (!File.Exists(path)) return new(null, null);
            if (new FileInfo(path).Length > MaximumBytes) throw new InvalidDataException();
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > MaximumBytes) throw new InvalidDataException();
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 || !json.RootElement.TryGetProperty("format", out var format)) throw new InvalidDataException();
            var selected = format.ValueKind == JsonValueKind.Null ? null : format.ValueKind == JsonValueKind.String ? format.GetString() : throw new InvalidDataException();
            if (selected is not (null or "vanessa" or "vanessa-runner")) throw new InvalidDataException();
            return new(selected, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { return new(null, "Не удалось прочитать сохранённый формат. Выберите формат повторно."); }
    }

    public void Save(string documentPath, string? format)
    {
        if (format is not (null or "vanessa" or "vanessa-runner")) throw new ArgumentException("Неподдерживаемый формат.");
        var path = PreferencePath(documentPath);
        Directory.CreateDirectory(directory);
        if (Read(documentPath).Diagnostic is not null && File.Exists(path))
        {
            if (new FileInfo(path).Length > MaximumBytes) throw new IOException("Файл настроек формата превышает допустимый размер.");
            File.Copy(path, path + ".corrupt-" + Guid.NewGuid());
        }
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { format });
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
