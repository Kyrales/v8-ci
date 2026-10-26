use async_trait::async_trait;
use std::{collections::BTreeMap, fs, path::PathBuf, sync::Mutex, time::Duration};
use tokio_util::sync::CancellationToken;
use v8_ci::{
    config::{
        HostPolicy, RedactionSet, SecretString, SonarConfig, SonarMountGrant, SonarScannerConfig,
        SonarTransport,
    },
    executor::{
        DockerExecutionOptions, ExecutorLayout,
        sonar::{SonarDockerExecutor, SonarRunRequest},
    },
    process::{ProcessError, ProcessOutput, ProcessPort, ProcessRequest},
    steps::sonar::{SonarContext, SonarInputs},
};

const TOKEN: &str = "never-print-sonar-test-token";

#[test]
fn verifier_works_with_scanner_python_without_find_or_cmp() {
    let source = fs::read_to_string("src/executor/sonar.rs").unwrap();
    assert!(source.contains("python3 - /usr/src /v8-ci-sonar-work"));
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("source");
    let work = temp.path().join("work");
    fs::create_dir_all(&root).unwrap();
    fs::create_dir_all(&work).unwrap();
    fs::write(root.join("Module.bsl"), b"abc").unwrap();
    fs::write(work.join("expected.list"), "Module.bsl\n").unwrap();
    fs::write(
        work.join("inputs.sha256"),
        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad  Module.bsl\n",
    )
    .unwrap();
    let verify = || {
        std::process::Command::new("python")
            .arg("src/executor/sonar/verify.py")
            .arg(&root)
            .arg(&work)
            .output()
            .unwrap()
    };
    assert!(verify().status.success());
    fs::write(root.join("Module.bsl"), b"changed").unwrap();
    assert!(!verify().status.success());
    fs::write(root.join("Module.bsl"), b"abc").unwrap();
    fs::write(root.join("extra.env"), b"excluded").unwrap();
    assert!(!verify().status.success());
}
struct Harness {
    root: tempfile::TempDir,
    run: tempfile::TempDir,
    policy: HostPolicy,
    config: SonarConfig,
}
impl Harness {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        fs::write(
            root.path().join("sonar-project.properties"),
            "sonar.projectKey=test\nsonar.sources=.\n",
        )
        .unwrap();
        fs::write(
            root.path().join("Module.bsl"),
            "Процедура Тест()\nКонецПроцедуры",
        )
        .unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.mount_roots.push(root.path().to_owned());
        let config = SonarConfig {
            properties_file: root.path().join("sonar-project.properties"),
            server_url: "http://sonar:9000".parse().unwrap(),
            token_env: "MY_SONAR_TOKEN".into(),
            token: SecretString::new(TOKEN),
            scanner: SonarScannerConfig {
                image: format!("scanner@sha256:{}", "a".repeat(64)),
                context: None,
                transport: SonarTransport::Auto,
                host_project_root: None,
                timeout: Duration::from_secs(10),
                cache_volume: None,
            },
        };
        Self {
            root,
            run: tempfile::tempdir().unwrap(),
            policy,
            config,
        }
    }
    fn layout(&self) -> ExecutorLayout {
        ExecutorLayout {
            project_root: self.root.path().to_owned(),
            run_root: self.run.path().to_owned(),
            docker_executable: std::env::current_exe().unwrap(),
            runner_executable: PathBuf::new(),
            run_id: "run-test".into(),
        }
    }
    async fn execute(
        &self,
        port: &FakeDocker,
        cancel: CancellationToken,
    ) -> Result<v8_ci::executor::sonar::SonarContainerOutput, v8_ci::steps::sonar::SonarError> {
        let inputs =
            SonarInputs::collect(self.root.path(), &self.config.properties_file, &self.policy)
                .unwrap();
        SonarDockerExecutor::new(port)
            .execute(
                SonarRunRequest {
                    config: &self.config,
                    inputs: &inputs,
                    context: &SonarContext::Main,
                    policy: &self.policy,
                    layout: &self.layout(),
                    options: DockerExecutionOptions {
                        context: Some("selected".into()),
                        expected_endpoint: Some(port.endpoint.clone()),
                        expected_image_id: None,
                    },
                    attempt: 1,
                    redactions: RedactionSet::default(),
                    log: None,
                    git_executable: None,
                },
                cancel,
            )
            .await
    }
}

