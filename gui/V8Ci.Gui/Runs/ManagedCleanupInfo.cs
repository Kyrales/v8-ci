using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record ManagedResourceInfo(string Kind, string Path)
{
    public string KindLabel => Kind switch { "step-infobase" => "База этапа", "staging-one-cd" => "Промежуточная база",
        "prepared-one-cd" => "Подготовленная база", "prepared-dump" => "Выгрузка базы", "ibcmd-data" => "Данные ibcmd", _ => Kind };
}
public sealed record ManagedCleanupInfo(CleanupRequest Request, string RunRoot, IReadOnlyList<ManagedResourceInfo> Resources)
{
    public bool IsGuaranteedPreview => false;
    public static async Task<ManagedCleanupInfo> LoadAsync(Guid runId, string rootId, string runRoot, CancellationToken ct)
    {
        var root = System.IO.Path.GetFullPath(runRoot);
        if (runId == Guid.Empty || string.IsNullOrEmpty(rootId) || rootId == "local" ||
            System.IO.Path.GetFileName(root) != runId.ToString() || !ResultLinks.UnchangedPhysicalPath(root))
            throw new IOException("Не подтверждён managed запуск.");
        var path = System.IO.Path.Combine(root, "run.json");
        if (!ResultLinks.UnchangedPhysicalPath(path)) throw new IOException("Файл состояния перенаправлен.");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.Asynchronous);
        if (stream.Length > 4 * 1024 * 1024) throw new IOException("Файл состояния слишком большой.");
        using var parsed = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        StrictJson.RequireUniqueKeys(parsed.RootElement);
        DockerExpectation? docker = null;
        if (parsed.RootElement.TryGetProperty("docker_identity", out var identity) && identity.ValueKind != JsonValueKind.Null)
        {
            var context = identity.GetProperty("context").GetString(); var endpoint = identity.GetProperty("endpoint").GetString();
            if (string.IsNullOrWhiteSpace(context) || context.Length > 256 || context.Any(char.IsControl) ||
                string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 4096 || endpoint.Any(char.IsControl) ||
                Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && (uri.UserInfo.Length != 0 || uri.Query.Length != 0))
                throw new JsonException("Не подтверждена сохранённая идентичность Docker.");
            docker = new(context, endpoint, null);
        }
        var resources = new List<ManagedResourceInfo>();
        if (parsed.RootElement.TryGetProperty("database_payloads", out var payloads))
        {
            if (payloads.ValueKind != JsonValueKind.Array || payloads.GetArrayLength() > 4096) throw new JsonException();
            foreach (var item in payloads.EnumerateArray())
            {
                var kind = item.GetProperty("kind").GetString(); var value = item.GetProperty("path").GetString();
                if (kind is not ("staging-one-cd" or "prepared-one-cd" or "prepared-dump" or "step-infobase" or "ibcmd-data") ||
                    string.IsNullOrEmpty(value) || value.Length > 4096 || value.Any(char.IsControl)) throw new JsonException();
                resources.Add(new(kind, value));
            }
        }
        return new(new(runId, rootId, docker), root, resources.AsReadOnly());
    }
}
