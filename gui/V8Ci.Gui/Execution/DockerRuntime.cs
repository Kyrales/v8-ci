using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Execution;

public sealed record DockerExecutionIdentity(string Context, string Endpoint, string ImageReference, string ImageId, string ContextFingerprint);

public sealed class DockerRuntime(string executable, IReadOnlyDictionary<string, string>? probeEnvironment = null)
{
    // Cold CLI startup on the Windows runner can exceed ten seconds.
    internal TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> hostEnvironment = new(StringComparer.OrdinalIgnoreCase)
    { "PATH", "PATHEXT", "SystemRoot", "WINDIR", "SystemDrive", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "DOTNET_ROOT", "DOCKER_CONFIG", "DOCKER_HOST", "DOCKER_CONTEXT", "DOCKER_TLS_VERIFY", "DOCKER_CERT_PATH", "DOCKER_API_VERSION", "DOCKER_CUSTOM_HEADERS" };

    public static string LocateExecutable(IReadOnlyDictionary<string, string> environment)
    {
        foreach (var directory in environment.GetValueOrDefault("PATH", "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), "docker.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        throw new IOException("Docker не найден. Установите Docker Desktop и перезапустите приложение.");
    }

    public async Task<DockerExecutionIdentity> InspectAsync(OperationSnapshot owner, string? context, string imageReference, CancellationToken ct)
    {
        if (!Regex.IsMatch(imageReference, @"\A[a-zA-Z0-9\[][a-zA-Z0-9._/:\[\]-]*(?:@sha256:[a-fA-F0-9]{64})?\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Укажите образ Docker без неразрешённых переменных.");
        context ??= owner.Environment.GetValueOrDefault("DOCKER_CONTEXT");
        if (string.IsNullOrWhiteSpace(context)) context = (await ProbeAsync(owner, ["context", "show"], ct).ConfigureAwait(false)).Trim();
        if (string.IsNullOrWhiteSpace(context) || context.Any(char.IsControl)) throw new IOException("Docker вернул неизвестный context.");
        var before = await InspectContextAsync(owner, context, ct).ConfigureAwait(false);
        var imageJson = await ProbeAsync(owner, ["--context", context, "image", "inspect", imageReference, "--format", "{{json .Id}}"], ct).ConfigureAwait(false);
        var id = JsonSerializer.Deserialize<string>(imageJson);
        if (id is null || !Regex.IsMatch(id, @"\Asha256:[a-f0-9]{64}\z", RegexOptions.CultureInvariant)) throw new IOException("Docker не вернул полный ID образа.");
        var after = await InspectContextAsync(owner, context, ct).ConfigureAwait(false);
        if (before != after) throw new IOException("Docker context изменился во время проверки.");
        return new(context, before.Endpoint, imageReference, id, before.Fingerprint);
    }

    public async Task<bool> IsCurrentAsync(OperationSnapshot owner, DockerExecutionIdentity identity, CancellationToken ct)
    {
        try { return await InspectAsync(owner, identity.Context, identity.ImageReference, ct).ConfigureAwait(false) == identity; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or TimeoutException or KeyNotFoundException or ArgumentException) { return false; }
    }

    internal async Task<(string Endpoint, string Fingerprint)> InspectContextAsync(OperationSnapshot owner, string context, CancellationToken ct)
    {
        using var parsed = JsonDocument.Parse(await ProbeAsync(owner, ["context", "inspect", context], ct).ConfigureAwait(false));
        var records = parsed.RootElement;
        if (records.ValueKind != JsonValueKind.Array || records.GetArrayLength() != 1) throw new IOException("Docker вернул неоднозначный context.");
        var record = records[0];
        if (record.GetProperty("Name").GetString() != context) throw new IOException("Docker вернул другой context.");
        var endpoint = record.GetProperty("Endpoints").GetProperty("docker").GetProperty("Host").GetString();
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Any(char.IsControl) ||
            Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && (uri.UserInfo.Contains(':') || uri.Query.Length != 0))
            throw new IOException("Docker вернул неподдерживаемый адрес подключения.");
        var fingerprint = new StringBuilder(record.GetRawText());
        if (record.TryGetProperty("TLSMaterial", out var material) && material.TryGetProperty("docker", out var files) && files.GetArrayLength() != 0)
        {
            var root = record.GetProperty("Storage").GetProperty("TLSPath").GetString();
            if (root is null || !Path.IsPathFullyQualified(root)) throw new IOException("Не найден каталог сертификатов Docker context.");
            foreach (var file in files.EnumerateArray().Select(value => value.GetString()).Order(StringComparer.Ordinal))
            {
                if (file is not ("ca.pem" or "cert.pem" or "key.pem")) throw new IOException("Неподдерживаемый файл сертификата Docker context.");
                var hash = await ReadinessService.HashAsync(Path.Combine(root, "docker", file), ct).ConfigureAwait(false);
                if (hash is null) throw new IOException("Не найден сертификат Docker context.");
                fingerprint.Append('|').Append(file).Append(':').Append(hash);
            }
        }
        return (endpoint, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString()))));
    }

    internal const string RepoTagsCountFormat = "{{if .RepoTags}}{{len .RepoTags}}{{else}}0{{end}}";
    internal const string ProbeDiagnosticKey = "v8-ci.docker.probe";

    internal static bool IsInspectionArguments(IReadOnlyList<string> args) => args.SequenceEqual(new[] { "context", "show" }) ||
        args.Count == 5 && args[0] == "--context" && args[2] == "info" && args[3] == "--format" && args[4] == "{{json .}}" ||
        args.SequenceEqual(new[] { "context", "ls", "--format", "{{json .}}" }) ||
        args.Count == 3 && args[0] == "context" && args[1] == "inspect" ||
        args.Count == 7 && args[0] == "--context" && args[2] == "ps" && args[3] == "-aq" && args[4] == "--no-trunc" && args[5] == "--filter" && args[6].StartsWith("ancestor=sha256:", StringComparison.Ordinal) ||
        args.Count == 7 && args[0] == "--context" && args[2] == "image" && args[3] == "inspect" && args[5] == "--format" && args[6] is "{{json .Id}}" or "{{index .Config.Labels \"v8-ci.build-operation\"}}" or RepoTagsCountFormat or V8Ci.Gui.Docker.DockerClient.InspectFormat or V8Ci.Gui.Docker.DockerClient.ComponentFormat or V8Ci.Gui.Docker.LocalImageCatalog.MetadataFormat or V8Ci.Gui.ProjectFiles.ProjectFilesImages.MetadataFormat ||
        args.Count is >= 8 and <= 22 && args[0] == "--context" && args[2] == "image" && args[3] == "inspect" &&
        args[^2] == "--format" && args[^1] == V8Ci.Gui.Docker.LocalImageCatalog.MetadataFormat &&
        args.Skip(4).Take(args.Count-6).All(id=>Regex.IsMatch(id,@"\Asha256:[a-f0-9]{64}\z",RegexOptions.CultureInvariant)) ||
        args.Count == 8 && args[0] == "--context" && args[2] == "image" && args[3] == "ls" && args[4] == "--all" && args[5] == "--no-trunc" && args[6] == "--format" && args[7] == "{{.ID}}" ||
        args.Count == 8 && args[0] == "--context" && args[2] == "image" && args[3] == "ls" && args[4] == "--no-trunc" && args[5] == "--digests" && args[6] == "--format" && args[7] == "{{json .}}" ||
        (args.Count == 7 || args.Count == 9 && args[7] == "--filter" && args[8].StartsWith("reference=", StringComparison.Ordinal)) &&
        args[0] == "--context" && args[2] == "image" && args[3] == "ls" && args[4] == "--no-trunc" && args[5] == "--format" && args[6] == "{{json .}}";

    internal async Task<string> ProbeAsync(OperationSnapshot owner, IReadOnlyList<string> args, CancellationToken ct)
    {
        var environment = CreateHostEnvironment(owner.Environment);
        if (probeEnvironment is not null) foreach (var entry in probeEnvironment) environment[entry.Key] = entry.Value;
        var snapshot = new OperationSnapshot(Guid.NewGuid(), owner.Project, OperationKind.Plan, executable, args, owner.WorkingDirectory, environment, [], sensitiveValues: []);
        var invocation = await new CliClient().StartAsync(snapshot, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(ProbeTimeout);
        var text = new StringBuilder(); var oversized = false;
        var imageInspection = args.Count >= 5 && args[2] == "image" && args[3] == "inspect";
        var singleImage = imageInspection && args.Count == 7;
        var missingImage = false;
        var unavailable = false;
        var hasContext = args.Count > 2 && args[0] == "--context";
        Exception Failure(Exception error, string outcome)
        {
            error.Data[ProbeDiagnosticKey] = $"docker {string.Join(" ", args)} · {outcome}";
            return error;
        }
        try
        {
            await foreach (var line in invocation.Output.ReadAllAsync(deadline.Token).ConfigureAwait(false))
            {
                if (line.Stream == CliOutputStream.StandardOutput)
                {
                    if (text.Length + line.Text.Length > 128 * 1024) oversized = true;
                    else text.AppendLine(line.Text);
                }
                else
                {
                    missingImage |= imageInspection && (line.Text.Contains("No such image", StringComparison.OrdinalIgnoreCase) ||
                        line.Text.Contains("No such object", StringComparison.OrdinalIgnoreCase));
                    unavailable |= line.Text.Contains("Cannot connect to the Docker daemon", StringComparison.OrdinalIgnoreCase) ||
                        line.Text.Contains("error during connect", StringComparison.OrdinalIgnoreCase) ||
                        line.Text.Contains("failed to connect", StringComparison.OrdinalIgnoreCase) ||
                        line.Text.Contains("docker daemon is not running", StringComparison.OrdinalIgnoreCase);
                }
            }
            var exit = await invocation.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (oversized || invocation.DroppedOutputLines != 0)
                throw Failure(new IOException("Docker вернул неполный результат проверки."), $"неполный вывод, код {exit}");
            if (exit != 0)
            {
                var outcome = $"код {exit}";
                if (missingImage && singleImage)
                    throw Failure(new IOException($"Образ «{args[4]}» отсутствует в Docker. Загрузите его или выберите другой образ."), outcome);
                if (missingImage)
                    throw Failure(new IOException("Один или несколько образов отсутствуют в Docker."), outcome);
                if (unavailable)
                    throw Failure(new IOException("Docker недоступен. Проверьте, что Docker запущен."), outcome);
                if (args.Count == 3 && args[0] == "context" && args[1] == "inspect")
                    throw Failure(new IOException($"Не удалось проверить подключение Docker (код {exit})."), outcome);
                throw Failure(new IOException($"Команда Docker `{(hasContext ? args[2] : args[0])}` завершилась с кодом {exit}."), outcome);
            }
            return text.ToString();
        }
        catch (OperationCanceledException)
        {
            await invocation.StopProbeAsync().ConfigureAwait(false); ct.ThrowIfCancellationRequested();
            throw Failure(new TimeoutException(imageInspection
                ? $"Docker не ответил за {ProbeTimeout.TotalSeconds:g} с при проверке {(singleImage ? $"образа «{args[4]}»" : "образов")}."
                : $"Docker не ответил за {ProbeTimeout.TotalSeconds:g} с при проверке подключения."), $"таймаут {ProbeTimeout.TotalSeconds:g} с");
        }
    }
    internal static Dictionary<string, string> CreateHostEnvironment(IReadOnlyDictionary<string, string> environment)
        => environment.Where(entry => hostEnvironment.Contains(entry.Key)).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
}
