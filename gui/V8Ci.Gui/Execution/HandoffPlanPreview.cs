using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

// Integrity preview only. CLI preflight still verifies identity, permissions and generation.
public static class HandoffPlanPreview
{
    public static IReadOnlyList<PlannedStage> Read(string directory, IReadOnlyList<string>? secrets = null)
    {
        byte[] ReadFile(string name)
        {
            var path = Path.GetFullPath(Path.Combine(directory, name));
            if (!ProjectCatalog.FinalPath(path).Equals(ProjectCatalog.NormalizeAbsolutePath(path), StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь пакета изменился.");
            using var stream = File.OpenRead(path);
            if (stream.Length > 4 * 1024 * 1024) throw new IOException("Файл пакета слишком большой.");
            var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes); return bytes;
        }
        using var manifest = JsonDocument.Parse(ReadFile("handoff.json"));
        StrictJson.RequireUniqueKeys(manifest.RootElement);
        if (manifest.RootElement.GetProperty("version").GetInt32() != 1) throw new JsonException();
        var entries = manifest.RootElement.GetProperty("artifacts").EnumerateArray().Where(entry => entry.GetProperty("path").GetString() == "plan.json").ToArray();
        if (entries.Length != 1) throw new JsonException();
        var plan = ReadFile("plan.json");
        if (entries[0].GetProperty("size").GetInt64() != plan.Length ||
            !Convert.ToHexString(SHA256.HashData(plan)).Equals(entries[0].GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase)) throw new IOException("План не соответствует пакету.");
        return CliPlan.Parse(new UTF8Encoding(false, true).GetString(plan), secrets);
    }
}
