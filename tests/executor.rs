use async_trait::async_trait;
use camino::Utf8PathBuf;
use semver::Version;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{
    DockerExecutorConfig, ExecutorConfig, HostPolicy, LocalExecutorConfig, MountRequest,
    RedactionSet, SecretString, SeedLocator,
};
use v8_ci::executor::{
    DockerExecutionOptions, DockerExecutor, ExecutionId, ExecutorCommand, ExecutorContext,
    ExecutorError, ExecutorLayout, LocalExecutor, RunnerIdentity,
};

#[tokio::test]
async fn stage_retries_endpoint_timeout_once_and_runs_only_on_verified_endpoint() {
    const ENDPOINT: &str = "npipe:////./pipe/test";
    for (first, retry, expected) in [
        (Err(ProcessError::Timeout), output(ENDPOINT), "run"),
        (
            Err(ProcessError::Timeout),
            Err(ProcessError::Timeout),
            "timeout",
        ),
        (
            Err(ProcessError::Timeout),
            output("tcp://other-daemon:2375"),
            "mismatch",
        ),
        (Err(ProcessError::Cancelled), output(ENDPOINT), "cancelled"),
        (
            output("tcp://other-daemon:2375"),
            output(ENDPOINT),
            "mismatch-first",
        ),
    ] {
        let harness = Harness::new();
        let port = RecordingPort::new([
            output(ENDPOINT),
            output("sha256:image"),
            output(
                r#"{"Name":"test-context","Endpoints":{"docker":{"Host":"npipe:////./pipe/test","SkipTLSVerify":false}},"TLSMaterial":{}}"#,
            ),
            output(version_json()),
            first,
            retry,
            output(""),
        ]);
        let executor = DockerExecutor::prepare_with_options(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
            DockerExecutionOptions {
                context: Some("test-context".into()),
                ..Default::default()
            },
        )
        .await
        .unwrap();
        let result = executor
            .run(
                ExecutorCommand {
                    executable: PathBuf::from("/usr/bin/tool"),
                    args: vec![],
                    cwd: harness.project.clone(),
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(60),
                    sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                    id: ExecutionId::new("example-stage", 1),
                    log: None,
                },
                CancellationToken::new(),
            )
            .await;
        match expected {
            "run" => assert!(result.is_ok(), "{result:?}"),
            "timeout" => assert!(matches!(
                result,
                Err(ExecutorError::DockerEndpointCheckTimeout { seconds: 5 })
            )),
            "cancelled" => assert!(matches!(
                result,
                Err(ExecutorError::Process(ProcessError::Cancelled))
            )),
            _ => assert!(matches!(result, Err(ExecutorError::DockerEndpointMismatch))),
        }
        let requests = port.requests();
        let stage_requests = &requests[4..];
        assert_eq!(stage_requests[0].timeout, Duration::from_secs(30));
        match expected {
            "cancelled" | "mismatch-first" => assert_eq!(stage_requests.len(), 1),
            _ => {
                assert_eq!(stage_requests[0].args, stage_requests[1].args);
                assert_eq!(stage_requests[1].timeout, Duration::from_secs(5));
                assert_eq!(stage_requests.len(), if expected == "run" { 3 } else { 2 });
                if expected == "run" {
                    assert!(stage_requests[2].args.iter().any(|arg| arg == "run"));
                }
            }
        }
    }
}

#[tokio::test]
async fn all_docker_calls_use_selected_context_including_cancel_cleanup() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("npipe:////./pipe/test"),
        output("sha256:image"),
        output(
            r#"{"Name":"test-context","Endpoints":{"docker":{"Host":"npipe:////./pipe/test","SkipTLSVerify":false}},"TLSMaterial":{}}"#,
        ),
        output(version_json()),
        output("npipe:////./pipe/test"),
        Err(ProcessError::Cancelled),
        output("npipe:////./pipe/test"),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|run-42|secure"),
        output(""),
        output(""),
        output(""),
    ]);
    let options = DockerExecutionOptions {
        context: Some("test-context".into()),
        expected_image_id: Some("sha256:image".into()),
        expected_endpoint: Some("npipe:////./pipe/test".into()),
    };
    let context = DockerExecutor::prepare_with_options(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
        options,
    )
    .await
    .unwrap();
    assert_eq!(context.docker_identity().unwrap().context, "test-context");
    let result = context
        .run(
            ExecutorCommand {
                executable: PathBuf::from("/usr/bin/tool"),
                args: vec![],
                cwd: harness.project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(30),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("secure", 1),
                log: None,
            },
            CancellationToken::new(),
        )
        .await;
    assert!(matches!(
        result,
        Err(ExecutorError::Process(ProcessError::Cancelled))
    ));
    let requests = port.requests();
    let frozen = requests
        .iter()
        .find(|request| request.args.iter().any(|arg| arg == "run"))
        .and_then(|request| request.args.windows(2).find(|pair| pair[0] == "--config"))
        .map(|pair| PathBuf::from(&pair[1]))
        .unwrap();
    for request in &requests {
        assert_eq!(&args(request)[..2], &["--context", "test-context"]);
        if request
            .args
            .iter()
            .any(|arg| matches!(arg.to_str(), Some("run" | "rm" | "ps")))
            || request.args.iter().any(|arg| arg == "inspect")
                && !request
                    .args
                    .iter()
                    .any(|arg| arg == "context" || arg == "image")
        {
            let config = request
                .args
                .windows(2)
                .find(|pair| pair[0] == "--config")
                .unwrap();
            assert_eq!(Path::new(&config[1]), frozen);
        }
    }
    assert!(frozen.join("contexts/meta").is_dir());
    drop(context);
    assert!(
        !frozen.exists(),
        "Connection snapshot must not remain after executor lifetime"
    );
}

