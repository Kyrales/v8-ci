use async_trait::async_trait;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fs;
use std::path::Path;
use std::path::PathBuf;
use std::process::Command;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio_util::sync::CancellationToken;
use v8_ci::config::{
    Credentials, DatabaseAssignments, HostPolicy, InfobaseSource, LocalExecutorConfig, LockConfig,
    LockMode, RedactionSet, SecretString, SeedLocator,
};
use v8_ci::executor::{ExecutorContext, ExecutorLayout, LocalExecutor};
use v8_ci::infobase::lock::{self, DatabaseLockKey, LockOwner};
use v8_ci::infobase::server::{
    RefProbe, ServerOperationError, ServerOperations, ServerProvider, ServerProviderConfig,
    ServerProviderError,
};
use v8_ci::infobase::{InfobaseProvider, PreparedInfobase};
use v8_ci::process::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
};
use v8_ci::run_store::{RunStore, ServerBarrierPhase};
use v8_ci::steps::test::{TestOutcome, TestRequest, TestStep, TestStepExecutor};

#[derive(Default)]
struct FakeServer {
    trace: Mutex<Vec<String>>,
    protected: Mutex<bool>,
    probe_reference: Mutex<Option<String>>,
    sessions: Mutex<VecDeque<usize>>,
    fail_once: Mutex<Option<String>>,
    failures: Mutex<BTreeSet<String>>,
    cancel_on: Mutex<Option<String>>,
    restore_barrier: Mutex<Option<Arc<tokio::sync::Barrier>>>,
    restore_references: Mutex<Vec<String>>,
    fail_restore_refs: Mutex<BTreeSet<String>>,
    uncertain_restore_refs: Mutex<BTreeSet<String>>,
    corrupt_restore_refs: Mutex<BTreeSet<String>>,
}

#[async_trait]
impl ServerOperations for FakeServer {
    fn lifecycle_event(&self, event: &'static str) {
        self.push(event);
    }

