use super::*;
use crate::config::RedactionSet;
use crate::executor::{ExecutorLayout, RunnerRequirement};
use crate::process::{CapturedOutput, ProcessOutput, ProcessPort, ProcessRequest};
use std::collections::VecDeque;

struct RestorePort {
    outputs: Mutex<VecDeque<Result<ProcessOutput, ProcessError>>>,
    calls: Mutex<Vec<Vec<OsString>>>,
}

#[async_trait]
impl ProcessPort for RestorePort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        self.calls.lock().unwrap().push(request.args);
        self.outputs
            .lock()
            .unwrap()
            .pop_front()
            .expect("unexpected restore")
    }
}

fn output(
    status: ProcessStatus,
    stdout: &str,
    stderr: &str,
) -> Result<ProcessOutput, ProcessError> {
    Ok(ProcessOutput {
        status,
        stdout: CapturedOutput {
            text: stdout.into(),
            truncated: false,
        },
        stderr: CapturedOutput {
            text: stderr.into(),
            truncated: false,
        },
        duration: Duration::from_millis(1),
    })
}

async fn restore(
    outputs: Vec<Result<ProcessOutput, ProcessError>>,
) -> (Result<(), ServerOperationError>, Vec<Vec<OsString>>) {
    invoke(outputs, None).await
}

async fn invoke(
    outputs: Vec<Result<ProcessOutput, ProcessError>>,
    operation: Option<&'static str>,
) -> (Result<(), ServerOperationError>, Vec<Vec<OsString>>) {
    let temp = tempfile::tempdir().unwrap();
    let seed = temp.path().join("seed.dt");
    std::fs::write(&seed, b"fixture").unwrap();
    let port = RestorePort {
        outputs: Mutex::new(outputs.into()),
        calls: Mutex::new(vec![]),
    };
    let executor = ExecutorContext::prepare_scoped(
        ExecutorConfig::Local(crate::config::LocalExecutorConfig {
            env: BTreeMap::new(),
        }),
        crate::config::HostPolicy::deny_all(),
        ExecutorLayout {
            project_root: temp.path().into(),
            run_root: temp.path().into(),
            docker_executable: "unused".into(),
            runner_executable: "unused".into(),
            run_id: "restore-fixture".into(),
        },
        &port,
        CancellationToken::new(),
        None,
        RunnerRequirement::NotRequired,
    )
    .await
    .unwrap();
    let mut operations = RuntimeServerOperations::new(
        &executor,
        temp.path().into(),
        RedactionSet::default(),
        RuntimeServerConnection {
            server: "kantor2".into(),
            cluster_host: "kantor2".into(),
            ras_port: 1545,
        },
        None,
        Some(AssignedCredentials {
            user: "fixture-user".into(),
            password: Some("fixture-secret".into()),
        }),
        Arc::new(Mutex::new(None)),
    );
    operations.designer = if cfg!(windows) { "cmd.exe" } else { "sh" }.into();
    let result = if let Some(operation) = operation {
        operations
            .command(
                operation,
                operations.designer.clone(),
                vec![],
                CancellationToken::new(),
            )
            .await
            .map(|_| ())
    } else {
        operations
            .restore(
                "Srvr=kantor2;Ref=otus_jenkins_example_ci_va",
                &SeedLocator::Host(seed),
                CancellationToken::new(),
            )
            .await
    };
    let calls = port.calls.into_inner().unwrap();
    (result, calls)
}

#[tokio::test]
async fn restore_corruption_skips_credential_fallback() {
    for (stdout, stderr) in [
        (
            include_str!("../../tests/fixtures/runner/server-restore-corrupted-ru.txt"),
            "",
        ),
        (
            "",
            "\u{feff}runner: server-restore\r\nИнформационная база разрушена\r\nfixture-secret",
        ),
    ] {
        let (result, calls) = restore(vec![
            output(ProcessStatus::Exited(1), stdout, stderr),
            output(ProcessStatus::Exited(1), stdout, stderr),
        ])
        .await;
        assert_eq!(
            calls.len(),
            1,
            "confirmed corruption must not restore without credentials"
        );
        let error = result.unwrap_err();
        assert!(error.to_string().contains("server.infobase.corrupted"));
        assert!(!error.to_string().contains("fixture-secret"));
        let ServerOperationError::InfobaseCorrupted { failure } = error else {
            panic!("typed corruption required")
        };
        assert_eq!(failure.server, "kantor2");
        assert_eq!(failure.reference, "otus_jenkins_example_ci_va");
        assert_eq!(failure.exit_code, 1);
        assert_eq!(failure.operation, "server-restore");
    }
}

#[tokio::test]
async fn restore_corruption_on_fallback_keeps_primary_and_platform_diagnostics() {
    let (result, calls) = restore(vec![
        output(
            ProcessStatus::Exited(1),
            "",
            "authentication failed: fixture-secret",
        ),
        output(
            ProcessStatus::Exited(1),
            "Информационная база разрушена",
            "",
        ),
    ])
    .await;
    assert_eq!(calls.len(), 2);
    let error = result.unwrap_err().to_string();
    assert!(error.contains("server.infobase.corrupted"));
    assert!(error.contains("authentication failed"));
    assert!(error.contains("Информационная база разрушена"));
    assert!(!error.contains("fixture-secret"));
}

#[tokio::test]
async fn restore_corruption_does_not_replace_success_auth_fallback_or_process_errors() {
    let (result, calls) = restore(vec![output(
        ProcessStatus::Exited(0),
        "Информационная база разрушена",
        "",
    )])
    .await;
    assert!(result.is_ok());
    assert_eq!(calls.len(), 1);
    for status in [
        ProcessStatus::Exited(1),
        ProcessStatus::Signaled(9),
        ProcessStatus::Unknown,
    ] {
        let text = if status == ProcessStatus::Exited(1) {
            "authentication failed"
        } else {
            "Информационная база разрушена"
        };
        let (result, calls) = restore(vec![
            output(status, text, ""),
            output(ProcessStatus::Exited(0), "", ""),
        ])
        .await;
        assert!(result.is_ok());
        assert_eq!(calls.len(), 2);
    }
    for error in [ProcessError::Timeout, ProcessError::Cancelled] {
        let (result, _) = restore(vec![Err(error), output(ProcessStatus::Exited(0), "", "")]).await;
        assert!(
            !result
                .as_ref()
                .err()
                .is_some_and(|error| error.to_string().contains("server.infobase.corrupted"))
        );
    }
}

#[tokio::test]
async fn restore_corruption_does_not_classify_other_operations_or_similar_text() {
    let (result, calls) = invoke(
        vec![output(
            ProcessStatus::Exited(1),
            "Информационная база разрушена",
            "",
        )],
        Some("server-dump"),
    )
    .await;
    assert_eq!(calls.len(), 1);
    assert!(matches!(result, Err(ServerOperationError::Failed { .. })));
    let (result, calls) = restore(vec![
        output(
            ProcessStatus::Exited(1),
            "Информационная база не разрушена",
            "",
        ),
        output(ProcessStatus::Exited(0), "", ""),
    ])
    .await;
    assert!(result.is_ok());
    assert_eq!(calls.len(), 2);
}