#[tokio::test]
async fn docker_control_environment_is_rejected_before_probe() {
    let harness = Harness::new();
    let port = RecordingPort::new([]);
    let mut policy = harness.policy();
    policy.allowed_env.insert("DOCKER_HOST".into());
    let mut config = docker_config();
    config.env.insert(
        "DOCKER_HOST".into(),
        SecretString::new("tcp://unexpected-daemon:2375"),
    );
    let result = DockerExecutor::prepare_with_options(
        config,
        policy,
        harness.layout(),
        &port,
        CancellationToken::new(),
        DockerExecutionOptions::default(),
    )
    .await;
    assert!(matches!(
        result,
        Err(ExecutorError::DockerControlEnvironment)
    ));
    assert!(port.requests().is_empty());
}

#[tokio::test]
async fn endpoint_change_during_image_inspect_prevents_probe() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("npipe:////./pipe/test"),
        output("sha256:image"),
        output(
            r#"{"Name":"test-context","Endpoints":{"docker":{"Host":"tcp://other-daemon:2375"}},"TLSMaterial":{}}"#,
        ),
    ]);
    let result = DockerExecutor::prepare_with_options(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
        DockerExecutionOptions {
            context: Some("test-context".into()),
            ..Default::default()
        },
    )
    .await;
    assert!(matches!(result, Err(ExecutorError::DockerEndpointMismatch)));
    assert!(
        !port
            .requests()
            .iter()
            .any(|request| request.args.iter().any(|arg| arg == "run"))
    );
}

#[tokio::test]
async fn cleanup_rejects_changed_endpoint_without_removing_container() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("npipe:////./pipe/test"),
        output("sha256:image"),
        output(
            r#"{"Name":"test-context","Endpoints":{"docker":{"Host":"npipe:////./pipe/test","SkipTLSVerify":false}},"TLSMaterial":{}}"#,
        ),
        Err(ProcessError::Cancelled),
        output("tcp://other-daemon:2375"),
    ]);
    let result = DockerExecutor::prepare_with_options(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
        DockerExecutionOptions {
            context: Some("test-context".into()),
            expected_image_id: Some("sha256:image".into()),
            expected_endpoint: Some("npipe:////./pipe/test".into()),
        },
    )
    .await;
    assert!(
        matches!(result, Err(ExecutorError::CleanupAfterFailure { cleanup, .. }) if matches!(*cleanup, ExecutorError::DockerEndpointMismatch))
    );
    let requests = port.requests();
    assert_eq!(requests.len(), 5);
    assert!(!requests.iter().any(|request| {
        request
            .args
            .iter()
            .any(|arg| arg == "stop" || arg == "kill" || arg == "rm")
    }));
}

#[tokio::test]
async fn local_executor_rejects_docker_expectations_before_any_process() {
    let harness = Harness::new();
    let port = RecordingPort::new([]);
    let result = ExecutorContext::prepare_with_options(
        ExecutorConfig::Local(LocalExecutorConfig {
            env: BTreeMap::new(),
        }),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
        Some(DockerExecutionOptions {
            context: Some("test-context".into()),
            ..Default::default()
        }),
    )
    .await;
    assert!(matches!(result, Err(ExecutorError::DockerOptionsOnLocal)));
    assert!(port.requests().is_empty());
}
use v8_ci::process::{
    CapturedOutput, ProcessError, ProcessLogContext, ProcessOutput, ProcessPort, ProcessRequest,
    ProcessSensitivity, ProcessStatus,
};
use v8_ci::stage_log::StageLogWriter;

struct RecordingPort {
    results: Mutex<VecDeque<Result<ProcessOutput, ProcessError>>>,
    requests: Mutex<Vec<ProcessRequest>>,
}

impl RecordingPort {
    fn new(results: impl IntoIterator<Item = Result<ProcessOutput, ProcessError>>) -> Self {
        Self {
            results: Mutex::new(results.into_iter().collect()),
            requests: Mutex::new(Vec::new()),
        }
    }

    fn requests(&self) -> Vec<ProcessRequest> {
        self.requests.lock().expect("requests lock").clone()
    }
}

#[async_trait]
impl ProcessPort for RecordingPort {
    async fn run(
        &self,
        request: ProcessRequest,
        _cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        self.requests.lock().expect("requests lock").push(request);
        self.results
            .lock()
            .expect("results lock")
            .pop_front()
            .expect("recording result")
    }
}

fn output(stdout: &str) -> Result<ProcessOutput, ProcessError> {
    Ok(ProcessOutput {
        status: ProcessStatus::Exited(0),
        stdout: CapturedOutput {
            text: stdout.to_owned(),
            truncated: false,
        },
        stderr: CapturedOutput::default(),
        duration: Duration::from_millis(1),
    })
}

fn failed() -> Result<ProcessOutput, ProcessError> {
    Ok(ProcessOutput::exited(1))
}

