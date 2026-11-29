using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;

namespace V8Ci.Gui.Servers;

// Release archives stay public: credentials are attached only to GitHub API requests.
internal sealed class GitHubApiAuthorizationHandler(
    Func<CancellationToken,Task<string?>> tokenProvider,HttpMessageHandler inner):DelegatingHandler(inner)
{
    private string? token;
    private bool resolved;

    internal GitHubApiAuthorizationHandler():this(ReadTokenAsync,new HttpClientHandler()){}

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        if(request.RequestUri is {Scheme:"https",Host:"api.github.com"} && request.Headers.Authorization is null)
        {
            if(!resolved){token=await tokenProvider(ct);resolved=true;}
            if(!string.IsNullOrWhiteSpace(token))request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        }
        return await base.SendAsync(request,ct);
    }

    private static async Task<string?> ReadTokenAsync(CancellationToken ct)
    {
        var configured=Environment.GetEnvironmentVariable("GH_TOKEN")??Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if(!string.IsNullOrWhiteSpace(configured))return configured.Trim();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process=new Process{StartInfo=new ProcessStartInfo("gh")
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,
            ArgumentList={"auth","token","--hostname","github.com"}
        }};
        try
        {
            if(!process.Start())return null;
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var value=await output;await error;
            return process.ExitCode==0?value.Trim():null;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
        catch(Exception error) when(error is Win32Exception or InvalidOperationException){return null;}
        finally
        {
            try{if(!process.HasExited)process.Kill(entireProcessTree:true);}
            catch(Exception error) when(error is InvalidOperationException or Win32Exception){}
        }
    }
}
