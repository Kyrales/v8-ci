using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class OfflineHttpSourceTests
{
    [Fact]
    public async Task PublicRegistryChallengeUsesScopedTokenOnlyForItsArtifact()
    {
        var requests=new List<string>();
        using var http=new HttpClient(new Handler(request=>
        {
            requests.Add(request.RequestUri!.PathAndQuery);
            if(request.RequestUri.AbsolutePath=="/token")
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Contains("scope=repository%3Aastra%2Fubi18%3Apull",request.RequestUri.Query);
                return new(HttpStatusCode.OK){Content=new StringContent("{\"token\":\"public-token\"}")};
            }
            if(request.Headers.Authorization is null)
            {
                var response=new HttpResponseMessage(HttpStatusCode.Unauthorized);
                response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer",
                    "realm=\"https://registry.example/token\",service=\"registry.example\",scope=\"repository:astra/ubi18:pull\""));
                return response;
            }
            Assert.Equal("Bearer public-token",request.Headers.Authorization.ToString());
            return new(HttpStatusCode.OK){Content=new StringContent("verified elsewhere")};
        }));
        await using var content=await new OfflineHttpSource(http).OpenAsync(new("blob","https://registry.example/v2/blob",new string('a',64),1),default);
        using var reader=new StreamReader(content);
        Assert.Equal("verified elsewhere",await reader.ReadToEndAsync());
        Assert.Equal(3,requests.Count);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Theory]
    [InlineData("http://registry.example/token")]
    [InlineData("https://other.example/token")]
    [InlineData("https://user:password@registry.example/token")]
    public async Task InvalidTokenRealmStopsBeforeRequestingToken(string realm)
    {
        var requests=0;
        using var http=new HttpClient(new Handler(request=>
        {
            requests++;
            var response=new HttpResponseMessage(HttpStatusCode.Unauthorized);
            response.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer","realm=\""+realm+"\""));
            return response;
        }));
        await Assert.ThrowsAsync<IOException>(()=>new OfflineHttpSource(http).OpenAsync(new("blob","https://registry.example/v2/blob",new string('a',64),1),default));
        Assert.Equal(1,requests);
    }

    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> send):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();return Task.FromResult(send(request));}
    }
}
