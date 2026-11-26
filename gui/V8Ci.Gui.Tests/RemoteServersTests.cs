using System.IO;
using System.Text;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteServersTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;

    [Fact]
    public async Task CredentialsAreNotSerialized()
    {
        const string password = "SyntheticSSHPassword-746";
        var profiles = new ServerProfileStore(root, new SecretStore(Path.Combine(root, "secrets")));
        var profile = new ServerProfile { Name = "CI", Host = "example.test", Username = "runner" };

        profiles.Save([profile]);
        await profiles.SaveCredential(profile, password);

        Assert.Equal(profile, Assert.Single(profiles.Load()));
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
