using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public sealed class CommandBuilder(string executable, V8Ci.Gui.Servers.LocalImageSettingsStore? localImages = null, V8Ci.Gui.Servers.LocalImageBinding? runImage = null)
{
    public OperationSnapshot Create(ProjectIdentity project, DocumentSet documents, CliRequest request,
        IReadOnlyDictionary<string, string> environment, IReadOnlyList<string>? sensitiveValues = null, string? dockerContext = null, Runs.StageSelectionSnapshot? stageSelection = null)
    {
        if (project != documents.Project) throw new ArgumentException("Настройки принадлежат другому проекту.");
        var policy = documents.HostPolicy?.EffectivePath ?? throw new InvalidOperationException("Политика хоста не выбрана.");
        var args = new List<string> { "--config", Path.GetFullPath(documents.ConfigurationPath) };
        if (request is not PlanRequest { CatalogOnly: true }) args.AddRange(["--policy", Path.GetFullPath(policy)]);
        var jsonPreview = request is CleanRequest;
        if (!jsonPreview) args.AddRange(["--gui-events", "--gui-control"]);
        void Option(string flag, string? value)
        {
            if (value is null) return;
            Require(value); args.Add(flag); args.Add(value);
        }
        void PathOption(string flag, string? value) => Option(flag, value is null ? null : Path.GetFullPath(Require(value), project.RepositoryPath));
        void Selection(RunSelection selection, bool positional)
        {
            if (positional) args.Add(Require(selection.Pipeline)); else Option("--pipeline", selection.Pipeline);
            Option("--profile", selection.Profile);
        }
        void OnlyStages(IReadOnlyList<string>? ids, bool conflict = false)
        {
            if (ids is null) return;
            if (ids.Count == 0 || conflict) throw new ArgumentException("Выберите этапы без параметров продолжения CI.");
            foreach (var id in ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) Option("--only-stage", id);
        }
        void Docker(DockerExpectation? docker, bool imageAllowed)
        {
            if (docker is null) return;
            Option("--docker-context", docker.Context); Option("--expected-docker-endpoint", docker.Endpoint);
            if (!imageAllowed && docker.ImageId is not null) throw new ArgumentException("Очистка не принимает идентификатор образа.");
            if (imageAllowed) Option("--expected-docker-image-id", docker.ImageId);
        }
        void Staged(StagedOptions staged, OperationKind kind)
        {
            if (staged.ContextFile is not null && staged.CiProvider is not null) throw new ArgumentException("Выберите файл контекста или CI-провайдер.");
            if (staged.CiProvider is not null && staged.CiProvider != "gitflic") throw new ArgumentException("Неизвестный CI-провайдер.");
            if (kind == OperationKind.Run && (staged.HandoffIn is not null || staged.HandoffOut is null))
                throw new ArgumentException("Для нового staged запуска нужен выходной handoff без входного.");
            if (kind == OperationKind.Validate) args.Add("--staged");
            Option("--through", staged.Through);
            PathOption("--context", staged.ContextFile); Option("--ci-context", staged.CiProvider);
            PathOption(kind == OperationKind.Continue ? "--handoff" : "--handoff-in", staged.HandoffIn);
            PathOption("--handoff-out", staged.HandoffOut);
        }
        OperationKind kind;
        switch (request)
        {
            case ValidateRequest validate:
                kind = OperationKind.Validate; args.Add("validate"); Selection(validate.Selection, false);
                if (validate.Staged is { } validateStaged) Staged(validateStaged, kind);
                OnlyStages(validate.OnlyStageIds, validate.Staged is not null);
                Docker(validate.Docker, true); break;
            case PlanRequest plan:
                kind = OperationKind.Plan; args.AddRange(["plan", Require(plan.Pipeline)]); Option("--profile", plan.Profile);
                OnlyStages(plan.OnlyStageIds, plan.CatalogOnly); if (plan.CatalogOnly) args.Add("--catalog-only"); break;
            case RunRequest run:
                kind = OperationKind.Run; args.Add("run"); Selection(run.Selection, true);
                if (run.Selection.KeepFailedInfobase) args.Add("--keep-failed-infobase");
                if (run.Staged is { } runStaged) Staged(runStaged, kind);
                OnlyStages(run.OnlyStageIds, run.Staged is not null);
                Docker(run.Docker, true); break;
            case ContinueRequest continuation:
                kind = OperationKind.Continue; args.Add("continue"); Staged(continuation.Staged, kind); Docker(continuation.Docker, true); break;
            case CleanupRequest cleanup:
                if (cleanup.RunId == Guid.Empty) throw new ArgumentException("Укажите идентификатор запуска.");
                kind = OperationKind.Cleanup; args.Add("cleanup"); Option("--run-id", cleanup.RunId.ToString());
                if (cleanup.LocalRun) {
                    if (cleanup.RootId is not null) throw new ArgumentException("Для локального запуска каталог CI не нужен.");
                    args.Add("--local");
                }
                Option("--root-id", cleanup.RootId); Docker(cleanup.Docker, false); break;
            case CleanRequest clean:
                if (clean.OlderThan <= TimeSpan.Zero) throw new ArgumentException("Срок хранения должен быть положительным.");
                kind = OperationKind.Clean; args.Add("clean"); Option("--older-than", clean.OlderThan.TotalSeconds.ToString("0.#########", CultureInfo.InvariantCulture) + "s");
                if (clean.LocalRun)
                {
                    if (clean.RootId is not null || clean.RunId is null) throw new ArgumentException("Для локальной сборки укажите ID без каталога CI.");
                    args.Add("--local");
                }
                else Option("--root-id", clean.RootId);
                if (clean.RunId is { } runId)
                { if (runId == Guid.Empty || (!clean.LocalRun && string.IsNullOrEmpty(clean.RootId))) throw new ArgumentException("Укажите ID сборки и каталог истории."); Option("--run-id", runId.ToString()); }
                if (clean.DryRun) args.Add("--dry-run");
                args.Add("--json");
                break;
            default: throw new ArgumentException("Неизвестная команда CLI.");
        }
        var hashes = documents.Documents.ToDictionary(file => file.Path, file => file.OriginalHash, StringComparer.OrdinalIgnoreCase);
        hashes[policy] = documents.HostPolicy?.Preview?.FileHash;
        var profile = (request switch { RunRequest run => run.Selection.Profile, ValidateRequest validate => validate.Selection.Profile, PlanRequest plan => plan.Profile, _ => null })
            ?? (request is CleanupRequest or CleanRequest ? null : documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]));
        string[] executorKeys = request is not (CleanupRequest or CleanRequest) && profile is not null && documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", profile, "executor", "type"]) is not null
            ? ["profiles", profile, "executor"] : ["executor"];
        var runSelection = request switch { RunRequest run => run.Selection, ValidateRequest validate => validate.Selection, _ => null };
        var onlyStages = request switch { RunRequest run => run.OnlyStageIds, ValidateRequest validate => validate.OnlyStageIds, _ => null };
        var configForm = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
        var pipelineNode = runSelection is null ? null : configForm.ReadValue(["pipelines", runSelection.Pipeline]);
        var pipelineSteps = SelectedPipelineSteps.Read(pipelineNode, onlyStages).ToArray();
        var sonarSelected = pipelineSteps.Any(step => step.Kind == "sonar.scan");
        var sonarOnly = sonarSelected && !pipelineSteps.Any(step => step.Kind == "exec" ||
            step.Kind.StartsWith("v8.", StringComparison.Ordinal) && step.Kind != "v8.cleanup");
        string? scannerImage = null;
        if (sonarSelected)
        {
            scannerImage = documents.ReadYamlScalar(documents.ConfigurationPath, ["sonar", "scanner", "image"]) ?? "";
            scannerImage = Regex.Replace(scannerImage, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match => environment.GetValueOrDefault(match.Groups[1].Value) ?? match.Value, RegexOptions.CultureInvariant);
            if (sensitiveValues?.Any(secret => secret.Length != 0 && scannerImage.Contains(secret, StringComparison.Ordinal)) == true)
                throw new InvalidOperationException("Образ SonarScanner ссылается на секретное значение.");
            Option("--sonar-docker-context", documents.ReadYamlScalar(documents.ConfigurationPath, ["sonar", "scanner", "context"]) ?? dockerContext);
        }
        string? image = null;
        V8Ci.Gui.Servers.LocalImageBinding? working=null;
        if (request is RunRequest or ValidateRequest or PlanRequest { CatalogOnly: false } && !sonarOnly && documents.ReadYamlScalar(documents.ConfigurationPath, [.. executorKeys, "type"]) == "docker")
        {
            image = documents.ReadYamlScalar(documents.ConfigurationPath, [.. executorKeys, "image"]) ?? "";
            image = Regex.Replace(image, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match => environment.GetValueOrDefault(match.Groups[1].Value) ?? match.Value, RegexOptions.CultureInvariant);
            working=runImage??localImages?.FindWorkingImage(V8Ci.Gui.Servers.LocalProjectKey.From(documents));
            if(working is not null)
            {image=working.Image.Reference;Option("--execution-image",image);}
            if (sensitiveValues?.Any(secret => secret.Length != 0 && image.Contains(secret, StringComparison.Ordinal)) == true)
                throw new InvalidOperationException("Образ Docker ссылается на секретное значение.");
        }
        if (request is ContinueRequest { Docker.ImageId: { } originalImage }) image = originalImage;
        if (request is ContinueRequest continuationRequest && continuationRequest.Staged.HandoffIn is { } handoffPath)
        {
            var directory = Path.GetFullPath(handoffPath, project.RepositoryPath);
            var manifestPath = DocumentPaths.Canonical(Path.Combine(directory, "handoff.json"));
            using var stream = File.OpenRead(manifestPath);
            if (stream.Length > 1024 * 1024) throw new InvalidOperationException("Манифест handoff превышает допустимый размер.");
            var bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            hashes[manifestPath] = Convert.ToHexString(SHA256.HashData(bytes));
            using var manifest = JsonDocument.Parse(bytes);
            if (manifest.RootElement.GetProperty("version").GetInt32() != 1) throw new InvalidOperationException("Неподдерживаемый формат handoff.");
            if (manifest.RootElement.TryGetProperty("docker_image_id", out var id) && id.ValueKind != JsonValueKind.Null)
            {
                var handoffImage = id.GetString();
                if (handoffImage is null || !Regex.IsMatch(handoffImage, @"\Asha256:[a-f0-9]{64}\z", RegexOptions.CultureInvariant))
                    throw new InvalidOperationException("В handoff отсутствует полный ID образа Docker.");
                if (continuationRequest.Docker?.ImageId is { } expected && handoffImage != expected)
                    throw new InvalidOperationException("Выбранный образ отличается от handoff.");
                image = handoffImage;
            }
            else image = null; // The receiving project's current executor does not define the original run identity.
            foreach (var name in new[] { "run.json", "plan.json", "ci-context.json" })
            {
                var path = DocumentPaths.Canonical(Path.Combine(directory, name));
                using var file = File.OpenRead(path); hashes[path] = Convert.ToHexString(SHA256.HashData(file));
            }
            // CLI staged preflight verifies manifest/index/generation/artifacts; this preview grants no trust.
        }
        var localBinding = working ?? (request is RunRequest or ValidateRequest && image is not null
            ? localImages?.FindBinding(V8Ci.Gui.Servers.LocalProjectKey.From(documents), profile, image) : null);
        var expectation = request is not (RunRequest or ValidateRequest)?null:localBinding is { } binding
            ? new DockerExpectation(binding.Image.Context, binding.Image.Endpoint, binding.Image.Id)
            : request is RunRequest or ValidateRequest && image is not null ? V8Ci.Gui.Docker.ImageSettings.AppliedImage(documents, profile, image) : null;
        if (expectation is { } applied)
        {
            if (dockerContext is not null && dockerContext != applied.Context)
                throw new InvalidOperationException("Образ применён для другого Docker context. Выберите и примените образ для нужного context.");
            void Pin(string flag, string value)
            {
                var index = args.IndexOf(flag);
                if (index >= 0 && args[index + 1] != value) throw new InvalidOperationException("Выбранная идентичность Docker отличается от применённого образа.");
                if (index < 0) Option(flag, value);
            }
            Pin("--docker-context", applied.Context); Pin("--expected-docker-endpoint", applied.Endpoint); Pin("--expected-docker-image-id", applied.ImageId!);
        }
        if (kind is OperationKind.Validate or OperationKind.Run or OperationKind.Continue or OperationKind.Cleanup &&
            dockerContext is not null && image is not null && !args.Contains("--docker-context")) Option("--docker-context", dockerContext);
        var contextIndex = args.IndexOf("--context");
        if (contextIndex >= 0)
        {
            var path = args[contextIndex + 1];
            if (File.Exists(path)) { using var stream = File.OpenRead(path); hashes[path] = Convert.ToHexString(SHA256.HashData(stream)); }
            else hashes[path] = null;
        }
        var resourceKeys = new List<string>();
        if (kind == OperationKind.Run)
        {
            resourceKeys.Add("run-isolation|v1");
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            var infobase = (profile is null ? null : form.ReadValue(["profiles", profile, "infobase"])) ?? form.ReadValue(["infobase"]);
            if (infobase is System.Text.Json.Nodes.JsonObject server && server["type"]?.ToString() == "server")
            {
                string Expand(string value) => Regex.Replace(value, @"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", match => environment.GetValueOrDefault(match.Groups[1].Value) ?? match.Value);
                var host = Expand(server["server"]?.ToString() ?? "").Trim().ToLowerInvariant();
                if (host.EndsWith(":1541", StringComparison.Ordinal)) host = host[..^5];
                var databases = server["databases"] as JsonObject;
                IEnumerable<string> selectedDatabases;
                if (pipelineNode is JsonObject)
                {
                    selectedDatabases = pipelineSteps.Select(step =>
                    {
                        if (step.Settings?.ContainsKey("database") == true) return step.Settings["database"]?.ToString() ?? "";
                        return step.Kind switch
                        {
                            "v8.prepare" => databases?["prepare"]?.ToString() ?? "",
                            "v8.syntax" => databases?["syntax"]?.ToString() ?? "",
                            "v8.test.yaxunit" => databases?["yaxunit"]?.ToString() ?? "",
                            "v8.test.va" when int.TryParse(step.Settings?["legacy_va_index"]?.ToString(), out var index) && index > 0 =>
                                Expand(databases?["va"]?.ToString() ?? "").Split(',').ElementAtOrDefault(index - 1) ?? "",
                            _ => ""
                        };
                    }).Select(Expand);
                }
                else if (databases is not null)
                    selectedDatabases = databases.Where(item => stageSelection is not { Mode: "subset" } scope || item.Key switch {
                        "prepare" => scope.Ids.Contains("v8.prepare") || scope.Ids.Contains("v8.make.cf") || scope.Ids.Contains("v8.make.cfe"),
                        "syntax" => scope.Ids.Contains("v8.syntax"), "yaxunit" => scope.Ids.Contains("v8.test.yaxunit"),
                        "va" => scope.Ids.Any(id => id == "v8.test.va" || id.StartsWith("v8.test.va.", StringComparison.Ordinal)),
                        _ => false
                    }).SelectMany(item => Expand(item.Value?.ToString() ?? "").Split(',').Where((value, index) => item.Key != "va" || stageSelection is not { Mode: "subset" } scope || scope.Ids.Contains("v8.test.va") || scope.Ids.Contains("v8.test.va." + (index + 1))));
                else if (sonarOnly) selectedDatabases = [];
                else throw new InvalidOperationException("Для серверного профиля нужны явные имена баз этапов.");
                foreach (var database in selectedDatabases.Select(name => name.Trim()).Where(name => name.Length != 0).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                        var identity = host + "|" + database.Trim().ToLowerInvariant();
                        resourceKeys.Add("server-db|" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity))));
                        var dbmsIdentity = Expand(server["dbms"]?["server"]?.ToString() ?? "").Trim().ToLowerInvariant() + "|" + database.Trim().ToLowerInvariant();
                        resourceKeys.Add("dbms-db|" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dbmsIdentity))));
                }
            }
        }
        return new OperationSnapshot(Guid.NewGuid(), project, kind, Path.GetFullPath(Require(executable)), args, project.RepositoryPath, environment,
            hashes.Keys.ToArray(), sensitiveValues, hashes, documents.CanExecute && documents.HostPolicy?.IsTrusted == true, image, resourceKeys, stageSelection: stageSelection)
            { SonarScannerImageReference = scannerImage };
    }

    private static string Require(string value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0')
        ? value : throw new ArgumentException("Не задан обязательный параметр команды.");
}
