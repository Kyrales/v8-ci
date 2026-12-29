use async_trait::async_trait;
use std::{
    collections::BTreeMap,
    fs,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::{Semaphore, mpsc};
use tokio_util::sync::CancellationToken;
use v8_ci::{
    config::{EnvError, EnvSource, HostPolicy, RedactionSet, Selection},
    domain::{PlanNode, StepId},
    infobase::{FileInfobase, PreparedInfobase, ResourceLease},
    run_store::{RunStore, RunStoreAccess},
    scheduler::{
        GraphStage, GraphStepExecutor, GraphWorkerResult, Scheduler, StageExecutionContext,
        StepExecutionOutcome, StoreStepExecutor,
    },
};

#[derive(Clone)]
struct NoEnv;
impl EnvSource for NoEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok((name == "SONAR_TOKEN").then(|| "test-token".into()))
    }
    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

struct Serial {
    prepared: PreparedInfobase,
}
#[async_trait]
impl StoreStepExecutor for Serial {
    async fn execute(
        &mut self,
        _: &mut RunStore,
        _: &PlanNode,
        _: StageExecutionContext,
        _: CancellationToken,
    ) -> StepExecutionOutcome {
        StepExecutionOutcome::Succeeded
    }
    fn prepared_for_workers(&self) -> Option<PreparedInfobase> {
        Some(self.prepared.clone())
    }
}

struct Checks {
    started: mpsc::UnboundedSender<String>,
    gates: BTreeMap<String, Arc<Semaphore>>,
    outcomes: Mutex<BTreeMap<String, StepExecutionOutcome>>,
    active: std::sync::atomic::AtomicUsize,
    peak: std::sync::atomic::AtomicUsize,
}

#[tokio::test]
async fn independent_sonar_starts_while_prepare_is_blocked() {
    sonar_gates(2, false, false, false).await;
}

#[tokio::test]
async fn sonar_respects_single_worker_limit() {
    sonar_gates(1, false, false, false).await;
}

#[tokio::test]
async fn sonar_respects_explicit_prepare_dependency() {
    sonar_gates(2, true, false, false).await;
}

#[tokio::test]
async fn cancel_drains_prepare_and_sonar_before_returning() {
    sonar_gates(2, false, true, false).await;
}

#[tokio::test]
async fn sonar_failure_does_not_cancel_independent_prepare() {
    sonar_gates(2, false, false, true).await;
}

async fn sonar_gates(max_parallel: usize, needs: bool, cancel: bool, fail: bool) {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        temp.path().join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    let sonar = if needs {
        "step: sonar.scan\n      needs: [v8.prepare]"
    } else {
        "sonar.scan"
    };
    fs::write(&path, format!("version: 2\nscheduling: {{max_parallel: {max_parallel}}}\ninfobase: {{type: file}}\npipelines:\n  ci:\n    - v8.prepare\n    - {sonar}\n    - v8.cleanup\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: scanner@sha256:{}\n", "a".repeat(64))).unwrap();
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env.insert("SONAR_TOKEN".into());
    policy.mount_roots.push(temp.path().to_owned());
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection::default(),
        &policy,
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("prepared/1Cv8.1CD"),
            ResourceLease::new(Vec::new()),
        )),
    };
    let (tx, mut rx) = mpsc::unbounded_channel();
    let gates: BTreeMap<_, _> = ["v8.prepare", "sonar.scan"]
        .map(|id| (id.to_owned(), Arc::new(Semaphore::new(0))))
        .into();
    let checks = Checks {
        started: tx,
        gates: gates.clone(),
        outcomes: Mutex::new(if fail {
            BTreeMap::from([(
                "sonar.scan".into(),
                StepExecutionOutcome::infra("sonar.failed", "injected failure"),
            )])
        } else {
            BTreeMap::new()
        }),
        active: Default::default(),
        peak: Default::default(),
    };
    let token = CancellationToken::new();
    let control = async {
        if max_parallel == 1 || needs {
            assert_eq!(rx.recv().await.unwrap(), "v8.prepare");
            assert!(rx.try_recv().is_err());
            gates["v8.prepare"].add_permits(1);
            assert_eq!(rx.recv().await.unwrap(), "sonar.scan");
        } else {
            let mut starts = vec![rx.recv().await.unwrap(), rx.recv().await.unwrap()];
            starts.sort();
            assert_eq!(starts, ["sonar.scan", "v8.prepare"]);
        }
        if cancel {
            token.cancel();
        } else {
            gates["sonar.scan"].add_permits(1);
            gates["v8.prepare"].add_permits(1);
        }
    };
    let (result, ()) = tokio::time::timeout(Duration::from_secs(2), async {
        let mut scheduler = Scheduler::new(&mut store, token.clone());
        tokio::join!(
            scheduler.run_graph(&plan, None, &checks, &mut serial),
            control
        )
    })
    .await
    .expect("Sonar scheduling must make progress without waiting for blocked preparation");
    let result = result.unwrap();
    assert_eq!(
        result.outcome(&StepId::new("v8.prepare")),
        Some(&if cancel {
            StepExecutionOutcome::Cancelled
        } else {
            StepExecutionOutcome::Succeeded
        })
    );
    let sonar = result.outcome(&StepId::new("sonar.scan")).unwrap();
    if cancel {
        assert_eq!(sonar, &StepExecutionOutcome::Cancelled);
    } else if fail {
        assert!(matches!(
            sonar,
            StepExecutionOutcome::InfraFailedWithReason { .. }
        ));
    } else {
        assert_eq!(sonar, &StepExecutionOutcome::Succeeded);
    }
    assert_eq!(checks.active.load(std::sync::atomic::Ordering::SeqCst), 0);
    assert!(checks.peak.load(std::sync::atomic::Ordering::SeqCst) <= max_parallel);
}

