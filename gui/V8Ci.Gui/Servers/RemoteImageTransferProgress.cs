using System.Diagnostics;
using System.IO;

namespace V8Ci.Gui.Servers;

public sealed record RemoteImageTransferProgress(string FileName,long BytesRead,long TotalBytes,bool Completed=false);

internal sealed class ImageTransferStream(Stream source,string file,IProgress<RemoteImageTransferProgress> progress) : Stream
{
    private readonly Stopwatch clock=Stopwatch.StartNew();
    private long lastReport;
    private void Report()
    {
        if(clock.ElapsedMilliseconds-lastReport<200) return;
        lastReport=clock.ElapsedMilliseconds;
        progress.Report(new(file,source.Position,source.Length));
    }
    public override int Read(byte[] buffer,int offset,int count) { var read=source.Read(buffer,offset,count);Report();return read; }
    public override int Read(Span<byte> buffer) { var read=source.Read(buffer);Report();return read; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
    { var read=await source.ReadAsync(buffer,ct).ConfigureAwait(false);Report();return read; }
    public override async Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken ct)
    { var read=await source.ReadAsync(buffer.AsMemory(offset,count),ct).ConfigureAwait(false);Report();return read; }
    public override bool CanRead=>source.CanRead;
    public override bool CanSeek=>source.CanSeek;
    public override bool CanWrite=>false;
    public override long Length=>source.Length;
    public override long Position {get=>source.Position;set=>source.Position=value;}
    public override long Seek(long offset,SeekOrigin origin)=>source.Seek(offset,origin);
    public override void Flush()=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
}
