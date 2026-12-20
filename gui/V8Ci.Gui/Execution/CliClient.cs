using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace V8Ci.Gui.Execution;

public enum CliOutputStream { StandardOutput, StandardError }
public sealed record CliOutput(CliOutputStream Stream, string Text, bool IsTerminated = true);
public sealed record CliProcessIdentity(int ProcessId, DateTimeOffset? CreationTime, string Executable, string ExecutableHash);

public sealed class CliClient
{
    public Task<CliInvocation> StartAsync(OperationSnapshot snapshot, CancellationToken ct, Action? processStarted = null)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(snapshot.Executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = snapshot.WorkingDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in snapshot.Arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var entry in snapshot.Environment) start.Environment[entry.Key] = entry.Value;
        string executableHash;
        using (var executableStream = File.OpenRead(snapshot.Executable)) executableHash = Convert.ToHexString(SHA256.HashData(executableStream));
        ct.ThrowIfCancellationRequested();
        var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new IOException("CLI не запущен.");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        { process.Dispose(); throw new IOException("Не удалось запустить CLI. Проверьте файл приложения и рабочий каталог."); }
        processStarted?.Invoke();
        DateTimeOffset? creationTime = null;
        try { creationTime = new DateTimeOffset(process.StartTime.ToUniversalTime()); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException) { /* An already exited process has no recoverable live identity. */ }
        var identity = new CliProcessIdentity(process.Id, creationTime, snapshot.Executable, executableHash);
        return Task.FromResult(new CliInvocation(process, snapshot, identity));
    }
}