#[async_trait]
impl GraphStepExecutor for Checks {
    async fn execute(
        &self,
        _: &mut RunStoreAccess<'_>,
        stage: GraphStage,
        cancellation: CancellationToken,
    ) -> GraphWorkerResult {
        let id = stage.node.id().as_str().to_owned();
        let prepared = (id == "v8.prepare").then(|| {
            PreparedInfobase::File(FileInfobase::new(
                std::env::temp_dir().join("fake-prepared.1CD"),
                ResourceLease::new(Vec::new()),
            ))
        });
        if id == "v8.prepare" && !self.gates.contains_key(&id) {
            return GraphWorkerResult {
                id: stage.node.id().clone(),
                outcome: StepExecutionOutcome::Succeeded,
                resources_quiescent: true,
                materialized: Vec::new(),
                prepared,
                progress_message: None,
            };
        }

        use std::sync::atomic::Ordering;
        let count = self.active.fetch_add(1, Ordering::SeqCst) + 1;
        self.peak.fetch_max(count, Ordering::SeqCst);
        self.started.send(id.clone()).unwrap();
        let outcome = tokio::select! {
            _ = cancellation.cancelled() => StepExecutionOutcome::Cancelled,
            permit = self.gates[&id].acquire() => {
                permit.unwrap().forget();
                self.outcomes.lock().unwrap().remove(&id).unwrap_or(StepExecutionOutcome::Succeeded)
            }
        };
        self.active.fetch_sub(1, Ordering::SeqCst);
        if matches!(&outcome, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "test.panic")
        {
            panic!("injected worker panic");
        }
        let resources_quiescent = !matches!(&outcome, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "test.unsafe" || reason.message == "unsafe corruption");
        GraphWorkerResult {
            id: stage.node.id().clone(),
            outcome,
            resources_quiescent,
            materialized: Vec::new(),
            prepared,
            progress_message: None,
        }
    }
}

async fn scenario(all_parallel: bool, cancel: bool, fault: StepExecutionOutcome) {
    let unsafe_result = matches!(&fault, StepExecutionOutcome::InfraFailedWithReason { reason } if matches!(reason.code.as_str(), "test.unsafe" | "test.panic"));
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    let va_needs = if all_parallel {
        "v8.prepare"
    } else {
        "v8.test.yaxunit"
    };
    fs::write(&path, format!("version: 2\nscheduling: {{ max_parallel: 3 }}\ninfobase: {{ type: file }}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [{va_needs}]\n    - v8.cleanup\n")).unwrap();
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("prepared/1Cv8.1CD"),
            ResourceLease::new(Vec::new()),
        )),
    };
    let (tx, mut rx) = mpsc::unbounded_channel();
    let gates: BTreeMap<_, _> = ["v8.syntax", "v8.test.yaxunit", "v8.test.va"]
        .map(|id| (id.to_owned(), Arc::new(Semaphore::new(0))))
        .into();
    let checks = Checks {
        started: tx,
        gates: gates.clone(),
        outcomes: Mutex::new(BTreeMap::from([("v8.test.yaxunit".into(), fault)])),
        active: Default::default(),
        peak: Default::default(),
    };
    let token = CancellationToken::new();
    let mut scheduler = Scheduler::new(&mut store, token.clone());
    let execution = scheduler.run_graph(&plan, None, &checks, &mut serial);
    let control = async {
        let mut first = vec![rx.recv().await.unwrap(), rx.recv().await.unwrap()];
        first.sort();
        assert_eq!(first, ["v8.syntax", "v8.test.yaxunit"]);
        if cancel {
            token.cancel();
            return;
        }
        if !all_parallel {
            assert!(rx.try_recv().is_err());
            gates["v8.test.yaxunit"].add_permits(1);
        }
        if unsafe_result {
            return;
        }
        assert_eq!(rx.recv().await.unwrap(), "v8.test.va");
        // VA starts while syntax remains blocked, with no whole-wave barrier.
        gates["v8.test.va"].add_permits(1);
        gates["v8.syntax"].add_permits(1);
        if all_parallel {
            gates["v8.test.yaxunit"].add_permits(1);
        }
    };
    let (summary, ()) = tokio::time::timeout(Duration::from_secs(5), async {
        tokio::join!(execution, control)
    })
    .await
    .expect("graph scheduler must make progress");
    let summary = summary.unwrap();
    assert_eq!(checks.active.load(std::sync::atomic::Ordering::SeqCst), 0);
    assert_eq!(
        summary.outcome(&StepId::new("v8.syntax")),
        Some(&if cancel || unsafe_result {
            StepExecutionOutcome::Cancelled
        } else {
            StepExecutionOutcome::Succeeded
        })
    );
    if unsafe_result {
        assert!(matches!(
            summary.outcome(&StepId::new("v8.test.va")),
            Some(StepExecutionOutcome::Skipped { .. })
        ));
        assert!(rx.try_recv().is_err());
    }
}

#[tokio::test]
async fn va_barrier_releases_syntax_while_independent_yaxunit_is_running() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\nscheduling: { max_parallel: 3 }\ninfobase: { type: file }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [v8.prepare]\n      tag: smoke\n    - step: v8.test.va\n      needs: [v8.prepare]\n      untag: smoke\n    - step: v8.syntax\n      needs: [v8.test.va]\n    - v8.cleanup\n").unwrap();
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection::default(),
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("prepared/1Cv8.1CD"),
            ResourceLease::new(vec![]),
        )),
    };
    let gates: BTreeMap<_, _> = [
        "v8.test.yaxunit",
        "v8.test.va.1",
        "v8.test.va.2",
        "v8.syntax",
    ]
    .map(|id| (id.to_owned(), Arc::new(Semaphore::new(0))))
    .into();
    let (tx, mut rx) = mpsc::unbounded_channel();
    let checks = Checks {
        started: tx,
        gates: gates.clone(),
        outcomes: Mutex::default(),
        active: Default::default(),
        peak: Default::default(),
    };
    let mut scheduler = Scheduler::new(&mut store, CancellationToken::new());
    let execution = scheduler.run_graph(&plan, None, &checks, &mut serial);
    let control = async {
        let mut first = vec![
            rx.recv().await.unwrap(),
            rx.recv().await.unwrap(),
            rx.recv().await.unwrap(),
        ];
        first.sort();
        assert_eq!(first, ["v8.test.va.1", "v8.test.va.2", "v8.test.yaxunit"]);
        gates["v8.test.va.1"].add_permits(1);
        gates["v8.test.va.2"].add_permits(1);
        assert_eq!(
            rx.recv().await.unwrap(),
            "v8.syntax",
            "VA barrier must not wait for YAxUnit"
        );
        gates["v8.syntax"].add_permits(1);
        gates["v8.test.yaxunit"].add_permits(1);
    };
    let (summary, ()) = tokio::time::timeout(Duration::from_secs(3), async {
        tokio::join!(execution, control)
    })
    .await
    .expect("VA barrier must not drain independent workers");
    assert_eq!(
        summary.unwrap().outcome(&StepId::new("v8.syntax")),
        Some(&StepExecutionOutcome::Succeeded)
    );
}

