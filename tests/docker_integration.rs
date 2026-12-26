#![cfg(feature = "docker-integration")]

use camino::Utf8PathBuf;
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{DockerExecutorConfig, HostPolicy, MountRequest, RedactionSet, SecretString};
use v8_ci::executor::{
    DockerExecutionOptions, DockerExecutor, ExecutionId, ExecutorCommand, ExecutorError,
    ExecutorLayout,
};
use v8_ci::process::{ProcessError, ProcessSensitivity, ProcessStatus, SystemProcessPort};

/// Keep run.json and exchange files when a real Docker assertion fails, so an
/// owned volume can be reconciled instead of losing its ownership journal.
#[cfg(windows)]
struct DockerFixtureTemp(Option<TempDir>);
#[cfg(windows)]
impl DockerFixtureTemp {
    fn path(&self) -> &Path {
        self.0.as_ref().unwrap().path()
    }
}
#[cfg(windows)]
impl Drop for DockerFixtureTemp {
    fn drop(&mut self) {
        if std::thread::panicking() {
            eprintln!(
                "Failed Docker fixture preserved: {}",
                self.0.take().unwrap().keep().display()
            );
        }
    }
}

#[cfg(windows)]
#[tokio::test]
async fn docker_prepare_volume_preserves_database_and_complete_logs() {
    check_prepare_volume(false).await;
}

#[cfg(windows)]
#[tokio::test]
async fn docker_prepare_volume_resolves_nested_xml_bsp_from_frozen_sources() {
    check_prepare_volume(true).await;
}