    async fn probe_ref(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<RefProbe, ServerOperationError> {
        self.action("probe-ref", &cancellation)?;
        Ok(RefProbe {
            reference: self
                .probe_reference
                .lock()
                .unwrap()
                .clone()
                .unwrap_or_else(|| reference.to_owned()),
            protected: *self.protected.lock().unwrap(),
        })
    }

    async fn deny_sessions(
        &self,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.action("deny-sessions", &_cancellation)?;
        Ok(())
    }

    async fn terminate_sessions(
        &self,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.action("terminate", &_cancellation)?;
        Ok(())
    }

    async fn active_sessions(
        &self,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<usize, ServerOperationError> {
        self.action("verify", &_cancellation)?;
        Ok(self.sessions.lock().unwrap().pop_front().unwrap_or(0))
    }

    async fn allow_sessions(&self, _reference: &str) -> Result<(), ServerOperationError> {
        self.action("allow-sessions", &CancellationToken::new())?;
        Ok(())
    }

    async fn restore(
        &self,
        reference: &str,
        _dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.restore_references
            .lock()
            .unwrap()
            .push(reference.to_owned());
        let barrier = self.restore_barrier.lock().unwrap().clone();
        if let Some(barrier) = barrier {
            barrier.wait().await;
        }
        self.action("restore", &cancellation)?;
        if self
            .corrupt_restore_refs
            .lock()
            .unwrap()
            .contains(reference)
        {
            return Err(ServerOperationError::InfobaseCorrupted {
                failure: v8_ci::infobase::InfobaseCorruption {
                    server: "host".into(),
                    reference: "prepare".into(),
                    operation: "server-restore",
                    exit_code: 1,
                    diagnostic: "Информационная база разрушена".into(),
                },
            });
        }
        if self
            .uncertain_restore_refs
            .lock()
            .unwrap()
            .contains(reference)
        {
            return Err(ServerOperationError::Uncertain {
                message: "restore process did not stop".into(),
            });
        }
        if self.fail_restore_refs.lock().unwrap().contains(reference) {
            return Err(ServerOperationError::Failed {
                message: "group restore failed".into(),
            });
        }
        Ok(())
    }

    async fn dump(
        &self,
        _reference: &str,
        destination: &Path,
        _cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.action("dump", &_cancellation)?;
        fs::create_dir_all(destination.parent().unwrap()).unwrap();
        fs::write(destination, b"prepared dump").unwrap();
        Ok(())
    }

    async fn export_cf(
        &self,
        _reference: &str,
        destination: &Path,
        _cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.action("export-cf", &_cancellation)?;
        fs::create_dir_all(destination.parent().unwrap()).unwrap();
        fs::write(destination, b"server cf").unwrap();
        Ok(())
    }

    async fn export_cfe(
        &self,
        reference: &str,
        destination: &Path,
        extension: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.action("export-cfe", &cancellation)?;
        fs::write(destination, format!("{reference}|{extension}")).unwrap();
        Ok(())
    }
}

impl FakeServer {
    fn push(&self, value: &str) {
        self.trace.lock().unwrap().push(value.to_owned());
    }

    fn trace(&self) -> Vec<String> {
        self.trace.lock().unwrap().clone()
    }

    fn clear_trace(&self) {
        self.trace.lock().unwrap().clear();
    }

    fn action(
        &self,
        value: &str,
        cancellation: &CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.push(value);
        if self.cancel_on.lock().unwrap().as_deref() == Some(value) {
            cancellation.cancel();
        }
        let mut fail = self.fail_once.lock().unwrap();
        if fail.as_deref() == Some(value) {
            fail.take();
            return Err(ServerOperationError::Failed {
                message: format!("injected {value} failure"),
            });
        }
        if self.failures.lock().unwrap().remove(value) {
            return Err(ServerOperationError::Failed {
                message: format!("injected {value} failure"),
            });
        }
        Ok(())
    }
}

#[test]
fn lock_key_is_normalized_and_collision_safe() {
    let first = DatabaseLockKey::new(" HOST.Example:1545 ", "ci/prepare").unwrap();
    let normalized = DatabaseLockKey::new("host.example:1545", "ci/prepare").unwrap();
    let collision = DatabaseLockKey::new("host.example:1545/ci", "prepare").unwrap();

    assert_eq!(first, normalized);
    assert_ne!(first, collision);
    assert!(
        first
            .file_name()
            .chars()
            .all(|value| value.is_ascii_hexdigit())
    );
}

#[tokio::test]
async fn server_prepare_is_locked_quiesced_dumped_and_consumers_are_isolated() {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();

    let staged = provider
        .stage(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    operations.push("build");
    operations.push("migrate");
    let prepared = provider
        .publish_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let yax = provider
        .materialize_for_test(
            &mut store,
            &prepared,
            "yaxunit/attempt-1",
            CancellationToken::new(),
        )
        .await
        .unwrap();

    assert_eq!(
        server_ref(&prepared),
        "Srvr=host.example:1545;Ref=ci_prepare"
    );
    assert_eq!(server_ref(&yax), "Srvr=host.example:1545;Ref=ci_yaxunit");
    assert_eq!(
        operations.trace(),
        [
            "lock",
            "probe-ref",
            "deny-sessions",
            "terminate",
            "verify",
            "restore",
            "allow-sessions",
            "build",
            "migrate",
            "deny-sessions",
            "terminate",
            "verify",
            "dump",
            "allow-sessions",
            "lock",
            "probe-ref",
            "deny-sessions",
            "terminate",
            "verify",
            "restore",
            "allow-sessions",
        ]
    );
    assert!(store.root().join("prepared/prepared.dt").is_file());
    drop(yax);
    drop(prepared);
    assert_eq!(&operations.trace()[21..], ["unlock", "unlock"]);
}

#[tokio::test]
async fn server_cf_exports_exact_prepared_ref_and_restores_durable_barrier() {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let destination = store.root().join("staging/cf/server-release.cf");

    provider
        .export_prepared_cf(
            &mut store,
            &prepared,
            &destination,
            CancellationToken::new(),
        )
        .await
        .unwrap();

    assert_eq!(fs::read(&destination).unwrap(), b"server cf");
    assert_eq!(
        &operations.trace()[operations.trace().len() - 5..],
        [
            "deny-sessions",
            "terminate",
            "verify",
            "export-cf",
            "allow-sessions"
        ]
    );
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(store.root().join("run.json")).unwrap()).unwrap();
    assert!(record.get("server_barrier").is_none());

    let destination = store.root().join("staging/cfe/server-extension.cfe");
    provider
        .export_prepared_cfe(
            &mut store,
            &prepared,
            &destination,
            "Колонтитулы",
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert_eq!(
        fs::read_to_string(destination).unwrap(),
        "Srvr=host.example:1545;Ref=ci_prepare|Колонтитулы"
    );
    assert_eq!(
        &operations.trace()[operations.trace().len() - 5..],
        [
            "deny-sessions",
            "terminate",
            "verify",
            "export-cfe",
            "allow-sessions"
        ]
    );
    assert!(store.server_barrier().is_none());
}

#[tokio::test]
async fn resumed_server_cf_reuses_the_barrier_destination_and_does_not_repeat_export() {
    for exported in [false, true] {
        let temp = tempfile::tempdir().unwrap();
        let lock_root = temp.path().join("locks");
        prepare_shared_dir(&lock_root);
        let seed = temp.path().join("seed.dt");
        fs::write(&seed, b"seed").unwrap();
        let operations = Arc::new(FakeServer::default());
        let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let staged = provider
            .restore_prepare(
                &mut store,
                &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
                CancellationToken::new(),
            )
            .await
            .unwrap();
        let prepared = provider
            .snapshot_prepared(&mut store, staged, CancellationToken::new())
            .await
            .unwrap();
        let destination = store.root().join("staging/cf/resumed/release.cf");
        store
            .begin_server_barrier(server_ref(&prepared), &destination)
            .unwrap();
        store
            .advance_server_barrier(ServerBarrierPhase::Denied)
            .unwrap();
        if exported {
            store
                .advance_server_barrier(ServerBarrierPhase::Quiesced)
                .unwrap();
            fs::create_dir_all(destination.parent().unwrap()).unwrap();
            fs::write(&destination, b"already exported").unwrap();
            store
                .advance_server_barrier(ServerBarrierPhase::Exported)
                .unwrap();
        }
        operations.clear_trace();

        provider
            .export_prepared_cf(
                &mut store,
                &prepared,
                &destination,
                CancellationToken::new(),
            )
            .await
            .unwrap();

        let trace = operations.trace();
        assert_eq!(trace.first().map(String::as_str), Some("allow-sessions"));
        assert_eq!(
            trace
                .iter()
                .filter(|event| event.as_str() == "export-cf")
                .count(),
            usize::from(!exported)
        );
        assert!(store.server_barrier().is_none());
        assert_eq!(
            fs::read(&destination).unwrap(),
            if exported {
                b"already exported".as_slice()
            } else {
                b"server cf".as_slice()
            }
        );
    }
}

#[cfg(feature = "acceptance-fault-injection")]
#[tokio::test]
async fn acceptance_hook_runs_only_during_export_and_cleanup_allows_sessions() {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let control = temp.path().join("acceptance-control");
    let run_id = store
        .root()
        .file_name()
        .unwrap()
        .to_str()
        .unwrap()
        .to_owned();
    let run_root = control.join(&run_id);
    fs::create_dir_all(&run_root).unwrap();
    fs::write(run_root.join("intent.release"), b"release\n").unwrap();
    // SAFETY: this test is the only process using these private acceptance variables.
    unsafe {
        std::env::set_var("V8_CI_ACCEPTANCE_CONTROL_ROOT", &control);
        std::env::set_var("V8_CI_ACCEPTANCE_PAUSE_AFTER_SERVER_BARRIER", "intent");
        std::env::set_var("V8_CI_ACCEPTANCE_RUN_ID", &run_id);
    }
    let destination = store.root().join("staging/cf/acceptance.cf");
    let result = provider
        .export_prepared_cf(
            &mut store,
            &prepared,
            &destination,
            CancellationToken::new(),
        )
        .await;
    // SAFETY: restore the process environment after the isolated test.
    unsafe {
        std::env::remove_var("V8_CI_ACCEPTANCE_CONTROL_ROOT");
        std::env::remove_var("V8_CI_ACCEPTANCE_PAUSE_AFTER_SERVER_BARRIER");
        std::env::remove_var("V8_CI_ACCEPTANCE_RUN_ID");
    }
    result.unwrap();
    assert!(run_root.join("intent.paused").is_file());
    assert!(operations.trace().contains(&"allow-sessions".to_owned()));
}

#[tokio::test]
async fn restart_reconciles_every_durable_server_barrier_phase_without_export() {
    for phases in [
        vec![],
        vec![ServerBarrierPhase::Denied],
        vec![ServerBarrierPhase::Denied, ServerBarrierPhase::Quiesced],
        vec![
            ServerBarrierPhase::Denied,
            ServerBarrierPhase::Quiesced,
            ServerBarrierPhase::Exported,
        ],
    ] {
        let temp = tempfile::tempdir().unwrap();
        let lock_root = temp.path().join("locks");
        prepare_shared_dir(&lock_root);
        let operations = Arc::new(FakeServer::default());
        let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let destination = store.root().join("staging/cf/release.cf");
        store
            .begin_server_barrier("Srvr=host.example:1545;Ref=ci_prepare", &destination)
            .unwrap();
        for phase in phases {
            store.advance_server_barrier(phase).unwrap();
        }

        provider.reconcile_server_barrier(&mut store).await.unwrap();

        assert!(store.server_barrier().is_none());
        assert_eq!(operations.trace(), ["allow-sessions"]);
        assert!(!operations.trace().contains(&"export-cf".to_owned()));
    }
}

#[test]
fn server_provider_accepts_a_plan_with_only_a_syntax_database() {
    let temp = tempfile::tempdir().unwrap();
    let settings = || {
        let mut settings = config(temp.path());
        settings.locks.mode = LockMode::Local;
        settings.assignments = DatabaseAssignments {
            syntax: Some("ci_syntax".to_owned()),
            ..DatabaseAssignments::default()
        };
        settings
    };
    let operations = Arc::new(FakeServer::default());
    assert!(matches!(
        ServerProvider::new(settings(), operations.clone()),
        Err(ServerProviderError::InvalidAssignment)
    ));
    let provider = ServerProvider::new_borrowed(settings(), operations.clone(), true).unwrap();
    provider.validate().unwrap();
    let mut invalid = settings();
    invalid.cluster_endpoint.clear();
    assert!(ServerProvider::new_borrowed(invalid, operations, true).is_err());
}

#[test]
fn validation_rejects_assignment_collision_and_unverified_shared_locking() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    prepare_shared_dir(&root);
    let operations = Arc::new(FakeServer::default());

    let mut csv_collision = config(&root);
    csv_collision.assignments.va = format!(
        "va_first, {}",
        csv_collision.assignments.prepare.to_uppercase()
    );
    assert!(matches!(
        ServerProvider::new(csv_collision, operations.clone()),
        Err(ServerProviderError::AssignmentCollision)
    ));

    let mut collision = config(&root);
    collision.assignments.va = collision.assignments.yaxunit.clone();
    assert!(matches!(
        ServerProvider::new(collision, operations.clone()),
        Err(ServerProviderError::AssignmentCollision)
    ));

    let mut unattested = config(&root);
    unattested.shared_lock_semantics_attested = false;
    assert!(matches!(
        ServerProvider::new(unattested, operations),
        Err(ServerProviderError::UnverifiedSharedSemantics)
    ));
}

#[tokio::test]
async fn local_lock_mode_is_single_host_and_uses_run_diagnostics_root() {
    let temp = tempfile::tempdir().unwrap();
    let configured = temp.path().join("must-not-be-used");
    let mut local = config(&temp.path().join("unused-shared-root"));
    local.locks.mode = LockMode::Local;
    local.locks.root = configured.clone();
    local.shared_lock_semantics_attested = false;
    local.policy.approved_shared_lock_roots.clear();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(local, operations).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();

    assert!(store.root().join("diagnostics/server-locks").is_dir());
    assert!(!configured.exists());
    drop(staged);
}

#[test]
fn database_lock_excludes_a_competing_owner_until_release() {
    let temp = tempfile::tempdir().unwrap();
    let key = DatabaseLockKey::new("host:1545", "ci_prepare").unwrap();
    let first = lock::acquire(
        temp.path(),
        &key,
        &LockOwner {
            run_id: "one".to_owned(),
            host: "host-a".to_owned(),
        },
        Duration::from_millis(20),
    )
    .unwrap();
    let owner: serde_json::Value = serde_json::from_slice(
        &fs::read(temp.path().join(format!("{}.owner.json", key.file_name()))).unwrap(),
    )
    .unwrap();
    assert_eq!(owner["run_id"], "one");
    assert_eq!(owner["host"], "host-a");
    assert!(owner["pid"].as_u64().is_some());
    assert!(owner["timestamp"].as_u64().is_some());
    assert!(matches!(
        lock::acquire(
            temp.path(),
            &key,
            &LockOwner {
                run_id: "two".to_owned(),
                host: "host-b".to_owned(),
            },
            Duration::from_millis(20),
        ),
        Err(lock::LockError::Timeout { .. })
    ));
    drop(first);
    assert!(
        lock::acquire(
            temp.path(),
            &key,
            &LockOwner {
                run_id: "two".to_owned(),
                host: "host-b".to_owned(),
            },
            Duration::from_millis(20),
        )
        .is_ok()
    );
}

#[test]
fn database_lock_is_exclusive_across_processes() {
    let temp = tempfile::tempdir().unwrap();
    let ready = temp.path().join("ready");
    let mut child = Command::new(std::env::current_exe().unwrap())
        .args(["--exact", "database_lock_child_helper", "--nocapture"])
        .env("V8_CI_LOCK_TEST_ROOT", temp.path())
        .env("V8_CI_LOCK_TEST_READY", &ready)
        .spawn()
        .unwrap();
    let started = Instant::now();
    while !ready.is_file() && started.elapsed() < Duration::from_secs(2) {
        std::thread::sleep(Duration::from_millis(5));
    }
    assert!(ready.is_file(), "child did not acquire lock");
    let key = DatabaseLockKey::new("host:1545", "cross-process").unwrap();
    assert!(matches!(
        lock::acquire(
            temp.path(),
            &key,
            &LockOwner {
                run_id: "parent".to_owned(),
                host: "parent".to_owned(),
            },
            Duration::from_millis(30),
        ),
        Err(lock::LockError::Timeout { .. })
    ));
    assert!(child.wait().unwrap().success());
}

#[test]
fn database_lock_child_helper() {
    let Some(root) = std::env::var_os("V8_CI_LOCK_TEST_ROOT") else {
        return;
    };
    let ready = PathBuf::from(std::env::var_os("V8_CI_LOCK_TEST_READY").unwrap());
    let key = DatabaseLockKey::new("host:1545", "cross-process").unwrap();
    let _lease = lock::acquire(
        Path::new(&root),
        &key,
        &LockOwner {
            run_id: "child".to_owned(),
            host: "child".to_owned(),
        },
        Duration::from_millis(100),
    )
    .unwrap();
    fs::write(ready, b"ready").unwrap();
    std::thread::sleep(Duration::from_millis(250));
}

#[tokio::test]
async fn protected_and_missing_refs_are_typed_prerequisite_failures() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    prepare_shared_dir(&root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let source = InfobaseSource::DumpDt(SeedLocator::Host(seed));

    let protected = Arc::new(FakeServer::default());
    *protected.protected.lock().unwrap() = true;
    let provider = ServerProvider::new(config(&root), protected).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    assert!(matches!(
        provider
            .restore_prepare(&mut store, &source, CancellationToken::new())
            .await,
        Err(ServerProviderError::ClusterAuthRequired)
    ));

    let missing = Arc::new(FakeServer::default());
    *missing.probe_reference.lock().unwrap() = Some("different-ref".to_owned());
    let mut authenticated = config(&root);
    authenticated.cluster_auth = Some(Credentials {
        user: "cluster-admin".to_owned(),
        password: SecretString::new("secret"),
    });
    let provider = ServerProvider::new(authenticated, missing).unwrap();
    assert!(matches!(
        provider
            .restore_prepare(&mut store, &source, CancellationToken::new())
            .await,
        Err(ServerProviderError::MissingRef(_))
    ));

    let protected = Arc::new(FakeServer::default());
    *protected.protected.lock().unwrap() = true;
    let mut authenticated = config(&root);
    authenticated.cluster_auth = Some(Credentials {
        user: "cluster-admin".to_owned(),
        password: SecretString::new("secret"),
    });
    let provider = ServerProvider::new(authenticated, protected).unwrap();
    assert!(
        provider
            .restore_prepare(&mut store, &source, CancellationToken::new())
            .await
            .is_ok()
    );
}

#[tokio::test]
async fn restore_stale_dump_activity_and_cancellation_leave_dirty_and_allow_sessions() {
    for failure in ["restore", "stale-restore", "dump", "pre-dump", "cancel"] {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("locks");
        prepare_shared_dir(&root);
        let seed = temp.path().join("seed.dt");
        fs::write(&seed, b"seed").unwrap();
        let source = InfobaseSource::DumpDt(SeedLocator::Host(seed));
        let operations = Arc::new(FakeServer::default());
        match failure {
            "restore" => *operations.fail_once.lock().unwrap() = Some("restore".to_owned()),
            "stale-restore" => operations.sessions.lock().unwrap().push_back(1),
            "dump" => *operations.fail_once.lock().unwrap() = Some("dump".to_owned()),
            "pre-dump" => operations.sessions.lock().unwrap().extend([0, 1]),
            "cancel" => *operations.cancel_on.lock().unwrap() = Some("deny-sessions".to_owned()),
            _ => unreachable!(),
        }
        let provider = ServerProvider::new(config(&root), operations.clone()).unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let staged = provider
            .restore_prepare(&mut store, &source, CancellationToken::new())
            .await;
        let failed = if matches!(failure, "dump" | "pre-dump") {
            match staged {
                Ok(staged) => provider
                    .snapshot_prepared(&mut store, staged, CancellationToken::new())
                    .await
                    .is_err(),
                Err(_) => false,
            }
        } else {
            staged.is_err()
        };
        assert!(failed, "{failure} must fail");
        let key = DatabaseLockKey::new("host.example:1545", "ci_prepare").unwrap();
        assert!(root.join(format!("{}.dirty", key.file_name())).is_file());
        let trace = operations.trace();
        if trace.contains(&"deny-sessions".to_owned()) {
            assert!(trace.contains(&"allow-sessions".to_owned()));
        }
        assert!(!store.root().join("prepared/prepared.dt").exists());
    }
}

#[tokio::test]
async fn session_barrier_retains_primary_and_allow_sessions_failures() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    prepare_shared_dir(&root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    operations
        .failures
        .lock()
        .unwrap()
        .extend(["restore".to_owned(), "allow-sessions".to_owned()]);
    let provider = ServerProvider::new(config(&root), operations).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();

    let error = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .expect_err("both barrier failures must be retained");
    let ServerProviderError::SessionBarrier { primary, cleanup } = error else {
        panic!("expected typed combined barrier error");
    };
    assert!(primary.to_string().contains("injected restore failure"));
    assert!(
        cleanup
            .to_string()
            .contains("injected allow-sessions failure")
    );
    assert!(store.server_barrier().is_some());
}

#[tokio::test]
async fn server_provider_corruption_survives_session_barrier() {
    for cleanup_fails in [false, true] {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("locks");
        prepare_shared_dir(&root);
        let seed = temp.path().join("seed.dt");
        fs::write(&seed, b"seed").unwrap();
        let operations = Arc::new(FakeServer::default());
        operations
            .corrupt_restore_refs
            .lock()
            .unwrap()
            .insert("Srvr=host.example:1545;Ref=ci_prepare".into());
        if cleanup_fails {
            operations
                .failures
                .lock()
                .unwrap()
                .insert("allow-sessions".into());
        }
        let provider = ServerProvider::new(config(&root), operations.clone()).unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let error = provider
            .stage(
                &mut store,
                &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
                CancellationToken::new(),
            )
            .await
            .unwrap_err();
        let corruption = error
            .corruption()
            .expect("typed primary reason must survive provider conversion");
        assert_eq!(corruption.exit_code, 1);
        assert_eq!(corruption.reference, "prepare");
        assert!(error.to_string().contains("Информационная база разрушена"));
        assert_eq!(
            error.to_string().contains("allow-sessions failure"),
            cleanup_fails
        );
        assert_eq!(store.server_barrier().is_some(), cleanup_fails);
        assert!(
            operations
                .trace()
                .iter()
                .any(|event| event == "allow-sessions")
        );
        let lease = lock::acquire(
            &root,
            &DatabaseLockKey::new("host.example:1545", "ci_prepare").unwrap(),
            &LockOwner {
                run_id: "probe".into(),
                host: "test".into(),
            },
            Duration::from_secs(1),
        )
        .unwrap();
        assert!(lease.is_dirty().unwrap());
    }
}

#[tokio::test]
async fn successful_consumer_restore_recovers_and_clears_a_dirty_marker() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    prepare_shared_dir(&root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&root), operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    *operations.fail_once.lock().unwrap() = Some("restore".to_owned());
    assert!(
        provider
            .restore_consumer(
                &mut store,
                &prepared,
                "yaxunit/attempt-1",
                CancellationToken::new(),
            )
            .await
            .is_err()
    );
    let key = DatabaseLockKey::new("host.example:1545", "ci_yaxunit").unwrap();
    let marker = root.join(format!("{}.dirty", key.file_name()));
    assert!(marker.is_file());
    let restored = provider
        .restore_consumer(
            &mut store,
            &prepared,
            "yaxunit/attempt-2",
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert!(!marker.exists());
    drop(restored);
}

#[tokio::test]
async fn multiple_va_groups_restore_their_assigned_server_databases() {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let mut server_config = config(&lock_root);
    server_config.assignments.va = "ci_va_one,ci_va_two".into();
    let provider = ServerProvider::new(server_config, operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();

    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut access = shared.access();
    let first = provider
        .materialize_for_test_shared(
            &mut access,
            &prepared,
            "v8.test.va.1/attempt-1",
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let second = provider
        .materialize_for_test_shared(
            &mut access,
            &prepared,
            "v8.test.va.2/attempt-1",
            CancellationToken::new(),
        )
        .await
        .unwrap();

    assert_eq!(server_ref(&first), "Srvr=host.example:1545;Ref=ci_va_one");
    assert_eq!(server_ref(&second), "Srvr=host.example:1545;Ref=ci_va_two");
}

#[tokio::test]
async fn common_test_executor_runs_yaxunit_on_a_prepared_server_infobase() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    let project = temp.path().join("project");
    prepare_shared_dir(&root);
    fs::create_dir_all(&project).unwrap();
    fs::write(
        project.join("v8project.yaml"),
        "basePath: .\nworkPath: old\ninfobase:\n  connection: File=old\n",
    )
    .unwrap();
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&root), operations).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let runner = temp.path().join("v8-runner.exe");
    fs::write(&runner, []).unwrap();
    let port = FakeProcess::new();
    let context = ExecutorContext::Local(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            HostPolicy {
                sonar_mounts: Vec::new(),
                allowed_env: BTreeSet::new(),
                mount_roots: vec![project.clone()],
                approved_shared_lock_roots: BTreeSet::new(),
                allure_recovery: None,
                continuation: Default::default(),
            },
            ExecutorLayout {
                project_root: project.clone(),
                run_root: store.root().to_path_buf(),
                docker_executable: runner.clone(),
                runner_executable: runner,
                run_id: "run-1".to_owned(),
            },
            &port,
            CancellationToken::new(),
        )
        .await
        .unwrap(),
    );

