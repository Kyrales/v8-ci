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
    fn get(&self, _: &str) -> Result<Option<String>, EnvError> {
        Ok(None)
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
#[async_trait]
impl GraphStepExecutor for Checks {
    async fn execute(
        &self,
        _: &mut RunStoreAccess<'_>,
        stage: GraphStage,
        cancellation: CancellationToken,
    ) -> GraphWorkerResult {
        let id = stage.node.id().as_str().to_owned();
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
        let resources_quiescent = !matches!(&outcome, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "test.unsafe");
        GraphWorkerResult {
            id: stage.node.id().clone(),
            outcome,
            resources_quiescent,
            materialized: Vec::new(),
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