#[cfg(windows)]
async fn check_prepare_volume(xml: bool) {
    use async_trait::async_trait;
    use std::sync::Arc;
    use v8_ci::config::{InfobaseSource, SeedLocator};
    use v8_ci::executor::{ExecutorContext, docker_prepare::DockerPrepareWorkspace};
    use v8_ci::infobase::docker_file::DockerFileInfobaseProvider;
    use v8_ci::infobase::file::SeedOperations;
    use v8_ci::infobase::{InfobaseProvider, PreparedInfobase, StagedInfobase};
    use v8_ci::run_store::RunStore;
    struct Unused;
    #[async_trait]
    impl SeedOperations for Unused {
        async fn initialize_empty(&self, _: &Path, _: CancellationToken) -> Result<(), String> {
            panic!("unexpected seed operation")
        }
        async fn restore_dump(
            &self,
            _: &SeedLocator,
            _: &Path,
            _: CancellationToken,
        ) -> Result<(), String> {
            panic!("unexpected seed operation")
        }
        async fn copy_image_onecd(
            &self,
            _: &Utf8PathBuf,
            _: &Path,
            _: CancellationToken,
        ) -> Result<(), String> {
            panic!("unexpected seed operation")
        }
    }
    let image = std::env::var("V8_CI_DOCKER_TEST_IMAGE")
        .expect("set V8_CI_DOCKER_TEST_IMAGE to existing pinned image");
    assert!(image.contains("@sha256:"));
    let context = std::env::var("V8_CI_DOCKER_TEST_CONTEXT").expect("set Docker context");
    let temp = DockerFixtureTemp(Some(TempDir::new().unwrap()));
    let project = temp.path().join("project");
    std::fs::create_dir_all(&project).unwrap();
    std::fs::write(
        project.join("v8project.yaml"),
        if xml {
            "format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n"
        } else {
            "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\n"
        },
    )
    .unwrap();
    if xml {
        let module =
            project.join("src/cf/CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl");
        std::fs::create_dir_all(module.parent().unwrap()).unwrap();
        std::fs::write(module, "fixture").unwrap();
    }
    std::fs::write(project.join("seed.1CD"), "seed bytes").unwrap();
    std::fs::write(project.join("Новый файл.bsl"), "dirty-untracked").unwrap();
    let writable = temp.path().join("external writable");
    std::fs::create_dir(&writable).unwrap();
    let external = temp.path().join("external-seed.1CD");
    std::fs::write(&external, "seed bytes").unwrap();
    let mut store = RunStore::create(&temp.path().join("build"), RedactionSet::default()).unwrap();
    let port = SystemProcessPort::new();
    let docker = DockerExecutor::prepare_with_options(
        DockerExecutorConfig {
            image,
            env: BTreeMap::new(),
            extra_hosts: BTreeMap::new(),
            mounts: vec![
                MountRequest {
                    source: external.clone(),
                    target: "/external/seed.1CD".into(),
                    read_only: true,
                },
                MountRequest {
                    source: writable.clone(),
                    target: "/external/writable".into(),
                    read_only: false,
                },
            ],
        },
        HostPolicy {
            mount_roots: vec![temp.path().to_path_buf()],
            allowed_env: BTreeSet::new(),
            approved_shared_lock_roots: BTreeSet::new(),
            sonar_mounts: Default::default(),
            allure_recovery: None,
            continuation: Default::default(),
        },
        ExecutorLayout {
            project_root: project.clone(),
            run_root: store.root().to_path_buf(),
            docker_executable: find_docker().unwrap(),
            runner_executable: "v8-runner".into(),
            run_id: store.root().file_name().unwrap().to_str().unwrap().into(),
        },
        &port,
        CancellationToken::new(),
        DockerExecutionOptions {
            context: Some(context),
            ..Default::default()
        },
    )
    .await
    .unwrap();
    let mut workspace =
        DockerPrepareWorkspace::create(&docker, &mut store, 1, CancellationToken::new())
            .await
            .unwrap();
    std::fs::write(project.join("Configuration.xml"), "late host change").unwrap();
    let (frozen_format, frozen_bsp) = workspace
        .freeze_project(
            &docker,
            &project.join("v8project.yaml"),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    use v8_ci::infobase::bsp::{BspMode, SourceFormat};
    assert_eq!(
        frozen_format,
        if xml {
            SourceFormat::Designer
        } else {
            SourceFormat::Edt
        }
    );
    assert_eq!(frozen_bsp, if xml { BspMode::Bsp } else { BspMode::Plain });
    let executor = workspace.scoped_executor(&docker);
    if xml {
        use v8_ci::runner::{AssignedInfobase, EffectiveConfigBuilder};
        let guard = EffectiveConfigBuilder::for_step(
            project.join("v8project.yaml"),
            store.root().join("steps/v8-prepare/build"),
            AssignedInfobase::File {
                database: store.root().join("assigned/1Cv8.1CD"),
            },
        )
        .build_for_loading(&executor, CancellationToken::new())
        .await
        .unwrap();
        let yaml: serde_yaml::Value =
            serde_yaml::from_slice(&std::fs::read(guard.path()).unwrap()).unwrap();
        let source = yaml["source-set"][0]["path"].as_str().unwrap();
        assert!(source.starts_with("/v8-ci-run/"), "{source}");
        let output = executor.run(ExecutorCommand {
            executable: "sh".into(), args: vec!["-c".into(), "set -eu; test -s \"$1/CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl\"; printf '<info/>' > \"$1/ConfigDumpInfo.xml\"".into(), "source-write-proof".into(), source.into()],
            cwd: project.clone(), env: BTreeMap::new(), timeout: Duration::from_secs(30),
            sensitivity: ProcessSensitivity::normal(RedactionSet::default()), id: ExecutionId::new("source-write-proof", 1), log: None,
        }, CancellationToken::new()).await.unwrap();
        assert_eq!(output.status, ProcessStatus::Exited(0));
        assert!(!project.join("src/cf/ConfigDumpInfo.xml").exists());
    }
    let provider = DockerFileInfobaseProvider {
        executor: &executor,
        workspace: &workspace,
        operations: Arc::new(Unused),
        project_root: &project,
        redactions: RedactionSet::default(),
    };
    let staged = provider
        .stage(
            &mut store,
            &InfobaseSource::File1Cd(SeedLocator::Host(external)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let StagedInfobase::File(ref file) = staged else {
        panic!("file")
    };
    assert!(
        !file.database().exists(),
        "working database must stay inside Docker"
    );
    let database = executor.map_path(file.database()).unwrap();
    let private = v8_ci::runner::EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        store.root().join("steps/v8-prepare/build"),
        v8_ci::runner::AssignedInfobase::File {
            database: file.database().into(),
        },
    )
    .with_credentials(v8_ci::runner::AssignedCredentials {
        user: "AssignedUser".into(),
        password: Some("fixture-private-password".into()),
    })
    .build(&executor)
    .unwrap();
    let overlay = executor
        .map_path(
            &private
                .path()
                .parent()
                .unwrap()
                .join("v8project.local.yaml"),
        )
        .unwrap();
    let script = r#"test "$(cat '/workspace/Новый файл.bsl')" = dirty-untracked
test ! -w /workspace
printf 'host bind preserved' > /external/writable/marker
test -f "$2"
grep -q AssignedUser "$2"
grep -q fixture-private-password "$2"
grep -q -- "${1%/*}" "$2"
printf '\nprepared' >> "$1"
mkdir -p /v8-ci-run/steps/v8-prepare/build/edt-workspace/.metadata /v8-ci-run/steps/v8-prepare/logs/platform
printf 'complete edt log' > /v8-ci-run/steps/v8-prepare/build/edt-workspace/.metadata/.log
printf 'shutdown' > /v8-ci-run/steps/v8-prepare/build/edt-workspace/.metadata/1cedtcli-shutdown-hook.log
head -c 2000000 /dev/zero | tr '\0' x > /v8-ci-run/steps/v8-prepare/logs/platform/big.log
printf 0 > /v8-ci-run/steps/v8-prepare/result.exit
exit 7
"#;
    let output = executor
        .run(
            ExecutorCommand {
                executable: "/bin/bash".into(),
                args: vec![
                    "-eu".into(),
                    "-c".into(),
                    script.into(),
                    "fixture".into(),
                    database.as_str().into(),
                    overlay.as_str().into(),
                ],
                cwd: project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(60),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("v8.prepare", 1),
                log: None,
            },
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert_eq!(output.status, ProcessStatus::Exited(7));
    assert_eq!(
        std::fs::read(writable.join("marker")).unwrap(),
        b"host bind preserved"
    );
    assert_eq!(
        std::fs::metadata(store.root().join("steps/v8-prepare/logs/platform/big.log"))
            .unwrap()
            .len(),
        2_000_000
    );
    assert_eq!(
        std::fs::read(
            store
                .root()
                .join("steps/v8-prepare/build/edt-workspace/.metadata/.log")
        )
        .unwrap(),
        b"complete edt log"
    );
    // Cancellation must close the tool before exporting its final diagnostics.
    let cancellation = CancellationToken::new();
    let trigger = cancellation.clone();
    let timer = tokio::spawn(async move {
        tokio::time::sleep(Duration::from_secs(20)).await;
        trigger.cancel();
    });
    let cancelled = executor.run(ExecutorCommand {
        executable: "/bin/bash".into(),
        args: vec!["-eu".into(), "-c".into(),
            "printf 'before cancellation' > /v8-ci-run/steps/v8-prepare/cancel.log; exec sleep 120".into()],
        cwd: project.clone(), env: BTreeMap::new(), timeout: Duration::from_secs(180),
        sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
        id: ExecutionId::new("v8.prepare", 2), log: None,
    }, cancellation).await;
    timer.await.unwrap();
    assert!(
        matches!(
            &cancelled,
            Err(ExecutorError::Process(ProcessError::Cancelled))
        ),
        "cancellation must drain and export: {cancelled:?}"
    );
    assert_eq!(
        std::fs::read(store.root().join("steps/v8-prepare/cancel.log")).unwrap(),
        b"before cancellation"
    );
    let prepared = provider
        .publish_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let PreparedInfobase::File(file) = prepared else {
        panic!("file")
    };
    assert_eq!(
        std::fs::read(file.database()).unwrap(),
        b"seed bytes\nprepared"
    );
    // Simulate a process restart with a pending volume and missing host logs.
    // The public recovery command must re-export them before removing the volume.
    let run_root = store.root().to_owned();
    let run_id = run_root.file_name().unwrap().to_str().unwrap().to_owned();
    drop(store);
    std::fs::remove_file(run_root.join("steps/v8-prepare/logs/platform/big.log")).unwrap();
    let config_path = temp.path().join("v8ci.yaml");
    std::fs::write(
        &config_path,
        serde_json::to_vec(&serde_json::json!({
            "version": 1, "project": project.join("v8project.yaml"),
        "executor": {"type":"local"}, "infobase": {"type":"file"},
            "pipelines": {"ci": [{"step":"v8.prepare"}]}
        }))
        .unwrap(),
    )
    .unwrap();
    use clap::Parser;
    let cli = v8_ci::cli::Cli::try_parse_from([
        "v8-ci",
        "--config",
        config_path.to_str().unwrap(),
        "cleanup",
        "--local",
        "--run-id",
        &run_id,
    ])
    .unwrap();
    assert_eq!(
        v8_ci::run_cli(cli).await.unwrap(),
        v8_ci::domain::AppExitCode::Infra
    );
    assert_eq!(
        std::fs::metadata(run_root.join("steps/v8-prepare/logs/platform/big.log"))
            .unwrap()
            .len(),
        2_000_000
    );
    let record: serde_json::Value =
        serde_json::from_slice(&std::fs::read(run_root.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["prepare_workspace"]["state"], "removed");
    let ExecutorContext::Docker(_) = executor else {
        panic!("Docker")
    };
    eprintln!(
        "Windows volume smoke executed with real Docker; database, full logs and removal verified"
    );
}

#[tokio::test]
async fn real_docker_lifecycle_without_1c() {
    let Some(docker) = find_docker() else {
        eprintln!("Docker contour unavailable: docker CLI was not found");
        return;
    };
    let context = std::env::var("V8_CI_DOCKER_TEST_CONTEXT").unwrap_or_else(|_| {
        let output = Command::new(&docker)
            .args(["context", "show"])
            .output()
            .unwrap();
        assert!(output.status.success());
        String::from_utf8(output.stdout).unwrap().trim().to_owned()
    });
    if !Command::new(&docker)
        .args([
            "--context",
            &context,
            "version",
            "--format",
            "{{.Server.Version}}",
        ])
        .output()
        .is_ok_and(|output| output.status.success())
    {
        eprintln!("Docker contour unavailable: daemon did not answer");
        return;
    }
    let Some(image) = std::env::var_os("V8_CI_DOCKER_TEST_IMAGE") else {
        eprintln!("Docker contour unavailable: V8_CI_DOCKER_TEST_IMAGE is not configured");
        return;
    };
    let image = image.to_string_lossy().into_owned();
    assert!(
        image.contains("@sha256:"),
        "V8_CI_DOCKER_TEST_IMAGE must be pinned by digest"
    );
    if !Command::new(&docker)
        .args(["--context", &context, "image", "inspect", &image])
        .output()
        .is_ok_and(|output| output.status.success())
    {
        eprintln!("Docker contour unavailable: configured pinned image is not present locally");
        return;
    }

    let temp = TempDir::new().expect("integration temp dir");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(temp.path(), std::fs::Permissions::from_mode(0o755)).unwrap();
    }
    let project = temp.path().join("project");
    let run_root = temp.path().join("run");
    std::fs::create_dir(&project).expect("project root");
    std::fs::create_dir(&run_root).expect("run root");
    std::fs::write(project.join("marker"), "read-only").expect("project marker");
    let runner = temp.path().join("v8-runner");
    std::fs::write(
        &runner,
        b"#!/bin/sh\nprintf '%s\\n' '{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{\"name\":\"v8-runner\",\"version\":\"0.11.2\"},\"warnings\":[],\"steps\":[],\"error\":null}'\n",
    )
    .expect("runner probe script");
    make_executable(&runner);

    let run_id = format!("docker-integration-{}", std::process::id());
    let config = DockerExecutorConfig {
        image,
        env: BTreeMap::from([(
            "V8_CI_ALLOWED".to_owned(),
            SecretString::new("allowed-value"),
        )]),
        extra_hosts: BTreeMap::new(),
        mounts: vec![MountRequest {
            source: runner.clone(),
            target: Utf8PathBuf::from("/usr/local/bin/v8-runner"),
            read_only: true,
        }],
    };
    let policy = HostPolicy {
        sonar_mounts: Vec::new(),
        allowed_env: BTreeSet::from(["V8_CI_ALLOWED".to_owned()]),
        mount_roots: vec![temp.path().to_path_buf()],
        approved_shared_lock_roots: BTreeSet::new(),
        allure_recovery: None,
        continuation: Default::default(),
    };
    let layout = ExecutorLayout {
        project_root: project.clone(),
        run_root: run_root.clone(),
        docker_executable: docker.clone(),
        runner_executable: runner,
        run_id: run_id.clone(),
    };
    let port = SystemProcessPort::new();
    let inspected = Command::new(&docker)
        .args([
            "--context",
            &context,
            "image",
            "inspect",
            "--format",
            "{{.Id}}",
            &config.image,
        ])
        .output()
        .unwrap();
    assert!(inspected.status.success());
    let image_id = String::from_utf8(inspected.stdout)
        .unwrap()
        .trim()
        .to_owned();
    let inspected = Command::new(&docker)
        .args([
            "--context",
            &context,
            "context",
            "inspect",
            &context,
            "--format",
            "{{.Endpoints.docker.Host}}",
        ])
        .output()
        .unwrap();
    assert!(inspected.status.success());
    let endpoint = String::from_utf8(inspected.stdout)
        .unwrap()
        .trim()
        .to_owned();
    let options = DockerExecutionOptions {
        context: Some(context.clone()),
        expected_image_id: Some(image_id),
        expected_endpoint: Some(endpoint),
    };
    let wrong = DockerExecutionOptions {
        expected_image_id: Some(format!("sha256:{}", "0".repeat(64))),
        ..options.clone()
    };
    assert!(matches!(
        DockerExecutor::prepare_with_options(
            config.clone(),
            policy.clone(),
            layout.clone(),
            &port,
            CancellationToken::new(),
            wrong
        )
        .await,
        Err(ExecutorError::DockerImageMismatch)
    ));
    if let (Ok(alternate_context), Ok(alternate_image)) = (
        std::env::var("V8_CI_DOCKER_TEST_ALTERNATE_CONTEXT"),
        std::env::var("V8_CI_DOCKER_TEST_ALTERNATE_IMAGE"),
    ) {
        let inspect = Command::new(&docker)
            .args([
                "context",
                "inspect",
                &alternate_context,
                "--format",
                "{{.Endpoints.docker.Host}}",
            ])
            .output()
            .expect("alternate context");
        assert!(inspect.status.success());
        let alternate_endpoint = String::from_utf8(inspect.stdout).unwrap().trim().to_owned();
        assert_ne!(
            Some(&alternate_endpoint),
            options.expected_endpoint.as_ref()
        );
        let mut fixture = OwnedDockerIdentityFixture {
            docker: docker.clone(),
            base_context: context.clone(),
            context: format!("v8-ci-integration-{}", uuid::Uuid::new_v4()),
            image: format!("v8-ci-integration:{}", uuid::Uuid::new_v4()),
            context_created: false,
            image_created: false,
        };
        assert!(
            !Command::new(&docker)
                .args(["context", "inspect", &fixture.context])
                .output()
                .unwrap()
                .status
                .success()
        );
        assert!(
            !Command::new(&docker)
                .args(["--context", &context, "image", "inspect", &fixture.image])
                .output()
                .unwrap()
                .status
                .success()
        );
        assert!(
            Command::new(&docker)
                .args([
                    "context",
                    "create",
                    &fixture.context,
                    "--docker",
                    &format!("host={}", options.expected_endpoint.as_ref().unwrap())
                ])
                .output()
                .unwrap()
                .status
                .success()
        );
        fixture.context_created = true;
        assert!(
            Command::new(&docker)
                .args([
                    "context",
                    "update",
                    &fixture.context,
                    "--docker",
                    &format!("host={alternate_endpoint}")
                ])
                .output()
                .unwrap()
                .status
                .success()
        );
        let changed_context = DockerExecutionOptions {
            context: Some(fixture.context.clone()),
            ..options.clone()
        };
        assert!(matches!(
            DockerExecutor::prepare_with_options(
                config.clone(),
                policy.clone(),
                layout.clone(),
                &port,
                CancellationToken::new(),
                changed_context
            )
            .await,
            Err(ExecutorError::DockerEndpointMismatch)
        ));

        assert!(
            Command::new(&docker)
                .args(["--context", &context, "tag", &config.image, &fixture.image])
                .output()
                .unwrap()
                .status
                .success()
        );
        fixture.image_created = true;
        let alternate = Command::new(&docker)
            .args([
                "--context",
                &context,
                "image",
                "inspect",
                "--format",
                "{{.Id}}",
                &alternate_image,
            ])
            .output()
            .unwrap();
        assert!(alternate.status.success());
        assert_ne!(
            String::from_utf8(alternate.stdout).unwrap().trim(),
            options.expected_image_id.as_deref().unwrap()
        );
        assert!(
            Command::new(&docker)
                .args([
                    "--context",
                    &context,
                    "tag",
                    &alternate_image,
                    &fixture.image
                ])
                .output()
                .unwrap()
                .status
                .success()
        );
        let changed_image = DockerExecutorConfig {
            image: fixture.image.clone(),
            ..config.clone()
        };
        assert!(matches!(
            DockerExecutor::prepare_with_options(
                changed_image,
                policy.clone(),
                layout.clone(),
                &port,
                CancellationToken::new(),
                options.clone()
            )
            .await,
            Err(ExecutorError::DockerImageMismatch)
        ));
        assert!(fixture.remove());
        eprintln!(
            "Real Docker identity cases passed: changed endpoint under same private context name; retagged private reference"
        );
    }
    let executor = DockerExecutor::prepare_with_options(
        config,
        policy,
        layout,
        &port,
        CancellationToken::new(),
        options,
    )
    .await
    .expect("prepare pinned Docker executor");
    assert!(
        executor
            .identity()
            .image_id
            .as_deref()
            .is_some_and(|id| id.starts_with("sha256:"))
    );

    assert_eq!(
        run(
            &executor,
            &project,
            "/usr/bin/test",
            ["-r", "/workspace/marker"],
            "read"
        )
        .await,
        ProcessStatus::Exited(0)
    );
    assert_ne!(
        run(
            &executor,
            &project,
            "/bin/touch",
            ["/workspace/denied"],
            "ro"
        )
        .await,
        ProcessStatus::Exited(0)
    );
    assert_eq!(
        run(
            &executor,
            &project,
            "/bin/touch",
            ["/v8-ci-run/writable"],
            "rw"
        )
        .await,
        ProcessStatus::Exited(0)
    );
    assert!(run_root.join("writable").is_file());
    let environment = executor
        .run(
            command(&project, "/usr/bin/env", std::iter::empty::<&str>(), "env"),
            CancellationToken::new(),
        )
        .await
        .expect("environment probe");
    assert!(environment.stdout.text.contains("V8_CI_ALLOWED=[REDACTED]"));

    let mut hanging = command(&project, "/bin/sleep", ["30"], "timeout");
    hanging.timeout = Duration::from_millis(250);
    assert!(matches!(
        executor.run(hanging, CancellationToken::new()).await,
        Err(ExecutorError::Process(ProcessError::Timeout))
    ));
    let leftovers = Command::new(&docker)
        .args([
            "--context",
            &context,
            "ps",
            "-a",
            "--filter",
            &format!("label=v8-ci.run={run_id}"),
            "--format",
            "{{.ID}}",
        ])
        .output()
        .expect("list integration containers");
    assert!(leftovers.status.success());
    assert!(leftovers.stdout.is_empty());
}

struct OwnedDockerIdentityFixture {
    docker: PathBuf,
    base_context: String,
    context: String,
    image: String,
    context_created: bool,
    image_created: bool,
}
impl OwnedDockerIdentityFixture {
    fn remove(&mut self) -> bool {
        if self.image_created {
            if !Command::new(&self.docker)
                .args([
                    "--context",
                    &self.base_context,
                    "image",
                    "rm",
                    "--no-prune",
                    &self.image,
                ])
                .output()
                .is_ok_and(|output| output.status.success())
            {
                return false;
            }
            self.image_created = false;
        }
        if self.context_created {
            if !Command::new(&self.docker)
                .args(["context", "rm", &self.context])
                .output()
                .is_ok_and(|output| output.status.success())
            {
                return false;
            }
            self.context_created = false;
        }
        true
    }
}
impl Drop for OwnedDockerIdentityFixture {
    fn drop(&mut self) {
        if !self.remove() {
            eprintln!(
                "Owned Docker identity fixture cleanup failed: {} {}",
                self.context, self.image
            );
        }
    }
}

async fn run<const N: usize>(
    executor: &DockerExecutor<'_>,
    project: &Path,
    executable: &str,
    args: [&str; N],
    step: &str,
) -> ProcessStatus {
    executor
        .run(
            command(project, executable, args, step),
            CancellationToken::new(),
        )
        .await
        .unwrap_or_else(|error| panic!("Docker integration {step}: {error:?}"))
        .status
}

fn command(
    project: &Path,
    executable: &str,
    args: impl IntoIterator<Item = impl Into<OsString>>,
    step: &str,
) -> ExecutorCommand {
    ExecutorCommand {
        executable: PathBuf::from(executable),
        args: args.into_iter().map(Into::into).collect(),
        cwd: project.to_owned(),
        env: BTreeMap::new(),
        timeout: Duration::from_secs(10),
        sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
        id: ExecutionId::new(step, 1),
        log: None,
    }
}

fn find_docker() -> Option<PathBuf> {
    let locator = if cfg!(windows) { "where.exe" } else { "which" };
    Command::new(locator)
        .arg("docker")
        .output()
        .ok()
        .filter(|output| output.status.success())
        .and_then(|output| {
            String::from_utf8(output.stdout)
                .ok()?
                .lines()
                .next()
                .map(str::trim)
                .map(PathBuf::from)
        })
        .and_then(|path| path.canonicalize().ok())
}

#[cfg(unix)]
fn make_executable(path: &Path) {
    use std::os::unix::fs::PermissionsExt;
    let mut permissions = std::fs::metadata(path)
        .expect("runner metadata")
        .permissions();
    permissions.set_mode(0o755);
    std::fs::set_permissions(path, permissions).expect("runner executable mode");
}

#[cfg(windows)]
fn make_executable(_path: &Path) {}