    let result = TestStepExecutor::new(&provider, &context, RedactionSet::default())
        .execute(
            &mut store,
            TestRequest {
                selection: None,
                id: "yaxunit",
                attempt: 1,
                step: TestStep::Yaxunit,
                prepared: &prepared,
                primary_config: project.join("v8project.yaml"),
                credentials: None,
                dbms: Some(v8_ci::runner::AssignedDbms {
                    kind: "PostgreSQL".to_owned(),
                    server: "postgresql".to_owned(),
                    user: "pg1cv8".to_owned(),
                    password: v8_ci::config::SecretString::new("db-secret"),
                }),
            },
            CancellationToken::new(),
        )
        .await;

    assert_eq!(result.outcome, TestOutcome::Succeeded);
    let PreparedInfobase::Server(materialized) = result.materialized.unwrap() else {
        panic!("server expected")
    };
    assert_eq!(materialized.database_name(), "ci_yaxunit");
}

struct FakeProcess {
    results: Mutex<VecDeque<Result<ProcessOutput, ProcessError>>>,
}

impl FakeProcess {
    fn new() -> Self {
        Self {
            results: Mutex::new(VecDeque::from([
                Ok(output(include_str!("fixtures/runner/version-ok.json"))),
                Ok(output(include_str!("fixtures/runner/test-ok.json"))),
            ])),
        }
    }
}