#[tokio::test]
async fn graph_syntax_overlaps_yaxunit_then_va() {
    scenario(false, false, StepExecutionOutcome::TestFailed).await;
}
#[tokio::test]
async fn graph_needs_change_runs_three_checks_concurrently() {
    scenario(true, false, StepExecutionOutcome::TestFailed).await;
}
#[tokio::test]
async fn graph_cancellation_drains_workers() {
    scenario(false, true, StepExecutionOutcome::TestFailed).await;
}

#[tokio::test]
async fn graph_known_infra_allows_independent_checks() {
    scenario(false, false, StepExecutionOutcome::InfraFailed).await;
}

#[tokio::test]
async fn graph_unsafe_restore_blocks_new_database_operations() {
    scenario(
        false,
        false,
        StepExecutionOutcome::infra("test.unsafe", "restore process remains"),
    )
    .await;
}

#[tokio::test]
async fn graph_worker_panic_drains_siblings_and_blocks_pending_database_operations() {
    scenario(
        false,
        false,
        StepExecutionOutcome::infra("test.panic", "injected worker panic"),
    )
    .await;
}

#[tokio::test]
async fn graph_global_limit_counts_va_leaves() {
    for limit in [1, 2, 4] {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("v8ci.yaml");
        fs::write(&path, format!("version: 2\nscheduling: {{ max_parallel: {limit} }}\ninfobase: {{ type: file }}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [v8.prepare]\n      tag: Smoke\n    - step: v8.test.va\n      needs: [v8.prepare]\n      untag: Smoke\n    - v8.cleanup\n")).unwrap();
        let config = v8_ci::config::resolve_config(
            v8_ci::config::load_config(&path, &NoEnv).unwrap(),
            Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &HostPolicy::deny_all(),
        )
        .unwrap();
        let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let mut serial = Serial {
            prepared: PreparedInfobase::File(FileInfobase::new(
                temp.path().join("prepared/1Cv8.1CD"),
                ResourceLease::new(Vec::new()),
            )),
        };
        let (tx, mut rx) = mpsc::unbounded_channel();
        let gates: BTreeMap<_, _> = [
            "v8.syntax",
            "v8.test.yaxunit",
            "v8.test.va.1",
            "v8.test.va.2",
        ]
        .map(|id| (id.to_owned(), Arc::new(Semaphore::new(0))))
        .into();
        let checks = Checks {
            started: tx,
            gates: gates.clone(),
            outcomes: Mutex::new(BTreeMap::new()),
            active: Default::default(),
            peak: Default::default(),
        };
        let mut scheduler = Scheduler::new(&mut store, CancellationToken::new());
        let execution = scheduler.run_graph(&plan, None, &checks, &mut serial);
        let control = async {
            let mut initial = Vec::new();
            for _ in 0..limit {
                initial.push(rx.recv().await.unwrap());
            }
            assert!(rx.try_recv().is_err());
            for id in initial {
                gates[&id].add_permits(1);
            }
            for _ in limit..4 {
                let id = rx.recv().await.unwrap();
                gates[&id].add_permits(1);
            }
        };
        let (result, ()) = tokio::time::timeout(Duration::from_secs(5), async {
            tokio::join!(execution, control)
        })
        .await
        .unwrap();
        result.unwrap();
        assert_eq!(checks.peak.load(std::sync::atomic::Ordering::SeqCst), limit);
    }
}

#[tokio::test]
async fn graph_syntax_retry_is_one_attempt_per_worker() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\ninfobase: { type: file }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n      retry: 1\n    - v8.cleanup\n").unwrap();
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("prepared/1Cv8.1CD"),
            ResourceLease::new(Vec::new()),
        )),
    };
    let (tx, mut rx) = mpsc::unbounded_channel();
    let checks = Checks {
        started: tx,
        gates: BTreeMap::from([("v8.syntax".into(), Arc::new(Semaphore::new(2)))]),
        outcomes: Mutex::new(BTreeMap::from([(
            "v8.syntax".into(),
            StepExecutionOutcome::InfraFailed,
        )])),
        active: Default::default(),
        peak: Default::default(),
    };
    let summary = Scheduler::new(&mut store, CancellationToken::new())
        .run_graph(&plan, None, &checks, &mut serial)
        .await
        .unwrap();
    let mut starts = Vec::new();
    while let Ok(id) = rx.try_recv() {
        starts.push(id);
    }
    assert_eq!(starts, ["v8.syntax", "v8.syntax"]);
    assert_eq!(
        summary.outcome(&StepId::new("v8.syntax")),
        Some(&StepExecutionOutcome::Succeeded)
    );
}