#[tokio::test]
async fn docker_runner_probe_has_sixty_second_budget() {
    let harness = Harness::new();
    let port = RecordingPort::new([output("sha256:image"), output(version_json())]);
    DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .unwrap();
    assert_eq!(port.requests()[1].timeout, Duration::from_secs(60));
    assert_eq!(port.requests()[0].timeout, Duration::from_secs(30));
}

#[tokio::test]
async fn late_created_probe_is_found_and_removed_by_verified_id() {
    let harness = Harness::new();
    let id = "a".repeat(64);
    let port = RecordingPort::new([
        output("sha256:image"),
        Err(ProcessError::Timeout),
        output(""),
        output(&id),
        output(&format!("{id}|run-42|runner-probe")),
        output(""),
        output(""),
        output(""),
    ]);
    let error = match DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    {
        Ok(_) => panic!("probe should fail"),
        Err(error) => error,
    };
    assert!(matches!(
        error,
        ExecutorError::Process(ProcessError::Timeout)
    ));
    let requests = port.requests();
    let removal = requests
        .iter()
        .find(|request| request.args.iter().any(|arg| arg == "rm"))
        .expect("late-created container must be explicitly removed");
    assert_eq!(args(removal), ["rm", "--force", "--volumes", &id]);
    assert!(
        requests[2..]
            .iter()
            .all(|request| request.timeout <= Duration::from_secs(5))
    );
}

#[tokio::test]
async fn unavailable_cleanup_preserves_timeout_and_reports_uncertainty() {
    let harness = Harness::new();
    let port = RecordingPort::new([output("sha256:image"), Err(ProcessError::Timeout), failed()]);
    let error = match DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    {
        Ok(_) => panic!("probe should fail"),
        Err(error) => error,
    };
    let message = error.to_string();
    assert!(message.contains("timed out"), "{message}");
    assert!(message.contains("cleanup"), "{message}");
    assert!(message.contains("uncertain"), "{message}");
}

#[tokio::test]
async fn cleanup_inspect_or_removal_failure_never_claims_success() {
    let harness = Harness::new();
    let id = "a".repeat(64);
    for inspect_fails in [true, false] {
        let mut responses = vec![
            output("sha256:image"),
            Err(ProcessError::Cancelled),
            output(&id),
        ];
        if !inspect_fails {
            responses.push(output(&format!("{id}|run-42|runner-probe")));
        }
        responses.push(failed());
        let port = RecordingPort::new(responses);
        let error = match DockerExecutor::prepare(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await
        {
            Ok(_) => panic!("cancelled probe should fail"),
            Err(error) => error,
        };
        assert!(
            matches!(error, ExecutorError::CleanupAfterFailure { primary, cleanup }
            if matches!(*primary, ExecutorError::Process(ProcessError::Cancelled))
            && matches!(*cleanup, ExecutorError::CleanupUncertain { .. }))
        );
        let removals = port
            .requests()
            .iter()
            .filter(|request| request.args.iter().any(|arg| arg == "rm"))
            .count();
        assert_eq!(removals, usize::from(!inspect_fails));
    }
}

#[tokio::test(start_paused = true)]
async fn cleanup_waits_for_docker_auto_removal_and_preserves_timeout() {
    let harness = Harness::new();
    let id = "a".repeat(64);
    let mut conflict = ProcessOutput::exited(1);
    conflict.stderr.text =
        format!("Error response from daemon: removal of container {id} is already in progress\r\n");
    let port = RecordingPort::new([
        output("sha256:image"),
        Err(ProcessError::Timeout),
        output(&id),
        output(&format!("{id}|run-42|runner-probe")),
        Ok(conflict),
        output(&id),
        output(""),
        output(""),
        output(""),
    ]);
    let result = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await;
    assert!(matches!(
        result,
        Err(ExecutorError::Process(ProcessError::Timeout))
    ));
    let requests = port.requests();
    let removals = requests
        .iter()
        .filter(|request| request.args.iter().any(|arg| arg == "rm"))
        .collect::<Vec<_>>();
    assert_eq!(removals.len(), 1);
    assert_eq!(removals[0].args.last().unwrap(), std::ffi::OsStr::new(&id));
    assert_eq!(requests.len(), 9);
}

#[tokio::test(start_paused = true)]
async fn cleanup_conflict_does_not_accept_other_ids_errors_or_truncated_output() {
    let harness = Harness::new();
    let id = "a".repeat(64);
    let foreign = "b".repeat(64);
    let message =
        format!("Error response from daemon: removal of container {id} is already in progress");
    for (stderr, truncated, expected_checks) in [
        (message.clone(), false, 2),
        (message.clone(), true, 0),
        (
            format!("{message}\nError response from daemon: access denied"),
            false,
            0,
        ),
        (message.replace(&id, &foreign), false, 0),
    ] {
        let mut conflict = ProcessOutput::exited(1);
        conflict.stderr = CapturedOutput {
            text: stderr,
            truncated,
        };
        let port = RecordingPort::new([
            output("sha256:image"),
            Err(ProcessError::Timeout),
            output(&id),
            output(&format!("{id}|run-42|runner-probe")),
            Ok(conflict),
            output(&id),
            output(&foreign),
        ]);
        let result = DockerExecutor::prepare(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await;
        assert!(
            matches!(result, Err(ExecutorError::CleanupAfterFailure { primary, .. })
            if matches!(*primary, ExecutorError::Process(ProcessError::Timeout)))
        );
        assert_eq!(port.requests().len(), 5 + expected_checks);
    }
}

#[tokio::test(start_paused = true)]
async fn cleanup_conflict_respects_the_original_deadline() {
    let harness = Harness::new();
    let id = "a".repeat(64);
    let mut conflict = ProcessOutput::exited(1);
    conflict.stderr.text =
        format!("Error response from daemon: removal of container {id} is already in progress");
    let port = RecordingPort::new(
        [
            output("sha256:image"),
            Err(ProcessError::Timeout),
            output(&id),
            output(&format!("{id}|run-42|runner-probe")),
            Ok(conflict),
        ]
        .into_iter()
        .chain((0..490).map(|_| output(&id))),
    );
    let started = tokio::time::Instant::now();
    let result = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await;
    assert!(
        matches!(result, Err(ExecutorError::CleanupAfterFailure { cleanup, .. })
        if matches!(*cleanup, ExecutorError::CleanupUncertain { .. }))
    );
    assert_eq!(started.elapsed(), Duration::from_secs(60));
}

struct UnfinishedCreatePort {
    list_hangs: bool,
}

#[async_trait]
impl ProcessPort for UnfinishedCreatePort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        if request.args.iter().any(|arg| arg == "image") {
            return output("sha256:image");
        }
        if request.args.iter().any(|arg| arg == "run") {
            return Err(ProcessError::Timeout);
        }
        assert!(request.args.iter().any(|arg| arg == "ps"));
        if self.list_hangs {
            std::future::pending().await
        } else {
            output("")
        }
    }
}