#[async_trait]
impl ProcessPort for FakeProcess {
    async fn run(
        &self,
        request: ProcessRequest,
        _cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        let args = request
            .args
            .iter()
            .map(|value| value.to_string_lossy())
            .collect::<Vec<_>>();
        if let Some(index) = args.iter().position(|value| value == "--junit-output") {
            fs::write(PathBuf::from(args[index + 1].as_ref()), b"<testsuites/>").unwrap();
        }
        self.results.lock().unwrap().pop_front().unwrap()
    }
}

fn output(stdout: &str) -> ProcessOutput {
    ProcessOutput {
        status: ProcessStatus::Exited(0),
        stdout: CapturedOutput {
            text: stdout.to_owned(),
            truncated: false,
        },
        stderr: CapturedOutput::default(),
        duration: Duration::from_millis(1),
    }
}

fn prepare_shared_dir(path: &Path) {
    fs::create_dir_all(path).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(path, fs::Permissions::from_mode(0o700)).unwrap();
    }
}

fn config(lock_root: &Path) -> ServerProviderConfig {
    ServerProviderConfig {
        cluster_endpoint: "host.example:1545".to_owned(),
        assignments: DatabaseAssignments {
            syntax: None,
            prepare: "ci_prepare".to_owned(),
            yaxunit: "ci_yaxunit".to_owned(),
            va: "ci_va".to_owned(),
        },
        locks: LockConfig {
            mode: LockMode::Shared,
            root: lock_root.to_path_buf(),
            timeout: Duration::from_millis(100),
        },
        policy: HostPolicy {
            sonar_mounts: Vec::new(),
            allowed_env: BTreeSet::new(),
            mount_roots: Vec::new(),
            approved_shared_lock_roots: BTreeSet::from([lock_root.to_path_buf()]),
            allure_recovery: None,
            continuation: Default::default(),
        },
        shared_lock_semantics_attested: true,
        cluster_auth: None,
        run_id: "run-1".to_owned(),
        host: "test-host".to_owned(),
    }
}