#[tokio::test]
async fn unsafe_prepare_finishes_attempt_before_marking_cleanup_pending() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\ninfobase: {type: file}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - v8.cleanup\n").unwrap();
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection::default(),
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let database = store.root().join("prepared/1Cv8.1CD");
    store
        .allocate_file_infobase(
            v8_ci::run_store::DatabasePayloadKind::PreparedOneCd,
            &database,
        )
        .unwrap();
    fs::create_dir_all(database.parent().unwrap()).unwrap();
    fs::write(&database, b"still owned").unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("unused.1CD"),
            ResourceLease::new(Vec::new()),
        )),
    };
    let (tx, _rx) = mpsc::unbounded_channel();
    let checks = Checks {
        started: tx,
        gates: BTreeMap::from([("v8.prepare".into(), Arc::new(Semaphore::new(1)))]),
        outcomes: Mutex::new(BTreeMap::from([(
            "v8.prepare".into(),
            StepExecutionOutcome::infra("test.unsafe", "volume response timed out"),
        )])),
        active: Default::default(),
        peak: Default::default(),
    };
    let summary = Scheduler::new(&mut store, CancellationToken::new())
        .run_graph(&plan, None, &checks, &mut serial)
        .await
        .unwrap();
    assert!(matches!(
        summary.outcome(&StepId::new("v8.prepare")),
        Some(StepExecutionOutcome::InfraFailedWithReason { .. })
    ));
    assert_eq!(store.lifecycle_name(), "cleanup-pending");
    assert!(database.exists());
    let record: serde_json::Value =
        serde_json::from_str(&fs::read_to_string(store.root().join("run.json")).unwrap()).unwrap();
    assert!(record.get("graph_recovery").is_none());
    assert_eq!(
        record["attempt_history"]["v8.prepare"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    assert_eq!(record["states"]["v8.prepare"]["state"], "infra-failed");
    assert!(
        !record["states"]
            .as_object()
            .unwrap()
            .values()
            .any(|state| state["state"] == "running")
    );
    assert!(
        record["errors"]
            .as_array()
            .unwrap()
            .iter()
            .any(|issue| issue["message"] == "volume response timed out")
    );
}

#[tokio::test]
async fn graph_corruption_is_not_retried_and_primary_survives_unsafe_cleanup() {
    for step in ["v8.syntax", "v8.test.va"] {
        for unsafe_cleanup in [false, true] {
            let temp = tempfile::tempdir().unwrap();
            let path = temp.path().join("v8ci.yaml");
            fs::write(&path, format!("version: 2\ninfobase: {{type: file}}\npipelines:\n  ci:\n    - v8.prepare\n    - step: {step}\n      needs: [v8.prepare]\n      retry: 1\n    - v8.cleanup\n")).unwrap();
            let config = v8_ci::config::resolve_config(
                v8_ci::config::load_config(&path, &NoEnv).unwrap(),
                Selection::default(),
                &HostPolicy::deny_all(),
            )
            .unwrap();
            let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
            let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
            let mut serial = Serial {
                prepared: PreparedInfobase::File(FileInfobase::new(
                    temp.path().join("prepared.1CD"),
                    ResourceLease::new(Vec::new()),
                )),
            };
            let id = step;
            let failure = StepExecutionOutcome::infra(
                "server.infobase.corrupted",
                if unsafe_cleanup {
                    "unsafe corruption"
                } else {
                    "confirmed corruption"
                },
            );
            let (tx, mut rx) = mpsc::unbounded_channel();
            let checks = Checks {
                started: tx,
                gates: BTreeMap::from([(id.into(), Arc::new(Semaphore::new(2)))]),
                outcomes: Mutex::new(BTreeMap::from([(id.into(), failure.clone())])),
                active: Default::default(),
                peak: Default::default(),
            };
            let summary = Scheduler::new(&mut store, CancellationToken::new())
                .run_graph(&plan, None, &checks, &mut serial)
                .await
                .unwrap();
            assert_eq!(rx.try_recv().unwrap(), id);
            assert!(rx.try_recv().is_err(), "corrupted restore was retried");
            if unsafe_cleanup {
                assert!(
                    matches!(summary.outcome(&StepId::new(id)), Some(StepExecutionOutcome::InfraFailedWithReason { reason }) if reason.code == "graph.cleanup-uncertain")
                );
                let record = fs::read_to_string(store.root().join("run.json")).unwrap();
                assert!(record.contains("server.infobase.corrupted"));
            } else {
                assert_eq!(summary.outcome(&StepId::new(id)), Some(&failure));
            }
        }
    }
}

#[tokio::test]
async fn mixed_va_corruption_barrier_keeps_group_causes_after_continue() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\nscheduling: {max_parallel: 2}\ninfobase: {type: file}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.test.va\n      needs: [v8.prepare]\n      tag: one\n      retry: 1\n    - step: v8.test.va\n      needs: [v8.prepare]\n      tag: two\n    - v8.cleanup\n").unwrap();
    let config = v8_ci::config::resolve_config(
        v8_ci::config::load_config(&path, &NoEnv).unwrap(),
        Selection::default(),
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), Default::default()).unwrap();
    let mut serial = Serial {
        prepared: PreparedInfobase::File(FileInfobase::new(
            temp.path().join("prepared.1CD"),
            ResourceLease::new(vec![]),
        )),
    };
    let (tx, mut rx) = mpsc::unbounded_channel();
    let corruption = StepExecutionOutcome::infra(
        "server.infobase.corrupted",
        "RestoreIB failed, tests were not started.",
    );
    let checks = Checks {
        started: tx,
        gates: ["v8.test.va.1", "v8.test.va.2"]
            .map(|id| (id.into(), Arc::new(Semaphore::new(2))))
            .into(),
        outcomes: Mutex::new(BTreeMap::from([
            ("v8.test.va.1".into(), corruption.clone()),
            ("v8.test.va.2".into(), StepExecutionOutcome::TestFailed),
        ])),
        active: Default::default(),
        peak: Default::default(),
    };
    let prefix = plan.prefix_through(&StepId::new("v8.test.va")).unwrap();
    store.write_plan(&plan).unwrap();
    let first = Scheduler::new(&mut store, CancellationToken::new())
        .run_graph(&plan, Some(&prefix), &checks, &mut serial)
        .await
        .unwrap();
    let Some(StepExecutionOutcome::InfraFailedWithReason { reason }) =
        first.outcome(&StepId::new("v8.test.va.barrier"))
    else {
        panic!("missing barrier cause: {:?}", first.outcomes())
    };
    assert_eq!(reason.code, "va.block");
    assert!(
        reason
            .message
            .contains("v8.test.va.1 [server.infobase.corrupted]")
    );
    assert!(reason.message.contains("v8.test.va.2 [test-failed]"));
    assert!(!reason.message.contains("tests were not started"));
    assert_eq!(
        (0..2)
            .map(|_| rx.try_recv().unwrap())
            .collect::<std::collections::BTreeSet<_>>()
            .len(),
        2
    );
    assert!(rx.try_recv().is_err());
    let continued = Scheduler::new(&mut store, CancellationToken::new())
        .run_graph(&plan, Some(&prefix), &checks, &mut serial)
        .await
        .unwrap();
    assert_eq!(
        continued.outcome(&StepId::new("v8.test.va.1")),
        Some(&corruption)
    );
    assert_eq!(
        continued.outcome(&StepId::new("v8.test.va.barrier")),
        first.outcome(&StepId::new("v8.test.va.barrier"))
    );
    assert!(rx.try_recv().is_err());
}