#[tokio::test(start_paused = true)]
async fn cleanup_deadline_bounds_both_missing_container_and_hung_daemon() {
    let harness = Harness::new();
    for list_hangs in [false, true] {
        let started = tokio::time::Instant::now();
        let port = UnfinishedCreatePort { list_hangs };
        let error = match DockerExecutor::prepare(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await
        {
            Ok(_) => panic!("probe should fail"),
            Err(error) => error,
        };
        assert_eq!(started.elapsed(), Duration::from_secs(60));
        assert!(
            matches!(error, ExecutorError::CleanupAfterFailure { cleanup, .. }
            if matches!(*cleanup, ExecutorError::CleanupUncertain { .. }))
        );
    }
}

fn version_json() -> &'static str {
    r#"{"ok":true,"command":"version","duration_ms":1,"data":{"name":"v8-runner","version":"0.11.2"},"warnings":[],"steps":[],"error":null}"#
}

#[tokio::test]
async fn runner_probe_accepts_known_legacy_versions() {
    let harness = Harness::new();
    for version in ["0.11.2", "0.11.3"] {
        let response = version_json().replace("0.11.2", version);
        let port = RecordingPort::new([output(&response)]);
        let context = LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await
        .expect("known legacy runner version");
        assert_eq!(context.identity().version.to_string(), version);
    }
}

#[tokio::test]
async fn runner_probe_rejects_versions_without_a_supported_contract() {
    let harness = Harness::new();
    for version in ["0.11.4", "0.12.0", "0.19.14", "1.0.0"] {
        let response = version_json().replace("0.11.2", version);
        let port = RecordingPort::new([output(&response)]);
        let result = LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await;
        assert!(
            matches!(result, Err(ExecutorError::InvalidVersionEnvelope { .. })),
            "{version}"
        );
    }
}

struct Harness {
    _temp: TempDir,
    project: PathBuf,
    run_root: PathBuf,
    docker: PathBuf,
    runner: PathBuf,
}

impl Harness {
    fn new() -> Self {
        let temp = TempDir::new().expect("temp dir");
        let project = temp.path().join("project");
        let run_root = temp.path().join("run");
        std::fs::create_dir_all(project.join("src")).expect("project tree");
        std::fs::create_dir_all(run_root.join("steps")).expect("run tree");
        let docker = temp.path().join("docker.exe");
        let runner = temp.path().join("v8-runner.exe");
        std::fs::write(&docker, []).expect("docker fixture");
        std::fs::write(&runner, []).expect("runner fixture");
        make_executable(&docker);
        make_executable(&runner);
        Self {
            _temp: temp,
            project,
            run_root,
            docker,
            runner,
        }
    }

    fn layout(&self) -> ExecutorLayout {
        ExecutorLayout {
            project_root: self.project.clone(),
            run_root: self.run_root.clone(),
            docker_executable: self.docker.clone(),
            runner_executable: self.runner.clone(),
            run_id: "run-42".to_owned(),
        }
    }

    fn policy(&self) -> HostPolicy {
        HostPolicy {
            sonar_mounts: Vec::new(),
            allowed_env: BTreeSet::from(["ALLOWED".to_owned()]),
            mount_roots: vec![self.project.clone()],
            approved_shared_lock_roots: BTreeSet::new(),
            allure_recovery: None,
            continuation: Default::default(),
        }
    }
}

#[cfg(unix)]
fn make_executable(path: &Path) {
    use std::os::unix::fs::PermissionsExt;

    let mut permissions = std::fs::metadata(path)
        .expect("fixture metadata")
        .permissions();
    permissions.set_mode(0o700);
    std::fs::set_permissions(path, permissions).expect("executable fixture");
}