fn server_ref(value: &PreparedInfobase) -> &str {
    match value {
        PreparedInfobase::Server(server) => server.reference(),
        PreparedInfobase::File(_) => panic!("server expected"),
    }
}

#[tokio::test]
async fn shared_yaxunit_syntax_and_va_consumers_restore_distinct_databases() {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let mut settings = config(&lock_root);
    settings.assignments.syntax = Some("ci_syntax".into());
    let provider = ServerProvider::new(settings, operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    *operations.restore_barrier.lock().unwrap() = Some(Arc::new(tokio::sync::Barrier::new(3)));
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut a = shared.access();
    let mut b = shared.access();
    let mut c = shared.access();
    let results = tokio::time::timeout(Duration::from_secs(3), async {
        tokio::join!(
            provider.materialize_for_test_shared(
                &mut a,
                &prepared,
                "syntax/attempt-1",
                CancellationToken::new()
            ),
            provider.materialize_for_test_shared(
                &mut b,
                &prepared,
                "yaxunit/attempt-1",
                CancellationToken::new()
            ),
            provider.materialize_for_test_shared(
                &mut c,
                &prepared,
                "va/attempt-1",
                CancellationToken::new()
            ),
        )
    })
    .await
    .expect("shared consumers restore outside store transaction");
    assert!(server_ref(&results.0.unwrap()).ends_with("Ref=ci_syntax"));
    assert!(server_ref(&results.1.unwrap()).ends_with("Ref=ci_yaxunit"));
    assert!(server_ref(&results.2.unwrap()).ends_with("Ref=ci_va"));
}

#[tokio::test]
async fn server_graph_continue_consumers_without_prepare_uses_verified_dump_and_one_lease() {
    use v8_ci::{
        ci_context::{CiContext, CiProvider, ProjectIdentity, RefKind},
        config::{CanonicalConfigSnapshot, ContinuationPolicy},
        continuation::{ReservationResource, TrustedBinaryIdentity},
        domain::{ExecutablePlanSnapshot, StepId, StepState},
    };
    let temp = tempfile::tempdir().unwrap();
    let state = temp.path().join("state");
    let locks = temp.path().join("locks");
    let server_locks = temp.path().join("server-locks");
    fs::create_dir(&state).unwrap();
    prepare_shared_dir(&locks);
    prepare_shared_dir(&server_locks);
    let policy = ContinuationPolicy {
        managed_state_roots: BTreeMap::from([("test".into(), state)]),
        durable_lock_root: locks.clone(),
        runner_instance_id: "test-runner".into(),
        ci_export_roots: vec![temp.path().join("exports")],
        trusted_tool_roots: vec![temp.path().join("tools")],
        process_lease: Duration::from_secs(30),
        max_handoff_bytes: 1024 * 1024,
        max_handoff_files: 32,
        max_handoff_file_bytes: 512 * 1024,
    };
    let context = CiContext {
        provider: CiProvider::Gitflic,
        project: ProjectIdentity::new("https://example.org", "test", "project").unwrap(),
        pipeline_id: "1".into(),
        pipeline_number: None,
        logical_job_name: None,
        commit_sha: "a".repeat(40),
        ref_name: "main".into(),
        ref_kind: RefKind::Branch,
        source: None,
        actor: None,
        pipeline_url: None,
    };
    let config: v8_ci::config::RawConfig = serde_yaml::from_str("version: 2\ninfobase: { type: file }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - v8.cleanup\n").unwrap();
    let resolved =
        v8_ci::config::resolve_config(config, Default::default(), &HostPolicy::deny_all()).unwrap();
    let plan = v8_ci::planner::Planner::build(&resolved, "ci").unwrap();
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        temp.path().to_owned(),
        None,
        "ci".into(),
        serde_json::json!({}),
        [],
        [],
    )
    .unwrap();
    let binary = TrustedBinaryIdentity {
        product: "v8-ci".into(),
        version: env!("CARGO_PKG_VERSION").parse().unwrap(),
        sha256: "a".repeat(64),
        canonical_path: std::env::current_exe().unwrap(),
    };
    let mut store =
        RunStore::create_invocation(&policy, "test", &context, binary, RedactionSet::default())
            .unwrap();
    let identity = store
        .bind_plan(&snapshot, &ExecutablePlanSnapshot::from_plan(&plan), &plan)
        .unwrap();
    let locator = store.locator().unwrap().clone();
    store
        .claim_reservation(
            "server",
            ReservationResource::Server {
                cluster_id: "test-cluster".into(),
                reference: "ci_prepare".into(),
            },
        )
        .unwrap();
    let operations = Arc::new(FakeServer::default());
    let mut settings = super_config_for_graph(&server_locks);
    settings.run_id = identity.run_id.clone();
    let provider = ServerProvider::new(settings, operations.clone()).unwrap();
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    for state in [StepState::Ready, StepState::Running, StepState::Succeeded] {
        store.transition(&StepId::new("v8.prepare"), state).unwrap();
    }
    drop(prepared);
    drop(store);
    let (mut store, restored, _) = RunStore::open_managed(
        &policy,
        &locator,
        &identity,
        &context,
        RedactionSet::default(),
    )
    .unwrap();
    assert_eq!(
        restored.execution().mode,
        v8_ci::config::PipelineExecutionMode::Graph
    );
    operations.clear_trace();
    let hydrated = provider.hydrate_prepared(&store).unwrap().unwrap();
    assert_eq!(operations.trace(), ["lock"]);
    *operations.restore_barrier.lock().unwrap() = Some(Arc::new(tokio::sync::Barrier::new(2)));
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut a = shared.access();
    let mut b = shared.access();
    let (syntax, yaxunit) = tokio::time::timeout(Duration::from_secs(3), async {
        tokio::join!(
            provider.materialize_for_test_shared(
                &mut a,
                &hydrated,
                "syntax/attempt-1",
                CancellationToken::new()
            ),
            provider.materialize_for_test_shared(
                &mut b,
                &hydrated,
                "yaxunit/attempt-1",
                CancellationToken::new()
            ),
        )
    })
    .await
    .unwrap();
    assert!(server_ref(&syntax.unwrap()).ends_with("Ref=ci_syntax"));
    assert!(server_ref(&yaxunit.unwrap()).ends_with("Ref=ci_yaxunit"));
    assert_eq!(
        operations
            .trace()
            .iter()
            .filter(|event| *event == "lock")
            .count(),
        3
    );
    assert_eq!(
        operations
            .trace()
            .iter()
            .filter(|event| *event == "restore")
            .count(),
        2
    );
    assert!(!operations.trace().iter().any(|event| event == "dump"));
    drop(a);
    drop(b);
    drop(shared);
    drop(hydrated);
    operations.clear_trace();
    fs::write(
        store.root().join("prepared/prepared.dt"),
        b"tampered snapshot",
    )
    .unwrap();
    assert!(provider.hydrate_prepared(&store).is_err());
    assert!(
        operations.trace().is_empty(),
        "hash mismatch must fail before acquiring a database lease"
    );
}

