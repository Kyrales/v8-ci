using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);
static void Event(string name, object? payload = null) => Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, @event = name, payload }));
if (Environment.GetEnvironmentVariable("V8CI_TEST_DOCKER_STATE") is { } dockerState)
{
    if (Environment.GetEnvironmentVariable("V8CI_TEST_DOCKER_CALLS") is { } dockerCalls)
        await File.AppendAllTextAsync(dockerCalls, JsonSerializer.Serialize(new { args, hasProjectPassword = Environment.GetEnvironmentVariable("IB_PASSWORD") is not null }) + "\n");
    using var state = JsonDocument.Parse(await File.ReadAllTextAsync(dockerState));
    var context = state.RootElement.GetProperty("context").GetString();
    if (args.SequenceEqual(new[] { "context", "show" })) Console.WriteLine(context);
    else if (args.Length == 3 && args[0] == "context" && args[1] == "inspect" && args[2] == context)
    {
        var tls = state.RootElement.TryGetProperty("tlsPath", out var tlsPath) ? tlsPath.GetString() : null;
        Console.WriteLine(JsonSerializer.Serialize(new[] { new { Name = context, Endpoints = new { docker = new { Host = state.RootElement.GetProperty("endpoint").GetString() } },
            TLSMaterial = new { docker = tls is null ? Array.Empty<string>() : new[] { "ca.pem" } }, Storage = new { TLSPath = tls ?? "" } } }, new JsonSerializerOptions { WriteIndented = true }));
    }
    else if (args.Length == 7 && args[0] == "--context" && args[1] == context && args[2] == "image" && args[3] == "inspect")
        Console.WriteLine(JsonSerializer.Serialize(state.RootElement.GetProperty("imageId").GetString()));
    else return 3;
    return 0;
}
if (Environment.GetEnvironmentVariable("V8CI_TEST_CALLS") is { } calls) await File.AppendAllTextAsync(calls, JsonSerializer.Serialize(args) + "\n");
if (args.Contains("--version")) { Console.WriteLine("v8-ci " + (Environment.GetEnvironmentVariable("V8CI_TEST_VERSION") ?? "0.1.14")); return 0; }
if (args.Contains("--help"))
{
    var flags = new[] { "config", "policy", "gui-events", "gui-control", "profile", "pipeline", "staged", "through", "context", "ci-context", "handoff-in", "handoff-out", "handoff", "keep-failed-infobase", "docker-context", "expected-docker-endpoint", "expected-docker-image-id", "run-id", "root-id", "json", "older-than", "dry-run" };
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
    if (exit != 0) Console.Error.WriteLine(Environment.GetEnvironmentVariable("V8CI_TEST_VALIDATE_DIAGNOSTIC") ?? "validation failed");
    Console.WriteLine(JsonSerializer.Serialize(new { protocol = 1, @event = "invocation-finished", exit_code = exit }));
    return exit;
}
if (args.Contains("plan"))
{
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
    Event("stdin-eof"); return 0;
}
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
