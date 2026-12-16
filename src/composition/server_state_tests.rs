use super::{
    BTreeMap, CancellationToken, ExecutorConfig, ExecutorContext, PathBuf, RuntimeServerConnection,
    RuntimeServerOperations, server_runner_state,
};
use crate::config::RedactionSet;
use crate::executor::{ExecutorLayout, RunnerRequirement};
use crate::process::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
};
use std::{
    sync::{Arc, Mutex},
    time::Duration,
};

struct MaintenancePort(tokio::sync::Barrier);

#[async_trait::async_trait]
impl ProcessPort for MaintenancePort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        let project: serde_yaml::Value =
            serde_yaml::from_slice(&std::fs::read(request.cwd.join("effective.yaml")).unwrap())
                .unwrap();
        let state = PathBuf::from(project["localPath"].as_str().unwrap());
        std::fs::create_dir_all(&state).unwrap();
        let lock = state.join(".lock");
        let denied = request.args.iter().any(|arg| arg == "deny");
        if denied {
            std::fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&lock)
                .expect("parallel commands share localPath");
            tokio::time::timeout(Duration::from_secs(5), self.0.wait())
                .await
                .unwrap();
        } else {
            std::fs::remove_file(lock).expect("cleanup must reopen the state of the same base");
        }
        let action = if denied { "deny" } else { "allow" };
        Ok(ProcessOutput {
            status: ProcessStatus::Exited(0),
            stdout: CapturedOutput {
                text: serde_json::json!({
                    "ok": true, "command": format!("sessions {action}"), "duration_ms": 1,
                    "data": {"sessions_denied": denied}, "warnings": [], "steps": []
                })
                .to_string(),
                ..Default::default()
            },
            stderr: Default::default(),
            duration: Duration::ZERO,
        })
    }
}

#[tokio::test]
async fn parallel_server_checks_use_independent_state() {
    let dir = tempfile::tempdir().unwrap();
    let port = MaintenancePort(tokio::sync::Barrier::new(2));
    let cancel = CancellationToken::new();
    let executor = ExecutorContext::prepare_scoped(
        ExecutorConfig::Local(crate::config::LocalExecutorConfig {
            env: BTreeMap::new(),
        }),
        crate::config::HostPolicy::deny_all(),
        ExecutorLayout {
            project_root: dir.path().into(),
            run_root: dir.path().into(),
            docker_executable: "unused-docker".into(),
            runner_executable: "unused-runner".into(),
            run_id: "parallel-state".into(),
        },
        &port,
        cancel.clone(),
        None,
        RunnerRequirement::NotRequired,
    )
    .await
    .unwrap();
    let mut operations = RuntimeServerOperations::new(
        &executor,
        dir.path().into(),
        RedactionSet::default(),
        RuntimeServerConnection {
            server: "srv".into(),
            cluster_host: "srv".into(),
            ras_port: 1545,
        },
        None,
        None,
        Arc::new(Mutex::new(None)),
    );
    operations.designer = dir.path().join("1cv8");
    let (syntax, yaxunit) = tokio::join!(
        operations.modern_session_access("syntax", true, cancel.clone()),
        operations.modern_session_access("yaxunit", true, cancel.clone()),
    );
    syntax.unwrap();
    yaxunit.unwrap();
    operations
        .modern_session_access("Srvr=srv;Ref=syntax", false, cancel.clone())
        .await
        .unwrap();
    operations
        .modern_session_access("Srvr=srv;Ref=yaxunit", false, cancel)
        .await
        .unwrap();
}

#[test]
fn server_state_follows_database_across_commands() {
    let dir = tempfile::tempdir().unwrap();
    let path = |server, reference| server_runner_state(dir.path(), server, reference).unwrap();
    assert_eq!(path("srv", "Тест"), path("SRV", "Srvr=srv;Ref=Тест"));
    assert_ne!(path("srv", "syntax"), path("srv", "yaxunit"));
    assert_ne!(path("srv", "Тест"), path("srv2", "Тест"));

    let syntax = path("srv", "syntax");
    std::fs::create_dir_all(&syntax).unwrap();
    assert_eq!(path("srv", "Srvr=srv;Ref=syntax"), syntax);
}

#[test]
fn legacy_server_state_is_reused_for_recovery() {
    let dir = tempfile::tempdir().unwrap();
    let legacy = dir.path().join("state");
    std::fs::create_dir(&legacy).unwrap();
    assert_eq!(
        server_runner_state(dir.path(), "srv", "syntax").unwrap(),
        legacy
    );
}