#[derive(Default)]
struct State {
    calls: Vec<ProcessRequest>,
    containers: BTreeMap<String, serde_json::Value>,
    volumes: BTreeMap<String, serde_json::Value>,
}
struct FakeDocker {
    endpoint: String,
    state: Mutex<State>,
    fail_create: bool,
    cancel_start: bool,
    fail_remove: bool,
    foreign_cache: bool,
    bad_manifest: bool,
    bad_bind: bool,
    reject_bind: bool,
    changed_endpoint: bool,
    delayed_create: bool,
    missing_volume_error: Option<&'static str>,
}
impl FakeDocker {
    fn new(endpoint: &str) -> Self {
        Self {
            endpoint: endpoint.into(),
            state: Mutex::new(State::default()),
            fail_create: false,
            cancel_start: false,
            fail_remove: false,
            foreign_cache: false,
            bad_manifest: false,
            bad_bind: false,
            reject_bind: false,
            changed_endpoint: false,
            delayed_create: false,
            missing_volume_error: None,
        }
    }
    fn calls(&self) -> Vec<Vec<String>> {
        self.state
            .lock()
            .unwrap()
            .calls
            .iter()
            .map(|r| {
                r.args
                    .iter()
                    .map(|v| v.to_string_lossy().into_owned())
                    .collect()
            })
            .collect()
    }
}
fn output(text: &str) -> ProcessOutput {
    let mut out = ProcessOutput::exited(0);
    out.stdout.text = text.into();
    out
}
fn absent(kind: &str) -> ProcessOutput {
    let mut out = ProcessOutput::exited(1);
    out.stderr.text = format!("Error: No such {kind}");
    out
}
#[async_trait]
impl ProcessPort for FakeDocker {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        let all: Vec<String> = request
            .args
            .iter()
            .map(|v| v.to_string_lossy().into_owned())
            .collect();
        let a: Vec<&str> = all.iter().map(String::as_str).collect();
        let mut s = self.state.lock().unwrap();
        s.calls.push(request);
        let pos = a
            .iter()
            .position(|v| {
                matches!(
                    *v,
                    "context"
                        | "image"
                        | "volume"
                        | "container"
                        | "create"
                        | "start"
                        | "cp"
                        | "stop"
                        | "rm"
                        | "wait"
                )
            })
            .expect("known Docker operation");
        let a = &a[pos..];
        let last = *a.last().unwrap();
        match a[0] {
            "context" => Ok(if a.contains(&"{{json .}}") {
                output(&serde_json::json!({"Name":"selected","Endpoints":{"docker":{"Host":if self.changed_endpoint { "ssh://other" } else { &self.endpoint },"SkipTLSVerify":false}},"TLSMaterial":{}}).to_string())
            } else {
                output(&self.endpoint)
            }),
            "image" => Ok(output("sha256:scanner")),
            "volume" if a[1] == "inspect" => Ok(s
                .volumes
                .get(last)
                .map(|v| output(&v.to_string()))
                .unwrap_or_else(|| {
                    if self.foreign_cache && last.starts_with("v8-ci-sonar-cache-") {
                        output("{\"Labels\":{}}")
                    } else if let Some(message) = self.missing_volume_error {
                        let mut out = ProcessOutput::exited(1);
                        out.stderr.text = message.replace("$name", last);
                        out
                    } else {
                        absent("volume")
                    }
                })),
            "volume" if a[1] == "create" => {
                let labels = labels(a);
                s.volumes.insert(
                    last.into(),
                    serde_json::json!({"Name":last,"Labels":labels}),
                );
                Ok(output(last))
            }
            "volume" if a[1] == "rm" => {
                if self.fail_remove {
                    return Ok(ProcessOutput::exited(1));
                }
                s.volumes.remove(last);
                Ok(output(last))
            }
            "container" => Ok(s
                .containers
                .get(last)
                .map(|v| output(&v.to_string()))
                .unwrap_or_else(|| absent("container"))),
            "create" => {
                let bind = a.iter().any(|arg| arg.starts_with("type=bind,"));
                if bind && self.reject_bind {
                    return Ok(ProcessOutput::exited(1));
                }
                let name = a[a.iter().position(|v| *v == "--name").unwrap() + 1];
                let scanner = a.contains(&"/opt/sonar-scanner/bin/sonar-scanner");
                if scanner && self.delayed_create {
                    return Err(ProcessError::Timeout);
                }
                s.containers.insert(name.into(), serde_json::json!({"Id":name,"Config":{"Labels":labels(a)},"State":{"Running":false,"ExitCode":0},"Scanner":scanner,"Bind":bind}));
                if self.fail_create && scanner {
                    return Err(ProcessError::Timeout);
                }
                Ok(output(name))
            }
            "start" => {
                let scanner = s.containers.get(last).unwrap()["Scanner"] == true;
                if scanner && self.cancel_start {
                    s.containers.get_mut(last).unwrap()["State"]["Running"] = true.into();
                    return Err(ProcessError::Cancelled);
                }
                if self.bad_manifest && !scanner {
                    return Ok(ProcessOutput::exited(1));
                }
                if self.bad_bind && s.containers.get(last).unwrap()["Bind"] == true {
                    return Ok(ProcessOutput::exited(1));
                }
                Ok(output(if scanner { TOKEN } else { "" }))
            }
            "wait" => Ok(output("0")),
            "cp" => {
                if a[a.len() - 2].contains(":/v8-ci-sonar-work/report-task.txt") {
                    fs::write(last, "dashboardUrl=http://sonar:9000/dashboard?id=test\nceTaskId=task\nceTaskUrl=http://sonar:9000/api/ce/task?id=task\n").unwrap();
                }
                Ok(output(""))
            }
            "stop" => Ok(output("")),
            "rm" => {
                if self.fail_remove {
                    return Ok(ProcessOutput::exited(1));
                }
                s.containers.remove(last);
                Ok(output(""))
            }
            _ => panic!("unexpected command: {a:?}"),
        }
    }
}
fn labels(a: &[&str]) -> BTreeMap<String, String> {
    a.windows(2)
        .filter(|p| p[0] == "--label")
        .map(|p| {
            let (k, v) = p[1].split_once('=').unwrap();
            (k.into(), v.into())
        })
        .collect()
}