#[cfg(not(unix))]
fn make_executable(_path: &Path) {}

fn docker_config() -> DockerExecutorConfig {
    DockerExecutorConfig {
        image: "registry.example/image:latest".to_owned(),
        env: BTreeMap::from([
            (
                "ALLOWED".to_owned(),
                SecretString::new("visible-to-container"),
            ),
            ("DENIED".to_owned(), SecretString::new("must-not-pass")),
        ]),
        extra_hosts: BTreeMap::from([("kantor2".to_owned(), "192.0.2.42".to_owned())]),
        mounts: Vec::new(),
    }
}

#[tokio::test]
async fn docker_secrets_are_env_only_for_executor_command_and_probe() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        output("ok"),
        Err(ProcessError::Cancelled),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|run-42|secure2"),
        output(""),
        output(""),
        output(""),
    ]);
    let mut policy = harness.policy();
    policy.allowed_env.insert("EMPTY".to_owned());
    let mut config = docker_config();
    config.env.insert(
        "ALLOWED".to_owned(),
        SecretString::new("executor-canary-secret"),
    );
    let context = DockerExecutor::prepare(
        config,
        policy,
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .unwrap();
    for step in ["secure1", "secure2"] {
        let result = context
            .run(
                ExecutorCommand {
                    executable: PathBuf::from("/usr/bin/tool"),
                    args: vec![],
                    cwd: harness.project.clone(),
                    env: BTreeMap::from([
                        (
                            OsString::from("ALLOWED"),
                            OsString::from("command-canary-secret"),
                        ),
                        (OsString::from("EMPTY"), OsString::from("")),
                        (
                            OsString::from("DENIED"),
                            OsString::from("denied-canary-secret"),
                        ),
                    ]),
                    timeout: Duration::from_secs(30),
                    sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                    id: ExecutionId::new(step, 1),
                    log: None,
                },
                CancellationToken::new(),
            )
            .await;
        if step == "secure1" {
            result.unwrap();
        } else {
            assert!(matches!(
                result,
                Err(ExecutorError::Process(ProcessError::Cancelled))
            ));
        }
    }
    let requests = port.requests();
    assert!(requests[0].env.is_empty());
    assert_eq!(
        requests[1].env.get(&OsString::from("ALLOWED")),
        Some(&OsString::from("executor-canary-secret"))
    );
    for request in &requests[1..4] {
        let argv = args(request);
        assert!(argv.windows(2).any(|pair| pair == ["--env", "ALLOWED"]));
        for secret in [
            "executor-canary-secret",
            "command-canary-secret",
            "denied-canary-secret",
        ] {
            assert!(!argv.join(" ").contains(secret));
            assert!(!format!("{request:?}").contains(secret));
        }
        assert!(!request.env.contains_key(&OsString::from("DENIED")));
    }
    for request in &requests[2..4] {
        assert_eq!(
            request.env.get(&OsString::from("ALLOWED")),
            Some(&OsString::from("command-canary-secret"))
        );
        assert_eq!(
            request.env.get(&OsString::from("EMPTY")),
            Some(&OsString::from(""))
        );
    }
    for request in &requests[4..] {
        assert!(request.env.is_empty());
    }
}

#[tokio::test]
async fn runner_probe_requires_complete_0112_version_envelope() {
    let harness = Harness::new();
    let base: serde_json::Value = serde_json::from_str(version_json()).unwrap();
    for missing in ["command", "duration_ms", "warnings", "steps"] {
        let mut value = base.clone();
        value.as_object_mut().unwrap().remove(missing);
        let port = RecordingPort::new([output(&value.to_string())]);
        assert!(
            matches!(
                LocalExecutor::prepare(
                    LocalExecutorConfig {
                        env: BTreeMap::new()
                    },
                    harness.policy(),
                    harness.layout(),
                    &port,
                    CancellationToken::new(),
                )
                .await,
                Err(ExecutorError::InvalidVersionEnvelope { .. })
            ),
            "missing {missing}"
        );
        assert_eq!(port.requests().len(), 1);
    }
    for value in [
        serde_json::json!({"ok":true,"command":"version","duration_ms":1,"data":{"name":"v8-runner","version":"0.5.5"},"warnings":[],"steps":[]}),
        serde_json::json!({"ok":false,"command":"version","duration_ms":1,"data":{"name":"v8-runner","version":"0.11.2"},"warnings":[],"steps":[]}),
        serde_json::json!({"ok":true,"command":"version","duration_ms":1,"data":{"name":"wrong","version":"0.11.2"},"warnings":[],"steps":[]}),
    ] {
        let port = RecordingPort::new([output(&value.to_string())]);
        assert!(matches!(
            LocalExecutor::prepare(
                LocalExecutorConfig {
                    env: BTreeMap::new()
                },
                harness.policy(),
                harness.layout(),
                &port,
                CancellationToken::new(),
            )
            .await,
            Err(ExecutorError::InvalidVersionEnvelope { .. })
        ));
        assert_eq!(port.requests().len(), 1);
    }
    let port = RecordingPort::new([output("{\"ok\":")]);
    assert!(matches!(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new()
            },
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await,
        Err(ExecutorError::InvalidVersionEnvelope { .. })
    ));
    let port = RecordingPort::new([Ok(ProcessOutput {
        status: ProcessStatus::Exited(2),
        stdout: CapturedOutput {
            text: version_json().to_owned(),
            truncated: false,
        },
        stderr: CapturedOutput::default(),
        duration: Duration::from_millis(1),
    })]);
    assert!(matches!(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new()
            },
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await,
        Err(ExecutorError::RunnerProbeFailed { .. })
    ));
}

