using System.Net;
using System.Net.Http;
using System.Text;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class LocalRegistryCatalogTests
{
    [Fact]
    public async Task RefreshCredentialIsExchangedAtTokenEndpointWithoutLeakingToRegistry()
    {
        var refreshRequests=0;
        using var http=new HttpClient(new Handler(request=>
        {
            if(request.RequestUri!.Host=="auth.example.test")
            {
                refreshRequests++;
                Assert.Equal(HttpMethod.Post,request.Method);
                Assert.Null(request.Headers.Authorization);
                var form=request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert.Contains("refresh_token=refresh-canary",form);
                return new(HttpStatusCode.OK){Content=new StringContent("{\"token\":\"access\"}")};
            }
            Assert.DoesNotContain("refresh-canary",request.Headers.ToString());
            if(request.Headers.Authorization?.Scheme!="Bearer")
            {
                var denied=new HttpResponseMessage(HttpStatusCode.Unauthorized);
                denied.Headers.TryAddWithoutValidation("WWW-Authenticate","Bearer realm=\"https://auth.example.test/token\",service=\"registry\"");
                return denied;
            }
            var response=new HttpResponseMessage(request.Method==HttpMethod.Post?HttpStatusCode.Accepted:HttpStatusCode.NoContent);
            if(request.Method==HttpMethod.Post)response.Headers.Location=new Uri("/v2/project/blobs/uploads/id",UriKind.Relative);
            return response;
        }));
        await new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(("<token>","refresh-canary")))
            .VerifyPushAccessAsync("registry.example.test","project",default);
        Assert.Equal(1,refreshRequests);
    }

    [Fact]
    public async Task PushProbeRequestsRepositoryWriteScopeAndUsesItForCleanup()
    {
        var calls=new List<string>();
        using var http=new HttpClient(new Handler(request=>
        {
            calls.Add(request.Method+" "+request.RequestUri!.Host);
            if(request.RequestUri.Host=="auth.example.test")
            {
                Assert.Contains("repository%3Ateam%2Fimage%3Apull%2Cpush",request.RequestUri.Query);
                return new(HttpStatusCode.OK){Content=new StringContent("{\"token\":\"write-token\"}")};
            }
            if(request.Headers.Authorization?.Scheme!="Bearer")
            {
                var denied=new HttpResponseMessage(HttpStatusCode.Unauthorized);
                denied.Headers.TryAddWithoutValidation("WWW-Authenticate","Bearer realm=\"https://auth.example.test/token\",service=\"registry\",scope=\"repository:team/image:pull\"");
                return denied;
            }
            Assert.Equal("write-token",request.Headers.Authorization.Parameter);
            var response=new HttpResponseMessage(request.Method==HttpMethod.Post?HttpStatusCode.Accepted:HttpStatusCode.NoContent);
            if(request.Method==HttpMethod.Post)response.Headers.Location=new Uri("/v2/team/image/blobs/uploads/probe?_state=opaque",UriKind.Relative);
            return response;
        }));
        var catalog=new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(("user","secret")));
        await catalog.VerifyPushAccessAsync("registry.example.test","team/image",default);
        Assert.Equal(4,calls.Count);
    }

    [Theory]
    [InlineData(202)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task PushProbeChecksWriteAccessAndCancelsOnlyItsUpload(int status)
    {
        var calls=new List<string>();
        using var http=new HttpClient(new Handler(request=>
        {
            calls.Add(request.Method+" "+request.RequestUri!.PathAndQuery);
            Assert.Equal("Basic",request.Headers.Authorization?.Scheme);
            if(request.Method==HttpMethod.Delete)return new(HttpStatusCode.NoContent);
            Assert.Equal(HttpMethod.Post,request.Method);
            var response=new HttpResponseMessage((HttpStatusCode)status);
            if(status==202)response.Headers.Location=new Uri("/v2/team/image/blobs/uploads/probe?_state=opaque",UriKind.Relative);
            return response;
        }));
        var catalog=new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(("user","secret")));
        if(status==202)
        {
            await catalog.VerifyPushAccessAsync("registry.example.test","team/image",default);
            Assert.Equal(new[]{"POST /v2/team/image/blobs/uploads/","DELETE /v2/team/image/blobs/uploads/probe?_state=opaque"},calls);
        }
        else
        {
            var error=await Assert.ThrowsAsync<ServerRegistryException>(()=>catalog.VerifyPushAccessAsync("registry.example.test","team/image",default));
            Assert.Equal(status,error.HttpStatus);
            Assert.Single(calls);
        }
    }

    [Fact]
    public async Task PushProbeNeverFollowsForeignUploadLocation()
    {
        var calls=0;
        using var http=new HttpClient(new Handler(_=>
        {
            calls++;
            var response=new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Location=new Uri("https://other.example/v2/project/blobs/uploads/probe");
            return response;
        }));
        var catalog=new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(("user","secret")));
        await Assert.ThrowsAsync<System.IO.IOException>(()=>catalog.VerifyPushAccessAsync("registry.example.test","project",default));
        Assert.Equal(1,calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidCredentialConfigurationIsReportedAsAnIoFailure(bool missingHelper)
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Network must not be reached")));
        var catalog = new LocalRegistryCatalog(http, (_, _) => missingHelper
            ? throw new System.ComponentModel.Win32Exception("helper not installed")
            : throw new FormatException("invalid credential encoding"));
        await Assert.ThrowsAsync<System.IO.IOException>(() => catalog.ListRepositoriesAsync("registry.example.test", default));
    }
    [Fact]
    public async Task CatalogAndTagsUseBasicCredentialsAndFollowSameHostPagination()
    {
        var calls=new List<Uri>();
        using var http=new HttpClient(new Handler(request=>
        {
            calls.Add(request.RequestUri!);
            Assert.Equal("Basic",request.Headers.Authorization!.Scheme);
            Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("user:secret")),request.Headers.Authorization.Parameter);
            var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(request.RequestUri!.AbsolutePath.Contains("tags")?"{\"tags\":[\"two\",\"one\"]}":request.RequestUri.Query.Contains("last=")?"{\"repositories\":[\"second\"]}":"{\"repositories\":[\"first\"]}")};
            if(!request.RequestUri.AbsolutePath.Contains("tags")&&!request.RequestUri.Query.Contains("last="))response.Headers.TryAddWithoutValidation("Link","</v2/_catalog?n=100&last=first>; rel=\"next\"");
            return response;
        }));
        var catalog=new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(new("user","secret")));
        Assert.Equal(new[]{"first","second"},await catalog.ListRepositoriesAsync("registry.example.test",default));
        Assert.Equal(new[]{"one","two"},await catalog.ListTagsAsync("registry.example.test","first",default));
        Assert.Equal(3,calls.Count);
    }

    [Fact]
    public async Task BearerChallengeObtainsTokenWithoutForwardingItToOtherOrigins()
    {
        var tokens=0;
        using var http=new HttpClient(new Handler(request=>
        {
            if(request.RequestUri!.Host=="auth.example.test")
            {tokens++;return new(HttpStatusCode.OK){Content=new StringContent("{\"token\":\"access-token\"}")};}
            if(request.Headers.Authorization?.Scheme!="Bearer")
            {var denied=new HttpResponseMessage(HttpStatusCode.Unauthorized);denied.Headers.TryAddWithoutValidation("WWW-Authenticate","Bearer realm=\"https://auth.example.test/token\",service=\"registry\",scope=\"registry:catalog:*\"");return denied;}
            Assert.Equal("access-token",request.Headers.Authorization.Parameter);
            return new(HttpStatusCode.OK){Content=new StringContent("{\"repositories\":[\"project\"]}")};
        }));
        var catalog=new LocalRegistryCatalog(http,(_,_)=>Task.FromResult<(string,string)?>(null));
        Assert.Equal("project",Assert.Single(await catalog.ListRepositoriesAsync("registry.example.test",default)));
        Assert.Equal(1,tokens);
    }

    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> response):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>Task.FromResult(response(request));}
}
