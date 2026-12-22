using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);
if (args.SequenceEqual(new[] { "allure-check" }))
{
    using var input = JsonDocument.Parse(await Console.In.ReadToEndAsync());
    var config = input.RootElement;
    if (config.GetProperty("service_url").GetString() != "http://localhost:5050/new") return 2;
    var username = config.GetProperty("username").GetString();
    var password = config.GetProperty("password").GetString();
    if (username is null && password is null)
    {
        Console.WriteLine("Allure without credentials");
        return 0;
    }
    if (username != "unsaved-admin" || password != "unsaved-password" ||
        Environment.GetEnvironmentVariable("ALLURE_PASSWORD") is not null) return 2;
    Console.WriteLine("Allure with credentials " + password);
    return 0;
}
if (args.Length == 2 && args[0] == "--binary-image-producer")
{
    var data = Enumerable.Range(0, 65536).Select(i => (byte)i).ToArray();
    using var output = Console.OpenStandardOutput();
    for (var block = 0; args[1] == "forever" || block < 16; block++)
        await output.WriteAsync(data);
    await output.FlushAsync();
    Console.Error.WriteLine("binary producer completed");
    return args[1] == "nonzero" ? 8 : 0;
}
if (args.Contains("DESIGNER") && args.Contains("/DumpIB"))
{
    string Value(string name) => args[Array.IndexOf(args, name) + 1];
    var source = Path.Combine(Value("/F"), "1Cv8.1CD");
    var mode = await File.ReadAllTextAsync(source);
    var secret = args.Contains("/P") ? Value("/P") : "";
    if (mode == "wait-before-ready") await Task.Delay(TimeSpan.FromSeconds(5));
    Console.WriteLine("designer-ready"); Console.Error.WriteLine("password=" + secret);
    await File.WriteAllTextAsync(Value("/Out"), "Designer log password=" + secret);
    await File.WriteAllTextAsync(source, "modified by designer fixture");
    if (mode is "wait" or "wait-before-ready") await Task.Delay(TimeSpan.FromMinutes(1));
    if (mode == "fail") return 9;
    await File.WriteAllTextAsync(Value("/DumpIB"), mode == "empty" ? "" : "fixture-dt");
    return 0;
}
static void Event(string name, object? payload = null) => Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, @event = name, payload }));
if (args.Contains("clean") && Environment.GetEnvironmentVariable("V8CI_TEST_CLEAN_ERROR") is { } cleanError)
{ Console.Error.WriteLine(cleanError); return 2; }
if (args.Contains("clean") && Environment.GetEnvironmentVariable("V8CI_TEST_CLEAN_REPORT") is { } cleanReport)
{
    Console.WriteLine(await File.ReadAllTextAsync(cleanReport));
    return 0;
}
if (args.Contains("clean") && Environment.GetEnvironmentVariable("V8CI_TEST_EXACT_CLEAN") == "1")
{
    string Argument(string name) => args[Array.IndexOf(args, name) + 1];
    var id = Guid.Parse(Argument("--run-id")).ToString();
    if (!args.Contains("--local") || args.Contains("--root-id")) return 2;
    var parent = Path.Combine(Path.GetDirectoryName(Argument("--config"))!, "build", "v8-ci");
    var target = Path.Combine(parent, id); var preview = args.Contains("--dry-run");
    if (!Directory.Exists(target)) return 2;
    if (!preview) Directory.Delete(target, true); // Temporary fixture only; production GUI delegates deletion to Rust CLI.
    Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, command = "clean", dry_run = preview, older_than_seconds = 1,
        complete = true, roots = new[] { new { root_id = "local", path = parent, kind = "local" } },
        actions = new[] { new { run_id = id, root_id = "local", path = target, outcome = preview ? "would-remove" : "removed", size_bytes = 0 } },
        counters = new { examined = 1, deleted = preview ? 0 : 1, skipped = 0, failed = 0, candidate_size_bytes = 0, deleted_size_bytes = 0 }, diagnostics = Array.Empty<object>() }));
    return 0;
}
if (args.Length == 4 && args[0] == "--owner-gui")
{
    var registry = new V8Ci.Gui.Execution.OperationRegistry(args[1]);
    var project = V8Ci.Gui.Projects.ProjectCatalog.Resolve(args[2]);
    var runRoot = Path.Combine(project.RepositoryPath, "build", "v8-ci", Guid.NewGuid().ToString());
    var snapshot = new V8Ci.Gui.Execution.OperationSnapshot(Guid.NewGuid(), project, V8Ci.Gui.Execution.OperationKind.Run,
        Environment.ProcessPath!, ["run", "ci", "--wait-control"], project.RepositoryPath,
        new Dictionary<string, string> { ["V8CI_TEST_RUN_ROOT"] = runRoot, ["V8CI_TEST_IGNORE_EOF"] = "1" },
        [Path.Combine(project.RepositoryPath, "v8ci.yaml")], ["private-canary"]);
    registry.Reserve(snapshot);
    var child = await new V8Ci.Gui.Execution.CliClient().StartAsync(snapshot, CancellationToken.None);
    registry.AttachProcess(snapshot.Id, child.Identity);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (true)
    {
        var line = await child.Output.ReadAsync(timeout.Token);
        if (!line.Text.Contains("run-started", StringComparison.Ordinal)) continue;
        registry.AttachRun(snapshot.Id, Guid.Parse(Path.GetFileName(runRoot)), runRoot); break;
    }
    var guiFinished = new TaskCompletionSource();
    var thread = new Thread(() =>
    {
        try
        {
            var shell = new V8Ci.Gui.Shell.ShellViewModel(environmentRoot: Path.Combine(args[1], "environment"), operations: registry);
            shell.RefreshOperationsAsync(CancellationToken.None).GetAwaiter().GetResult();
            shell.SelectProjectAsync(project, CancellationToken.None).GetAwaiter().GetResult();
            var window = new V8Ci.Gui.Shell.MainWindow(shell, new V8Ci.Gui.Projects.ProjectCatalog(Path.Combine(args[1], "projects.json")))
                { ShowInTaskbar = false, ShowActivated = false, Left = -10000, Top = -10000, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
            window.Show();
            var markerTemporary = args[3] + ".tmp";
            File.WriteAllText(markerTemporary, JsonSerializer.Serialize(new { operationId = snapshot.Id, identity = child.Identity, runRoot }));
            File.Move(markerTemporary, args[3]);
            System.Windows.Threading.Dispatcher.Run();
            guiFinished.SetResult();
        }
        catch (Exception error) { guiFinished.SetException(error); }
    }) { IsBackground = true };
    thread.SetApartmentState(ApartmentState.STA); thread.Start();
    await guiFinished.Task; return 0;
}
if (Environment.GetEnvironmentVariable("V8CI_TEST_DOCKER_STATE") is { } dockerState)
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_REQUIRE_PROFILE") == "1" && Environment.GetEnvironmentVariable("USERPROFILE") is null) return 41;
    if (Environment.GetEnvironmentVariable("V8CI_TEST_DOCKER_CALLS") is { } dockerCalls)
        await File.AppendAllTextAsync(dockerCalls, JsonSerializer.Serialize(new { args, hasProjectPassword = Environment.GetEnvironmentVariable("IB_PASSWORD") is not null }) + "\n");
    using var state = JsonDocument.Parse(await File.ReadAllTextAsync(dockerState));
    if (state.RootElement.TryGetProperty("components", out var components) && components.GetBoolean())
        return await ComponentDockerFixture.RunAsync(args, dockerState);
    var context = state.RootElement.GetProperty("context").GetString();
    if(args.Length==7&&args[0]=="--context"&&args[2]=="login"&&args[3]=="--username"&&args[5]=="--password-stdin")
    {var password=await Console.In.ReadToEndAsync();if(password.Length<2)return 2;Console.WriteLine("Login Succeeded");return 0;}
    if (args.SequenceEqual(new[] { "context", "show" })) Console.WriteLine(context);
    else if (args.Length == 3 && args[0] == "context" && args[1] == "inspect" && args[2] == context)
    {
        var tls = state.RootElement.TryGetProperty("tlsPath", out var tlsPath) ? tlsPath.GetString() : null;
        Console.WriteLine(JsonSerializer.Serialize(new[] { new { Name = context, Endpoints = new { docker = new { Host = state.RootElement.GetProperty("endpoint").GetString() } },
            TLSMaterial = new { docker = tls is null ? Array.Empty<string>() : new[] { "ca.pem" } }, Storage = new { TLSPath = tls ?? "" } } }, new JsonSerializerOptions { WriteIndented = true }));
    }
    else if (args.SequenceEqual(new[] { "context", "ls", "--format", "{{json .}}" })) Console.WriteLine(JsonSerializer.Serialize(new { Name = context }));
    else if (args.SequenceEqual(new[] { "--context", context!, "info", "--format", "{{json .}}" }))
        Console.WriteLine(JsonSerializer.Serialize(new { OSType = state.RootElement.GetProperty("engineOs").GetString(),
            Architecture = state.RootElement.GetProperty("engineArch").GetString(), ID = state.RootElement.GetProperty("engineId").GetString(),
            ServerVersion = state.RootElement.GetProperty("serverVersion").GetString() }));
    else if (args.Length is 7 or 9 && args[0] == "--context" && args[1] == context && args[2] == "image" && args[3] == "ls")
    {
        if (state.RootElement.TryGetProperty("imageListExit", out var listExit) && listExit.GetInt32() != 0) return listExit.GetInt32();
        foreach (var image in state.RootElement.GetProperty("images").EnumerateArray())
        {
            var reference = image.GetProperty("reference").GetString()!; var colon = reference.LastIndexOf(':');
            if (args.Length == 9 && reference != args[8]["reference=".Length..]) continue;
            Console.WriteLine(JsonSerializer.Serialize(new { ID = image.GetProperty("id").GetString(), Repository = reference[..colon], Tag = reference[(colon + 1)..], Size = "10.2GB" }));
        }
    }
    else if (args.Length == 7 && args[0] == "--context" && args[1] == context && args[2] == "image" && args[3] == "inspect")
    {
        if (state.RootElement.TryGetProperty("imageMissing", out var missing) && missing.GetBoolean())
        {
            Console.Error.WriteLine("Error response from daemon: No such image: " + args[4]);
            return 1;
        }
        if (args[6] == "{{json .Id}}")
        {
            var inspectedId = args[4].StartsWith("sha256:", StringComparison.Ordinal) ? args[4] : state.RootElement.GetProperty("imageId").GetString();
            Console.WriteLine(JsonSerializer.Serialize(inspectedId));
            if (args[4].StartsWith("sha256:", StringComparison.Ordinal) && state.RootElement.TryGetProperty("moveTagOnImmutableProbe", out var nextId) && nextId.ValueKind == JsonValueKind.String)
            {
                var changed = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(dockerState))!;
                changed["imageId"] = nextId.GetString();
                changed.AsObject().Remove("moveTagOnImmutableProbe");
                await File.WriteAllTextAsync(dockerState, changed.ToJsonString());
            }
        }
        else if (args[6].Contains(".Config.Labels", StringComparison.Ordinal)||args[6].Contains(".Architecture",StringComparison.Ordinal))
        {
            var image = state.RootElement.GetProperty("images").EnumerateArray().Single(item => item.GetProperty("id").GetString() == args[4] || item.GetProperty("reference").GetString() == args[4]);
            Console.WriteLine(JsonSerializer.Serialize(new { Id = image.GetProperty("id").GetString(), Os = "linux", Architecture = "amd64", Labels = image.GetProperty("labels") }));
        }
        else
        {
            var image = state.RootElement.GetProperty("images").EnumerateArray().Single(item => item.GetProperty("id").GetString() == args[4] || item.GetProperty("reference").GetString() == args[4]);
            Console.WriteLine(JsonSerializer.Serialize(new { Id = image.GetProperty("id").GetString(), Size = image.GetProperty("size").GetInt64() }));
        }
    }
    else if (args.Length >= 10 && args[0] == "--context" && args[1] == context && args[2] == "build")
    {
        Console.Error.WriteLine("build output build-private-canary");
        if (state.RootElement.TryGetProperty("buildError", out var buildError) && buildError.ValueKind == JsonValueKind.String) Console.Error.WriteLine(buildError.GetString());
        if (state.RootElement.TryGetProperty("buildOutputFlood", out var flood))
        {
            while (!File.Exists(flood.GetProperty("start").GetString())) await Task.Delay(10);
            for (var index = 0; index < 6000; index++) Console.Error.WriteLine("build progress " + index + " " + new string('x', 256));
            Console.Error.Flush();
            await File.WriteAllTextAsync(flood.GetProperty("done").GetString()!, "done");
        }
        if (state.RootElement.TryGetProperty("buildWait", out var marker))
        {
            if (state.RootElement.TryGetProperty("buildPidFile", out var pidFile)) await File.WriteAllTextAsync(pidFile.GetString()!, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await File.WriteAllTextAsync(marker.GetString()!, "started");
            if (state.RootElement.TryGetProperty("buildContinue", out var continuation))
                while (!File.Exists(continuation.GetString())) await Task.Delay(10);
            else await Task.Delay(Timeout.Infinite);
        }
        if (!state.RootElement.TryGetProperty("buildMissingIid", out var missing) || !missing.GetBoolean())
            await File.WriteAllTextAsync(args[Array.IndexOf(args, "--iidfile") + 1], (state.RootElement.TryGetProperty("buildIid", out var iid) ? iid.GetString() : state.RootElement.GetProperty("imageId").GetString()) + "\n");
        return state.RootElement.TryGetProperty("buildExit", out var exit) ? exit.GetInt32() : 0;
    }
    else if (args.Length == 5 && args[0] == "--context" && args[1] == context && args[2] == "image" && args[3] is "pull" or "push")
    {
        Console.Error.WriteLine(args[3] + " output private-project-canary");
        if (state.RootElement.TryGetProperty(args[3] + "Error", out var operationError) && operationError.ValueKind == JsonValueKind.String)
            Console.Error.WriteLine(operationError.GetString());
        if (state.RootElement.TryGetProperty(args[3] + "Wait", out var marker) && marker.ValueKind == JsonValueKind.String)
        {
            await File.WriteAllTextAsync(marker.GetString()!, "started");
            if (state.RootElement.TryGetProperty(args[3] + "Continue", out var continuation))
                while (!File.Exists(continuation.GetString())) await Task.Delay(10);
            else await Task.Delay(Timeout.Infinite);
        }
        return state.RootElement.TryGetProperty(args[3] + "Exit", out var exit) ? exit.GetInt32() : 0;
    }
    else return 3;
    return 0;
}
if (Environment.GetEnvironmentVariable("V8CI_TEST_CALLS") is { } calls) await File.AppendAllTextAsync(calls, JsonSerializer.Serialize(args) + "\n");
if (args.Contains("--version"))
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_VERSION_WAIT_STDIN") == "1")
        await Console.In.ReadLineAsync();
    if (Environment.GetEnvironmentVariable("V8CI_TEST_VERSION_DELAY_MS") is { } delay)
        await Task.Delay(int.Parse(delay));
    Console.WriteLine("v8-ci " + (Environment.GetEnvironmentVariable("V8CI_TEST_VERSION") ?? "0.1.14")); return 0;
}
if (args.Contains("--help"))
{
    var flags = new[] { "config", "policy", "gui-events", "gui-control", "execution-image", "profile", "pipeline", "staged", "through", "context", "ci-context", "handoff-in", "handoff-out", "handoff", "keep-failed-infobase", "docker-context", "expected-docker-endpoint", "expected-docker-image-id", "sonar-docker-context", "expected-sonar-docker-endpoint", "expected-sonar-docker-image-id", "run-id", "root-id", "json", "older-than", "dry-run", "only-stage", "catalog-only" };
    foreach (var flag in flags.Where(flag => flag != Environment.GetEnvironmentVariable("V8CI_TEST_MISSING_FLAG"))) Console.WriteLine("      --" + flag + " <VALUE>");
    return 0;
}
if (args.Contains("validate"))
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_VALIDATE_WAIT") is { } marker)
    {
        await File.WriteAllTextAsync(marker + ".ready", "ready");
        var control = await Console.In.ReadLineAsync();
        using var parsed = JsonDocument.Parse(control!);
        if (parsed.RootElement.GetProperty("command").GetString() != "cancel") return 3;
        await File.WriteAllTextAsync(marker + ".cancel", "received");
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!File.Exists(marker + ".release") && DateTime.UtcNow < timeout) await Task.Delay(10);
        await File.WriteAllTextAsync(marker + ".closed", "closed");
        Console.WriteLine("{\"protocol\":1,\"event\":\"invocation-finished\",\"exit_code\":130}");
        return 130;
    }
    if (Environment.GetEnvironmentVariable("V8CI_TEST_MUTATE_PATH") is { } mutated) await File.AppendAllTextAsync(mutated, "# changed during validation\n");
    var exit = int.Parse(Environment.GetEnvironmentVariable("V8CI_TEST_VALIDATE_EXIT") ?? "0");
    if (exit != 0)
    {
        Console.Error.WriteLine("v8-ci version 0.1.28, profile local, pipeline ci");
        Console.Error.WriteLine(Environment.GetEnvironmentVariable("V8CI_TEST_VALIDATE_DIAGNOSTIC") ?? "validation failed");
    }
    Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, @event = "invocation-finished", exit_code = exit }));
    return exit;
}
if (args.Contains("plan"))
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_PLAN_FILE") is { } planFile) { Console.WriteLine(await File.ReadAllTextAsync(planFile)); return 0; }
    if (Environment.GetEnvironmentVariable("V8CI_TEST_PLAN_ECHO") == "1")
        Console.Error.WriteLine(Environment.GetEnvironmentVariable("V8CI_TEST_ENV"));
    if (Environment.GetEnvironmentVariable("V8CI_TEST_PLAN_WAIT") is { } marker)
    {
        await File.WriteAllTextAsync(marker, "ready");
        await Task.Delay(TimeSpan.FromMinutes(1));
    }
    Console.WriteLine("{\"nodes\":[{\"id\":\"v8.prepare\",\"ordinal\":0,\"step\":{\"type\":\"built-in\",\"kind\":\"v8.prepare\"},\"dependencies\":[]},{\"id\":\"v8.cleanup\",\"ordinal\":1,\"step\":{\"type\":\"built-in\",\"kind\":\"v8.cleanup\"},\"dependencies\":[{\"pipeline-terminal\":{\"nodes\":[\"v8.prepare\"]}}]}]}");
    return 0;
}
if (args.Contains("run") && Environment.GetEnvironmentVariable("V8CI_TEST_RUN_ROOT") is { } observedRoot)
{
    if (observedRoot == "__AUTO_RUN_ROOT__") observedRoot = Path.Combine(Environment.CurrentDirectory, "build", "v8-ci", Guid.NewGuid().ToString());
    Directory.CreateDirectory(observedRoot);
    await File.WriteAllTextAsync(Path.Combine(observedRoot, "run.json"), "{\"version\":1,\"lifecycle\":{\"phase\":\"running\"},\"states\":{\"v8.prepare\":{\"state\":\"running\"}},\"attempt_history\":{},\"artifacts\":{},\"terminal_exit\":null,\"stage_logs\":{\"v8.prepare\":{\"step_id\":\"v8.prepare\",\"plan_position\":0,\"relative_path\":\"v8_prepare.log\",\"lifecycle\":\"active\"}}}");
    await File.WriteAllTextAsync(Path.Combine(observedRoot, "v8_prepare.log"), $"{DateTimeOffset.Now.AddSeconds(-5):O} [ПОПЫТКА] Начало: 1 из максимум 1\n{DateTimeOffset.Now:O} [STDOUT] Подготовка базы\n");
    await File.WriteAllTextAsync(Path.Combine(observedRoot, "plan.json"), "{\"nodes\":[{\"id\":\"v8.prepare\",\"ordinal\":0,\"step\":{\"type\":\"built-in\",\"kind\":\"v8.prepare\"},\"dependencies\":[]}]}");
    Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, @event = "run-started", run_id = Path.GetFileName(observedRoot), run_root = observedRoot }));
}
if (args.Contains("--wait-control") || args.Contains("run") && Environment.GetEnvironmentVariable("V8CI_TEST_RUN_WAIT_CONTROL") == "1")
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_ENV") is { } secret) Console.Error.WriteLine("password=" + secret);
    Event("ready");
    while (await Console.In.ReadLineAsync() is { } line)
    {
        using var parsed = JsonDocument.Parse(line);
        if (parsed.RootElement.GetProperty("protocol").GetInt32() == 1 && parsed.RootElement.GetProperty("command").GetString() == "cancel")
        {
            Console.Error.WriteLine("cleanup complete");
            Console.WriteLine("{\"protocol\":1,\"event\":\"invocation-finished\",\"exit_code\":130}");
            return 130;
        }
    }
    if (Environment.GetEnvironmentVariable("V8CI_TEST_IGNORE_EOF") == "1") await Task.Delay(Timeout.Infinite);
    Event("stdin-eof"); return 0;
}
if (args.Contains("run") && Environment.GetEnvironmentVariable("V8CI_TEST_REPORT_URL") is { } reportUrl)
    Console.Error.WriteLine("Report publication: published; project=fixture; url=" + reportUrl);
if (args.Contains("--flood"))
{
    var stdout = Task.Run(() => { for (var i = 0; i < 3000; i++) Event("noise", new { index = i, text = new string('x', 128) }); });
    var stderr = Task.Run(() => { for (var i = 0; i < 3000; i++) Console.Error.WriteLine("diagnostic-" + i + new string('y', 128)); });
    await Task.WhenAll(stdout, stderr);
}
var value = Environment.GetEnvironmentVariable("V8CI_TEST_ENV") ?? "";
Event("test-payload", new { args, cwd = Environment.CurrentDirectory, environmentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))) });
if (args.Contains("--echo-secret"))
{
    Event("secret-payload", new { value });
    Console.Error.WriteLine("credential=" + value);
}
Console.WriteLine("{\"protocol\":1,\"event\":\"invocation-finished\",\"exit_code\":0}");
return 0;
