using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Servers;

internal sealed partial class ServerDirectRun
{
    internal static async Task<(string Text, string Hash)> ReadDirectConfigurationAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        using var reader = new StreamReader(new MemoryStream(bytes));
        return (await reader.ReadToEndAsync(ct), Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static JsonObject ProjectConfiguration(string configuration, string pipeline, string executionProfile, string image)
    {
        JsonObject effective;
        try { effective = ParseConfiguration(configuration); }
        catch (YamlDotNet.Core.YamlException error)
        { throw new IOException("Не удалось прочитать конфигурацию проекта. Проверьте синтаксис YAML.", error); }
        var implicitProfile = string.IsNullOrWhiteSpace(executionProfile);
        if (implicitProfile) executionProfile = "__direct";
        var selected = implicitProfile ? new JsonObject() : effective["profiles"]?[executionProfile]?.DeepClone() as JsonObject;
        if (selected is null || effective["pipelines"]?[pipeline] is not { } selectedPipeline)
            throw new InvalidOperationException("Выберите существующие профиль и конвейер проекта.");

        var executor = (selected["executor"] ?? effective["executor"])?.DeepClone() as JsonObject ?? new JsonObject();
        executor["type"] = "docker";
        executor["image"] = image;
        selected["executor"] = executor;
        effective["profiles"] = new JsonObject { [executionProfile] = selected };
        effective.Remove("executor");
        if (selected["infobase"] is not null) effective.Remove("infobase");
        effective["pipelines"] = new JsonObject { [pipeline] = selectedPipeline.DeepClone() };
        effective["default_pipeline"] = pipeline;
        effective["default_profile"] = executionProfile;
        return effective;
    }

    internal static async Task<StageSelectionCatalog> ReadStageCatalogAsync(DocumentSet project, string configuration,
        string pipeline, string executionProfile, string image, CancellationToken ct,
        IReadOnlyList<string>? sensitiveValues = null, string? executable = null)
    {
        var projection = ProjectConfiguration(configuration, pipeline, executionProfile, image);
        var directory = UserStorage.CreateTemporaryDirectory("v8-ci-stage-catalog-");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        CliInvocation? invocation = null;
        try
        {
            var file = Path.Combine(directory, "config.json");
            await File.WriteAllTextAsync(file, projection.ToJsonString(), deadline.Token);
            var snapshot = new OperationSnapshot(Guid.NewGuid(), project.Project, OperationKind.Plan,
                executable ?? Path.Combine(AppContext.BaseDirectory, "v8-ci.exe"),
                ["--config", file, "plan", pipeline, "--profile", projection["default_profile"]!.GetValue<string>(), "--catalog-only"],
                project.Project.RepositoryPath, new Dictionary<string, string>(), []);
            invocation = await new CliClient().StartAsync(snapshot, deadline.Token);
            var output = new StringBuilder();
            await foreach (var line in invocation.Output.ReadAllAsync(deadline.Token))
            {
                if (line.Stream != CliOutputStream.StandardOutput) continue;
                if (output.Length + line.Text.Length > 1024 * 1024)
                    throw new IOException("Каталог этапов превышает допустимый размер.");
                output.AppendLine(line.Text);
            }
            if (await invocation.Completion.WaitAsync(deadline.Token) != 0 || invocation.DroppedOutputLines != 0)
                throw new IOException("Не удалось получить каталог этапов. Проверьте конфигурацию и версию локального v8-ci.");
            try { return StageSelectionCatalog.Parse(output.ToString(), sensitiveValues); }
            catch (Exception error) when (error is JsonException or KeyNotFoundException or ArgumentException or InvalidOperationException)
            { throw new IOException("Локальный v8-ci вернул некорректный каталог этапов.", error); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Локальный v8-ci не вернул каталог этапов за 30 секунд.");
        }
        finally
        {
            try
            {
                if (invocation is not null && !invocation.Completion.IsCompleted) await invocation.StopProbeAsync();
            }
            finally { Directory.Delete(directory, recursive: true); }
        }
    }

    private async Task CheckStageSelectionSupportAsync(CancellationToken ct)
    {
        var binary = ServerSsh.Quote(ServerSsh.ValidateAbsolutePath(profile.BinaryPath));
        var result = await ssh.RunAsync(binary + " run --help", ct, timeout: TimeSpan.FromSeconds(15));
        if (result.ExitCode != 0 || !Regex.IsMatch(result.Output, @"(?m)^\s+(?:-[A-Za-z],\s+)?--only-stage(?=\s|=|$)"))
            throw new DirectStageSelectionException("Серверный v8-ci не поддерживает --only-stage. Обновите CLI для частичного запуска.");
    }
}