fn super_config_for_graph(lock_root: &Path) -> ServerProviderConfig {
    let mut settings = config(lock_root);
    settings.assignments.syntax = Some("ci_syntax".into());
    settings
}

#[tokio::test]
async fn shared_server_workers_restore_distinct_bases_and_isolate_failure() {
    shared_restore_failure(false).await;
}

#[tokio::test]
async fn uncertain_server_restore_keeps_only_its_barrier_and_blocks_publication() {
    shared_restore_failure(true).await;
}

async fn shared_restore_failure(uncertain: bool) {
    let temp = tempfile::tempdir().unwrap();
    let lock_root = temp.path().join("locks");
    prepare_shared_dir(&lock_root);
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let operations = Arc::new(FakeServer::default());
    let provider = ServerProvider::new(config(&lock_root), operations.clone()).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .unwrap();
    let prepared = provider
        .snapshot_prepared(&mut store, staged, CancellationToken::new())
        .await
        .unwrap();
    let mut first_config = config(&lock_root);
    first_config.assignments.va = "ci_va_first".into();
    let mut second_config = config(&lock_root);
    second_config.assignments.va = "ci_va_second".into();
    let first = ServerProvider::new(first_config, operations.clone()).unwrap();
    let second = ServerProvider::new(second_config, operations.clone()).unwrap();
    *operations.restore_barrier.lock().unwrap() = Some(Arc::new(tokio::sync::Barrier::new(2)));
    if uncertain {
        &operations.uncertain_restore_refs
    } else {
        &operations.fail_restore_refs
    }
    .lock()
    .unwrap()
    .insert("Srvr=host.example:1545;Ref=ci_va_second".into());
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut a = shared.access();
    let mut b = shared.access();
    let allowances = || {
        operations.trace.lock().unwrap().iter()
            .filter(|event| *event == "allow-sessions")
            .count()
    };
    let allowances_before_restore = allowances();
    let (ok, failed) = tokio::time::timeout(Duration::from_secs(2), async {
        tokio::join!(
            first.materialize_for_test_shared(
                &mut a,
                &prepared,
                "v8.test.va.1/attempt-1",
                CancellationToken::new()
            ),
            second.materialize_for_test_shared(
                &mut b,
                &prepared,
                "v8.test.va.2/attempt-1",
                CancellationToken::new()
            )
        )
    })
    .await
    .expect("database restores must overlap outside store transactions");
    assert_eq!(
        server_ref(&ok.unwrap()),
        "Srvr=host.example:1545;Ref=ci_va_first"
    );
    assert!(failed.is_err());
    assert_eq!(allowances() - allowances_before_restore, if uncertain { 1 } else { 2 });
    drop(a);
    drop(b);
    drop(shared);
    assert_eq!(store.group_server_barriers().len(), usize::from(uncertain));
    assert_eq!(store.va_resources_quiescent(), !uncertain);
    if uncertain {
        assert!(store.group_server_barriers().contains_key("v8.test.va.2"));
    }
    let references = operations.restore_references.lock().unwrap();
    assert!(references.contains(&"Srvr=host.example:1545;Ref=ci_va_first".to_string()));
    assert!(references.contains(&"Srvr=host.example:1545;Ref=ci_va_second".to_string()));
}

