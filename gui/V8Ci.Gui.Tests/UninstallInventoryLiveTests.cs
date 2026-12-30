using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class UninstallInventoryLiveTests
{
    [Fact]
    [Trait("Category", "Workstation")]
    public async Task PinnedStandRejectsMismatchedHostKeyBeforeCommand()
    {
        var (profile, _) = OpenProfile();
        const string differentKey = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var changed = new ServerSsh(profile with { HostKeyFingerprint = differentKey }, new ServerProfileStore());
        var exception = await Assert.ThrowsAsync<ServerHostKeyException>(() =>
            changed.RunAsync("true", CancellationToken.None));
        Assert.True(exception.IsChanged);
        Assert.Equal(profile.HostKeyFingerprint, exception.Fingerprint);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task StorageCommandsRespectExclusiveMaintenanceAndKeepStdin()
    {
        var (_, ssh) = OpenProfile();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        var command = ServerStorageSsh.ProtectCommand("cat");
        var probe = await ssh.RunAsync("bash -s", ct,
            "set -eu\nexec 9</srv\nflock -xn 9\n"
            + "if bash -c " + ServerSsh.Quote(command) + " </dev/null 9<&-; then exit 1; else test \"$?\" -eq 75; fi\n"
            + "flock -u 9\nprintf '%s\\n' data | bash -c " + ServerSsh.Quote(command) + " 9<&-\n");
        Assert.True(probe.ExitCode == 0, probe.Output + probe.Error);
        Assert.Equal("data", probe.Output.Trim());
        var exclusive = "if flock -xn /srv true; then exit 1; else test \"$?\" -eq 1; fi";
        var held = await ssh.RunAsync(ServerStorageSsh.ProtectCommand(exclusive), ct);
        Assert.True(held.ExitCode == 0, held.Output + held.Error);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task BuildsAcceptanceProjectAndKeepsDistributions()
    {
        var (profile, ssh) = OpenProfile();
        Assert.Equal(profile.Host, Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY"));
        var offline = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_OFFLINE") == "1";
        var project = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_PROJECT")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_PROJECT.");
        var platform = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_PLATFORM")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_PLATFORM.");
        var buildProfile = profile with
        {
            ProjectUrl = "https://localhost/v8_ci_gitlab",
            DoNotStoreDistributions = false,
            DoNotStoreSystemDistributions = false,
            ServerWithoutInternet = offline
        };
        var cache = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_CACHE")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_CACHE.");
        var inputs = new RemoteImageInputs
        {
            ProjectName = "v8_ci_gitlab_issue47",
            Platform = new(platform),
            PlatformVersion = "8.5.1.1621",
            BaseFormat = RemoteBaseFormat.Dump,
            Base = new(Path.Combine(project, "build", "seed", "base.dt")),
            TargetRepository = "local/v8_ci_gitlab_issue47",
            ServerWithoutInternet = offline,
            ImageFilesDirectory = cache
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var ct = limit.Token;
        var build = new ServerImageBuild(ssh, buildProfile);
        if (offline)
        {
            using var bundle = await OfflineImageBundle.PrepareAsync(cache, ct);
            var definition = new OfflineSystemBuild(bundle.RecipeRevision, bundle.LocalReference,
                bundle.SourceManifestDigest, bundle.BaseLayers);
            var staging = "/srv/v8-ci/ci-image-builds/issue47-system-" + Guid.NewGuid().ToString("N");
            var created = await ssh.RunAsync("umask 077; mkdir -- " + ServerSsh.Quote(staging), ct);
            Assert.Equal(0, created.ExitCode);
            try
            {
                await build.StageOfflineSystemAsync(bundle, definition, false, staging, ct, null, null);
            }
            finally
            {
                var path = ServerSsh.Quote(staging);
                var cleanup = await ssh.RunAsync($"test \"$(realpath -e {path})\" = {path} && test -O {path} && rm -rf -- {path}", default);
                Assert.Equal(0, cleanup.ExitCode);
            }
        }
        var existingId = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_BUILD_ID");
        var id = existingId is null ? Guid.NewGuid() : Guid.ParseExact(existingId, "N");
        var state = existingId is null ? await build.BuildAsync(id, inputs, null, ct)
            : (await build.GetStatusAsync(id, ct))!;
        var log = Path.Combine(cache, $"issue47-{profile.Host}.log");
        while (state.Status is "staging" or "running")
        {
            await File.WriteAllTextAsync(log, state.Status + "\n" + state.Stage + "\n" + state.Log, ct);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            state = (await build.GetStatusAsync(id, ct))!;
        }
        await File.WriteAllTextAsync(log, state.Status + "\n" + state.Stage + "\n" + state.Log, ct);
        Assert.True(state.Verified, $"Build failed: {state.Status}/{state.Stage}. See {log}.");
        var finalized = await build.FinalizeAsync(state, inputs, ct);
        Assert.True(finalized.Verified);
        if (offline)
        {
            var preview = await new ServerUninstall(profile, ssh).PreviewAsync(ct);
            Assert.Empty(preview.Blockers);
            Assert.Contains(preview.Remove, resource => resource.Kind == "path" &&
                resource.Id.StartsWith("/srv/v8-ci/inputs/software/system/", StringComparison.Ordinal));
            Assert.Contains(preview.Remove, resource => resource.Kind == "path" &&
                resource.Id.EndsWith("/platform.run", StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ScannerRemovalPreservesOtherResourcesOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var service = new ServerUninstall(profile, ssh);
        var before = await service.PreviewAsync(ct);
        Assert.Empty(before.Blockers);
        var scanner = before.Remove.First(item =>
            item.Evidence.StartsWith(ServerUninstall.ScannerEvidencePrefix, StringComparison.Ordinal));
        Assert.StartsWith(ServerUninstall.ScannerEvidencePrefix, scanner.Evidence);
        var result = await service.ExecuteAsync(before, ct);
        Assert.True(result.Verified, string.Join("; ", result.Issues));
        Assert.Contains(scanner.Id, result.Removed);
        Assert.All(before.Keep, item => Assert.Contains(result.Preserved,
            kept => kept.Kind == item.Kind && kept.Id == item.Id));
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ConfirmsScannerRemovalThroughBothPromptsOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(55));
        var ct = limit.Token;
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_NO_TIMER") is { Length: > 0 } bareBinary)
        {
            var install = await new ServerMaintenance(ssh, profile.BinaryPath).InstallV8CiAsync(bareBinary, ct);
            Assert.True(install.Succeeded, install.Error);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_EXISTING_SEED") is { Length: > 0 } seed)
        {
            var buildProfile = profile with { ProjectUrl = "", ProjectScope = null };
            var builder = new ServerImageBuild(ssh, buildProfile);
            var inputs = new RemoteImageInputs
            {
                ProjectName = "v8_ci_gitlab_issue47", BaseProjectName = "v8_ci_gitlab", Base = new(seed),
                TargetRepository = "local/v8_ci_gitlab_issue47",
                PlatformVersion = "8.5.1.1621"
            };
            var plan = builder.Preview(Guid.NewGuid(), inputs);
            Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/base.dt", plan.BasePath);
            var earlier = profile.ImageInputs is { } existing
                ? profile.DistributionCleanupInputs.Append(existing).ToArray() : profile.DistributionCleanupInputs;
            profile = profile with { ImageInputs = plan.Promote(inputs), DistributionCleanupInputs = earlier };
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_REINSTALL") is { Length: > 0 } candidate)
        {
            var install = await new ServerMaintenance(ssh, profile.BinaryPath).InstallV8CiAsync(candidate, ct);
            Assert.True(install.Succeeded, install.Error);
            var oldLayout = await ssh.RunAsync("""
                set -eu
                root=/srv/v8-ci/auto-clean
                if ! test -e /srv/v8-ci/policy.yaml && test -d "$root"; then
                    test "$(realpath -e "$root")" = "$root"
                    for folder in exports locks trusted-tools; do
                        test ! -e "$root/$folder" || rmdir -- "$root/$folder"
                    done
                    rmdir -- "$root"
                fi
                """, ct);
            Assert.Equal(0, oldLayout.ExitCode);
            await new ServerAutoClean(ssh, profile).EnsureAsync(3, ct);
            var oldHelper = await ssh.RunAsync("""
                set -eu
                helper=/etc/v8-ci/direct-clean.py
                if test -f "$helper" && ! test -e /etc/systemd/system/v8-ci-direct-clean.service; then
                    test ! -L "$helper"
                    test "$(head -n 1 "$helper")" = 'ROOT="/srv/v8-ci/direct"'
                    test "$(sed -n '2p' "$helper")" = 'BINARY="/usr/local/bin/v8-ci"'
                    mv -- "$helper" "$helper.issue47-fixture"
                fi
                """, ct);
            Assert.Equal(0, oldHelper.ExitCode);
            await ServerDirectCleanup.EnsureAsync(ssh, profile, 3, ct);
            var previous = await ssh.RunAsync("rm -f -- /etc/v8-ci/direct-clean.py.issue47-fixture", ct);
            Assert.Equal(0, previous.ExitCode);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_FULL") == "1")
        {
            await DiscoveryWindowShowsCurrentAndAllowsClosingAlternative();
            await CanCancelSystemMaintenanceOnPinnedServer();
            await BuildsAcceptanceProjectAndKeepsDistributions();
        }
        var reviewFixture = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_REVIEW") == "1";
        const string directRun = "/srv/v8-ci/direct/issue47-review/89a3baa5-14a5-43d1-b68b-5dbfa7a9e403";
        const string orphanService = "/etc/systemd/system/v8-ci-direct-clean.service";
        string? managedRun = null;
        if (reviewFixture)
        {
            var prepared = await ssh.RunAsync("""
                set -eu
                test "$(systemd-detect-virt --container)" = lxc
                systemctl disable --now v8-ci-direct-clean.timer
                rm -- /etc/systemd/system/v8-ci-direct-clean.timer
                systemctl daemon-reload
                project=/srv/v8-ci/direct/issue47-review
                run=$project/89a3baa5-14a5-43d1-b68b-5dbfa7a9e403
                umask 077
                mkdir -p -- "$run/workspace"
                printf '%s\n' '{"identity":"C:/issue47/review"}' > "$project/.project.json"
                printf '{"Version":1,"Id":"%s","Root":"%s","ConfigurationPath":"%s/workspace/config.yaml","PolicyPath":"%s/policy.yaml"}\n' \
                    "${run##*/}" "$run" "$run" "$run" > "$run/submission.json"
                printf '%s\n' 0 > "$run/exit.txt"
                printf '%s\n' log > "$run/workspace/execution.log"
                touch "$run/workspace/config.yaml" "$run/policy.yaml" "$run/worker.lock" "$project/.launch.lock"
                python3 - <<'PY'
                import hashlib, json, pathlib, re
                base = pathlib.Path('/srv/v8-ci')
                runner = re.search(r'^  runner_instance_id: (.+)$', (base/'policy.yaml').read_text(), re.M)[1]
                project = 'https://example.test/issue47/managed'
                run_id = 'e4caf8f9-17c4-48b3-a8c0-2508bd5dff09'
                pipeline = base / hashlib.sha256(project.encode()).hexdigest() / '42'
                run = pipeline / run_id
                run.mkdir(parents=True, exist_ok=True)
                identity = dict(project=project,pipeline_id='42',commit_sha='a'*40,runner_instance_id=runner,
                    run_id=run_id,ci_context_sha256='b'*64,config_fingerprint='c'*64,plan_sha256='d'*64,
                    binary=dict(product='v8-ci',version='0.2.3',sha256='e'*64,canonical_path='/usr/local/bin/v8-ci'))
                (run/'identity.json').write_text(json.dumps(identity))
                (run/'run.json').write_text(json.dumps(dict(version=1,started_unix_ms=1000,states={},artifacts={},
                    database_payloads=[],cleanup=dict(removed=[],remaining=[],retained=False,entries=[],
                        total_bytes=0,total_duration_ms=0),lifecycle=dict(phase='terminal',exit='success',retained=False))))
                (run/'execution.log').write_text('managed run')
                (pipeline/'.leases').mkdir(exist_ok=True)
                (pipeline/'.leases'/(run_id+'.lock')).touch()
                print(run)
                PY
                """, ct);
            Assert.True(prepared.ExitCode == 0, prepared.Error);
            managedRun = prepared.Output.Trim().Split('\n').Last().Trim();
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_REAL_SCANNER") == "1")
        {
            var pulled = await ssh.RunAsync("docker pull sonarsource/sonar-scanner-cli:latest", ct,
                timeout: TimeSpan.FromMinutes(6));
            Assert.True(pulled.ExitCode == 0, pulled.Error);
        }
        var fixture = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test "$(id -u)" = 0
            test -f /run/v8-ci-maintenance.lock
            if ! docker image ls --format '{{.Repository}}' | grep -Fxq sonarsource/sonar-scanner-cli; then
                tar -c --files-from /dev/null | docker image import - sonarsource/sonar-scanner-cli:latest
            fi
            """, ct);
        Assert.Equal(0, fixture.ExitCode);
        const string ownedContainer = "v8-ci-sonar-57bae831-a42f-4825-8473-ea4cd7428901-c0";
        const string ownedVolume = "v8-ci-sonar-57bae831-a42f-4825-8473-ea4cd7428901-work";
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_DOCKER_RESOURCES") == "1")
        {
            var dockerFixture = await ssh.RunAsync("""
                set -eu
                owner=57bae831-a42f-4825-8473-ea4cd7428901
                volume=v8-ci-sonar-$owner-work
                docker volume create --label io.v8-ci.sonar.schema=1 --label io.v8-ci.sonar.owner="$owner" "$volume"
                if ! docker container inspect "v8-ci-sonar-$owner-c0" >/dev/null 2>&1; then
                    docker create --name "v8-ci-sonar-$owner-c0" \
                        --label io.v8-ci.sonar.schema=1 --label io.v8-ci.sonar.owner="$owner" \
                        --mount "type=volume,source=$volume,target=/test" \
                        sonarsource/sonar-scanner-cli:latest /bin/false
                fi
                """, ct);
            Assert.True(dockerFixture.ExitCode == 0, dockerFixture.Error);
        }
        const string migratedLock = "/srv/v8-ci/.input-store.lock";
        const string currentLock = "/srv/v8-ci/locks/inputs.lock";
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_MIGRATION") == "1")
        {
            var migration = await ssh.RunAsync("""
                set -eu
                umask 077
                mkdir -p -- /srv/v8-ci/locks
                test "$(realpath -e /srv/v8-ci/locks)" = /srv/v8-ci/locks
                test ! -L /srv/v8-ci/locks/inputs.lock
                touch -- /srv/v8-ci/locks/inputs.lock
                if ! test /srv/v8-ci/locks/inputs.lock -ef /srv/v8-ci/.input-store.lock; then
                    ln -- /srv/v8-ci/locks/inputs.lock /srv/v8-ci/.input-store.lock
                fi
                mkdir -p -- /srv/v8-ci/ci-image-builds/issue47-empty/2026-12-29_21-00-00/launch \
                    /srv/v8-ci/inputs/issue47-external-empty/base
                """, ct);
            Assert.True(migration.ExitCode == 0, migration.Error);
        }
        const string testBase = "/srv/v8-ci/inputs/issue47-final/base/base.dt";
        const string unrelatedBase = "/srv/v8-ci/inputs/issue47-final/base/outside.dt";
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_LEGACY") == "1")
        {
            var oldBuild = await ssh.RunAsync("""
                set -eu
                op=/srv/v8-ci/ci-image-builds/issue47-final/2026-12-29_21-00-00
                mkdir -p -- "$op" /srv/v8-ci/inputs/issue47-final/base
                printf '%s\n' '{"Scope":"issue47-fixture"}' > "$op/../.project.json"
                printf '%s\n' '{"Version":1,"Id":"12341234123412341234123412341234","Scope":"issue47-fixture"}' > "$op/operation.json"
                printf '%s\n' '{"BasePath":"/srv/v8-ci/inputs/issue47-final/base/base.dt"}' > "$op/input-hashes.json"
                printf '%s\n' v8-ci-test-base > /srv/v8-ci/inputs/issue47-final/base/base.dt
                cp -- /srv/v8-ci/inputs/issue47-final/base/base.dt /srv/v8-ci/inputs/issue47-final/base/outside.dt
                digest=$(sha256sum /srv/v8-ci/inputs/issue47-final/base/base.dt | cut -d ' ' -f 1)
                printf '%s  context/inputs/base.dt\n' "$digest" > "$op/inputs.sha256"
                printf 'succeeded\tcomplete\t-\t-\t-\t-\n' > "$op/status"
                printf '%s\n' local/v8-ci-issue47-fixture:old > "$op/reference"
                : > "$op/worker.lock"
                """, ct);
            Assert.True(oldBuild.ExitCode == 0, oldBuild.Error);
        }
        const string sentinel = "v8ci47-external-control";
        const string controlState = """
            set -eu
            docker inspect --format '{{.Id}} {{.Image}} {{.State.Running}} {{range .Mounts}}{{.Name}} {{end}}' v8ci47-external-control
            docker exec v8ci47-external-control sha256sum /control/sentinel
            if test -f /srv/v8-ci/v8_ci_gitlab.env; then sha256sum /srv/v8-ci/v8_ci_gitlab.env; fi
            """;
        string? preserved = null;
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_SHARED") == profile.Host)
        {
            var ready = await ssh.RunAsync("""
                set -eu
                if ! docker container inspect v8ci47-external-control >/dev/null 2>&1; then
                    docker run -d --name v8ci47-external-control --mount source=v8ci47-external-control,target=/control busybox:1.37 sh -c 'printf "%s\n" external-service > /control/sentinel; exec sleep 86400'
                fi
                """, ct, timeout: TimeSpan.FromMinutes(3));
            Assert.True(ready.ExitCode == 0, ready.Output + ready.Error);
            var state = await ssh.RunAsync(controlState, ct);
            Assert.Equal(0, state.ExitCode);
            Assert.Contains(sentinel, state.Output);
            preserved = state.Output;
        }
        var service = new ServerUninstall(profile, ssh);
        const string helper = "v8-ci-prepare-issue47-run-1-12341234123412341234123412341234-helper";
        const string workspaceVolume = "v8-ci-prepare-issue47-run-1-12341234123412341234123412341234";
        const string boundVolume = "v8-ci-sonar-57bae831-a42f-4825-8473-ea4cd7428901-source";
        var verifyRunningHelper = preserved is not null &&
            Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_DOCKER_RESOURCES") == "1";
        if (verifyRunningHelper)
        {
            var ready = await ssh.RunAsync("""
                set -eu
                nonce=12341234123412341234123412341234
                volume=v8-ci-prepare-issue47-run-1-$nonce
                docker volume create --label v8-ci.run=issue47-run --label v8-ci.step=v8.prepare \
                    --label "v8-ci.nonce=$nonce" "$volume"
                if ! docker container inspect "$volume-helper" >/dev/null 2>&1; then
                    docker create --name "$volume-helper" --label v8-ci.run=issue47-run \
                        --label v8-ci.step=v8.prepare --label "v8-ci.nonce=$nonce" \
                        --mount "type=volume,source=$volume,target=/test" busybox:1.37 sleep 900
                fi
                docker start "$volume-helper"
                owner=57bae831-a42f-4825-8473-ea4cd7428901
                protected=v8-ci-sonar-$owner-source
                docker volume create --label io.v8-ci.sonar.schema=1 --label io.v8-ci.sonar.owner="$owner" "$protected"
                mount=$(docker volume inspect --format '{{.Mountpoint}}' "$protected")
                printf '%s\n' protected-by-bind > "$mount/issue47-test"
                if ! docker container inspect issue47-external-bind >/dev/null 2>&1; then
                    docker create --name issue47-external-bind \
                        --mount "type=bind,source=$mount,target=/test,readonly" busybox:1.37 cat /test/issue47-test
                fi
                """, ct);
            Assert.True(ready.ExitCode == 0, ready.Error);
            try
            {
                var active = await service.PreviewAsync(ct);
                Assert.Contains(active.Blockers, message => message.Contains("работает контейнер v8-ci"));
                Assert.Empty(active.Remove);
            }
            finally
            {
                var stopped = await ssh.RunAsync("docker stop -t 1 -- " + helper, ct);
                Assert.Equal(0, stopped.ExitCode);
            }
        }
        var before = await service.PreviewAsync(ct);
        Assert.Empty(before.Blockers);
        if (reviewFixture)
        {
            Assert.Contains(before.Remove, item => item.Id == directRun);
            Assert.Contains(before.Remove, item => item.Id == orphanService);
            Assert.Contains(before.Remove, item => item.Id == managedRun);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_DOCKER_RESOURCES") == "1")
        {
            Assert.Contains(before.Remove, item => item.Kind == "volume" && item.Id == ownedVolume);
            var container = await ssh.RunAsync("docker container inspect --format '{{.Id}}' " + ownedContainer, ct);
            Assert.Equal(0, container.ExitCode);
            Assert.Contains(before.Remove, item => item.Kind == "container" && item.Id == container.Output.Trim());
        }
        if (verifyRunningHelper)
        {
            Assert.Contains(before.Remove, item => item.Kind == "volume" && item.Id == workspaceVolume);
            Assert.Contains(before.Keep, item => item.Kind == "volume" && item.Id == boundVolume);
            var container = await ssh.RunAsync("docker container inspect --format '{{.Id}}' " + helper, ct);
            Assert.Equal(0, container.ExitCode);
            Assert.Contains(before.Remove, item => item.Kind == "container" && item.Id == container.Output.Trim());
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_NO_TIMER") is { Length: > 0 })
        {
            Assert.Contains(before.Remove, item => item.Id == profile.BinaryPath);
            Assert.DoesNotContain(before.Remove, item => item.Kind == "timer");
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_MIGRATION") == "1")
        {
            Assert.Contains(before.Remove, item => item.Id == migratedLock);
            Assert.Contains(before.Remove, item => item.Id == currentLock);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_EXISTING_SEED") is { Length: > 0 })
            Assert.Contains(before.Remove, item => item.Id == "/srv/v8-ci/inputs/v8_ci_gitlab/base/base.dt");
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_LEGACY") == "1")
        {
            Assert.Contains(before.Remove, item => item.Id == testBase);
            Assert.DoesNotContain(before.Remove, item => item.Id == unrelatedBase);
        }
        var scanner = before.Remove.First(item =>
            item.Evidence.StartsWith(ServerUninstall.ScannerEvidencePrefix, StringComparison.Ordinal));
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_TIMERS") == "1")
        {
            Assert.Contains(before.Remove, item => item.Kind == "timer" && item.Id == "v8-ci-clean.timer");
            Assert.Contains(before.Remove, item => item.Kind == "timer" && item.Id == "v8-ci-direct-clean.timer");
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_PARTIAL") == "1")
        {
            var interrupted = new ServerUninstall(profile, new UninstallProbeSsh(ssh, interrupt: true));
            var partial = await interrupted.ExecuteAsync(before, ct);
            Assert.False(partial.Verified);
            Assert.NotEmpty(partial.Issues);
            Assert.Contains(partial.Removed, id => id == ownedVolume);
            Assert.DoesNotContain(scanner.Id, partial.Removed);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(before, ct));
            before = await service.PreviewAsync(ct);
            Assert.Empty(before.Blockers);
            Assert.Contains(before.Remove, item => item.Id == scanner.Id);
            Assert.DoesNotContain(before.Remove, item => item.Id == ownedVolume);
        }
        if (reviewFixture && Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_RUN_RECOVERY") == "1")
        {
            const string volume = "issue47-detached-review";
            var detached = await ssh.RunAsync("docker volume create --driver local --opt type=none --opt o=bind --opt device=" +
                ServerSsh.Quote(directRun) + " " + volume, ct);
            Assert.True(detached.ExitCode == 0, detached.Error);
            try
            {
                var protectedPlan = await service.PreviewAsync(ct);
                Assert.Empty(protectedPlan.Blockers);
                Assert.Contains(protectedPlan.Keep, item => item.Id == directRun &&
                    item.KeepReason?.Contains("томом Docker", StringComparison.Ordinal) == true);
                Assert.DoesNotContain(protectedPlan.Remove, item => item.Id == directRun);
            }
            finally
            {
                var cleanup = await ssh.RunAsync("docker volume rm " + volume, CancellationToken.None);
                Assert.True(cleanup.ExitCode == 0, cleanup.Error);
            }
            var interrupted = new ServerUninstall(profile,
                new UninstallProbeSsh(ssh, interrupt: true, runToInterrupt: directRun));
            var partial = await interrupted.ExecuteAsync(before, ct);
            Assert.False(partial.Verified);
            Assert.NotEmpty(partial.Issues);
            var recovery = await service.PreviewAsync(ct);
            Assert.Equal(directRun, Assert.Single(recovery.Remove).Id);
            var resumed = await service.ExecuteAsync(recovery, ct);
            Assert.True(resumed.Verified, string.Join("\n", resumed.Issues));
            Assert.Contains(directRun, resumed.Removed);
            before = await service.PreviewAsync(ct);
            Assert.Empty(before.Blockers);
            Assert.Contains(before.Remove, item => item.Id == scanner.Id);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_DIAGNOSE") == "1")
        {
            var report = await new ServerUninstall(profile, new UninstallProbeSsh(ssh)).ExecuteAsync(before, ct);
            Assert.True(report.Verified, string.Join("\n", report.Issues));
            return;
        }
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var type = typeof(ServersView);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                type.GetField("selected", flags)!.SetValue(view, profile);
                type.GetField("ssh", flags)!.SetValue(view, ssh);
                var open = type.GetMethod("UninstallAsync", flags)!;
                var observer = ObserveAsync();
                await (Task)open.Invoke(view, [profile, ssh, ct])!;
                await observer;

                async Task ObserveAsync()
                {
                    var first = false;
                    var second = false;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                            is { Content: ScrollViewer { Content: StackPanel panel } } modal)
                        {
                            var buttons = panel.Children.OfType<Panel>()
                                .SelectMany(row => row.Children.OfType<Button>()).ToArray();
                            if (!first && buttons.FirstOrDefault(b => Equals(b.Content, "Удалить подтверждённое")) is { } preview)
                            {
                                first = true;
                                Assert.Contains(panel.Children.OfType<TextBlock>(), item => item.Text.Contains(scanner.Id));
                                Assert.False(preview.IsDefault);
                                preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (first && !second && buttons.FirstOrDefault(b => Equals(b.Content, "Да, удалить")) is { } confirm)
                            {
                                var stillPresent = await service.PreviewAsync(ct);
                                Assert.Contains(stillPresent.Remove, item => item.Id == scanner.Id);
                                Assert.False(confirm.IsDefault);
                                second = true;
                                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (buttons.Any(button => Equals(button.Content, "Закрыть")))
                            {
                                modal.Close();
                                Assert.True(first && second);
                                Assert.True(panel.Children.OfType<TextBlock>().Any(item =>
                                    item.Text.StartsWith("Подтверждённое удаление проверено.", StringComparison.Ordinal)),
                                    string.Join("\n", panel.Children.OfType<TextBlock>().Select(item => item.Text)));
                                return;
                            }
                        }
                        await Task.Delay(50, ct);
                    }
                }
            }
            finally { owner.Close(); }
        }, TimeSpan.FromMinutes(8));
        var after = await service.PreviewAsync(ct);
        Assert.True(ServerUninstallVerification.Verify(before, after.Source).Complete);
        Assert.True(after.Source.Local);
        Assert.Empty(after.Remove);
        var discovery = await ServerInstallationDiscovery.DiscoverAsync(profile, ssh, ct);
        Assert.Empty(discovery.Issues);
        Assert.Null(discovery.Current);
        Assert.Empty(discovery.Alternatives);
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_LEGACY") == "1")
        {
            var outside = await ssh.RunAsync("cat -- " + ServerSsh.Quote(unrelatedBase), ct);
            Assert.Equal(0, outside.ExitCode);
            Assert.Equal("v8-ci-test-base", outside.Output.Trim());
            var cleanup = await ssh.RunAsync("rm -- " + ServerSsh.Quote(unrelatedBase) +
                " && rmdir -- /srv/v8-ci/inputs/issue47-final/base /srv/v8-ci/inputs/issue47-final", ct);
            Assert.Equal(0, cleanup.ExitCode);
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_MIGRATION") == "1")
        {
            var folders = await ssh.RunAsync("""
                set -eu
                test ! -e /srv/v8-ci/ci-image-builds/issue47-empty/2026-12-29_21-00-00
                rmdir -- /srv/v8-ci/ci-image-builds/issue47-empty \
                    /srv/v8-ci/inputs/issue47-external-empty/base /srv/v8-ci/inputs/issue47-external-empty
                """, ct);
            Assert.Equal(0, folders.ExitCode);
        }
        var files = before.Remove.Where(item => item.Kind == "path").Select(item => ServerSsh.Quote(item.Id)).ToArray();
        if (files.Length > 0)
        {
            var check = await ssh.RunAsync("bash -s", ct,
                "set -eu\nfor path in " + string.Join(" ", files) +
                "; do test ! -e \"$path\" && test ! -L \"$path\" || exit 1; done\n");
            Assert.Equal(0, check.ExitCode);
        }
        if (preserved is not null)
        {
            var state = await ssh.RunAsync(controlState, ct);
            Assert.Equal(0, state.ExitCode);
            Assert.Equal(preserved, state.Output);
        }
        foreach (var timer in before.Remove.Where(item => item.Kind == "timer"))
        {
            var check = await ssh.RunAsync("systemctl show --property=LoadState --value " + ServerSsh.Quote(timer.Id), ct);
            Assert.Equal(0, check.ExitCode);
            Assert.Equal("not-found", check.Output.Trim());
        }
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_EMPTY") == "1")
        {
            var remaining = await ssh.RunAsync("""
                set -eu
                if test -d /srv/v8-ci; then
                    find /srv/v8-ci ! -type d ! -path /srv/v8-ci/v8_ci_gitlab.env -print
                fi
                find /usr/local/bin -maxdepth 2 -name .v8-ci-install.lock -print
                find /usr/local/bin -maxdepth 2 -type f -path '*/.v8-ci-transaction.*/*' -print
                find /run/lock -maxdepth 1 -name 'v8-ci*' -print
                if test -e /run/v8-ci-maintenance.lock; then printf '%s\n' /run/v8-ci-maintenance.lock; fi
                """, ct);
            Assert.Equal(0, remaining.ExitCode);
            Assert.Equal("", remaining.Output.Trim());
        }
        Assert.All(before.Keep, item => Assert.Contains(after.Keep,
            kept => kept.Kind == item.Kind && kept.Id == item.Id));
        if (verifyRunningHelper)
        {
            var boundData = await ssh.RunAsync("""
                set -eu
                docker start --attach issue47-external-bind
                docker container rm issue47-external-bind >/dev/null
                docker volume rm v8-ci-sonar-57bae831-a42f-4825-8473-ea4cd7428901-source >/dev/null
                """, ct);
            Assert.Equal(0, boundData.ExitCode);
            Assert.Equal("protected-by-bind", boundData.Output.Trim());
        }
    }

    private sealed class UninstallProbeSsh(IServerSsh transport, bool interrupt = false,
        string? runToInterrupt = null, string? buildFileToInterrupt = null) : IServerSsh
    {
        public async Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            var applying = standardInput?.StartsWith("{\"Mode\":\"apply\"", StringComparison.Ordinal) == true;
            if (interrupt && applying)
            {
                var point = buildFileToInterrupt is not null ? "        if path.startswith('/usr/local/bin/'):"
                    : runToInterrupt is null ? "            for entry in request['Images']:"
                    : "        remove_empty_folders(dict.fromkeys(current['Folders'], root)";
                var index = standardInput!.IndexOf(point, StringComparison.Ordinal);
                Assert.True(index > 0);
                var failure = buildFileToInterrupt is not null
                    ? "        if path == " + System.Text.Json.JsonSerializer.Serialize(buildFileToInterrupt) +
                        ": raise ValueError('Injected build cleanup interruption')\n"
                    : runToInterrupt is null ? "            raise ValueError('Injected test interruption')\n"
                    : "        if root == " + System.Text.Json.JsonSerializer.Serialize(runToInterrupt) +
                        ": raise ValueError('Injected run cleanup interruption')\n";
                standardInput = standardInput.Insert(index, failure);
            }
            var result = await transport.RunAsync(command, ct, standardInput, timeout);
            if (applying && !interrupt)
                Assert.True(result.ExitCode == 0 && !result.Output.Contains("\"Issue\":", StringComparison.Ordinal),
                    result.Error);
            return result;
        }

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) =>
            transport.UploadAsync(source, remotePath, ct);

        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) =>
            transport.DownloadAsync(remotePath, target, ct);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ReviewsBuildRecoveryAndNetworkOwnership()
    {
        var (profile, ssh) = OpenProfile();
        Assert.Equal(profile.Host, Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY"));
        var nonce = Guid.NewGuid().ToString("N");
        var network = "v8-ci-network-" + nonce;
        var image = "local/issue47-review:" + nonce;
        var container = "issue47-review-" + nonce;
        var scope = ServerUninstallInventory.NetworkScope(profile);
        const string inputRoot = "/srv/v8-ci/inputs";
        const string baseProject = inputRoot + "/issue47-review";
        const string basePath = baseProject + "/base/user.dt";
        const string ownedBase = baseProject + "/base/uploaded.dt";
        const string software = inputRoot + "/software";
        const string changedPath = software + "/v8-runner/v8-runner";
        const string project = "/srv/v8-ci/ci-image-builds/issue47-review";
        const string build = project + "/2026-12-30_10-35-41";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        var clear = await ssh.RunAsync($"""
            set -eu
            test ! -e {baseProject}
            test ! -e {software}
            test ! -e {project}
            """, ct);
        Assert.True(clear.ExitCode == 0, clear.Error);
        try
        {
            var recipe = V8Ci.Gui.Docker.DockerRecipeTemplate.Render("remote-image-build",
                new Dictionary<string, string>(), false);
            var functions = recipe[recipe.IndexOf("copy_file()", StringComparison.Ordinal)..recipe.IndexOf("state()", StringComparison.Ordinal)]
                + recipe[recipe.IndexOf("physical_directory()", StringComparison.Ordinal)..recipe.IndexOf("stage=save-inputs", StringComparison.Ordinal)];
            var setup = $$"""
                set -eu
                umask 077
                mkdir -p {{baseProject}}/base {{software}}/v8-runner {{build}}
                printf '%s' 'independent user base' > {{basePath}}
                printf '%s' 'uploaded v8-ci base' > {{baseProject}}/staged.dt
                inputs_base={{inputRoot}}
                input_owner={{scope}}
                prepared=(); backups=(); promoted=()
                {{functions}}
                promote {{baseProject}}/staged.dt {{ownedBase}} 600 base >/dev/null
                rm -- {{baseProject}}/staged.dt
                printf '%s' 'before update' > {{changedPath}}
                digest=$(sha256sum {{changedPath}} | cut -d ' ' -f 1)
                printf '{"Version":1,"Files":{"v8-runner/v8-runner":{"Component":"v8-runner","Sha256":"%s"} } }' "$digest" > {{software}}/.manifest.json
                printf '%s' v8-ci-software-v1 > {{software}}/.v8-ci-owner
                printf '%s' 'changed distribution' > {{changedPath}}
                printf '%s' '{"Scope":"review"}' > {{project}}/.project.json
                printf '{"Version":1,"Id":"%s","Scope":"review"}' '{{nonce}}' > {{build}}/operation.json
                printf '{"BasePath":"%s","BaseStorageScope":"%s"}' '{{basePath}}' '{{scope}}' > {{build}}/input-hashes.json
                digest=$(sha256sum {{basePath}} | cut -d ' ' -f 1)
                printf '%s  context/inputs/base.dt\n' "$digest" > {{build}}/inputs.sha256
                printf 'succeeded\tready\t-\t-\t-\t-\n' > {{build}}/status
                printf '%s\n' '-' > {{build}}/reference
                tar -c --files-from /dev/null | docker image import - {{image}} >/dev/null
                docker network create --label io.v8-ci.network.schema=1 --label io.v8-ci.network.installation={{scope}} --label io.v8-ci.network.nonce={{nonce}} {{network}}
                docker create --network {{network}} --name {{container}} {{image}} /unused >/dev/null
                """;
            var prepared = await ssh.RunAsync("bash -s", ct, setup.ReplaceLineEndings("\n"));
            Assert.True(prepared.ExitCode == 0, prepared.Error);
            var networkId = prepared.Output.Trim();
            var service = new ServerUninstall(profile, ssh);
            var before = await service.PreviewAsync(ct);
            Assert.Empty(before.Blockers);
            Assert.Contains(before.Keep, item => item.Id == networkId);
            Assert.Contains(before.Keep, item => item.Id == basePath && item.KeepReason is not null);
            Assert.Contains(before.Keep, item => item.Id == changedPath && item.KeepReason is not null);
            Assert.Contains(before.Remove, item => item.Id == ownedBase);
            Assert.DoesNotContain(before.Remove, item => item.Id == basePath || item.Id == changedPath);
            Assert.Equal(0, (await ssh.RunAsync("docker rm " + container, ct)).ExitCode);
            before = await service.PreviewAsync(ct);
            Assert.Contains(before.Remove, item => item.Id == networkId);
            Assert.Contains(before.Remove, item => item.Id == build + "/operation.json");
            var interrupted = new ServerUninstall(profile,
                new UninstallProbeSsh(ssh, interrupt: true, buildFileToInterrupt: build + "/status"));
            var partial = await interrupted.ExecuteAsync(before, ct);
            Assert.False(partial.Verified);
            Assert.Contains(networkId, partial.Removed);
            Assert.Contains(build + "/operation.json", partial.Removed);
            Assert.DoesNotContain(build + "/status", partial.Removed);
            Assert.Contains(partial.Preserved, item => item.Id == basePath);
            var retry = await service.PreviewAsync(ct);
            Assert.Contains(retry.Remove, item => item.Id == build + "/status");
            var removed = await service.ExecuteAsync(retry, ct);
            Assert.True(removed.Verified, string.Join("\n", removed.Issues));
            Assert.Contains(removed.Preserved, item => item.Id == changedPath);
            var verify = await ssh.RunAsync($"""
                set -eu
                test ! -e {build}
                test ! -e {ownedBase}
                ! docker network inspect {networkId} >/dev/null 2>&1
                test "$(cat {basePath})" = 'independent user base'
                test "$(cat {changedPath})" = 'changed distribution'
                docker info >/dev/null
                """, ct);
            Assert.True(verify.ExitCode == 0, verify.Error);
        }
        finally
        {
            var cleaned = await ssh.RunAsync($"""
                docker rm {container} >/dev/null 2>&1 || :
                docker network rm {network} >/dev/null 2>&1 || :
                docker image rm {image} >/dev/null 2>&1 || :
                rm -f -- {basePath} {ownedBase} {baseProject}/staged.dt {changedPath} {software}/.manifest.json {software}/.v8-ci-owner
                rm -f -- {build}/operation.json {build}/reference {build}/status {build}/input-hashes.json {build}/inputs.sha256 {project}/.project.json
                for dir in {baseProject}/base {baseProject} {software}/v8-runner {software} {build} {project}; do
                    if [ -d "$dir" ]; then rmdir -- "$dir" || exit; fi
                done
                """, CancellationToken.None);
            Assert.True(cleaned.ExitCode == 0, cleaned.Error);
        }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RemovesConfiguredInstallationFromCustomPaths()
    {
        var (profile, ssh) = OpenProfile();
        Assert.Equal(profile.Host, Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY"));
        var binary = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_BINARY")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_BINARY to the candidate Linux release.");
        const string root = "/opt/v8-ci-issue47-acceptance";
        const string sentinel = root + "/external";
        profile = profile with { BinaryPath = root + "/v8-ci", PolicyPath = root + "/policy.yaml", StateRoot = root + "/state" };
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        var prepared = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test ! -e /usr/local/bin/v8-ci
            mkdir -p -m 700 -- /opt/v8-ci-issue47-acceptance/state
            printf '%s\n' external-control > /opt/v8-ci-issue47-acceptance/external
            """, ct);
        Assert.Equal(0, prepared.ExitCode);
        var installed = await new ServerMaintenance(ssh, profile.BinaryPath).InstallV8CiAsync(binary, ct);
        Assert.True(installed.Succeeded, installed.Error);
        var timer = await new ServerAutoClean(ssh, profile).EnsureAsync(3, ct);
        const string otherService = "v8-ci-issue47-shared-test.service";
        var shared = await ssh.RunAsync("""
            set -eu
            service=/etc/systemd/system/v8-ci-issue47-shared-test.service
            test ! -L "$service"
            printf '%s\n' '[Service]' 'Type=oneshot' \
                'ExecStart=/opt/v8-ci-issue47-acceptance/v8-ci --version' > "$service"
            systemctl daemon-reload
            """, ct);
        Assert.Equal(0, shared.ExitCode);
        var service = new ServerUninstall(profile, ssh);
        var before = await service.PreviewAsync(ct);
        Assert.Empty(before.Blockers);
        Assert.DoesNotContain(before.Remove, item => item.Id == profile.BinaryPath);
        Assert.Contains(before.Remove, item => item.Id == timer.Unit);
        var removed = await service.ExecuteAsync(before, ct);
        Assert.True(removed.Verified, string.Join("\n", removed.Issues));
        var sharedBinary = await ssh.RunAsync("systemctl start " + otherService, ct);
        Assert.Equal(0, sharedBinary.ExitCode);
        var releaseShared = await ssh.RunAsync("rm -- /etc/systemd/system/" + otherService +
            " && systemctl daemon-reload", ct);
        Assert.Equal(0, releaseShared.ExitCode);
        var residual = await service.PreviewAsync(ct);
        Assert.Contains(residual.Remove, item => item.Id == profile.BinaryPath);
        Assert.Contains(residual.Remove, item => item.Id == profile.PolicyPath);
        var retried = await service.ExecuteAsync(residual, ct);
        Assert.True(retried.Verified, string.Join("\n", retried.Issues));
        Assert.Empty((await service.PreviewAsync(ct)).Remove);
        var remaining = await ssh.RunAsync("find " + root + " -mindepth 1 ! -type d -print", ct);
        Assert.Equal(0, remaining.ExitCode);
        Assert.Equal(sentinel, remaining.Output.Trim());
        var cleanup = await ssh.RunAsync("rm -- " + sentinel + " && rmdir -- " + root + "/state " + root, ct);
        Assert.Equal(0, cleanup.ExitCode);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task RequiresRuntimeGateForCustomInstallation()
    {
        var (profile, ssh) = OpenProfile();
        Assert.Equal(profile.Host, Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY"));
        var binary = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_BINARY")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_BINARY to the candidate Linux release.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = limit.Token;
        const string directory = "/opt/v8-ci-issue47-review";
        const string user = "v8ci47probe";
        var custom = profile with
        {
            BinaryPath = directory + "/v8-ci", PolicyPath = directory + "/policy.yaml", StateRoot = directory + "/state"
        };
        var prepared = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test ! -e /usr/local/bin/v8-ci
            test ! -e /run/v8-ci-maintenance.lock
            ! docker image inspect sonarsource/sonar-scanner-cli:latest >/dev/null 2>&1
            test -z "$(getent passwd v8ci47probe || :)"
            test ! -e /etc/sudoers.d/v8ci47probe
            mkdir -m 755 -- /opt/v8-ci-issue47-review
            """, ct);
        Assert.True(prepared.ExitCode == 0, prepared.Error);
        try
        {
            var installed = await new ServerMaintenance(ssh, custom.BinaryPath).InstallV8CiAsync(binary, ct);
            Assert.True(installed.Succeeded, installed.Error);
            var partial = await ServerInstallationDiscovery.DiscoverAsync(custom, ssh, ct);
            Assert.Null(partial.Current);
            Assert.Empty(partial.Alternatives);
            Assert.Single(partial.Notices);
            var fixture = await ssh.RunAsync("""
                set -eu
                printf '%s\n' 'continuation:' '  managed_state_roots: {primary: /opt/v8-ci-issue47-review/state}' \
                    > /opt/v8-ci-issue47-review/policy.yaml
                useradd --system --no-create-home --shell /usr/sbin/nologin --groups docker v8ci47probe
                printf '%s\n' 'v8ci47probe ALL=(root) NOPASSWD: ALL' > /etc/sudoers.d/v8ci47probe
                chmod 0440 /etc/sudoers.d/v8ci47probe
                visudo -cf /etc/sudoers.d/v8ci47probe
                tar -c --files-from /dev/null | docker image import - sonarsource/sonar-scanner-cli:latest
                """, ct);
            Assert.True(fixture.ExitCode == 0, fixture.Error);
            var found = await ServerInstallationDiscovery.DiscoverAsync(custom, ssh, ct);
            Assert.NotNull(found.Current);
            Assert.Empty(found.Notices);
            var elevated = new RunAsUserSsh(ssh, user);
            var service = new ServerUninstall(custom with { Username = user }, elevated);
            Assert.Equal(0, (await ssh.RunAsync(
                "mv -T -- /run/v8-ci-maintenance.lock /run/v8-ci-issue47-review.lock", ct)).ExitCode);
            try
            {
                var blocked = await service.PreviewAsync(ct);
                Assert.Contains(blocked.Blockers, issue => issue.Contains("Блокировка обслуживания", StringComparison.Ordinal));
                Assert.Empty(blocked.Remove);
            }
            finally
            {
                Assert.Equal(0, (await ssh.RunAsync(
                    "mv -T -- /run/v8-ci-issue47-review.lock /run/v8-ci-maintenance.lock", CancellationToken.None)).ExitCode);
            }
            var before = await service.PreviewAsync(ct);
            Assert.Empty(before.Blockers);
            var scanner = Assert.Single(before.Remove, item => item.Kind == "image");
            Assert.Contains(before.Keep, item => item.Id == custom.PolicyPath && item.KeepReason is not null);
            var removed = await service.ExecuteAsync(before, ct);
            Assert.True(removed.Verified, string.Join("\n", removed.Issues));
            Assert.Contains(scanner.Id, removed.Removed);
            Assert.Contains(removed.Preserved, item => item.Id == custom.PolicyPath);
        }
        finally
        {
            var cleaned = await ssh.RunAsync("""
                set -eu
                rm -f -- /etc/sudoers.d/v8ci47probe /opt/v8-ci-issue47-review/v8-ci \
                    /opt/v8-ci-issue47-review/policy.yaml /opt/v8-ci-issue47-review/.v8-ci-install.lock
                if [ "$(cat /etc/tmpfiles.d/v8-ci-maintenance.conf 2>/dev/null || :)" = 'f /run/v8-ci-maintenance.lock 0644 root root -' ]; then
                    rm -f -- /etc/tmpfiles.d/v8-ci-maintenance.conf /run/v8-ci-maintenance.lock
                fi
                if getent passwd v8ci47probe >/dev/null; then userdel v8ci47probe; fi
                if docker image inspect sonarsource/sonar-scanner-cli:latest >/dev/null 2>&1; then
                    docker image rm --no-prune sonarsource/sonar-scanner-cli:latest
                fi
                rmdir -- /opt/v8-ci-issue47-review
                """, CancellationToken.None);
            Assert.True(cleaned.ExitCode == 0, cleaned.Error);
        }
    }

    private sealed class RunAsUserSsh(IServerSsh transport, string user) : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null) =>
            transport.RunAsync("runuser -u " + ServerSsh.Quote(user) + " -- sh -c " + ServerSsh.Quote(command),
                ct, standardInput, timeout);

        public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) =>
            transport.UploadAsync(source, remotePath, ct);

        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) =>
            transport.DownloadAsync(remotePath, target, ct);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ReadInventoryThroughPinnedSsh()
    {
        var (profile, ssh) = OpenProfile();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var inventory = await new ServerUninstallInventory(profile, ssh).ReadAsync(timeout.Token);
        Assert.Empty(inventory.Errors);
        Assert.True(inventory.Local);
        Assert.False(string.IsNullOrWhiteSpace(inventory.EngineId));
        Assert.Contains(inventory.Items, item => item.Kind == "timer" && item.Id == "v8-ci-clean.timer");
        Assert.Contains(inventory.Items, item => item.Kind == "timer" && item.Id == "v8-ci-direct-clean.timer");
        Assert.Contains(inventory.Items, item => item.Kind == "image");
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DiscoversCurrentAndUnsavedInstallationThroughPinnedSsh()
    {
        var (profile, ssh) = OpenProfile();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var found = await ServerInstallationDiscovery.DiscoverAsync(profile, ssh, timeout.Token);
        Assert.NotNull(found.Current);
        var changed = profile with { BinaryPath = "/opt/v8-ci-test-missing/v8-ci" };
        var offer = await ServerInstallationDiscovery.DiscoverAsync(changed, ssh, timeout.Token);
        Assert.Null(offer.Current);
        Assert.Contains(found.Current, offer.Alternatives);

        var directory = Directory.CreateTempSubdirectory("v8ci-discovery-live-");
        try
        {
            var copy = new ServerProfileStore(directory.FullName);
            copy.Save([changed]);
            copy.SaveDiscoveredPaths(changed, found.Current);
            var saved = Assert.Single(copy.Load());
            var after = await ServerInstallationDiscovery.DiscoverAsync(saved, ssh, timeout.Token);
            Assert.Equal(found.Current, after.Current);
            Assert.Equal(profile.BinaryPath, Assert.Single(new ServerProfileStore().Load(),
                item => item.Id == profile.Id).BinaryPath);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static (ServerProfile, ServerSsh) OpenProfile()
    {
        var host = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_HOST")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_HOST to the test server.");
        var fingerprint = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_FINGERPRINT")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_FINGERPRINT from the trusted host.");
        Assert.False(string.IsNullOrWhiteSpace(host));
        Assert.False(string.IsNullOrWhiteSpace(fingerprint));

        var store = new ServerProfileStore();
        var profile = Assert.Single(store.Load(), item => item.Host == host);
        Assert.Equal(fingerprint, profile.HostKeyFingerprint);
        return (profile, new ServerSsh(profile, store));
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task DiscoveryWindowShowsCurrentAndAllowsClosingAlternative()
    {
        var (profile, ssh) = OpenProfile();
        await Sta.RunAsync(async () =>
        {
            using var storage = new TemporaryProfileStorage();
            var alternative = profile with { BinaryPath = "/opt/v8-ci-test-missing/v8-ci" };
            storage.Store.Save([alternative]);
            var view = new ServersView { DataContext = new ShellViewModel(environmentRoot: storage.Root.FullName) };
            SetField("store", storage.Store);
            var owner = new Window { Content = view, Width = 480, Height = 420, ShowInTaskbar = false };
            owner.Show();
            SetField("selected", alternative);
            SetField("ssh", ssh);
            try
            {
                var open = typeof(ServersView).GetMethod("DiscoverInstallationAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                await CheckWindow(profile, "Установка v8-ci уже настроена.");
                await CheckWindow(alternative, "Найдена установка v8-ci.");
                Assert.Equal(alternative.BinaryPath, Assert.Single(storage.Store.Load()).BinaryPath);
                await CheckWindow(alternative, "Пути установки сохранены в профиле.", save: true);
                Assert.Equal(profile.BinaryPath, Assert.Single(storage.Store.Load()).BinaryPath);
                Assert.Equal(profile.BinaryPath, Assert.Single(new ServerProfileStore().Load(),
                    item => item.Id == profile.Id).BinaryPath);

                async Task CheckWindow(ServerProfile candidate, string expected, bool save = false)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                    var observer = ObserveWindowAsync(expected, save, timeout.Token);
                    await (Task)open.Invoke(view, [candidate, ssh, timeout.Token, (Func<bool>)(() => false)])!;
                    await observer;
                }

                async Task ObserveWindowAsync(string expected, bool save, CancellationToken ct)
                {
                    var clicked = false;
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            var modal = owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible);
                            if (modal?.Content is ScrollViewer { Content: StackPanel panel } &&
                                panel.Children.OfType<TextBlock>().Any(label => label.Text == expected))
                                return;
                            if (save && !clicked && modal?.Content is ScrollViewer { Content: StackPanel content })
                            {
                                var button = content.Children.OfType<Panel>().SelectMany(row => row.Children.OfType<Button>())
                                    .FirstOrDefault(item => Equals(item.Content, "Сохранить пути в профиле"));
                                if (button is not null)
                                {
                                    Assert.True(button.IsEnabled);
                                    clicked = true;
                                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                }
                            }
                            await Task.Delay(50, ct);
                        }
                        ct.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        foreach (var modal in owner.OwnedWindows.OfType<Window>().ToArray())
                            modal.Close();
                    }
                }
            }
            finally { owner.Close(); }

            void SetField(string name, object value) => typeof(ServersView)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(view, value);
        });
    }

    private sealed class TemporaryProfileStorage : IDisposable
    {
        internal DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("v8ci-discovery-window-");
        internal ServerProfileStore Store => new(Root.FullName);
        public void Dispose() => Root.Delete(recursive: true);
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task ConfirmPackageUpdateAndRebootOnAuthorizedStand()
    {
        var (profile, ssh) = OpenProfile();
        if (Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_APPLY") != profile.Host)
            throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_APPLY to the authorized test server.");

        const string sessionProbe = "awk '$1 == \"btime\" {print $2}' /proc/stat; sed 's/^.*) //' /proc/1/stat | awk '{print $20}'";
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(50));
        var ct = limit.Token;
        var before = await SnapshotAsync();
        var binary = Environment.GetEnvironmentVariable("V8CI_UNINSTALL_PROBE_BINARY")
            ?? throw new InvalidOperationException("Set V8CI_UNINSTALL_PROBE_BINARY to the candidate Linux release.");
        var stage = await ssh.RunAsync("""
            set -eu
            test "$(systemd-detect-virt --container)" = lxc
            test "$(id -u)" = 0
            containers=$(docker ps -q)
            test -z "$containers"
            test -z "$(ps -C v8-ci,apt,apt-get,dpkg -o comm=)"
            """, ct);
        Assert.Equal(0, stage.ExitCode);
        var install = await new ServerMaintenance(ssh, profile.BinaryPath).InstallV8CiAsync(binary, ct);
        Assert.True(install.Succeeded, install.Error);
        var provision = await ssh.RunAsync("""
            set -eu
            path=/etc/tmpfiles.d/v8-ci-maintenance.conf
            definition='f /run/v8-ci-maintenance.lock 0644 root root -'
            test ! -L "$path"
            test "$(cat "$path")" = "$definition"
            test "$(stat -c '%u:%a:%h' /run/v8-ci-maintenance.lock)" = 0:644:1
            """, ct);
        Assert.Equal(0, provision.ExitCode);
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var type = typeof(ServersView);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                type.GetField("selected", flags)!.SetValue(view, profile);
                type.GetField("ssh", flags)!.SetValue(view, ssh);
                var open = type.GetMethod("RunSystemMaintenanceAsync", flags)!;
                await ExecuteAsync(update: true);
                Assert.Equal(before.Session, (await SnapshotAsync()).Session);
                await ExecuteAsync(update: false);

                async Task ExecuteAsync(bool update)
                {
                    var observer = ObserveAsync(update);
                    await (Task)open.Invoke(view, [profile, ssh, ct, update])!;
                    await observer;
                }

                async Task ObserveAsync(bool update)
                {
                    var confirmed = false;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                            is { Content: StackPanel panel } dialog)
                        {
                            var buttons = panel.Children.OfType<Panel>()
                                .SelectMany(row => row.Children.OfType<Button>()).ToArray();
                            var labels = panel.Children.OfType<TextBlock>().Select(label => label.Text).ToArray();
                            if (!confirmed && buttons.FirstOrDefault(button => Equals(button.Content,
                                    update ? "Продолжить" : "Перезагрузить сервер")) is { } confirm)
                            {
                                confirmed = true;
                                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            else if (confirmed && labels.Contains("Требуется перезагрузка сервера"))
                            {
                                Assert.True(update);
                                dialog.Close();
                                return;
                            }
                            else if (confirmed && labels.Contains("Результат операции"))
                            {
                                dialog.Close();
                                Assert.Contains(labels, label => label.StartsWith(update ? "Пакеты обновлены."
                                    : "Новая загрузка сервера и работа Docker подтверждены.", StringComparison.Ordinal));
                                return;
                            }
                        }
                        await Task.Delay(100, ct);
                    }
                }
            }
            finally { owner.Close(); }
        }, TimeSpan.FromMinutes(52));
        var after = await SnapshotAsync();
        Assert.NotEqual(before.Session, after.Session);
        Assert.False(string.IsNullOrWhiteSpace(after.Packages));

        async Task<(string Session, string Packages)> SnapshotAsync()
        {
            var result = await ssh.RunAsync("set -e; " + sessionProbe +
                "; dpkg-query -W | sha256sum; docker version --format '{{.Server.Version}}'", ct);
            Assert.Equal(0, result.ExitCode);
            var lines = result.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(4, lines.Length);
            return (lines[0] + "." + lines[1], lines[2]);
        }
    }

    [Fact]
    [Trait("Category", "Workstation")]
    public async Task CanCancelSystemMaintenanceOnPinnedServer()
    {
        var (profile, ssh) = OpenProfile();
        await Sta.RunAsync(async () =>
        {
            var view = new ServersView();
            var owner = new Window { Content = view, ShowInTaskbar = false };
            owner.Show();
            try
            {
                var open = typeof(ServersView).GetMethod("RunSystemMaintenanceAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (var update in new[] { true, false })
                {
                    var observer = CancelDialogAsync(update);
                    await (Task)open.Invoke(view, [profile, ssh, CancellationToken.None, update])!;
                    await observer;
                }

                async Task CancelDialogAsync(bool update)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    try
                    {
                        while (true)
                        {
                            if (owner.OwnedWindows.OfType<Window>().SingleOrDefault(window => window.IsVisible)
                                is { Content: StackPanel panel } dialog
                                && panel.Children.OfType<Panel>().SelectMany(row => row.Children.OfType<Button>())
                                    .FirstOrDefault(button => button.IsCancel) is { } cancel)
                            {
                                Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text ==
                                    (update ? "Обновить пакеты на сервере?" : "Перезагрузить сервер?"));
                                Assert.Contains(panel.Children.OfType<TextBlock>(), label => label.Text.Contains(profile.Host));
                                Assert.Empty(panel.Children.OfType<ProgressBar>());
                                Assert.True(cancel.IsCancel);
                                dialog.Close();
                                return;
                            }
                            await Task.Delay(50, timeout.Token);
                        }
                    }
                    finally
                    {
                        foreach (var dialog in owner.OwnedWindows.OfType<Window>().ToArray())
                            dialog.Close();
                    }
                }
            }
            finally { owner.Close(); }
        });
    }
}