struct GatewayExecutors {
    outcomes: BTreeMap<String, StepExecutionOutcome>,
    executed: Mutex<Vec<String>>,
}

impl GatewayExecutors {
    fn perform(&self, node: &PlanNode) -> StepExecutionOutcome {
        self.executed.lock().unwrap().push(node.id().to_string());
        self.outcomes.get(node.id().as_str()).cloned().unwrap_or(StepExecutionOutcome::Succeeded)
    }
}

#[async_trait]
impl StoreStepExecutor for GatewayExecutors {
    async fn execute(&mut self, store: &mut RunStore, node: &PlanNode, _: StageExecutionContext, _: CancellationToken) -> StepExecutionOutcome {
        if node.id().as_str() == "follow-up" {
            let states = store.state_snapshot();
            for id in ["syntax", "unit", "va-one", "va-two"] {
                assert!(states[&StepId::new(id)].is_terminal(), "{id} is not terminal");
            }
        }
        self.perform(node)
    }
}

#[async_trait]
impl GraphStepExecutor for GatewayExecutors {
    async fn execute(&self, _: &mut RunStoreAccess<'_>, stage: GraphStage, _: CancellationToken) -> GraphWorkerResult {
        GraphWorkerResult { id: stage.node.id().clone(), outcome: self.perform(&stage.node), resources_quiescent: true,
            materialized: Vec::new(), prepared: None, progress_message: None }
    }
}

