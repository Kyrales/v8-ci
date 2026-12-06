using System.Diagnostics;
using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class DockerImageTransferTests
{
    private static ProcessStartInfo Producer(string mode) => new(Path.Combine(AppContext.BaseDirectory, "TestProcess", "V8Ci.Gui.TestProcess.exe"))
    { ArgumentList = { "--binary-image-producer", mode } };

    [Fact]
    public async Task TransfersBinaryWithoutEncodingAndWaitsForEof()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = new MemoryStream();
        var eof = false;
        await DockerImageTransfer.RunProducerAsync(Producer("bytes"), async (source, ct) =>
        {
            // Deliberately consume in small blocks: exercises backpressure and NUL/invalid UTF8.
            var buffer = new byte[997];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) != 0)
                await output.WriteAsync(buffer.AsMemory(0, count), ct);
            eof = true;
            return new ServerCommandResult(0, "loaded", "");
        }, null, timeout.Token);
        Assert.True(eof);
        Assert.Equal(1024 * 1024, output.Length);
        Assert.Equal(Enumerable.Range(0, 1024 * 1024).Select(i => (byte)i).ToArray(), output.ToArray());
    }

    [Theory]
    [InlineData("nonzero", 0)]
    [InlineData("bytes", 7)]
    public async Task EitherNonzeroExitRejectsDelivery(string mode, int receiverExit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<IOException>(() => DockerImageTransfer.RunProducerAsync(Producer(mode), async (source, ct) =>
        {
            await source.CopyToAsync(Stream.Null, ct);
            return new(receiverExit, "Loaded image: this is not proof of success", "receiver error");
        }, null, timeout.Token));
    }

    [Fact]
    public async Task EarlyReceiverFailureStopsBlockedProducer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = Stopwatch.StartNew();
        await Assert.ThrowsAsync<IOException>(() => DockerImageTransfer.RunProducerAsync(Producer("forever"),
            (_, _) => Task.FromResult(new ServerCommandResult(3, "", "disk full")), null, timeout.Token));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CancellationStopsProducerAndBlockedReceiver()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = DockerImageTransfer.RunProducerAsync(Producer("forever"), async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new(0, "", "");
        }, null, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task BinarySshPumpClosesInputForEofBeforeWaitingForReceiver()
    {
        var command = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var target = new EofStream(() => command.TrySetResult());
        var bytes = Enumerable.Range(0, 65536).Select(i => (byte)i).ToArray();
        await ServerSsh.PumpInputAsync(new MemoryStream(bytes), target, command.Task, default)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(target.Closed);
        Assert.Equal(bytes, target.ToArray());
    }

    [Fact]
    public async Task BinarySshPumpObservesReceiverExitWhileReadIsBlocked()
    {
        var command = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new BlockedStream();
        using var target = new EofStream(() => { });
        var run = ServerSsh.PumpInputAsync(source, target, command.Task, default);
        await source.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        command.SetResult();
        await Assert.ThrowsAsync<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(target.Closed);
    }

    private sealed class EofStream(Action closed) : MemoryStream
    {
        internal bool Closed { get; private set; }
        protected override void Dispose(bool disposing) { Closed = true; closed(); base.Dispose(disposing); }
    }

    private sealed class BlockedStream : MemoryStream
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct) => Block(ct);
        private async Task Block(CancellationToken ct)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