fn args(request: &ProcessRequest) -> Vec<String> {
    let mut arguments = request
        .args
        .iter()
        .map(|value| value.to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    if let Some(index) = arguments.iter().position(|arg| arg == "--config") {
        assert!(Path::new(&arguments[index + 1]).is_absolute());
        arguments.drain(index..index + 2);
    }
    arguments
}

#[tokio::test]
async fn docker_probes_runner_inside_pinned_image() {
    let harness = Harness::new();
    let port = RecordingPort::new([output("sha256:image\n"), output(version_json())]);

    let context = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");

    assert_eq!(context.identity().image_id.as_deref(), Some("sha256:image"));
    assert_eq!(context.identity().version, Version::new(0, 11, 2));
    let requests = port.requests();
    assert_eq!(
        args(&requests[0]),
        [
            "image",
            "inspect",
            "--format",
            "{{.Id}}",
            "registry.example/image:latest"
        ]
    );
    let probe = args(&requests[1]);
    assert_eq!(&probe[..2], ["run", "--rm"]);
    assert!(probe.contains(&"sha256:image".to_owned()));
    assert!(probe.ends_with(&[
        "v8-runner".to_owned(),
        "--json-message".to_owned(),
        "version".to_owned()
    ]));
}

#[tokio::test]
async fn docker_maps_paths_mounts_and_policy_filtered_environment() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        output("command output"),
    ]);
    let mut config = docker_config();
    config.mounts.push(MountRequest {
        source: harness.project.join("src"),
        target: Utf8PathBuf::from("/opt/source"),
        read_only: true,
    });
    let context = DockerExecutor::prepare(
        config,
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");

    assert_eq!(
        context
            .map_path(&harness.project.join("src/module.bsl"))
            .expect("project mapping"),
        Utf8PathBuf::from("/opt/source/module.bsl")
    );
    assert_eq!(
        context
            .map_path(&harness.run_root.join("steps/result.json"))
            .expect("run mapping"),
        Utf8PathBuf::from("/v8-ci-run/steps/result.json")
    );
    let image = context
        .map_locator(&SeedLocator::Image(Utf8PathBuf::from("/opt/base.dt")))
        .expect("image locator");
    assert_eq!(image, Utf8PathBuf::from("/opt/base.dt"));

    let writer = StageLogWriter::open(harness.run_root.join("docker.log"), RedactionSet::default())
        .await
        .unwrap();
    context
        .run(
            ExecutorCommand {
                executable: PathBuf::from("/usr/bin/tool"),
                args: vec![OsString::from("C:\\repo path\\file.txt")],
                cwd: harness.project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(30),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("step yax", 2),
                log: Some(ProcessLogContext {
                    stage_id: "test.stage".to_owned(),
                    process_id: "docker-command".to_owned(),
                    command: "docker run tool".to_owned(),
                    stage: writer.handle(),
                    redactions: RedactionSet::default(),
                }),
            },
            CancellationToken::new(),
        )
        .await
        .expect("Docker command");

    let request = &port.requests()[2];
    assert_eq!(request.log.as_ref().unwrap().process_id, "docker:step-yax");
    assert!(request.log.as_ref().unwrap().command.contains("docker"));
    let run_args = args(request);
    assert!(run_args.windows(2).any(|pair| pair == ["--env", "ALLOWED"]));
    assert_eq!(
        request.env.get(&OsString::from("ALLOWED")),
        Some(&OsString::from("visible-to-container"))
    );
    assert!(
        !run_args
            .iter()
            .any(|arg| arg.contains("visible-to-container"))
    );
    assert!(!run_args.iter().any(|value| value.contains("DENIED")));
    assert!(
        run_args
            .windows(2)
            .any(|pair| pair == ["--add-host", "kantor2:192.0.2.42"])
    );
    assert!(
        run_args
            .windows(2)
            .any(|pair| pair[0] == "--volume" && pair[1].ends_with(":/workspace:ro"))
    );
    assert!(
        run_args
            .windows(2)
            .any(|pair| pair[0] == "--volume" && pair[1].ends_with(":/v8-ci-run:rw"))
    );
    #[cfg(windows)]
    assert!(
        !run_args
            .windows(2)
            .filter(|pair| pair[0] == "--volume")
            .any(|pair| pair[1].starts_with(r"\\?\"))
    );
    assert!(
        request
            .args
            .iter()
            .any(|value| value == "C:\\repo path\\file.txt")
    );
    assert_eq!(
        run_args
            .iter()
            .filter(|value| *value == "sha256:image")
            .count(),
        1
    );
    assert!(format!("{:?}", request.sensitivity).contains("secret_count: 1"));
    writer.finish("succeeded").await.unwrap();
}

#[tokio::test]
async fn docker_maps_continuation_run_root_to_writable_mount_when_project_root_is_same() {
    let harness = Harness::new();
    let port = RecordingPort::new([output("sha256:image"), output(version_json())]);
    let mut layout = harness.layout();
    layout.project_root = layout.run_root.clone();
    let context = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        layout,
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");

    assert_eq!(
        context
            .map_path(&harness.run_root.join("ibcmd-data"))
            .expect("continuation run mapping"),
        Utf8PathBuf::from("/v8-ci-run/ibcmd-data")
    );
}

#[tokio::test]
async fn docker_maps_project_and_nested_command_working_directories() {
    let harness = Harness::new();
    let nested = harness.project.join("src");
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        output("project"),
        output("nested"),
    ]);
    let context = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");

    for (step, cwd) in [("project", harness.project.clone()), ("nested", nested)] {
        context
            .run(
                ExecutorCommand {
                    executable: PathBuf::from("tool"),
                    args: Vec::new(),
                    cwd,
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(1),
                    sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                    id: ExecutionId::new(step, 1),
                    log: None,
                },
                CancellationToken::new(),
            )
            .await
            .expect("Docker command");
    }

    let requests = port.requests();
    for (request, expected) in requests[2..].iter().zip(["/workspace", "/workspace/src"]) {
        let actual = args(request);
        assert!(
            actual
                .windows(2)
                .any(|pair| pair == ["--workdir", expected]),
            "argv: {actual:?}"
        );
    }
}

