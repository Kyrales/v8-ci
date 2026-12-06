using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

// Transport only. The caller retains the operation/tag reservation and owns remote reconciliation.
internal static class DockerImageTransfer
{
    internal static readonly TimeSpan TransferTimeout = TimeSpan.FromHours(2);

    internal static async Task SendAsync(string executable, OperationSnapshot owner, LocalDesktopInfo desktop,
        string sourceTag, string expectedId, IServerSsh ssh, string command,
        IProgress<LocalBuildProgress>? progress, CancellationToken ct, OperationRegistry? registry=null)
    {
        ComponentImageRecipe.ValidateReference(sourceTag);
        var client = new DockerClient(executable, owner);
        if (await client.InspectContextAsync(desktop.Identity.Context, ct) != desktop.Identity ||
            (await client.InspectAsync(desktop.Identity.Context, sourceTag, ct)).Id != expectedId)
            throw new IOException("Локальный Docker или передаваемый тег изменился. Повторите проверку образа.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TransferTimeout);
        var start = new ProcessStartInfo(executable) { WorkingDirectory = owner.WorkingDirectory };
        start.Environment.Clear();
        foreach (var item in DockerRuntime.CreateHostEnvironment(owner.Environment)) start.Environment[item.Key] = item.Value;
        foreach (var argument in new[] { "--context", desktop.Identity.Context, "image", "save", sourceTag })
            start.ArgumentList.Add(argument);
        string hash;
        using(var file=File.OpenRead(executable)) hash=Convert.ToHexString(SHA256.HashData(file));
        CliProcessIdentity? identity=null;
        var stage=new OperationSnapshot(owner.Id,owner.Project,OperationKind.DockerBuild,executable,start.ArgumentList.ToArray(),
            owner.WorkingDirectory,owner.Environment,[],owner.SensitiveValues,dockerEndpoint:desktop.Identity.Endpoint,dockerContext:desktop.Identity.Context);
        await RunProducerAsync(start, (source, token) => ssh.RunBinaryAsync(command, source, token, TransferTimeout),
            progress, timeout.Token,
            process=>
            {
                identity=new(process.Id,new DateTimeOffset(process.StartTime.ToUniversalTime()),executable,hash);
                registry?.AttachComponentProcess(owner.Id,stage,identity);
            },_=>{if(identity is not null)registry?.ObserveComponentProcessExit(owner.Id,identity);}).ConfigureAwait(false);
    }

    internal static async Task RunProducerAsync(ProcessStartInfo start,
        Func<Stream, CancellationToken, Task<ServerCommandResult>> receive,
        IProgress<LocalBuildProgress>? progress, CancellationToken ct,Action<Process>? started=null,Action<Process>? exited=null)
    {
        ct.ThrowIfCancellationRequested();
        start.UseShellExecute = false; start.CreateNoWindow = true;
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Не удалось запустить экспорт Docker-образа.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var registration = stop.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var stderr = DrainAsync(process.StandardError, stop.Token);
        using var source = new TransferStream(process.StandardOutput.BaseStream, progress);
        try
        {
            started?.Invoke(process);
            var result = await receive(source, stop.Token).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new IOException("Docker сервера не подтвердил загрузку образа (код " + result.ExitCode + "). Проверьте состояние доставки.");
            if (!source.EndOfStream) throw new IOException("Получатель завершил загрузку до конца потока образа.");
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException("Экспорт Docker-образа завершился с кодом " + process.ExitCode + ".");
        }
        finally
        {
            // A failed/early receiver must not leave docker save blocked on a full stdout pipe.
            stop.Cancel();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            try { await stderr.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if(process.HasExited)exited?.Invoke(process);
        }
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken ct)
    {
        // No unbounded ReadToEnd/line buffering; errors are reported by exit code, not raw sensitive output.
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false) != 0) { }
    }

    private sealed class TransferStream(Stream source, IProgress<LocalBuildProgress>? progress) : Stream
    {
        private long transferred;
        private long lastNotification;
        internal bool EndOfStream { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
            EndOfStream = count == 0;
            transferred += count;
            var now = Environment.TickCount64;
            if (count == 0 || now - lastNotification >= 100)
            {
                lastNotification = now;
                progress?.Report(new("transfer", $"Передача на сервер · {transferred / 1048576d:N1} МБ", transferred));
            }
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