#[tokio::test]
async fn waiting_for_one_server_database_lock_does_not_block_the_other_group() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("locks");
    prepare_shared_dir(&root);
    let operations = Arc::new(FakeServer::default());
    let mut blocked_config = config(&root);
    blocked_config.assignments.va = "blocked_va".into();
    blocked_config.locks.timeout = Duration::from_millis(800);
    let held = lock::acquire_with_mode(
        &root,
        &DatabaseLockKey::new(&blocked_config.cluster_endpoint, "blocked_va").unwrap(),
        &LockOwner {
            run_id: "other-run".into(),
            host: "test-host".into(),
        },
        Duration::from_millis(100),
        None,
        lock::LockAccessMode::Shared,
    )
    .unwrap();
    let blocked = ServerProvider::new(blocked_config, operations.clone()).unwrap();
    let mut free_config = config(&root);
    free_config.assignments.va = "free_va".into();
    let free = ServerProvider::new(free_config, operations).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let seed = store.root().join("prepared/source.dt");
    fs::create_dir_all(seed.parent().unwrap()).unwrap();
    fs::write(&seed, b"prepared").unwrap();
    let prepared = PreparedInfobase::Server(v8_ci::infobase::ServerInfobase::new(
        "Srvr=host.example:1545;Ref=ci_prepare".into(),
        "ci_prepare".into(),
        Some(SeedLocator::Host(seed)),
        v8_ci::infobase::ResourceLease::new(vec![]),
    ));
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut a = shared.access();
    let mut b = shared.access();
    let started = Instant::now();
    let (failed, completed) = tokio::join!(
        blocked.materialize_for_test_shared(
            &mut a,
            &prepared,
            "v8.test.va.1/attempt-1",
            CancellationToken::new()
        ),
        async {
            let result = free
                .materialize_for_test_shared(
                    &mut b,
                    &prepared,
                    "v8.test.va.2/attempt-1",
                    CancellationToken::new(),
                )
                .await;
            (result, started.elapsed())
        }
    );
    assert!(failed.is_err());
    assert!(completed.0.is_ok());
    assert!(
        completed.1 < Duration::from_millis(400),
        "free group waited for unrelated database lock: {:?}",
        completed.1
    );
    drop(held);
}

#[tokio::test]
async fn shared_lock_validation_fails_before_probe_or_restore() {
    let temp = tempfile::tempdir().unwrap();
    let operations = Arc::new(FakeServer::default());

    let unapproved = temp.path().join("unapproved-locks");
    fs::create_dir_all(&unapproved).unwrap();
    let mut unapproved_cfg = config(&unapproved);
    unapproved_cfg.policy.approved_shared_lock_roots.clear();
    let err = match ServerProvider::new(unapproved_cfg, operations.clone()) {
        Ok(_) => panic!("unapproved shared lock root must fail"),
        Err(err) => err,
    };
    assert!(
        err.to_string().contains("unapproved-locks"),
        "missing path in error: {err}"
    );
    assert!(operations.trace().is_empty());

    let missing = temp.path().join("missing-locks");
    let missing_cfg = config(&missing);
    let err = match ServerProvider::new(missing_cfg, operations.clone()) {
        Ok(_) => panic!("missing shared lock root must fail"),
        Err(err) => err,
    };
    assert!(
        err.to_string().contains("missing-locks"),
        "missing path in error: {err}"
    );
    assert!(operations.trace().is_empty());

    let file_root = temp.path().join("file-locks");
    fs::write(&file_root, b"not a directory").unwrap();
    let file_cfg = config(&file_root);
    let err = match ServerProvider::new(file_cfg, operations.clone()) {
        Ok(_) => panic!("file shared lock root must fail"),
        Err(err) => err,
    };
    assert!(
        err.to_string().contains("file-locks"),
        "missing path in error: {err}"
    );
    assert!(operations.trace().is_empty());

    // Even if a shared directory disappears after construction, restore_prepare must fail
    // before any FakeServer call and must not silently recreate the shared directory.
    let valid = temp.path().join("valid-locks");
    prepare_shared_dir(&valid);
    let provider = ServerProvider::new(config(&valid), operations.clone()).unwrap();
    fs::remove_dir_all(&valid).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let seed = temp.path().join("seed.dt");
    fs::write(&seed, b"seed").unwrap();
    let err = provider
        .restore_prepare(
            &mut store,
            &InfobaseSource::DumpDt(SeedLocator::Host(seed)),
            CancellationToken::new(),
        )
        .await
        .expect_err("removed shared lock root must fail before restore");
    assert!(
        err.to_string().contains("valid-locks"),
        "missing path in error: {err}"
    );
    assert!(!valid.exists(), "must not recreate missing shared lock root");
    assert!(operations.trace().is_empty());
}

