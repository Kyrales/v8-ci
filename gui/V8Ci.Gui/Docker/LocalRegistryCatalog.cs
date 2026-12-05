using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

public sealed class LocalRegistryCatalog
{
    private readonly HttpClient http;
    private readonly Func<string,CancellationToken,Task<(string User,string Secret)?>> credentials;
    public LocalRegistryCatalog() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(30) },ReadDockerCredentialsAsync) { }
    internal LocalRegistryCatalog(string configDirectory) : this(
        new HttpClient(new HttpClientHandler { AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(30) },
        (host,ct)=>ReadDockerCredentialsAsync(host,ct,configDirectory)) { }
    internal LocalRegistryCatalog(HttpClient http,Func<string,CancellationToken,Task<(string,string)?>> credentials)
    {this.http=http;this.credentials=credentials;}

    public Task<IReadOnlyList<string>> ListRepositoriesAsync(string registry,CancellationToken ct)=>ListAsync(registry,"/v2/_catalog?n=100","repositories",ct);
    public async Task VerifyPushAccessAsync(string registry,string repository,CancellationToken ct)
    {
        registry=ServerRegistry.NormalizeHost(registry);
        if(!Regex.IsMatch(repository,@"\A[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*\z"))
            throw new ArgumentException("Укажите репозиторий registry без тега.");
        var saved=await credentials(registry,ct);
        if(saved is null)throw new ServerRegistryException("Выполните вход в registry на машине сборки.",401);
        var login=saved.Value;
        AuthenticationHeaderValue? authorization=login.User=="<registrytoken>"?new("Bearer",login.Secret):login.User=="<token>"?null:
            new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(login.User+":"+login.Secret)));
        var uri=new Uri("https://"+registry+"/v2/"+repository+"/blobs/uploads/");
        using var first=await UploadRequestAsync(HttpMethod.Post,uri,authorization,ct);
        HttpResponseMessage? retry=null;
        try
        {
            var response=first;
            if(first.StatusCode==HttpStatusCode.Unauthorized &&
                first.Headers.WwwAuthenticate.FirstOrDefault(value=>value.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase)) is {} challenge)
            {
                authorization=await BearerAsync(challenge.Parameter??"",saved,ct,"repository:"+repository+":pull,push");
                retry=await UploadRequestAsync(HttpMethod.Post,uri,authorization,ct);response=retry;
            }
            if(response.StatusCode!=HttpStatusCode.Accepted)
                throw new ServerRegistryException("Registry не разрешил запись в выбранный репозиторий.",(int)response.StatusCode);
            var location=response.Headers.Location;
            var upload=location is null?null:new Uri(uri,location);
            var prefix=uri.AbsolutePath;
            if(upload is null || upload.Scheme!="https" || upload.Authority!=uri.Authority ||
                upload.UserInfo.Length!=0 || upload.Fragment.Length!=0 || !upload.AbsolutePath.StartsWith(prefix,StringComparison.Ordinal) ||
                !Regex.IsMatch(upload.AbsolutePath[prefix.Length..],@"\A[a-zA-Z0-9_.=-]+\z"))
                throw new IOException("Registry вернул некорректный адрес сессии загрузки.");
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var cancelled=await UploadRequestAsync(HttpMethod.Delete,upload,authorization,cleanup.Token);
            if(cancelled.StatusCode is not(HttpStatusCode.NoContent or HttpStatusCode.NotFound))
                throw new IOException("Проверка записи выполнена, но registry не подтвердил отмену тестовой загрузки.");
        }
        finally {retry?.Dispose();}
    }

    private async Task<HttpResponseMessage> UploadRequestAsync(HttpMethod method,Uri uri,AuthenticationHeaderValue? authorization,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(method,uri);
        request.Headers.Authorization=authorization;
        request.Content=new ByteArrayContent([]);
        return await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
    }
    public Task<IReadOnlyList<string>> ListTagsAsync(string registry,string repository,CancellationToken ct)
    {
        if(!Regex.IsMatch(repository,@"\A[a-z0-9]+(?:[._-][a-z0-9]+)*(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)*\z"))throw new ArgumentException("Укажите имя repository без registry и тега.");
        return ListAsync(registry,"/v2/"+repository+"/tags/list?n=100","tags",ct);
    }
    private async Task<IReadOnlyList<string>> ListAsync(string host,string path,string property,CancellationToken ct)
    {
        host=ServerRegistry.NormalizeHost(host);
        var origin=new Uri("https://"+host);
        var uri=new Uri(origin,path);
        (string User,string Secret)? secret;
        try { secret=await credentials(host,ct); }
        catch(Exception error) when(error is System.ComponentModel.Win32Exception or FormatException or KeyNotFoundException)
        { throw new IOException("Не удалось прочитать авторизацию Docker. Выполните вход в registry заново.",error); }
        AuthenticationHeaderValue? authorization=secret is {User:"<registrytoken>"} token?new("Bearer",token.Secret):
            secret is {} login&&login.User!="<token>"?new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(login.User+":"+login.Secret))):null;
        var seen=new HashSet<string>();var values=new HashSet<string>(StringComparer.Ordinal);
        for(var page=0;page<100;page++)
        {
            if(!seen.Add(uri.AbsoluteUri))throw new IOException("Registry вернул повторяющуюся страницу каталога.");
            using var response=await SendAsync(uri,authorization,ct);
            HttpResponseMessage? authenticated=null;
            try
            {
                var actual=response;
                if(response.StatusCode==HttpStatusCode.Unauthorized && response.Headers.WwwAuthenticate.FirstOrDefault(value=>value.Scheme.Equals("Bearer",StringComparison.OrdinalIgnoreCase)) is {} challenge)
                {
                    authorization=await BearerAsync(challenge.Parameter??"",secret,ct);
                    authenticated=await SendAsync(uri,authorization,ct);actual=authenticated;
                }
                if(!actual.IsSuccessStatusCode)throw new ServerRegistryException("Registry не предоставил список. Укажите имя образа вручную или выполните вход.",(int)actual.StatusCode);
                using var json=await ReadJsonAsync(actual,ct);
                if(json.RootElement.TryGetProperty(property,out var array)&&array.ValueKind==JsonValueKind.Array)
                    foreach(var item in array.EnumerateArray())
                    {
                        var value=item.GetString();if(value is not null&&value.Length is >0 and <=1024&&!value.Any(char.IsControl))values.Add(value);
                        if(values.Count>10000)throw new IOException("Каталог registry слишком велик. Укажите образ вручную.");
                    }
                var next=actual.Headers.TryGetValues("Link",out var links)?links.Select(link=>Regex.Match(link,@"<([^>]+)>;\s*rel=""?next""?",RegexOptions.IgnoreCase)).FirstOrDefault(match=>match.Success):null;
                if(next is null)return values.Order(StringComparer.Ordinal).ToArray();
                var candidate=new Uri(uri,next.Groups[1].Value);
                if(candidate.Scheme!="https"||candidate.Authority!=origin.Authority||candidate.UserInfo.Length!=0)throw new IOException("Registry вернул ссылку на другой сервер.");
                uri=candidate;
            }
            finally{authenticated?.Dispose();}
        }
        throw new IOException("В каталоге registry слишком много страниц. Укажите образ вручную.");
    }
    private async Task<AuthenticationHeaderValue> BearerAsync(string challenge,(string User,string Secret)? secret,CancellationToken ct,string? scope=null)
    {
        var parameters=Regex.Matches(challenge,"([a-zA-Z_]+)=\"([^\"]*)\"").ToDictionary(match=>match.Groups[1].Value,match=>match.Groups[2].Value,StringComparer.OrdinalIgnoreCase);
        if(scope is not null)parameters["scope"]=scope;
        if(!parameters.TryGetValue("realm",out var realm)||!Uri.TryCreate(realm,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.UserInfo.Length!=0)
            throw new IOException("Registry вернул неподдерживаемый адрес авторизации.");
        var query=new List<string>();
        foreach(var key in new[]{"service","scope"})if(parameters.TryGetValue(key,out var value))query.Add(key+"="+Uri.EscapeDataString(value));
        var separator=uri.Query.Length==0?"?":"&";
        using var request=new HttpRequestMessage(secret?.User=="<token>"?HttpMethod.Post:HttpMethod.Get,new Uri(uri.AbsoluteUri+separator+string.Join('&',query)));
        if(secret is {} login)
        {
            if(login.User=="<token>")request.Content=new FormUrlEncodedContent(new Dictionary<string,string>{{"grant_type","refresh_token"},{"refresh_token",login.Secret},{"service",parameters.GetValueOrDefault("service","")},{"scope",parameters.GetValueOrDefault("scope","")}});
            else request.Headers.Authorization=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(login.User+":"+login.Secret)));
        }
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!response.IsSuccessStatusCode)throw new ServerRegistryException("Не удалось авторизоваться в registry.",(int)response.StatusCode);
        using var json=await ReadJsonAsync(response,ct);
        var token=json.RootElement.TryGetProperty("token",out var valueToken)?valueToken.GetString():json.RootElement.TryGetProperty("access_token",out valueToken)?valueToken.GetString():null;
        if(string.IsNullOrWhiteSpace(token)||token.Any(char.IsControl))throw new IOException("Registry не вернул токен доступа.");
        return new("Bearer",token);
    }
    private Task<HttpResponseMessage> SendAsync(Uri uri,AuthenticationHeaderValue? authorization,CancellationToken ct)
    {
        var request=new HttpRequestMessage(HttpMethod.Get,uri);request.Headers.Authorization=authorization;
        return SendAndDisposeAsync(request,ct);
    }
    private async Task<HttpResponseMessage> SendAndDisposeAsync(HttpRequestMessage request,CancellationToken ct)
    {using(request)return await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);}
    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response,CancellationToken ct)
    {
        await using var stream=await response.Content.ReadAsStreamAsync(ct);
        using var data=new MemoryStream();var buffer=new byte[16384];int count;
        while((count=await stream.ReadAsync(buffer,ct))>0){if(data.Length+count>2*1024*1024)throw new IOException("Ответ registry слишком велик.");await data.WriteAsync(buffer.AsMemory(0,count),ct);}
        return JsonDocument.Parse(data.ToArray());
    }

    private static Task<(string,string)?> ReadDockerCredentialsAsync(string host,CancellationToken ct)
        =>ReadDockerCredentialsAsync(host,ct,null);
    private static async Task<(string,string)?> ReadDockerCredentialsAsync(string host,CancellationToken ct,string? configDirectory)
    {
        var config=configDirectory??Environment.GetEnvironmentVariable("DOCKER_CONFIG")??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".docker");
        var path=Path.Combine(config,"config.json");if(!File.Exists(path))return null;
        if(new FileInfo(path).Length>2*1024*1024)throw new IOException("Файл авторизации Docker слишком велик.");
        using var json=JsonDocument.Parse(await File.ReadAllTextAsync(path,ct));var root=json.RootElement;
        var keys=host is "docker.io" or "index.docker.io" or "registry-1.docker.io"?new[]{"https://index.docker.io/v1/",host}:new[]{host,"https://"+host};
        string? helper=null;string helperKey=host;
        foreach(var key in keys)
            if(root.TryGetProperty("credHelpers",out var helpers)&&helpers.TryGetProperty(key,out var specific)) {helper=specific.GetString();helperKey=key;break;}
        if(helper is null&&root.TryGetProperty("credsStore",out var global))helper=global.GetString();
        if(!string.IsNullOrEmpty(helper))
        {
            if(!Regex.IsMatch(helper,@"\A[a-zA-Z0-9_.-]+\z"))throw new IOException("Некорректный Docker credential helper.");
            var start=new ProcessStartInfo("docker-credential-"+helper,"get"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
            using var process=Process.Start(start)??throw new IOException("Не запущен Docker credential helper.");
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await process.StandardInput.WriteLineAsync(helperKey);process.StandardInput.Close();
                var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);var result=await stdout;await stderr;
                if(process.ExitCode!=0)return null;
                if(result.Length>65536)throw new IOException("Ответ Docker credential helper слишком велик.");
                using var value=JsonDocument.Parse(result);
                return (value.RootElement.GetProperty("Username").GetString()!,value.RootElement.GetProperty("Secret").GetString()!);
            }
            catch(OperationCanceledException){try{process.Kill(true);}catch(InvalidOperationException){}throw;}
        }
        foreach(var key in keys)
            if(root.TryGetProperty("auths",out var auths)&&auths.TryGetProperty(key,out var auth))
            {
                if(auth.TryGetProperty("registrytoken",out var access)&&!string.IsNullOrEmpty(access.GetString()))return("<registrytoken>",access.GetString()!);
                if(auth.TryGetProperty("identitytoken",out var token)&&!string.IsNullOrEmpty(token.GetString()))return("<token>",token.GetString()!);
                if(auth.TryGetProperty("auth",out var encoded)&&!string.IsNullOrEmpty(encoded.GetString()))
                {var value=Encoding.UTF8.GetString(Convert.FromBase64String(encoded.GetString()!));var colon=value.IndexOf(':');if(colon>=0)return(value[..colon],value[(colon+1)..]);}
            }
        return null;
    }
}
