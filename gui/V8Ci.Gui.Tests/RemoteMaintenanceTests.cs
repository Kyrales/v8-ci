using System.IO;
using System.Security.Cryptography;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteMaintenanceTests
{
    [Fact]
    public async Task ImageListIncludesSizeAndCreationTime()
    {
        var ssh=new FixtureSsh((command,_)=>command.Contains("image ls --digests",StringComparison.Ordinal)
            ? Ok("registry.example/project/ci\tstable\tsha256:fixture\tsha256:digest\t12.4GB\t2026-11-26 18:21:30 +0000 UTC\n")
            : Ok("sha256:fixture\n"));
        var image=Assert.Single(await new ServerRegistry(ssh,"registry.example",null).ListImagesAsync(default));
        Assert.Equal("12.4GB",image.SizeDisplay);
        Assert.Equal(new DateTimeOffset(2026,11,26,18,21,30,TimeSpan.Zero),image.CreatedAt);
        Assert.Contains("Размер: 12.4GB",image.MetadataLabel);
        Assert.Contains(image.CreatedAt!.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"),image.MetadataLabel);
    }
    [Theory]
    [InlineData("{\"LastTagTime\":\"2026-11-28T14:31:19.618530296Z\"}",true)]
    [InlineData("null",false)]
    [InlineData("{\"LastTagTime\":\"0001-01-01T00:00:00Z\"}",false)]
    public async Task ImagePlacementUsesLocalDockerMetadataNotUpstreamCreation(string metadata,bool known)
    {
        var ssh=new FixtureSsh((command,_)=>command.Contains("image ls --digests",StringComparison.Ordinal)
            ?Ok("local/ci\tcurrent\tsha256:fixture\t<none>\t10GB\t2026-07-29 05:49:47 +0000 UTC\n")
            :command.Contains("json .Metadata",StringComparison.Ordinal)?Ok("sha256:fixture\t"+metadata+"\n"):Ok("sha256:fixture\n"));
        var image=Assert.Single(await new ServerRegistry(ssh,"local",null).ListImagesAsync(default));
        Assert.Equal(known,image.PlacedAt.HasValue);
        if(known)Assert.Equal(new DateTimeOffset(2026,11,28,14,31,19,TimeSpan.Zero),image.PlacedAt!.Value.AddTicks(-image.PlacedAt.Value.Ticks%TimeSpan.TicksPerSecond));
        Assert.Contains("Размещён/обновлён:",image.MetadataLabel);
        if(!known)Assert.Contains("Размещён/обновлён: нет данных",image.MetadataLabel);
    }
    [Fact]
    public async Task InstallUsesSiblingChecksum()
    {
        using var binary = new LocalBinary();
        var ssh = new FixtureSsh((_, _) => throw new InvalidOperationException("No server call expected"));
        var maintenance = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");

        var result = await maintenance.InstallV8CiAsync(binary.Path, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("v8-ci.sha256", result.Error);
        Assert.False(ssh.Uploaded);
    }

    [Fact]
    public async Task FailedInstallReturnsOldVersion()
    {
        using var binary = new LocalBinary();
        binary.WriteChecksum();
        var ssh = new FixtureSsh((command, input) =>
        {
            if (command.Contains("uname -s")) return Ok("Linux x86_64");
            if (command.Contains("mktemp -d")) return Ok("/usr/local/bin/.v8-ci-install.test");
            if (command.Contains("docker version")) return Ok("28.2.2");
            if (command.Contains("VERSION_CODENAME")) return Ok("ubuntu\nnoble\nUbuntu 24.04");
            if (input?.StartsWith("bin=") == true) return new(45, "", "Проверка нового бинарника не прошла");
            if (command.Contains("--version")) return Ok("v8-ci 0.1.23");
            if (command.Contains("rm -f")) return Ok();
            throw new InvalidOperationException(command);
        });
        var maintenance = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");

        var result = await maintenance.InstallV8CiAsync(binary.Path, CancellationToken.None);

        Assert.True(ssh.Uploaded);
        Assert.False(result.Succeeded);
        Assert.Equal("v8-ci 0.1.23", result.Inspection.V8CiVersion);
    }

    [Fact]
    public async Task InstallUpdatesProtectedBinaryViaSudoAndPreservesOwnerAndMode()
    {
        using var binary = new LocalBinary();
        binary.WriteChecksum();
        var expectedSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(binary.Path))).ToLowerInvariant();
        const string binaryPath = "/usr/local/bin/v8-ci";
        const string stagingDir = "/tmp/.v8-ci-install.test";
        var deployed = false;
        var versionProbes = new List<string>();
        string? prepareCommand = null;
        string? deployCommand = null;
        string? deployScript = null;
        string? cleanupCommand = null;

        var ssh = new FixtureSsh((command, input) =>
        {
            if (command.Contains("uname -s")) return Ok("Linux x86_64");
            if (command.Contains("docker version")) return Ok("28.2.2");
            if (command.Contains("VERSION_CODENAME")) return Ok("ubuntu\nnoble\nUbuntu 24.04");
            if (command.Contains("mktemp -d"))
            {
                prepareCommand = command;
                return Ok(stagingDir);
            }
            if (input?.StartsWith("bin=") == true)
            {
                deployCommand = command;
                deployScript = input;
                deployed = true;
                return Ok("v8-ci 0.1.27");
            }
            if (command.Contains("--version"))
            {
                var version = deployed ? "v8-ci 0.1.27" : "v8-ci 0.1.25";
                versionProbes.Add(version);
                return Ok(version);
            }
            if (command.Contains("rm -f"))
            {
                cleanupCommand = command;
                return Ok();
            }
            throw new InvalidOperationException(command);
        });

        var result = await new ServerMaintenance(ssh, binaryPath).InstallV8CiAsync(binary.Path, CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.Error);
        Assert.Equal("v8-ci 0.1.27", result.Inspection.V8CiVersion);
        Assert.Equal(["v8-ci 0.1.25", "v8-ci 0.1.27"], versionProbes);
        Assert.NotNull(prepareCommand);
        Assert.Contains("if [ -w '/usr/local/bin' ]; then mktemp -d -- '/usr/local/bin/.v8-ci-install.XXXXXXXXXX'; else mktemp -d -- /tmp/.v8-ci-install.XXXXXXXXXX; fi", prepareCommand);
        Assert.True(ssh.Uploaded);
        Assert.Equal($"{stagingDir}/v8-ci", ssh.UploadedPath);
        Assert.NotNull(deployCommand);
        Assert.Contains("if [ -w '/usr/local/bin' ]; then exec sh -s", deployCommand);
        Assert.Contains("elif command -v sudo >/dev/null 2>&1 && sudo -n true; then exec sudo -n sh -s", deployCommand);
        Assert.NotNull(deployScript);
        Assert.Contains($"bin='{binaryPath}'", deployScript);
        Assert.Contains($"upload='{stagingDir}/v8-ci'", deployScript);
        Assert.Contains($"expected='{expectedSha}'", deployScript);
        Assert.Contains("sha256sum --check --status", deployScript);
        Assert.Contains("mv -Tf -- \"$state/new\" \"$bin\"", deployScript);
        Assert.Contains("chown -- \"$owner\" \"$state/new\"", deployScript);
        Assert.Contains("chmod -- \"$mode\" \"$state/new\"", deployScript);
        Assert.Equal($"rm -f -- '{stagingDir}/v8-ci'; rmdir -- '{stagingDir}'", cleanupCommand);
    }

    [Fact]
    public async Task RegistryCatalogDeniedAllowsKnownRepository()
    {
        var ssh = new FixtureSsh((command, _) => command.Contains("'/v2/_catalog?n=100'")
            ? new(1, "", "registry-http:403")
            : command.Contains("'/v2/project/ci/tags/list?n=100'")
                ? Ok("""["checked","stable"]""")
                : throw new InvalidOperationException(command));
        var registry = new ServerRegistry(ssh, "registry.example", null);

        var denied = await Assert.ThrowsAsync<ServerRegistryException>(() => registry.ListRepositoriesAsync(CancellationToken.None));
        Assert.Equal(403, denied.HttpStatus);
        Assert.Equal(new[] { "checked", "stable" }, await registry.ListTagsAsync("project/ci", CancellationToken.None));
    }

    [Fact]
    public async Task ManifestDigestUsesExactRemoteReferenceAndServerDockerConfig()
    {
        const string digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var ssh = new FixtureSsh((command, _) =>
        {
            Assert.Equal("python3 - 'registry.example:5443' '/srv/registry-config' '/v2/project/ci/manifests/build-23' 'manifest'", command);
            return Ok(digest + "\n");
        });
        var registry = new ServerRegistry(ssh, "registry.example:5443", null, "/srv/registry-config");

        Assert.Equal(digest, await registry.GetManifestDigestAsync("registry.example:5443/project/ci:build-23", CancellationToken.None));
    }

    [Fact]
    public async Task ManifestDigestNeverQueriesAnotherRegistry()
    {
        var ssh = new FixtureSsh((_, _) => throw new Exception("No server call expected"));
        var registry = new ServerRegistry(ssh, "registry.example", null);

        await Assert.ThrowsAsync<ArgumentException>(() => registry.GetManifestDigestAsync("other.example/project/ci:build-23", CancellationToken.None));
    }

    [Fact]
    public async Task PinnedManifestDigestPreservesRegistryPort()
    {
        var digest="sha256:"+new string('a',64);
        var ssh=new FixtureSsh((command,_)=>
        {
            Assert.Contains("'/v2/project/ci/manifests/"+digest+"'",command);
            return Ok(digest);
        });
        var registry=new ServerRegistry(ssh,"registry.example:5443",null);
        Assert.Equal(digest,await registry.GetManifestDigestAsync("registry.example:5443/project/ci@"+digest,default));
    }

    [Fact]
    public async Task ManifestDigestRejectsUnexpectedOutput()
    {
        var registry = new ServerRegistry(new FixtureSsh((_, _) => Ok("invalid-response")), "registry.example", null);

        var failure = await Assert.ThrowsAsync<ServerRegistryException>(() =>
            registry.GetManifestDigestAsync("registry.example/project/ci:build-23", CancellationToken.None));

        Assert.DoesNotContain("invalid-response", failure.ToString());
    }

    [Fact]
    public async Task RegistryLoginDoesNotLogSecret()
    {
        const string password = "test-password";
        var ssh = new FixtureSsh((command, input) =>
        {
            Assert.DoesNotContain(password, command);
            Assert.Equal(password + "\n", input);
            return new(1, password, password);
        });
        var registry = new ServerRegistry(ssh, "registry.example", null);

        var failure = await Assert.ThrowsAsync<ServerRegistryException>(() => registry.LoginAsync("tester", password, CancellationToken.None));

        Assert.DoesNotContain(password, failure.ToString());
    }

    [Fact]
    public async Task PullCanInspectImageWithNoLabels()
    {
        const string reference = "docker.io/library/hello-world:linux";
        var ssh = new FixtureSsh((command, _) =>
        {
            if (command.Contains("pull --")) return Ok("");
            if (command.Contains("image inspect"))
            {
                Assert.DoesNotContain(".Config.Labels", command);
                return Ok("""{"Id":"sha256:fixture","RepoDigests":[]}""");
            }
            if (command.Contains("image ls --filter label=v8-ci.runtime")) return Ok("");
            throw new InvalidOperationException(command);
        });
        var registry = new ServerRegistry(ssh,"docker.io",null);
        var image = await registry.PullAsync(reference,CancellationToken.None);
        Assert.Equal(reference,image.Reference);
        Assert.False(image.IsCiImage);
    }

    [Fact]
    public async Task ImageInUseCannotBeDeleted()
    {
        const string image = "registry.example/project/ci:stable";
        var ssh = new FixtureSsh((command, _) =>
        {
            Assert.DoesNotContain("image rm", command);
            if (command.Contains("image inspect")) return Ok("""[{"Id":"sha256:fixture","RepoDigests":[],"Config":{"Labels":{}}}]""");
            if (command.Contains("docker ps")) return Ok("container1");
            if (command.Contains("container inspect")) return Ok("sha256:fixture");
            throw new InvalidOperationException(command);
        });
        var registry = new ServerRegistry(ssh, "registry.example", null);

        var failure = await Assert.ThrowsAsync<ServerRegistryException>(() => registry.RemoveAsync(image, null, null, CancellationToken.None));

        Assert.Contains("контейнером", failure.Message);
    }

    [Theory]
    [InlineData("alias", false)]
    [InlineData("working-tag", true)]
    [InlineData("image-id", true)]
    [InlineData("short-image-id", true)]
    [InlineData("digest", true)]
    public async Task WorkingImageProtectionDistinguishesAnotherTagFromImageDeletion(string selection, bool blocked)
    {
        const string working="local/project:working";
        const string alias="registry.example/test:old";
        var id="sha256:"+new string('a',64);
        var reference=selection switch {"working-tag"=>working,"image-id"=>id,"short-image-id"=>id[7..19],"digest"=>"registry.example/test@"+id,_=>alias};
        var removed=new List<string>();
        var ssh=new FixtureSsh((command,_)=>
        {
            if(command.Contains("image inspect --format '{{.Id}}'"))return Ok(id);
            if(command.Contains("image inspect"))return Ok(System.Text.Json.JsonSerializer.Serialize(new{Id=id,RepoDigests=Array.Empty<string>()}));
            if(command.Contains("ps -aq"))return Ok();
            if(command.Contains("image rm")){removed.Add(command);return Ok();}
            throw new InvalidOperationException(command);
        });
        var registry=new ServerRegistry(ssh,"registry.example",working);
        if(blocked)
        {
            await Assert.ThrowsAsync<ServerRegistryException>(()=>registry.RemoveAsync(reference,working,null,default,id));
            Assert.Empty(removed);
        }
        else
        {
            await registry.RemoveAsync(reference,working,null,default,id);
            Assert.Contains("image rm --no-prune -- '"+alias+"'",Assert.Single(removed));
            Assert.DoesNotContain("--force",removed[0]);
        }
    }

    [Fact]
    public async Task ImageRemovalRejectsTagChangedAfterConfirmation()
    {
        var ssh = new FixtureSsh((command, _) => command.Contains("image inspect")
            ? Ok("""{"Id":"sha256:current","RepoDigests":[],"Config":{"Labels":{}}}""")
            : throw new Exception("No further server call expected"));
        var registry = new ServerRegistry(ssh, "registry.example", null);

        var failure = await Assert.ThrowsAsync<ServerRegistryException>(() =>
            registry.RemoveAsync("registry.example/project/ci:stable", null, null, CancellationToken.None, "sha256:previous"));

        Assert.Contains("Тег образа изменился", failure.Message);
    }

    [Theory]
    [InlineData("project/ci")]
    [InlineData("registry.example/project/ci:latest")]
    [InlineData("project/ci:previous")]
    public async Task PullCannotMoveActiveOrRollbackTag(string reference)
    {
        var ssh = new FixtureSsh((_, _) => throw new InvalidOperationException("No server call expected"));
        var registry = new ServerRegistry(ssh, null, "registry.example/project/ci",
            rollbackImage: "registry.example/project/ci:previous");

        var failure = await Assert.ThrowsAsync<ServerRegistryException>(() => registry.PullAsync(reference, CancellationToken.None));

        Assert.Contains("тег закреплён", failure.Message);
    }

    [Fact]
    public async Task InstallDockerRequiresConfirmationBeforeServerCall()
    {
        var ssh = new FixtureSsh((_, _) => throw new Exception("No server call expected"));
        var maintenance = new ServerMaintenance(ssh, "/usr/local/bin/v8-ci");

        await Assert.ThrowsAsync<InvalidOperationException>(() => maintenance.InstallDockerAsync(false, CancellationToken.None));
    }

    [Theory]
    [InlineData(127, "", ServerDockerStatus.Missing)]
    [InlineData(1, "permission denied while trying to connect to the Docker daemon socket", ServerDockerStatus.PermissionDenied)]
    [InlineData(1, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock", ServerDockerStatus.DaemonUnavailable)]
    [InlineData(0, "", ServerDockerStatus.Running)]
    public async Task InspectDistinguishesDockerFailures(int code, string error, ServerDockerStatus status)
    {
        var ssh = new FixtureSsh((command, _) => command.Contains("docker version")
            ? new(code, code == 0 ? "28.2.2" : "", error)
            : Ok());

        var result = await new ServerMaintenance(ssh, "/usr/local/bin/v8-ci").InspectAsync(CancellationToken.None);

        Assert.Equal(status, result.DockerStatus);
    }

    private static ServerCommandResult Ok(string output = "") => new(0, output, "");

    private sealed class LocalBinary : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory().FullName;

        public LocalBinary()
        {
            Path = System.IO.Path.Combine(directory, "v8-ci");
            var elf = new byte[64];
            new byte[] { 0x7f, 0x45, 0x4c, 0x46, 2, 1, 1 }.CopyTo(elf, 0);
            elf[16] = 2;
            elf[18] = 62;
            File.WriteAllBytes(Path, elf);
        }

        public string Path { get; }

        public void WriteChecksum() => File.WriteAllText(Path + ".sha256",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path))) + "  v8-ci\n");

        public void Dispose() => Directory.Delete(directory, true);
    }

    private sealed class FixtureSsh(Func<string, string?, ServerCommandResult> run) : IServerSsh
    {
        public bool Uploaded { get; private set; }
        public string? UploadedPath { get; private set; }

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null,
            TimeSpan? timeout = null) => Task.FromResult(run(command, standardInput));

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct)
        {
            Uploaded = true;
            UploadedPath = remotePath;
            return Task.CompletedTask;
        }

        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