#[tokio::test]
async fn gateway_end_to_end_nested_routes() {
    use v8_ci::domain::GatewayBranch;
    for limit in [1, 3] {
        for (prepare_fails, test_fails, build_fails, common, notify_after_success, expected_notifications) in [
            (false, true, false, false, false, 0),
            (false, true, false, true, false, 1),
            (false, false, false, false, false, 0),
            (false, false, true, false, false, 1),
            (false, false, true, false, true, 0),
            (true, false, false, true, false, 1),
        ] {
            let yes = if common { "[build]" } else { "[build, gate2]" };
            let notify_branch = if notify_after_success { "then" } else { "else" };
            let temp = tempfile::tempdir().unwrap();
            let raw = serde_yaml::from_str(&format!(r#"
version: 2
default_pipeline: ci
scheduling: {{max_parallel: {limit}}}
infobase: {{type: file}}
pipelines:
  ci:
    steps:
      - {{id: prep, step: v8.prepare}}
      - {{id: unit, step: v8.test.yaxunit, needs: [prep]}}
      - {{id: gate1, step: gateway, phase: result, needs: [unit], then: {yes}}}
      - {{id: build, step: v8.make.cf}}
      - {{id: gate2, step: gateway, phase: result, needs: [build], {notify_branch}: [notify]}}
      - {{id: notify, step: notify.send}}
      - {{id: cleanup, step: v8.cleanup}}
"#)).unwrap();
            let cfg = v8_ci::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
            let plan = v8_ci::planner::Planner::build(&cfg, "ci").unwrap();
            let snapshot = v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan);
            let canonical = v8_ci::domain::ExecutablePlanSnapshot::decode_strict(
                &serde_json::to_vec(&snapshot).unwrap()
            ).unwrap();
            let plan = canonical.into_plan().unwrap();
            let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
            let mut checks = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
            if prepare_fails { checks.outcomes.insert("prep".into(), StepExecutionOutcome::InfraFailed); }
            if test_fails { checks.outcomes.insert("unit".into(), StepExecutionOutcome::TestFailed); }
            let mut serial = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
            if build_fails { serial.outcomes.insert("build".into(), StepExecutionOutcome::InfraFailed); }
            let target = StepId::new("gate1");
            store.write_plan(&plan).unwrap();
            let first = plan.prefix_through(&target).unwrap();
            Scheduler::new(&mut store, CancellationToken::new())
                .run_graph(&plan, Some(&first), &checks, &mut serial).await.unwrap();
            let first_branch = store.gateway_branch(&target).unwrap();
            let record: serde_json::Value = serde_json::from_slice(
                &fs::read(store.root().join("run.json")).unwrap(),
            ).unwrap();
            assert_eq!(record["gateway_decisions"]["gate1"]["branch"], serde_json::json!(first_branch));
            let complete = plan.prefix_through(&StepId::new("cleanup")).unwrap();
            let summary = Scheduler::new(&mut store, CancellationToken::new())
                .run_graph(&plan, Some(&complete), &checks, &mut serial).await.unwrap();
            assert_eq!(checks.executed.lock().unwrap().iter().filter(|id| id.as_str() == "prep").count(), 1);
            assert!(!summary.start_order().contains(&target));
            let serial_ids = serial.executed.get_mut().unwrap();
            assert_eq!(serial_ids.iter().filter(|id| id.as_str() == "notify").count(), expected_notifications);
            assert_eq!(serial_ids.last().map(String::as_str), Some("cleanup"));
            assert!(!serial_ids.iter().any(|id| id.starts_with("gate")));
            let second = store.gateway_branch(&StepId::new("gate2"));
            assert_eq!(second, if common || !test_fails { Some(if build_fails || common { GatewayBranch::No } else { GatewayBranch::Yes }) } else { None });
            let states = store.state_snapshot();
            let skip_reason = |id| {
                let Some(v8_ci::domain::StepState::Skipped { reason }) = states.get(&StepId::new(id)) else {
                    panic!("expected {id} to be skipped");
                };
                assert_eq!(reason.code, v8_ci::domain::ReasonCode::Gateway);
                reason.message.as_str()
            };
            if test_fails {
                let reason = skip_reason("build");
                assert!(reason.contains("Шлюз gate1 выбрал «Нет». Ветка «Да» пропущена."));
                assert!(reason.contains("этап unit завершился ошибкой проверки"));
                if !common {
                    assert_eq!(skip_reason("gate2"), reason);
                    assert_eq!(skip_reason("notify"), reason);
                }
            }
            if prepare_fails {
                let reason = skip_reason("build");
                assert!(reason.contains("этап unit пропущен"));
                let Some(v8_ci::domain::StepState::Skipped { reason: unit_reason }) = states.get(&StepId::new("unit")) else {
                    panic!("expected unit to be skipped");
                };
                assert!(reason.contains(&format!("Причина пропуска: {}", unit_reason.message)));
            }
            if !prepare_fails && !test_fails && !build_fails {
                assert_eq!(skip_reason("notify"), "Шлюз gate2 выбрал «Да». Ветка «Нет» пропущена.");
            }
            if notify_after_success {
                assert!(skip_reason("notify").contains("этап build завершился технической ошибкой"));
            }
            if test_fails { assert_ne!(summary.exit_code(), v8_ci::domain::AppExitCode::Success); }
        }
    }
}

#[test]
fn gateway_end_to_end_never_adds_cleanup() {
    for footer in ["", "      - {id: cleanup, step: v8.cleanup}\n"] {
        let yaml = format!(r#"
version: 2
default_pipeline: ci
infobase: {{type: file}}
cleanup: {{enabled: false}}
pipelines:
  ci:
    steps:
      - {{id: prep, step: v8.prepare}}
      - {{id: unit, step: v8.test.yaxunit, needs: [prep]}}
      - {{id: gate, step: gateway, phase: result, needs: [unit], then: [build]}}
      - {{id: build, step: v8.make.cf}}
{footer}"#);
        let raw = serde_yaml::from_str(&yaml).unwrap();
        let config = v8_ci::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
        assert!(!config.cleanup.enabled);
        let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
        assert_eq!(plan.node(&StepId::new("cleanup")).is_some(), !footer.is_empty());
    }
}

#[tokio::test]
async fn gateway_builds_cf_only_on_yes_and_runs_allure_once_on_both_routes() {
    use v8_ci::domain::{ExecutablePlanSnapshot, GatewayBranch, StepState};

    for (split_checks, failed_test, failed_build, second_build) in [
        (false, false, false, false),
        (false, true, false, false),
        (false, false, true, false),
        (true, false, false, false),
        (false, false, false, true),
        (false, true, false, true),
    ] {
        let routes = if split_checks { "then: [unit], else: [va]" } else { "then: [unit, va]" };
        let cfe = if second_build {
            "      - {id: extension, step: v8.make.cfe, needs: [build]}\n"
        } else {
            ""
        };
        let predecessor = if second_build { "extension" } else { "build" };
        let yaml = format!(r#"
version: 2
default_pipeline: ci
infobase: {{type: file}}
pipelines:
  ci:
    steps:
      - {{id: prep, step: v8.prepare}}
      - {{id: syntax, step: v8.syntax, needs: [prep]}}
      - {{id: tests, step: gateway, phase: checks, needs: [syntax], {routes}}}
      - {{id: unit, step: v8.test.yaxunit}}
      - {{id: va-one, step: v8.test.va, block: va}}
      - {{id: va-two, step: v8.test.va, block: va}}
      - {{id: gate, step: gateway, phase: result, needs: [unit, va], then: [build], else: [report]}}
      - {{id: build, step: v8.make.cf}}
{cfe}      - {{id: report, step: report.publish, needs: [{predecessor}]}}
      - {{id: cleanup, step: v8.cleanup}}
"#);
        let raw = serde_yaml::from_str(&yaml).unwrap();
        let cfg = v8_ci::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
        let plan = v8_ci::planner::Planner::build(&cfg, "ci").unwrap();
        let snapshot = ExecutablePlanSnapshot::from_plan(&plan);
        let plan = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
            .unwrap().into_plan().unwrap();
        if second_build {
            let selection = v8_ci::domain::StageSelection {
                ids: plan.nodes().iter()
                    .filter(|node| !matches!(node.payload(), v8_ci::domain::StepPayload::VaBarrier))
                    .filter(|node| node.id().as_str() != "cleanup")
                    .map(|node| node.id().clone()).collect(),
            };
            let selected = v8_ci::planner::Planner::select(&plan, &selection).unwrap();
            let snapshot = ExecutablePlanSnapshot::from_plan(&selected);
            ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
                .unwrap().into_plan().unwrap();
        }
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let mut checks = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        let mut serial = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        if failed_test { checks.outcomes.insert("va-two".into(), StepExecutionOutcome::TestFailed); }
        if failed_build { serial.outcomes.insert("build".into(), StepExecutionOutcome::InfraFailed); }
        let summary = Scheduler::new(&mut store, CancellationToken::new())
            .run_graph(&plan, None, &checks, &mut serial).await.unwrap();
        let build_runs = !failed_test && !split_checks;
        assert_eq!(store.gateway_branch(&StepId::new("gate")),
            Some(if build_runs { GatewayBranch::Yes } else { GatewayBranch::No }));
        let order = summary.start_order();
        let report = StepId::new("report");
        let report_position = order.iter().position(|id| id == &report).unwrap();
        assert_eq!(order.iter().filter(|id| *id == &report).count(), 1);
        assert_eq!(store.state_snapshot().get(&report), Some(&StepState::Succeeded));
        let build_position = order.iter().position(|id| id.as_str() == "build");
        assert_eq!(build_position.is_some(), build_runs);
        if let Some(position) = build_position { assert!(position < report_position); }
        let extension = order.iter().position(|id| id.as_str() == "extension");
        assert_eq!(extension.is_some(), second_build && build_runs);
        if let Some(position) = extension { assert!(position < report_position); }
    }
}

#[test]
fn gateway_join_through_an_intermediate_gateway_survives_selection_snapshot() {
    use v8_ci::domain::{Dependency, ExecutablePlanSnapshot, StageSelection, StepPayload};
    use v8_ci::planner::Planner;

    let raw = serde_yaml::from_str(r#"
version: 2
default_pipeline: ci
infobase: {type: file}
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
      - {id: first, step: gateway, phase: result, needs: [unit], then: [build], else: [report]}
      - {id: build, step: v8.make.cf}
      - {id: second, step: gateway, phase: result, needs: [build], then: [notify]}
      - {id: report, step: report.publish, needs: [second]}
      - {id: notify, step: notify.send}
      - {id: cleanup, step: v8.cleanup}
"#).unwrap();
    let config = v8_ci::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    let selection = StageSelection {
        ids: plan.nodes().iter()
            .filter(|node| !matches!(node.payload(), StepPayload::VaBarrier))
            .filter(|node| node.id().as_str() != "cleanup")
            .map(|node| node.id().clone()).collect(),
    };
    let plan = Planner::select(&plan, &selection).unwrap();
    let snapshot = ExecutablePlanSnapshot::from_plan(&plan);
    let restored = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
        .unwrap().into_plan().unwrap();
    assert!(restored.node(&StepId::new("report")).unwrap().dependencies().iter().any(|dependency|
        matches!(dependency, Dependency::Gateway { via, .. } if via == &[StepId::new("second")])));
}

#[tokio::test]
async fn allure_runs_only_when_a_direct_or_nested_gateway_route_reaches_it() {
    use v8_ci::domain::{Completion, Dependency, ExecutablePlanSnapshot, ReasonCode, StepState};

    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(temp.path().join("sonar-project.properties"), "sonar.projectKey=test\n").unwrap();
    fs::write(&path, r#"
version: 2
default_pipeline: ci
infobase: {type: file}
sonar:
  server_url: http://sonar:9000
  scanner:
    image: scanner@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: syntax, step: v8.syntax, needs: [prep]}
      - {id: outer, step: gateway, phase: checks, needs: [syntax], then: [inner], else: [report]}
      - {id: sonar, step: sonar.scan}
      - {id: inner, step: gateway, phase: checks, needs: [sonar], then: [unit, va]}
      - {id: unit, step: v8.test.yaxunit}
      - {id: va, step: v8.test.va}
      - {id: report, step: report.publish, needs: [unit, va]}
      - {id: cleanup, step: v8.cleanup}
"#).unwrap();
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env.insert("SONAR_TOKEN".into());
    policy.mount_roots.push(temp.path().to_owned());
    let raw = v8_ci::config::load_config(&path, &NoEnv).unwrap();
    let config = v8_ci::config::resolve_config(raw, Selection::default(), &policy).unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
    let snapshot = ExecutablePlanSnapshot::from_plan(&plan);
    let plan = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
        .unwrap().into_plan().unwrap();
    let report = StepId::new("report");
    let unit = StepId::new("unit");
    assert!(plan.node(&report).unwrap().dependencies().iter().any(|dependency|
        matches!(dependency, Dependency::Gateway { via, .. } if via.contains(&unit))));
    for (failure, runs_unit, runs_report) in [
        (None, true, true),
        (Some("syntax"), false, true),
        (Some("sonar"), false, false),
        (Some("unit"), true, true),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let mut checks = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        let mut serial = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        if let Some(id) = failure { checks.outcomes.insert(id.into(), StepExecutionOutcome::TestFailed); }
        let summary = Scheduler::new(&mut store, CancellationToken::new())
            .run_graph(&plan, None, &checks, &mut serial).await.unwrap();
        let order = summary.start_order();
        let states = store.state_snapshot();
        let completions = states.iter().filter(|(id, _)| *id != &report).filter_map(|(id, state)| match state {
            StepState::Succeeded if id.as_str() == "prep" => Some(Completion::artifact_succeeded(id.clone())),
            StepState::Succeeded => Some(Completion::succeeded(id.clone())),
            StepState::Skipped { reason } if reason.code == ReasonCode::Gateway => Some(Completion::GatewaySkipped(id.clone())),
            state if state.is_terminal() => Some(Completion::terminal(id.clone())),
            _ => None,
        }).collect::<Vec<_>>();
        let routes = ["outer", "inner"].into_iter().map(StepId::new)
            .filter_map(|id| store.gateway_branch(&id).map(|branch| (id, branch))).collect();
        assert_eq!(plan.ready_after_with_routes(&completions, &routes).contains(&report), runs_report, "failure={failure:?}");
        assert_eq!(order.contains(&unit), runs_unit, "failure={failure:?}");
        assert_eq!(order.iter().filter(|id| *id == &report).count(), usize::from(runs_report), "failure={failure:?}");
        if runs_unit {
            assert!(order.iter().position(|id| id == &unit) < order.iter().position(|id| id == &report));
        }
        if !runs_report {
            let Some(StepState::Skipped { reason }) = states.get(&report) else {
                panic!("expected report to be skipped");
            };
            assert!(reason.message.contains("Шлюз outer выбрал «Да»"));
            assert!(reason.message.contains("Обходной этап unit пропущен"));
            assert!(reason.message.contains("Обходной этап va пропущен"));
            assert!(reason.message.contains("Шлюз inner выбрал «Нет»"));
            assert!(reason.message.contains("этап sonar завершился ошибкой проверки"));
        }
    }
}

#[tokio::test]
async fn gateway_join_waits_for_checks_on_either_route() {
    use v8_ci::domain::{Dependency, ExecutablePlanSnapshot, GatewayBranch, StageSelection, StepState};

    for (syntax_fails, unit_fails, explicit_join, reversed, two_branch_inputs) in [
        (false, false, false, false, false),
        (true, false, false, false, false),
        (false, true, false, false, true),
        (true, false, false, false, true),
        (false, false, true, false, true),
        (true, false, true, false, true),
        (true, false, false, true, true),
        (false, false, false, true, true),
    ] {
        let branch_checks = if two_branch_inputs { "[unit, va-one]" } else { "[unit]" };
        let initial_checks = if two_branch_inputs { "[syntax, va-two]" } else { "[syntax, va-one, va-two]" };
        let (yes, no) = if reversed { ("[follow-up]", branch_checks) }
            else { (branch_checks, "[follow-up]") };
        let direct = if reversed { GatewayBranch::Yes } else { GatewayBranch::No };
        let runs_checks = syntax_fails == reversed;
        let downstream = if explicit_join {
            "      - {id: follow-up, step: notify.send, needs: [unit, va-one, va-two]}"
        } else {
            "      - {id: follow-up, step: report.publish, needs: []}"
        };
        let raw = serde_yaml::from_str(&format!(r#"
version: 2
default_pipeline: ci
scheduling: {{max_parallel: 4}}
infobase: {{type: file}}
pipelines:
  ci:
    steps:
      - {{id: prep, step: v8.prepare}}
      - {{id: start-checks, step: gateway, phase: checks, needs: [prep], then: {initial_checks}}}
      - {{id: syntax, step: v8.syntax, needs: [prep]}}
      - {{id: gate, step: gateway, phase: checks, needs: [syntax], then: {yes}, else: {no}}}
      - {{id: unit, step: v8.test.yaxunit, needs: [prep]}}
      - {{id: va-one, step: v8.test.va, needs: [prep]}}
      - {{id: va-two, step: v8.test.va, needs: [prep]}}
{downstream}
      - {{id: cleanup, step: v8.cleanup}}
"#)).unwrap();
        let cfg = v8_ci::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
        let plan = v8_ci::planner::Planner::build(&cfg, "ci").unwrap();
        let snapshot = ExecutablePlanSnapshot::from_plan(&plan);
        let mut old_snapshot = serde_json::to_value(&snapshot).unwrap();
        let old_nodes = old_snapshot["nodes"].as_array_mut().unwrap();
        let old_report = old_nodes.iter_mut().find(|node| node["id"] == "follow-up").unwrap();
        let old_control = old_report["dependencies"].as_array_mut().unwrap().iter_mut()
            .find_map(|dependency| dependency.get_mut("gateway")).unwrap();
        old_control.as_object_mut().unwrap().remove("via");
        let old_plan = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&old_snapshot).unwrap())
            .unwrap().into_plan().unwrap();
        let completed = old_plan.nodes().iter().filter(|node| node.id().as_str() != "follow-up")
            .map(|node| v8_ci::domain::Completion::succeeded(node.id().clone())).collect::<Vec<_>>();
        let route = BTreeMap::from([(StepId::new("gate"), if reversed { GatewayBranch::No } else { GatewayBranch::Yes })]);
        assert!(!old_plan.ready_after_with_routes(&completed, &route).contains(&StepId::new("follow-up")));
        if explicit_join {
            let mut altered = serde_json::to_value(&snapshot).unwrap();
            let follow_up = altered["nodes"].as_array_mut().unwrap().iter_mut()
                .find(|node| node["id"] == "follow-up").unwrap();
            let dependencies = follow_up["dependencies"].as_array_mut().unwrap();
            let explicit = dependencies.iter().position(|dependency|
                dependency["pipeline-terminal"]["nodes"] == serde_json::json!(["unit", "va-one", "va-two"])).unwrap();
            dependencies.remove(explicit);
            assert!(ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&altered).unwrap())
                .unwrap().into_plan().is_err());
        }
        let plan = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
            .unwrap().into_plan().unwrap();
        let follow_up = StepId::new("follow-up");
        let unit = StepId::new("unit");
        let expected_inputs = if two_branch_inputs { vec![unit.clone(), StepId::new("va-one")] } else { vec![unit.clone()] };
        assert!(plan.node(&follow_up).unwrap().dependencies().iter().any(|dependency|
            matches!(dependency, Dependency::Gateway { branch, via, .. }
                if *branch == direct && via == &expected_inputs)));
        let selection = StageSelection {
            ids: ["prep", "start-checks", "syntax", "gate", "follow-up"].into_iter().map(StepId::new).collect(),
        };
        let selected = v8_ci::planner::Planner::select(&plan, &selection);
        if explicit_join {
            assert!(selected.is_err());
        } else {
            let selected = selected.unwrap();
            let snapshot = ExecutablePlanSnapshot::from_plan(&selected);
            let selected = ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
                .unwrap().into_plan().unwrap();
            assert!(selected.node(&follow_up).unwrap().dependencies().iter().any(|dependency|
                matches!(dependency, Dependency::Gateway { via, .. } if via.is_empty())));
        }

        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.write_plan(&plan).unwrap();
        let scope = plan.prefix_through(&StepId::new("cleanup")).unwrap();
        let mut checks = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        if syntax_fails { checks.outcomes.insert("syntax".into(), StepExecutionOutcome::TestFailed); }
        if unit_fails { checks.outcomes.insert("unit".into(), StepExecutionOutcome::TestFailed); }
        let mut serial = GatewayExecutors { outcomes: Default::default(), executed: Default::default() };
        let summary = Scheduler::new(&mut store, CancellationToken::new())
            .run_graph(&plan, Some(&scope), &checks, &mut serial).await.unwrap();
        assert_eq!(store.gateway_branch(&StepId::new("gate")), Some(if syntax_fails { GatewayBranch::No } else { GatewayBranch::Yes }));
        assert_eq!(store.state_snapshot().get(&follow_up), Some(&StepState::Succeeded));
        let record: serde_json::Value = serde_json::from_slice(
            &fs::read(store.root().join("run.json")).unwrap(),
        ).unwrap();
        assert_eq!(record["states"]["follow-up"]["state"], "succeeded");
        assert_eq!(checks.executed.lock().unwrap().iter().any(|id| id == "unit"), runs_checks);
        let order = summary.start_order();
        let report_position = order.iter().position(|id| id == &follow_up).unwrap();
        assert_eq!(order.iter().filter(|id| *id == &follow_up).count(), 1);
        for id in ["syntax", "va-two"].into_iter().chain(runs_checks.then_some("unit"))
            .chain((runs_checks || !two_branch_inputs).then_some("va-one")) {
            assert!(order.iter().position(|step| step.as_str() == id).unwrap() < report_position);
        }
        let continued = Scheduler::new(&mut store, CancellationToken::new())
            .run_graph(&plan, Some(&scope), &checks, &mut serial).await.unwrap();
        assert!(!continued.start_order().contains(&follow_up));
    }
}
