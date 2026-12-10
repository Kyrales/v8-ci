using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace V8Ci.Gui.ProjectFiles;

// A dialog observes a session; closing the dialog does not restart or cancel its read.
internal sealed class ProjectFilesSession : IDisposable
{
    private readonly object gate = new();
    private readonly Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read;
    private readonly Func<ProjectFilesSnapshot, ProjectFileNode, CancellationToken, Task<ProjectFilesSnapshot>> refreshDirectory;
    private readonly CancellationToken lifetime;
    private readonly CancellationTokenSource stop;
    private readonly List<Channel<ProjectFilesSnapshot>> observers = [];
    private bool started;
    private bool busy;
    private ProjectFilesSnapshot snapshot;

    internal ProjectFilesSession(ProjectFilesSnapshot initial,
        Func<CancellationToken, IAsyncEnumerable<ProjectFilesSnapshot>> read,
        Func<ProjectFilesSnapshot, ProjectFileNode, CancellationToken, Task<ProjectFilesSnapshot>> refreshDirectory,
        CancellationToken lifetime = default)
    { snapshot = initial; this.read = read; this.refreshDirectory = refreshDirectory; stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime); this.lifetime = stop.Token; }

    public void Dispose() => stop.Cancel();

    internal ProjectFilesSnapshot Snapshot { get { lock (gate) return snapshot; } }
    internal bool NeedsRead { get { lock (gate) return !started || busy; } }

    internal IAsyncEnumerable<ProjectFilesSnapshot> Observe(CancellationToken ct) => ObserveCore(false, null, ct);
    internal IAsyncEnumerable<ProjectFilesSnapshot> Refresh(CancellationToken ct) => ObserveCore(true, null, ct);
    internal IAsyncEnumerable<ProjectFilesSnapshot> RefreshDirectory(ProjectFileNode node, CancellationToken ct) => ObserveCore(true, node, ct);

    private async IAsyncEnumerable<ProjectFilesSnapshot> ObserveCore(bool force, ProjectFileNode? directory,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateBounded<ProjectFilesSnapshot>(new BoundedChannelOptions(1)
            { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        lock (gate)
        {
            ct.ThrowIfCancellationRequested(); lifetime.ThrowIfCancellationRequested();
            observers.Add(channel);
            if (!busy && (!started || force))
            {
                started = busy = true;
                _ = Task.Run(() => Produce(directory));
            }
            channel.Writer.TryWrite(snapshot);
            if (!busy) { observers.Remove(channel); channel.Writer.TryComplete(); }
        }
        try
        {
            await foreach (var value in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return value;
        }
        finally { lock (gate) observers.Remove(channel); }
    }

    private async Task Produce(ProjectFileNode? directory)
    {
        Exception? failure = null;
        try
        {
            if (directory is null)
                await foreach (var value in read(lifetime).WithCancellation(lifetime).ConfigureAwait(false)) Publish(value);
            else Publish(await refreshDirectory(Snapshot, directory, lifetime).ConfigureAwait(false));
        }
        catch (Exception error) { failure = error; }
        finally
        {
            lock (gate)
            {
                busy = false;
                foreach (var channel in observers) channel.Writer.TryComplete(failure);
                observers.Clear();
            }
        }
    }

    private void Publish(ProjectFilesSnapshot value)
    {
        lock (gate)
        {
            lifetime.ThrowIfCancellationRequested();
            snapshot = value;
            foreach (var channel in observers) channel.Writer.TryWrite(value);
        }
    }
}