#[tokio::test]
async fn local_runs_direct_argv_and_maps_host_paths() {
    let harness = Harness::new();
    let port = RecordingPort::new([output(version_json()), output("ok")]);
    let config = LocalExecutorConfig {
        env: BTreeMap::from([
            ("ALLOWED".to_owned(), SecretString::new("allowed-value")),
            ("DENIED".to_owned(), SecretString::new("denied-value")),
        ]),
    };
    let context = LocalExecutor::prepare(
        config,
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("local prepare");
    assert_eq!(
        context.identity(),
        &RunnerIdentity {
            executable: Some(harness.runner.clone()),
            image_id: None,
            version: Version::new(0, 11, 2),
        }
    );
    std::fs::create_dir_all(harness.project.join("src")).unwrap();
    std::fs::write(harness.project.join("src/module.bsl"), "// source").unwrap();
    let mapped = context
        .map_path(&harness.project.join("src/module.bsl"))
        .expect("host path");
    assert_eq!(
        mapped.canonicalize().unwrap(),
        harness
            .project
            .join("src/module.bsl")
            .canonicalize()
            .unwrap()
    );
    #[cfg(windows)]
    assert!(
        !mapped.as_str().starts_with(r"\\?\"),
        "1C paths must not contain a Windows verbatim prefix: {mapped}"
    );

    let stage_path = harness.run_root.join("local.log");
    let writer = StageLogWriter::open(stage_path, RedactionSet::default())
        .await
        .unwrap();
    context
        .run(
            ExecutorCommand {
                executable: harness.runner.clone(),
                args: vec![OsString::from("arg with spaces")],
                cwd: harness.project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(5),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("local", 1),
                log: Some(ProcessLogContext {
                    stage_id: "test.stage".to_owned(),
                    process_id: "local-command".to_owned(),
                    command: "v8-runner arg with spaces".to_owned(),
                    stage: writer.handle(),
                    redactions: RedactionSet::default(),
                }),
            },
            CancellationToken::new(),
        )
        .await
        .expect("local command");
    let request = &port.requests()[1];
    assert_eq!(request.log.as_ref().unwrap().process_id, "local");
    assert!(
        request
            .log
            .as_ref()
            .unwrap()
            .command
            .contains("arg with spaces")
    );
    assert_eq!(request.executable, harness.runner);
    assert_eq!(request.args, [OsString::from("arg with spaces")]);
    assert_eq!(request.env.len(), 1);
    assert_eq!(
        request.env.get(&OsString::from("ALLOWED")),
        Some(&OsString::from("allowed-value"))
    );
    assert!(format!("{:?}", request.sensitivity).contains("secret_count: 1"));
    writer.finish("succeeded").await.unwrap();
}

#[tokio::test]
async fn cancellation_verifies_ownership_then_removes_id_and_confirms_absence() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        Err(ProcessError::Cancelled),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        output(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|run-42|cancel-step",
        ),
        output(""),
        output(""),
        output(""),
    ]);
    let context = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");

    let error = context
        .run(
            ExecutorCommand {
                executable: PathBuf::from("tool"),
                args: Vec::new(),
                cwd: harness.project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(1),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("cancel step", 1),
                log: None,
            },
            CancellationToken::new(),
        )
        .await
        .expect_err("cancelled run");
    assert!(matches!(
        error,
        ExecutorError::Process(ProcessError::Cancelled)
    ));

    let requests = port.requests();
    let cleanup: Vec<_> = requests[3..]
        .iter()
        .map(|request| args(request)[0].clone())
        .collect();
    assert_eq!(cleanup, ["ps", "inspect", "rm", "ps", "ps"]);
}