#[tokio::test]
async fn desktop_volume_not_found_allows_creation_and_confirms_cleanup() {
    let h = Harness::new();
    let mut port = FakeDocker::new("npipe:////./pipe/dockerDesktopLinuxEngine");
    port.missing_volume_error = Some("Error response from daemon: volume $name not found\r\n");
    let result = h.execute(&port, CancellationToken::new()).await.unwrap();
    assert_eq!(result.transport, SonarTransport::Mount);
    let record: serde_json::Value = serde_json::from_str(
        &fs::read_to_string(h.run.path().join("sonar-resources.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(record["cleanup"], "clean");
    assert!(port.state.lock().unwrap().volumes.is_empty());
}

#[tokio::test]
async fn unrelated_not_found_inspect_errors_keep_cleanup_uncertain() {
    for message in [
        "authorization plugin denied: volume $name not found",
        "Error response from daemon: volume another-volume not found",
        "Docker credential helper not found",
    ] {
        let h = Harness::new();
        let mut port = FakeDocker::new("npipe:////./pipe/dockerDesktopLinuxEngine");
        port.missing_volume_error = Some(message);
        assert!(h.execute(&port, CancellationToken::new()).await.is_err());
        assert!(!port.calls().iter().any(|a| a.iter().any(|v| v == "create")));
        let record: serde_json::Value = serde_json::from_str(
            &fs::read_to_string(h.run.path().join("sonar-resources.json")).unwrap(),
        )
        .unwrap();
        assert_eq!(record["cleanup"], "uncertain");
    }
}

#[tokio::test]
async fn missing_container_after_create_timeout_keeps_uncertain_record() {
    let h = Harness::new();
    let mut port = FakeDocker::new("ssh://remote");
    port.delayed_create = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(h.run.path().join("sonar-resources.json")).unwrap())
            .unwrap();
    assert_eq!(record["cleanup"], "uncertain");
    let state = port.state.lock().unwrap();
    assert!(
        record["volumes"]
            .as_array()
            .unwrap()
            .iter()
            .all(|name| state.volumes.contains_key(name.as_str().unwrap()))
    );
}

#[tokio::test]
async fn remote_auto_copies_snapshot_and_never_binds_client_path() {
    let h = Harness::new();
    let port = FakeDocker::new("ssh://remote");
    let result = h.execute(&port, CancellationToken::new()).await.unwrap();
    assert_eq!(result.transport, SonarTransport::Copy);
    assert!(result.metadata.starts_with(b"dashboardUrl="));
    let calls = port.calls();
    assert!(calls.iter().any(|a| a.iter().any(|v| v == "cp")));
    assert!(!calls.iter().flatten().any(|v| v.starts_with("type=bind")));
    assert!(port.state.lock().unwrap().containers.is_empty());
    assert!(port.state.lock().unwrap().volumes.is_empty());
}

#[tokio::test]
async fn clean_local_checkout_uses_mount_without_copying_sources() {
    let h = Harness::new();
    let port = FakeDocker::new("npipe:////./pipe/dockerDesktopLinuxEngine");
    let result = h.execute(&port, CancellationToken::new()).await.unwrap();
    assert!(
        !port
            .calls()
            .iter()
            .flatten()
            .any(|v| v.contains("target=/usr/src/.git"))
    );
    #[cfg(windows)]
    assert!(
        !port
            .calls()
            .iter()
            .flatten()
            .any(|v| v.starts_with("type=bind") && v.contains(r"\\?\"))
    );
    assert_eq!(result.transport, SonarTransport::Mount);
    assert!(
        port.calls()
            .iter()
            .flatten()
            .any(|v| v.starts_with("type=bind") && v.ends_with(",readonly"))
    );
    assert!(
        !port
            .calls()
            .iter()
            .any(|a| a.contains(&"cp".into()) && a.iter().any(|v| v.contains("snapshot/.")))
    );
}

#[tokio::test]
async fn excluded_files_force_copy_on_linux_and_explicit_mount_fails() {
    let mut h = Harness::new();
    fs::write(h.root.path().join(".env"), "SECRET=secret").unwrap();
    let port = FakeDocker::new("unix:///var/run/docker.sock");
    assert_eq!(
        h.execute(&port, CancellationToken::new())
            .await
            .unwrap()
            .transport,
        SonarTransport::Copy
    );
    h.config.scanner.transport = SonarTransport::Mount;
    let port = FakeDocker::new("unix:///var/run/docker.sock");
    assert!(
        h.execute(&port, CancellationToken::new())
            .await
            .unwrap_err()
            .to_string()
            .contains("mount")
    );
    assert!(!port.calls().iter().any(|a| a.contains(&"create".into())));
}

#[tokio::test]
async fn secret_is_only_in_scanner_environment_entrypoint_is_bypassed_and_logs_redacted() {
    let h = Harness::new();
    let port = FakeDocker::new("ssh://remote");
    let result = h.execute(&port, CancellationToken::new()).await.unwrap();
    assert!(!result.log.contains(TOKEN));
    let s = port.state.lock().unwrap();
    for r in &s.calls {
        assert!(!r.args.iter().any(|v| v.to_string_lossy().contains(TOKEN)));
        if r.env.contains_key(std::ffi::OsStr::new("SONAR_TOKEN")) {
            assert!(
                r.args
                    .iter()
                    .any(|v| v == "/opt/sonar-scanner/bin/sonar-scanner")
            );
            assert_eq!(
                r.env.get(std::ffi::OsStr::new("SONAR_TOKEN")).unwrap(),
                TOKEN
            );
        }
        assert!(
            !r.args
                .iter()
                .any(|v| v.to_string_lossy().contains("sonar.projectBaseDir"))
        );
    }
    assert!(
        !fs::read_to_string(h.run.path().join("sonar-resources.json"))
            .unwrap()
            .contains(TOKEN)
    );
}

#[tokio::test]
async fn remote_mapping_requires_endpoint_grant_before_side_effects() {
    let mut h = Harness::new();
    h.config.scanner.host_project_root = Some("/host/checkout".into());
    let port = FakeDocker::new("ssh://remote");
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    assert!(!port.calls().iter().any(|a| a.contains(&"create".into())));
    h.policy.sonar_mounts.push(SonarMountGrant {
        endpoint: port.endpoint.clone(),
        root: "/host".into(),
    });
    assert_eq!(
        h.execute(&port, CancellationToken::new())
            .await
            .unwrap()
            .transport,
        SonarTransport::Mount
    );
}

#[tokio::test]
async fn cancellation_and_lost_create_response_remove_owned_resources() {
    for lost in [false, true] {
        let h = Harness::new();
        let mut port = FakeDocker::new("ssh://remote");
        port.fail_create = lost;
        port.cancel_start = !lost;
        assert!(h.execute(&port, CancellationToken::new()).await.is_err());
        assert!(port.state.lock().unwrap().containers.is_empty());
        assert!(port.state.lock().unwrap().volumes.is_empty());
        assert!(port.calls().iter().any(|a| a.contains(&"rm".into())));
        if !lost {
            assert!(port.calls().iter().any(|a| a.contains(&"stop".into())));
        }
    }
}

#[tokio::test]
async fn cleanup_failure_retains_record_and_foreign_cache_is_rejected_before_helper() {
    let mut h = Harness::new();
    let mut port = FakeDocker::new("ssh://remote");
    port.fail_remove = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    let record = fs::read_to_string(h.run.path().join("sonar-resources.json")).unwrap();
    assert!(record.contains("uncertain"));
    h.config.scanner.cache_volume = Some("v8-ci-sonar-cache-shared".into());
    let mut port = FakeDocker::new("ssh://remote");
    port.foreign_cache = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    assert!(!port.calls().iter().any(|a| a.contains(&"create".into())));
}

#[tokio::test]
async fn daemon_manifest_mismatch_never_starts_scanner() {
    let h = Harness::new();
    let mut port = FakeDocker::new("unix:///var/run/docker.sock");
    port.bad_manifest = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    assert!(
        !port
            .calls()
            .iter()
            .any(|a| a.contains(&"/opt/sonar-scanner/bin/sonar-scanner".into()))
    );
}

#[tokio::test]
async fn auto_retries_copy_when_daemon_checkout_is_missing_or_different() {
    for missing in [false, true] {
        let h = Harness::new();
        let mut port = FakeDocker::new("unix:///var/run/docker.sock");
        port.bad_bind = !missing;
        port.reject_bind = missing;
        let result = h.execute(&port, CancellationToken::new()).await.unwrap();
        assert_eq!(result.transport, SonarTransport::Copy);
        assert!(
            result
                .warnings
                .iter()
                .any(|warning| warning.contains("copy"))
        );
        assert_eq!(
            port.calls()
                .iter()
                .filter(|args| args.contains(&"/opt/sonar-scanner/bin/sonar-scanner".into()))
                .count(),
            1
        );
        assert!(port.state.lock().unwrap().containers.is_empty());
        assert!(port.state.lock().unwrap().volumes.is_empty());
    }
}

#[tokio::test]
async fn forced_mount_still_fails_when_daemon_view_is_different() {
    let mut h = Harness::new();
    h.config.scanner.transport = SonarTransport::Mount;
    let mut port = FakeDocker::new("unix:///var/run/docker.sock");
    port.bad_bind = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    assert!(
        !port
            .calls()
            .iter()
            .any(|args| args.contains(&"/opt/sonar-scanner/bin/sonar-scanner".into()))
    );
}

#[tokio::test]
async fn real_run_store_is_hidden_without_copying_sources_in_mount() {
    let h = Harness::new();
    let store =
        v8_ci::run_store::RunStore::create(&h.root.path().join("build"), RedactionSet::default())
            .unwrap();
    assert!(store.root().join("run.json").is_file());
    let port = FakeDocker::new("unix:///var/run/docker.sock");
    let result = h.execute(&port, CancellationToken::new()).await.unwrap();
    assert_eq!(result.transport, SonarTransport::Mount);
    let calls = port.calls();
    assert!(calls.iter().any(|args| args.iter().any(|arg| {
        arg.contains("target=/usr/src/build/v8-ci,")
            && arg.contains("readonly")
            && arg.contains("volume-nocopy")
    })));
    assert!(
        !calls
            .iter()
            .any(|args| args.iter().any(|arg| arg.contains(":/v8-ci-sonar-source/")))
    );
    assert!(port.state.lock().unwrap().containers.is_empty());
    assert!(port.state.lock().unwrap().volumes.is_empty());
}

#[tokio::test]
async fn changed_endpoint_is_rejected_before_any_mutation() {
    let h = Harness::new();
    let mut port = FakeDocker::new("ssh://remote");
    port.changed_endpoint = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    assert!(!port.calls().iter().any(|a| a.contains(&"create".into())));
    assert!(!h.run.path().join("sonar-resources.json").exists());
}

#[tokio::test]
async fn reconciliation_never_removes_foreign_nonce_and_can_finish_after_retry() {
    let h = Harness::new();
    let mut port = FakeDocker::new("ssh://remote");
    port.fail_remove = true;
    assert!(h.execute(&port, CancellationToken::new()).await.is_err());
    port.fail_remove = false;
    let foreign = {
        let mut s = port.state.lock().unwrap();
        let (name, value) = s.containers.iter_mut().next().unwrap();
        value["Config"]["Labels"]["io.v8-ci.sonar.owner"] = "foreign".into();
        name.clone()
    };
    let record = h.run.path().join("sonar-resources.json");
    assert!(
        SonarDockerExecutor::new(&port)
            .reconcile_sonar_resources(&h.layout(), &record)
            .await
            .is_err()
    );
    assert!(port.state.lock().unwrap().containers.contains_key(&foreign));
    // The record contains the actual IDs of acknowledged creations, never only an assumed name.
    let value: serde_json::Value = serde_json::from_slice(&fs::read(record).unwrap()).unwrap();
    assert!(
        value["container_ids"]
            .as_object()
            .is_some_and(|ids| !ids.is_empty())
    );
}

#[tokio::test]
async fn owned_cache_survives_cleanup_and_is_initialized_as_root_scanner_runs_unprivileged() {
    let mut h = Harness::new();
    h.config.scanner.cache_volume = Some("v8-ci-sonar-cache-test".into());
    let port = FakeDocker::new("ssh://remote");
    h.execute(&port, CancellationToken::new()).await.unwrap();
    assert_eq!(port.state.lock().unwrap().volumes.len(), 1);
    let calls = port.calls();
    let scanner = calls
        .iter()
        .find(|a| a.contains(&"/opt/sonar-scanner/bin/sonar-scanner".into()))
        .unwrap();
    assert!(scanner.windows(2).any(|p| p == ["--user", "1000:1000"]));
    let init = calls
        .iter()
        .find(|a| a.iter().any(|s| s.contains("chown -R")))
        .unwrap();
    assert!(init.windows(2).any(|p| p == ["--user", "0:0"]));
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(h.run.path().join("sonar-resources.json")).unwrap())
            .unwrap();
    assert_eq!(record["cache"], "v8-ci-sonar-cache-test");
}

#[tokio::test]
async fn mount_scm_overlay_never_copies_project_sources_or_exposes_git_config() {
    let h = Harness::new();
    fs::create_dir(h.root.path().join(".git")).unwrap();
    fs::write(h.root.path().join(".git/HEAD"), "ref: refs/heads/main\n").unwrap();
    fs::write(
        h.root.path().join(".git/config"),
        "[remote \"origin\"]\nurl=https://private-token@example/repo\n",
    )
    .unwrap();
    let port = FakeDocker::new("unix:///var/run/docker.sock");
    assert_eq!(
        h.execute(&port, CancellationToken::new())
            .await
            .unwrap()
            .transport,
        SonarTransport::Mount
    );
    assert!(
        port.calls()
            .iter()
            .flatten()
            .any(|a| a.contains("target=/usr/src/.git,readonly"))
    );
    assert!(
        !port
            .calls()
            .iter()
            .any(|a| a.contains(&"cp".into()) && a.iter().any(|s| s.contains("snapshot/.")))
    );
}

#[tokio::test]
async fn missing_pr_target_history_fails_before_docker() {
    let h = Harness::new();
    let port = FakeDocker::new("ssh://remote");
    let inputs = SonarInputs::collect(h.root.path(), &h.config.properties_file, &h.policy).unwrap();
    let context = SonarContext::PullRequest {
        key: "12".into(),
        branch: "feature".into(),
        base: "main".into(),
    };
    let result = SonarDockerExecutor::new(&port)
        .execute(
            SonarRunRequest {
                config: &h.config,
                inputs: &inputs,
                context: &context,
                policy: &h.policy,
                layout: &h.layout(),
                options: DockerExecutionOptions::default(),
                attempt: 1,
                redactions: RedactionSet::default(),
                log: None,
                git_executable: None,
            },
            CancellationToken::new(),
        )
        .await;
    assert!(
        result
            .unwrap_err()
            .to_string()
            .contains("target ref/common ancestor")
    );
    assert!(port.calls().is_empty());
}
