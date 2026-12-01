using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteServersTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task SilentSshEndpointStillTimesOutInFiveSecondsWithLongerSessionTimeout()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (System.Net.IPEndPoint)listener.LocalEndpoint;
        var profile = new ServerProfile { Host = "127.0.0.1", Port = endpoint.Port, Username = "test" };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var connect = new ServerSsh(profile).RunAsync("true", default);
        using var socket = await listener.AcceptTcpClientAsync();
        var error = await Assert.ThrowsAsync<ServerConnectionException>(() => connect);
        Assert.Contains("5 секунд", error.Message);
        Assert.InRange(clock.Elapsed.TotalSeconds, 4, 9);
    }

    [Fact]
    public void ConnectionTimeoutExplainsUnavailableServerAndPreservesCause()
    {
        var profile = new ServerProfile { Name = "Test", Host = "192.168.1.43", Username = "root" };
        var cause = new OperationCanceledException();
        var error = ServerSsh.ConnectionFailure(profile, cause);
        Assert.Equal(TimeSpan.FromSeconds(5), ServerSsh.ConnectionTimeout);
        Assert.Contains("192.168.1.43:22", error.Message);
        Assert.Contains("не ответил за 5 секунд", error.Message);
        Assert.Contains("выключен", error.Message);
        Assert.Same(cause, error.InnerException);
    }

    [Fact]
    public void ConnectionFailureDistinguishesLoginFromUnavailableServer()
    {
        var profile = new ServerProfile { Name = "Test", Host = "example.test", Username = "root" };
        Assert.Contains("пароль или SSH-ключ", ServerSsh.ConnectionFailure(profile,
            new Renci.SshNet.Common.SshAuthenticationException("Authentication failed")).Message);
        Assert.Contains("отклонил SSH-подключение", ServerSsh.ConnectionFailure(profile,
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused)).Message);
    }

    [Fact]
    public async Task CredentialsAreNotSerialized()
    {
        const string password = "SyntheticSSHPassword-746";
        var profiles = new ServerProfileStore(root, new SecretStore(Path.Combine(root, "secrets")));
        var profile = new ServerProfile { Name = "CI", Host = "example.test", Username = "runner" };

        profiles.Save([profile]);
        await profiles.SaveCredential(profile, password);

        Assert.Equal(JsonSerializer.Serialize(profile), JsonSerializer.Serialize(Assert.Single(profiles.Load())));
        Assert.Equal(password, await profiles.ReadCredential(profile));
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(password, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path)), StringComparison.Ordinal);
        Assert.Null(await profiles.ReadCredential(profile with { Id = Guid.NewGuid() }));
        Assert.Null(await profiles.ReadCredential(profile with { Host = "other.example.test" }));
        Assert.Null(await profiles.ReadCredential(profile with { Authentication = ServerAuthentication.PrivateKey }));
        await profiles.SaveCredential(profile, null);
        Assert.Null(await profiles.ReadCredential(profile));
    }

    [Fact]
    public async Task PasswordAndPrivateKeyPassphraseUseSeparateDpapiValues()
    {
        var profiles = new ServerProfileStore(root, new SecretStore(Path.Combine(root, "secrets")));
        var profile = new ServerProfile { Name = "CI", Host = "example.test", Username = "runner" };
        var withKey = profile with { Authentication = ServerAuthentication.PrivateKey, PrivateKeyPath = @"C:\fake\first" };

        await profiles.SaveCredential(profile, "one");
        await profiles.SaveCredential(withKey, "two");

        Assert.Equal("one", await profiles.ReadCredential(profile));
        Assert.Equal("two", await profiles.ReadCredential(withKey));
        Assert.Null(await profiles.ReadCredential(withKey with { PrivateKeyPath = @"C:\fake\second" }));
    }

    [Fact]
    public void ChangedHostKeyDoesNotAuthenticate()
    {
        const string trusted = "SHA256:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0";
        var changed = Assert.Throws<ServerHostKeyException>(() => ServerSsh.VerifyHostKey(trusted, "abcd"u8));
        Assert.True(changed.IsChanged);
        Assert.Equal("SHA256:iNQmb9TmM40TuEX88olXnSCciXgjuSF9o+Fhk28DFYk", changed.Fingerprint);
        ServerSsh.VerifyHostKey(trusted, "abc"u8);
    }

    [Fact]
    public void UnknownHostKeyRequiresExplicitTrust()
    {
        var unknown = Assert.Throws<ServerHostKeyException>(() => ServerSsh.VerifyHostKey("", "abc"u8));
        Assert.False(unknown.IsChanged);
        Assert.Equal("SHA256:ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0", unknown.Fingerprint);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("//srv/v8-ci")]
    [InlineData("/srv/../etc/passwd")]
    [InlineData("/srv/./v8-ci")]
    [InlineData("/srv/v8-ci\n")]
    [InlineData("C:\\v8-ci")]
    public void RemotePathsRejectNonCanonicalInput(string path) =>
        Assert.Throws<ArgumentException>(() => ServerSsh.ValidateAbsolutePath(path));

    [Fact]
    public void ArgumentsAreSingleQuotedForPosixShells()
    {
        Assert.Equal("'/srv/ci data/file'\"'\"'s $(false)'", ServerSsh.Quote("/srv/ci data/file's $(false)"));
        Assert.Equal("/srv/CI data", ServerSsh.ValidateAbsolutePath("/srv/CI data"));
    }

    public void Dispose() => Directory.Delete(root, true);
}
