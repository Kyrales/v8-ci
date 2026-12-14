using System.IO;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    internal async Task<IReadOnlyList<string>> ReadStageDetailAsync(string stageId, string category, CancellationToken ct)
    {
        if (CurrentRun is not { } run) return [];
        if (category == "infrastructure")
            return GetStageFailure(stageId) is { Length: > 0 } failure ? [failure] : [];
        var stage = run.Plan.FirstOrDefault(stage => stage.Id == stageId);
        var observed = run.Stages.FirstOrDefault(stage => stage.Id == stageId);
        if (stage is null || observed is null) return [];
        var attempt = observed.Attempts.LastOrDefault()?.Number ?? 1;
        var kind = stage.Kind ?? stage.Id;
        var directory = kind switch
        {
            "v8.syntax" => $"results/tests/syntax/attempt-{attempt}",
            "v8.test.yaxunit" => $"results/tests/yaxunit/attempt-{attempt}",
            "v8.test.va" when stage.VaGroupIndex is { } index =>
                $"results/tests/va/{(stage.Id.StartsWith("v8.test.va.", StringComparison.Ordinal) ? stage.Id : $"v8.test.va.{index + 1}")}/attempt-{attempt}",
            "v8.test.va" => $"results/tests/va/attempt-{attempt}",
            _ => null,
        };
        if (directory is null) return [];
        var files = run.Artifacts.Where(file => file.RelativePath.StartsWith(directory + "/", StringComparison.Ordinal) &&
            file.Size is >= 0 and <= 2 * 1024 * 1024 &&
            (file.RelativePath.EndsWith("/junit.xml", StringComparison.Ordinal) ||
                file.RelativePath.EndsWith("-result.json", StringComparison.Ordinal))).Take(192).ToArray();
        if (files.Length == 0) return [];
        string? remote = null;
        if (IsRemoteMode)
            remote = await GetArtifactFolderAsync(new ResultArtifact("", directory, files.Length, true, ""), ct);
        var results = new List<string>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var root = remote ?? run.Root;
            var relative = remote is null ? file.RelativePath : file.RelativePath[(directory.Length + 1)..];
            var path = new ResultLinks().ResolveArtifact(root, relative);
            if (path is null || new FileInfo(path).Length != file.Size) continue;
            try
            {
                if (kind == "v8.test.va")
                {
                    if (category != "failed") continue;
                    using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, ct));
                    var test = document.RootElement;
                    if (test.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String &&
                        state.GetString() is "failed" or "broken" && test.TryGetProperty("name", out var name) &&
                        name.ValueKind == JsonValueKind.String)
                        results.Add(MaskResultDetail(name.GetString() ?? ""));
                }
                else
                {
                    using var stream = File.OpenRead(path);
                    using var xml = XmlReader.Create(stream, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null,
                        MaxCharactersInDocument = 2 * 1024 * 1024,
                    });
                    var report = XDocument.Load(xml);
                    foreach (var test in report.Descendants().Where(node => node.Name.LocalName == "testcase"))
                    {
                        var issue = test.Elements().FirstOrDefault(node =>
                            node.Name.LocalName == (category == "failed" ? "failure" : "error") ||
                            kind == "v8.syntax" && node.Name.LocalName == "failure");
                        if (issue is not null)
                        {
                            var caption = string.Join(" · ", new[] { test.Attribute("name")?.Value, issue.Attribute("message")?.Value, issue.Value }
                                .Where(value => !string.IsNullOrWhiteSpace(value)));
                            results.Add(MaskResultDetail(caption[..Math.Min(caption.Length, 2000)]));
                        }
                    }
                }
            }
            catch (Exception error) when (error is JsonException or XmlException or IOException or UnauthorizedAccessException) { }
            if (results.Count >= 200) break;
        }
        return CurrentRun?.RunId == run.RunId ? results.Take(200).ToArray() : [];
    }
}