#[tokio::test]
async fn cleanup_never_targets_container_with_wrong_owner_labels() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        Err(ProcessError::Timeout),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        output(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|other-run|cancel-step",
        ),
    ]);
    let context = DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("Docker prepare");
    let error = context
        .run(
            ExecutorCommand {
                executable: PathBuf::from("tool"),
                args: Vec::new(),
                cwd: harness.project.clone(),
                env: BTreeMap::new(),
                timeout: Duration::from_secs(1),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::new("cancel step", 1),
                log: None,
            },
            CancellationToken::new(),
        )
        .await
        .expect_err("ownership mismatch");
    assert!(matches!(
        error,
        ExecutorError::CleanupAfterFailure { cleanup, .. } if matches!(*cleanup, ExecutorError::ContainerOwnershipMismatch { .. })
    ));
    assert_eq!(port.requests().len(), 5);
}

#[tokio::test]
async fn cancelled_runner_probe_cleans_owned_ephemeral_container() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        Err(ProcessError::Cancelled),
        output("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        output(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa|run-42|runner-probe",
        ),
        output(""),
        output(""),
        output(""),
    ]);
    let error = match DockerExecutor::prepare(
        docker_config(),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    {
        Ok(_) => panic!("cancelled probe unexpectedly succeeded"),
        Err(error) => error,
    };
    assert!(matches!(
        error,
        ExecutorError::Process(ProcessError::Cancelled)
    ));
    let actions: Vec<_> = port.requests()[2..]
        .iter()
        .map(|request| args(request)[0].clone())
        .collect();
    assert_eq!(actions, ["ps", "inspect", "rm", "ps", "ps"]);
}

#[tokio::test]
async fn generic_context_prepare_dispatches_resolved_executor_kind() {
    let harness = Harness::new();
    let port = RecordingPort::new([output(version_json())]);
    let context = ExecutorContext::prepare(
        ExecutorConfig::Local(LocalExecutorConfig {
            env: BTreeMap::new(),
        }),
        harness.policy(),
        harness.layout(),
        &port,
        CancellationToken::new(),
    )
    .await
    .expect("generic local prepare");
    assert!(matches!(context, ExecutorContext::Local(_)));
}

#[tokio::test]
async fn typed_failures_cover_policy_mapping_image_and_version() {
    let harness = Harness::new();
    let outside = harness._temp.path().join("outside");
    std::fs::create_dir(&outside).expect("outside root");
    let mut denied = docker_config();
    denied.mounts.push(MountRequest {
        source: outside.clone(),
        target: Utf8PathBuf::from("/external"),
        read_only: true,
    });
    let port = RecordingPort::new([]);
    assert!(matches!(
        DockerExecutor::prepare(
            denied,
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new()
        )
        .await,
        Err(ExecutorError::MountDenied { .. })
    ));

    let mut overlap = docker_config();
    overlap.mounts.push(MountRequest {
        source: harness.project.join("src"),
        target: Utf8PathBuf::from("/workspace/custom"),
        read_only: true,
    });
    assert!(matches!(
        DockerExecutor::prepare(
            overlap,
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new()
        )
        .await,
        Err(ExecutorError::OverlappingMountTarget { .. })
    ));

    let mut relative_target = docker_config();
    relative_target.mounts.push(MountRequest {
        source: harness.project.join("src"),
        target: Utf8PathBuf::from("relative"),
        read_only: true,
    });
    assert!(matches!(
        DockerExecutor::prepare(
            relative_target,
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new()
        )
        .await,
        Err(ExecutorError::InvalidContainerPath { .. })
    ));

    let bad_version = RecordingPort::new([
        output("sha256:image"),
        output(r#"{"ok":true,"data":{"name":"not-runner","version":"bad"}}"#),
    ]);
    assert!(matches!(
        DockerExecutor::prepare(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &bad_version,
            CancellationToken::new()
        )
        .await,
        Err(ExecutorError::InvalidVersionEnvelope { .. })
    ));

    let local_port = RecordingPort::new([output(version_json())]);
    let context = ExecutorContext::Local(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            harness.policy(),
            harness.layout(),
            &local_port,
            CancellationToken::new(),
        )
        .await
        .expect("local context"),
    );
    assert!(matches!(
        context.map_path(&harness._temp.path().join("unmapped")),
        Err(ExecutorError::PathNotMapped { .. })
    ));
    assert!(matches!(
        context.map_locator(&SeedLocator::Image(Utf8PathBuf::from("/opt/base.dt"))),
        Err(ExecutorError::ImagePathOnLocal)
    ));
}

#[tokio::test]
async fn executor_runtime_probe_returns_prepared_identity_and_checks_image_path() {
    let harness = Harness::new();
    let port = RecordingPort::new([
        output("sha256:image"),
        output(version_json()),
        output("exists"),
    ]);
    let context = ExecutorContext::Docker(
        DockerExecutor::prepare(
            docker_config(),
            harness.policy(),
            harness.layout(),
            &port,
            CancellationToken::new(),
        )
        .await
        .expect("Docker context"),
    );
    let runtime = context.runtime_probe();
    let version = runtime
        .runner_version(
            &ExecutorConfig::Docker(docker_config()),
            CancellationToken::new(),
        )
        .await
        .expect("cached version");
    assert_eq!(version.name, "v8-runner");
    assert_eq!(version.version, Version::new(0, 11, 2));
    assert!(
        runtime
            .image_path_exists(
                &docker_config(),
                Path::new("/opt/base.dt").try_into().expect("UTF-8 path"),
                CancellationToken::new()
            )
            .await
            .expect("image path probe")
    );
}