public sealed class CliInvocation
{
    private readonly Process process;
    private readonly Channel<CliOutput> output = Channel.CreateBounded<CliOutput>(new BoundedChannelOptions(2048)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly SemaphoreSlim controlGate = new(1, 1);
    private readonly string[] redactions;
    private long dropped;
    private long stdoutLines, stderrLines;
    private bool cancelSent;
    private bool processDisposed;
    private readonly bool readOnlyProbe;
    private readonly bool dockerOperation;
    private readonly bool seedOperation;
    private readonly bool cancelProcessTree;
    public bool DockerOutcomeUncertain => dockerOperation && cancelSent;
    public CliProcessIdentity Identity { get; }
    public ChannelReader<CliOutput> Output => output.Reader;
    public Task<int> Completion { get; }
    public bool CanCancel { get; }
    public long DroppedOutputLines => Interlocked.Read(ref dropped);
    public long StandardOutputLinesRead => Interlocked.Read(ref stdoutLines);
    public long StandardErrorLinesRead => Interlocked.Read(ref stderrLines);

    internal CliInvocation(Process process, OperationSnapshot snapshot, CliProcessIdentity identity)
    {
        this.process = process; Identity = identity;
        readOnlyProbe = snapshot.Kind == OperationKind.Plan && (snapshot.Arguments.SequenceEqual(new[] { "--version" }) ||
            snapshot.Arguments.SequenceEqual(new[] { "--help" }) || snapshot.Arguments.Count == 2 && snapshot.Arguments[1] == "--help" ||
            snapshot.Arguments.SequenceEqual(new[] { "allure-check" }) ||
            DockerRuntime.IsInspectionArguments(snapshot.Arguments) ||
            snapshot.Arguments.Count >= 5 && snapshot.Arguments[0] == "--config" &&
            snapshot.Arguments[2] == "plan" && snapshot.Arguments[^1] == "--draft-stdin" ||
            snapshot.Arguments.Count == 7 && snapshot.Arguments[0] == "--config" &&
            snapshot.Arguments[2] == "plan" && snapshot.Arguments[4] == "--profile" && snapshot.Arguments[6] == "--catalog-only" ||
            snapshot.Arguments.Count >= 6 && snapshot.Arguments[0] == "--config" &&
            snapshot.Arguments[2] == "--policy" && snapshot.Arguments[4] == "plan");
        dockerOperation = snapshot.Kind is OperationKind.DockerPull or OperationKind.DockerBuild or OperationKind.DockerPush or OperationKind.DockerUpdate;
        seedOperation = snapshot.Kind == OperationKind.SeedPreparation;
        cancelProcessTree = seedOperation || snapshot.Kind == OperationKind.DockerUpdate || snapshot.CancelProcessTree;
        CanCancel = dockerOperation || seedOperation || snapshot.Kind is OperationKind.Validate or OperationKind.Run or OperationKind.Continue or OperationKind.Cleanup;
        redactions = snapshot.SensitiveValues.SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
        Completion = FinishAsync();
    }

    internal async Task StopProbeAsync()
    {
        if (!readOnlyProbe) throw new InvalidOperationException("Операция не является просмотром или проверкой CLI.");
        Exception? stopFailure = null;
        await controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Completion.IsCompleted) return;
            if (!processDisposed)
            {
                // Descendants can still hold redirected streams after the root exits.
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or AggregateException)
                { stopFailure = error; }
            }
        }
        finally { controlGate.Release(); }
        try { await Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) when (stopFailure is not null)
        { throw new IOException("Не удалось завершить проверку CLI.", stopFailure); }
        if (stopFailure is AggregateException)
            throw new IOException("Не удалось полностью завершить дерево процессов проверки CLI.", stopFailure);
    }

    internal async Task WriteInputAsync(string value, CancellationToken ct)
    {
        await controlGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if(processDisposed || Completion.IsCompleted)throw new IOException("Процесс завершился до передачи данных.");
            await process.StandardInput.WriteAsync(value.AsMemory(),ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        finally{controlGate.Release();}
    }

    public async Task SendCancelAsync()
    {
        if (!CanCancel) throw new InvalidOperationException("Команда не поддерживает отмену.");
        await controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (cancelSent || processDisposed || Completion.IsCompleted) return;
            if (dockerOperation || seedOperation)
            {
                try { process.Kill(entireProcessTree: cancelProcessTree); cancelSent = true; }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or ObjectDisposedException)
                { if (!Completion.IsCompleted) throw new IOException(seedOperation ? "Не удалось остановить процесс выгрузки базы. Дождитесь его завершения." : "Не удалось остановить клиент Docker. Результат операции daemon нужно проверить отдельно."); }
                return;
            }
            try
            {
                await process.StandardInput.WriteLineAsync("{\"protocol\":1,\"command\":\"cancel\"}").ConfigureAwait(false);
                await process.StandardInput.FlushAsync().ConfigureAwait(false);
                cancelSent = true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or ObjectDisposedException)
            {
                if (!Completion.IsCompleted) throw new IOException("CLI не принял команду отмены. Дождитесь завершения и проверьте состояние запуска.");
            }
        }
        finally { controlGate.Release(); }
    }

    private async Task<int> FinishAsync()
    {
        var stdout = ReadAsync(process.StandardOutput, CliOutputStream.StandardOutput);
        var stderr = ReadAsync(process.StandardError, CliOutputStream.StandardError);
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            output.Writer.TryComplete();
            return process.ExitCode;
        }
        catch
        {
            output.Writer.TryComplete(new IOException("Не удалось дочитать вывод CLI."));
            throw;
        }
        finally
        {
            await controlGate.WaitAsync().ConfigureAwait(false);
            try
            {
                processDisposed = true;
                process.Dispose();
            }
            finally { controlGate.Release(); }
        }
    }

    private async Task ReadAsync(StreamReader reader, CliOutputStream stream)
    {
        const int maxLine = 64 * 1024;
        var buffer = new char[4096]; var line = new StringBuilder(); var oversized = false;
        void Emit(bool terminated)
        {
            if (stream == CliOutputStream.StandardOutput) Interlocked.Increment(ref stdoutLines);
            else Interlocked.Increment(ref stderrLines);
            var text = oversized ? "Строка вывода CLI превышает допустимый размер." : line.ToString().TrimEnd('\r');
            text = Redact(text, stream);
            if (!output.Writer.TryWrite(new(stream, text, terminated))) Interlocked.Increment(ref dropped);
            line.Clear(); oversized = false;
        }
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
            for (var index = 0; index < count; index++)
            {
                var value = buffer[index];
                if (value == '\n') Emit(true);
                else if (!oversized)
                {
                    if (line.Length == maxLine) { oversized = true; line.Clear(); }
                    else line.Append(value);
                }
            }
        if (oversized || line.Length != 0) Emit(false);
    }

    private string Redact(string text, CliOutputStream stream)
    {
        if (redactions.Length == 0) return text;
        string Mask(string value)
        {
            foreach (var secret in redactions) value = value.Replace(secret, "[скрыто]", StringComparison.Ordinal);
            return value;
        }
        void MaskNode(JsonNode node)
        {
            if (node is JsonObject obj)
            {
                foreach (var key in obj.Select(pair => pair.Key).ToArray())
                {
                    if (obj[key] is JsonValue scalar && scalar.TryGetValue<string>(out var value)) obj[key] = Mask(value);
                    else if (obj[key] is { } child) MaskNode(child);
                }
            }
            else if (node is JsonArray array)
                for (var index = 0; index < array.Count; index++)
                {
                    if (array[index] is JsonValue scalar && scalar.TryGetValue<string>(out var value)) array[index] = Mask(value);
                    else if (array[index] is { } child) MaskNode(child);
                }
        }
        if (stream == CliOutputStream.StandardOutput && text.TrimStart().StartsWith('{'))
        {
            try
            {
                var node = JsonNode.Parse(text);
                if (node is not null) { MaskNode(node); return node.ToJsonString(); }
            }
            catch (JsonException) { return "Некорректная строка JSON от CLI: содержимое скрыто."; }
        }
        return Mask(text);
    }
}
