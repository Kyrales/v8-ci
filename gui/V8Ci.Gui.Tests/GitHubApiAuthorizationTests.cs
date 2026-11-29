using System.Net;
using System.Net.Http;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class GitHubApiAuthorizationTests
{
    [Fact]
    public async Task CredentialsAreUsedOnlyForHttpsGitHubApi()
    {
        var calls=0;
        using var client=new HttpClient(new GitHubApiAuthorizationHandler(_=>{calls++;return Task.FromResult<string?>("test-token");},new Sink()));
        foreach(var url in new[]{"https://api.github.com/repos/test/project","https://api.github.com/repos/test/project/releases","https://github.com/test/project/releases/download/v1/file","https://objects.githubusercontent.com/file","http://api.github.com/repos/test/project"})
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            using var response=await client.SendAsync(request);
            Assert.Equal(url.StartsWith("https://api.github.com/",StringComparison.Ordinal)?"Bearer test-token":null,request.Headers.Authorization?.ToString());
        }
        Assert.Equal(1,calls);
    }

    [Fact]
    public async Task AnonymousAccessStillWorksWithoutCredentials()
    {
        using var client=new HttpClient(new GitHubApiAuthorizationHandler(_=>Task.FromResult<string?>(null),new Sink()));
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/repos/test/project");
        using var response=await client.SendAsync(request);
        Assert.Null(request.Headers.Authorization);
        Assert.True(response.IsSuccessStatusCode);
    }

    private sealed class Sink:HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
