using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Docker;

internal sealed record ImageLayer(string DiffId,long SizeBytes);

internal static class LocalImageLayers
{
    internal static async Task<IReadOnlyList<ImageLayer>?> ReadAsync(LocalDesktopInfo desktop,string imageId,CancellationToken ct)
    {
        const string prefix="npipe:////./pipe/";
        if(!desktop.Identity.Endpoint.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return null;
        var pipeName=desktop.Identity.Endpoint[prefix.Length..];
        if(pipeName.Length==0||pipeName.Contains('/')||pipeName.Contains('\\'))return null;
        try
        {
            using var handler=new SocketsHttpHandler{UseProxy=false,ConnectCallback=async(_,token)=>
            {
                var pipe=new NamedPipeClientStream(".",pipeName,PipeDirection.InOut,PipeOptions.Asynchronous);
                try{await pipe.ConnectAsync(token);return pipe;}
                catch{pipe.Dispose();throw;}
            }};
            using var client=new HttpClient(handler){BaseAddress=new Uri("http://docker/"),Timeout=TimeSpan.FromSeconds(30),MaxResponseContentBufferSize=2*1024*1024};
            var route="images/"+Uri.EscapeDataString(imageId);
            return Parse(await client.GetStringAsync(route+"/json",ct),await client.GetStringAsync(route+"/history",ct),imageId);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
        catch(Exception error) when(error is IOException or HttpRequestException or JsonException or InvalidOperationException or ArgumentException)
        {return null;}
    }

    internal static IReadOnlyList<ImageLayer>? Parse(string inspect,string history,string imageId)
    {
        try
        {
            using var image=JsonDocument.Parse(inspect);
            using var entries=JsonDocument.Parse(history);
            if(image.RootElement.GetProperty("Id").GetString()!=imageId)return null;
            var ids=image.RootElement.GetProperty("RootFS").GetProperty("Layers").EnumerateArray().Select(value=>value.GetString()!).ToArray();
            var sizes=entries.RootElement.EnumerateArray().Select(value=>value.GetProperty("Size").GetInt64()).ToArray();
            if(sizes.Any(size=>size<0)||ids.Any(id=>id is null||!Regex.IsMatch(id,@"\Asha256:[a-f0-9]{64}\z")))return null;
            var nonempty=sizes.Where(size=>size>0).Reverse().ToArray();
            // Metadata-only history entries have no filesystem layer. Ambiguous zero-size layers use the fallback.
            if(nonempty.Length!=ids.Length||checked(nonempty.Sum())>image.RootElement.GetProperty("Size").GetInt64())return null;
            return ids.Select((id,index)=>new ImageLayer(id,nonempty[index])).ToArray();
        }
        catch(Exception error) when(error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {return null;}
    }
}
