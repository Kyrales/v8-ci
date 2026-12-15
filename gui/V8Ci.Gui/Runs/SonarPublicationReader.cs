using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record SonarPublicationResult(bool HasEvidence, Uri? Url, string Status);

public sealed class SonarPublicationReader
{
    private const string RelativePath = "results/sonar/sonar.scan/result.json";
    private const int Limit = 256 * 1024;
    public async Task<SonarPublicationResult> ReadAsync(RunObservation run, IReadOnlyList<string> secrets, CancellationToken ct)
    {
        var artifacts = run.Artifacts.Where(item => item.RelativePath == RelativePath).ToArray();
        if (artifacts.Length == 0) return new(false, null, "SonarQube: нет данных");
        try
        {
            if (artifacts.Length != 1) throw new IOException();
            var artifact = artifacts[0];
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
            var value = parsed.RootElement;
            if (value.GetProperty("status").GetString() == "failed") return new(true, null, "Ошибка отправки отчёта в SonarQube");
            if (value.GetProperty("status").GetString() != "submitted") throw new JsonException();
            var stageId = run.Plan.SingleOrDefault(item => item.Kind == "sonar.scan")?.Id ?? "sonar.scan";
            var stage = run.Stages.SingleOrDefault(item => item.Id == stageId);
            var attempt = value.GetProperty("attempt").GetInt32();
            if (run.IsStale || stage?.State != "succeeded" || attempt <= 0 || stage.Attempts.LastOrDefault()?.Number != attempt)
                return new(true, null, "SonarQube: отправка не подтверждена");
            var manifest = value.GetProperty("input_manifest_sha256").GetString();
            if (manifest?.Length != 64 || manifest.Any(c => !Uri.IsHexDigit(c))) throw new JsonException();
            var submission = value.GetProperty("submission");
            var links = new ResultLinks();
            var uri = links.ResolveAllure(submission.GetProperty("dashboard_url").GetString() ?? "", secrets) ?? throw new IOException();
            var task = links.ResolveAllure(submission.GetProperty("ce_task_url").GetString() ?? "", secrets) ?? throw new IOException();
            if (uri.Fragment.Length != 0 || task.Fragment.Length != 0 || uri.Scheme != task.Scheme || uri.Authority != task.Authority) throw new IOException();
            return new(true, uri, "Отчёт отправлен, обработка в SonarQube");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { return new(true, null, "Результат SonarQube недоступен"); }
    }
}
