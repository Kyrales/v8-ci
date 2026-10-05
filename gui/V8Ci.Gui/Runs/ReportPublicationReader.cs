using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record ReportPublicationResult(bool HasEvidence, Uri? Url, string Status);

public sealed class ReportPublicationReader
{
    private const string RelativePath = "results/publications/report.publish/result.json";
    private const int Limit = 1024 * 1024;
    public async Task<ReportPublicationResult> ReadAsync(RunObservation run, IReadOnlyList<string> secrets, CancellationToken ct)
    {
        var artifact = run.Artifacts.SingleOrDefault(item => item.RelativePath == RelativePath);
        if (artifact is null) return new(false, null, "Allure: нет данных");
        try
        {
            var file = new ResultLinks().ResolveArtifact(run.Root, RelativePath) ?? throw new IOException();
            if (artifact.Size is < 0 or > Limit || artifact.Sha256.Length != 64) throw new IOException();
            await using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length != artifact.Size) throw new IOException();
            using var buffer = new MemoryStream(); var block = new byte[8192]; int count;
            while ((count = await input.ReadAsync(block, ct).ConfigureAwait(false)) != 0)
            { if (buffer.Length + count > Limit) throw new IOException(); buffer.Write(block, 0, count); }
            var bytes = buffer.ToArray();
            if (bytes.Length != artifact.Size || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(artifact.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException();
            using var parsed = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(bytes));
            StrictJson.RequireUniqueKeys(parsed.RootElement);
            var value = parsed.RootElement; var command = value.GetProperty("command").GetString();
            if (command is not ("succeeded" or "infra-failed" or "cancelled" or "test-failed")) throw new JsonException();
            var publication = value.GetProperty("publication");
            if (publication.ValueKind == JsonValueKind.Null)
                return new(true, null, command == "cancelled" ? "Публикация Allure отменена" : command == "infra-failed" ? "Ошибка публикации Allure" : "Отчёт Allure не опубликован");
            if (command != "succeeded" || publication.GetProperty("kind").GetString() != "report") throw new JsonException();
            var result = publication.GetProperty("result");
            switch (result.GetProperty("outcome").GetString())
            {
                case "disabled": return new(true, null, "Публикация Allure отключена");
                case "dry-run": return new(true, null, "Allure: пробная публикация");
                case "published":
                    var candidate = result.GetProperty("report_url").GetString() ?? throw new JsonException();
                    var uri = new ResultLinks().ResolveAllure(candidate, secrets) ?? throw new IOException();
                    return new(true, uri, "Allure: открыть отчёт ↗");
                default: throw new JsonException();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { return new(true, null, "Результат публикации Allure недоступен"); }
    }
}
