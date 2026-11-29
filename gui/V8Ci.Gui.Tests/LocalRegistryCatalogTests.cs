using System.Net;
using System.Net.Http;
using System.Text;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Tests;

public sealed class LocalRegistryCatalogTests
{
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