#[test]
fn database_lock_key_matches_between_gitlab_and_direct_ssh_configs() {
    use v8_ci::config::{
        EnvError, EnvSource, InfobaseConfig, Selection, load_config, resolve_config,
    };

    #[derive(Clone)]
    struct EmptyEnv;

    impl EnvSource for EmptyEnv {
        fn get(&self, _name: &str) -> Result<Option<String>, EnvError> {
            Ok(None)
        }

        fn clone_box(&self) -> Box<dyn EnvSource> {
            Box::new(self.clone())
        }
    }

    let temp = tempfile::tempdir().unwrap();
    let shared_locks = temp.path().join("shared-locks");
    let gitlab_dir = temp.path().join("gitlab-builds/project-a");
    let direct_dir = temp.path().join("direct-ssh/work-99");
    prepare_shared_dir(&shared_locks);
    fs::create_dir_all(&gitlab_dir).unwrap();
    fs::create_dir_all(&direct_dir).unwrap();
    fs::write(gitlab_dir.join("seed.dt"), b"gitlab-seed").unwrap();
    fs::write(direct_dir.join("direct-seed.dt"), b"direct-seed").unwrap();

    let mut policy = HostPolicy::deny_all();
    policy.approved_shared_lock_roots.insert(shared_locks.clone());

    let gitlab_yaml = format!(
        r#"version: 2
profiles:
  gitlab-ci:
    infobase:
      type: server
      seed: seed.dt
      server: "  1C-Cluster.Example.Local:1545  "
      user: CIUser
      dbms:
        kind: postgresql
        server: pg.example
        user: pg
        password: secret
      databases:
        syntax: "  Кириллица_Syntax  "
        prepare: "  ci_Prep_DB  "
        yaxunit: "ci_YAx_DB"
        va: "ci_VA_1, ci_VA_2"
      locks:
        mode: shared
        root: "{}"
pipelines:
  ci:
    - v8.prepare
    - v8.syntax
    - v8.test.yaxunit
    - v8.test.va
    - v8.test.va
    - v8.cleanup
"#,
        shared_locks.display().to_string().replace('\\', "/")
    );
    let gitlab_path = gitlab_dir.join("v8ci.yaml");
    fs::write(&gitlab_path, gitlab_yaml).unwrap();
    let raw_gitlab = load_config(&gitlab_path, &EmptyEnv).unwrap();

    let direct_yaml = format!(
        r#"version: 2
profiles:
  direct-ssh-profile:
    infobase:
      type: server
      seed: direct-seed.dt
      server: "1c-cluster.example.local:1545"
      user: DirectUser
      dbms:
        kind: postgresql
        server: pg.example
        user: pg
        password: secret
      databases:
        syntax: "Кириллица_Syntax"
        prepare: "ci_Prep_DB"
        yaxunit: "  ci_YAx_DB "
        va: " ci_VA_1 , ci_VA_2 "
      locks:
        root: "{}"
pipelines:
  ci:
    - v8.prepare
    - v8.syntax
    - v8.test.yaxunit
    - v8.test.va
    - v8.test.va
    - v8.cleanup
"#,
        shared_locks.display().to_string().replace('\\', "/")
    );
    let direct_path = direct_dir.join("v8ci.yaml");
    fs::write(&direct_path, direct_yaml).unwrap();
    let raw_direct = load_config(&direct_path, &EmptyEnv).unwrap();

    let gitlab_cfg = resolve_config(
        raw_gitlab,
        Selection {
            profile: Some("gitlab-ci".into()),
            pipeline: Some("ci".into()),
        },
        &policy,
    )
    .unwrap();
    let direct_cfg = resolve_config(
        raw_direct,
        Selection {
            profile: Some("direct-ssh-profile".into()),
            pipeline: Some("ci".into()),
        },
        &policy,
    )
    .unwrap();

    let InfobaseConfig::Server(gitlab_server) = gitlab_cfg.infobase else {
        panic!("expected server infobase");
    };
    let InfobaseConfig::Server(direct_server) = direct_cfg.infobase else {
        panic!("expected server infobase");
    };
    assert_eq!(gitlab_server.locks.mode, LockMode::Shared);
    assert_eq!(direct_server.locks.mode, LockMode::Shared);
    assert_eq!(gitlab_server.locks.root, direct_server.locks.root);

    let pairs = [
        (
            gitlab_server.databases.prepare.as_str(),
            direct_server.databases.prepare.as_str(),
        ),
        (
            gitlab_server.databases.syntax.as_deref().unwrap(),
            direct_server.databases.syntax.as_deref().unwrap(),
        ),
        (
            gitlab_server.databases.yaxunit.as_str(),
            direct_server.databases.yaxunit.as_str(),
        ),
        ("ci_VA_1", " ci_VA_1 "),
        ("ci_VA_2", "ci_VA_2 "),
    ];
    for (gitlab_ref, direct_ref) in pairs {
        let gitlab_key = DatabaseLockKey::new(&gitlab_server.server, gitlab_ref).unwrap();
        let direct_key = DatabaseLockKey::new(&direct_server.server, direct_ref).unwrap();
        assert_eq!(gitlab_key.file_name(), direct_key.file_name());
        assert_eq!(gitlab_key, direct_key);
    }

    // Ref casing must remain distinct so distinct databases are never conflated.
    let upper_key = DatabaseLockKey::new(&gitlab_server.server, "CI_PREP_DB").unwrap();
    let lower_key = DatabaseLockKey::new(&gitlab_server.server, "ci_prep_db").unwrap();
    assert_ne!(upper_key.file_name(), lower_key.file_name());
}
