using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

internal sealed class OfflineHttpSource(HttpClient http)
{
    internal async Task<Stream> OpenAsync(OfflineArtifact artifact,CancellationToken ct)
    {
        if(artifact.Source.StartsWith("embedded:",StringComparison.Ordinal))
            return typeof(OfflineHttpSource).Assembly.GetManifestResourceStream(artifact.Source[9..])
                ??throw new IOException("В релизе отсутствует компонент: "+artifact.Name);
        var uri=new Uri(artifact.Source);
        if(uri.Scheme!="https" || uri.UserInfo.Length!=0)throw new IOException("Для компонента требуется HTTPS без пароля в ссылке.");
        var response=await http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,ct);
        try
        {
            if(response.StatusCode==HttpStatusCode.Unauthorized && response.Headers.WwwAuthenticate.FirstOrDefault(header=>header.Scheme=="Bearer") is {Parameter:{} challenge})
            {
                var fields=Regex.Matches(challenge,"([a-z]+)=\"([^\"]*)\"").ToDictionary(match=>match.Groups[1].Value,match=>match.Groups[2].Value);
                if(!fields.TryGetValue("realm",out var realm) || !Uri.TryCreate(realm,UriKind.Absolute,out var tokenUri) ||
                    tokenUri.Scheme!="https" || tokenUri.Host!=uri.Host || tokenUri.UserInfo.Length!=0)
                    throw new IOException("Registry вернул недопустимый адрес авторизации.");
                var query=string.Join('&',fields.Where(pair=>pair.Key is "service" or "scope").Select(pair=>Uri.EscapeDataString(pair.Key)+"="+Uri.EscapeDataString(pair.Value)));
                using var token=JsonDocument.Parse(await http.GetStringAsync(tokenUri.AbsoluteUri+(tokenUri.Query.Length==0?"?":"&")+query,ct));
                var bearer=token.RootElement.TryGetProperty("token",out var value)?value.GetString():token.RootElement.GetProperty("access_token").GetString();
                response.Dispose();
                using var request=new HttpRequestMessage(HttpMethod.Get,uri);
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearer);
                response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            }
            response.EnsureSuccessStatusCode();
            return new ResponseStream(await response.Content.ReadAsStreamAsync(ct),response);
        }
        catch{response.Dispose();throw;}
    }

    private sealed class ResponseStream(Stream source,HttpResponseMessage response):Stream
    {
        public override bool CanRead=>source.CanRead;
        public override bool CanSeek=>source.CanSeek;
        public override bool CanWrite=>false;
        public override long Length=>source.Length;
        public override long Position{get=>source.Position;set=>source.Position=value;}
        public override int Read(byte[] buffer,int offset,int count)=>source.Read(buffer,offset,count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)=>source.ReadAsync(buffer,ct);
        public override long Seek(long offset,SeekOrigin origin)=>source.Seek(offset,origin);
        public override void Flush()=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        protected override void Dispose(bool disposing){if(disposing){source.Dispose();response.Dispose();}base.Dispose(disposing);}
    }
}
