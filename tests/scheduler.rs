use async_trait::async_trait;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::time::Duration;
use tempfile::tempdir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{
    EnvError, EnvSource, ExecSpec, HostPolicy, PipelineConfig, RedactionSet, Selection, StepKind,
    StepSpec, load_config, resolve_config,
};
use v8_ci::domain::{AppExitCode, PlanNode, ReasonCode, StateReason, StepId};
use v8_ci::planner::{Planner, PlannerError};
use v8_ci::run_store::RunStore;
use v8_ci::scheduler::{
    RetryQuiescence, Scheduler, StageExecutionContext, StepExecutionOutcome, StepExecutor,
};

fn built_in(step: StepKind) -> StepSpec {
    built_in_with_retry(step, 0)
}

fn built_in_with_retry(step: StepKind, retry: u8) -> StepSpec {
    StepSpec::BuiltIn {
        needs: None,
        va_selection: None,
        extensions: None,
        step,
        timeout: None,
        retry,
    }
}

fn exec(name: &str) -> StepSpec {
    StepSpec::Exec(ExecSpec {
        command: PathBuf::from(name),
        args: Vec::new(),
        cwd: PathBuf::from("project"),
        env: BTreeMap::new(),
        timeout: None,
    })
}

#[derive(Clone)]
struct TestEnv(BTreeMap<String, String>);

impl EnvSource for TestEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok(self.0.get(name).cloned())
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn plan(steps: Vec<StepSpec>) -> v8_ci::domain::Plan {
    plan_with_version(steps, 1)
}

fn plan_with_version(steps: Vec<StepSpec>, version: u8) -> v8_ci::domain::Plan {
    let fixture_root = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let env = TestEnv(BTreeMap::from([
        (
            "FILE_SEED".to_owned(),
            fixture_root.join("base.1CD").to_string_lossy().into_owned(),
        ),
        ("FILE_PASSWORD".to_owned(), "test-secret".to_owned()),
    ]));
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env = BTreeSet::from(["FILE_SEED".to_owned(), "FILE_PASSWORD".to_owned()]);
    let raw = load_config(&fixture_root.join("minimal-file.yaml"), &env).expect("load fixture");
    let mut config =
        resolve_config(raw, Selection::default(), &policy).expect("resolve fixture config");
    config.version = version;
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            steps,
            execution_mode: Default::default(),
        },
    );
    Planner::build(&config, "ci").expect("valid plan")
}

#[tokio::test]
async fn failed_v2_test_skips_make_and_release_but_runs_notify_and_cleanup() {
    let plan = plan_with_version(
        vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Yaxunit),
            built_in(StepKind::Va),
            built_in(StepKind::ReportPublish),
            built_in(StepKind::MakeCf),
            built_in(StepKind::ReleasePublish),
            built_in(StepKind::NotifySend),
            built_in(StepKind::Cleanup),
        ],
        2,
    );
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.va", StepExecutionOutcome::Succeeded),
    ]);

    let (summary, _) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert!(matches!(
        summary.outcome(&StepId::new("v8.make.cf")),
        Some(StepExecutionOutcome::Skipped { .. })
    ));
    assert!(matches!(
        summary.outcome(&StepId::new("release.publish")),
        Some(StepExecutionOutcome::Skipped { .. })
    ));
    assert!(executor.starts().contains(&"notify.send".to_owned()));
    assert!(executor.starts().contains(&"v8.cleanup".to_owned()));
    assert_eq!(summary.exit_code(), AppExitCode::Test);
}

#[derive(Default)]
struct FakeExecutor {
    scripts: Mutex<BTreeMap<String, VecDeque<StepExecutionOutcome>>>,
    delays: Mutex<BTreeMap<String, Duration>>,
    starts: Mutex<Vec<String>>,
    active: AtomicUsize,
    maximum_active: AtomicUsize,
    guard: Mutex<BTreeMap<String, RetryQuiescence>>,
    guard_delays: Mutex<BTreeMap<String, Duration>>,
    guard_calls: AtomicUsize,
    guard_entered: AtomicBool,
}

impl FakeExecutor {
    fn scripted(entries: impl IntoIterator<Item = (&'static str, StepExecutionOutcome)>) -> Self {
        let scripts = entries.into_iter().fold(
            BTreeMap::<String, VecDeque<StepExecutionOutcome>>::new(),
            |mut scripts, (id, outcome)| {
                scripts.entry(id.to_owned()).or_default().push_back(outcome);
                scripts
            },
        );
        Self {
            scripts: Mutex::new(scripts),
            ..Self::default()
        }
    }

    fn delay(&self, id: &str, delay: Duration) {
        self.delays
            .lock()
            .expect("delays lock")
            .insert(id.to_owned(), delay);
    }

    fn block_retry(&self, id: &str) {
        self.guard.lock().expect("guard lock").insert(
            id.to_owned(),
            RetryQuiescence::OwnedResourcesRemain {
                cause: StateReason::new(ReasonCode::Other, "owned 1cv8 process remains"),
            },
        );
    }

    fn delay_guard(&self, id: &str, delay: Duration) {
        self.guard_delays
            .lock()
            .expect("guard delays lock")
            .insert(id.to_owned(), delay);
    }

    fn starts(&self) -> Vec<String> {
        self.starts.lock().expect("starts lock").clone()
    }

    fn maximum_active(&self) -> usize {
        self.maximum_active.load(Ordering::SeqCst)
    }
}

struct ActiveGuard<'a>(&'a AtomicUsize);

impl Drop for ActiveGuard<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::SeqCst);
    }
}

#[async_trait]
impl StepExecutor for FakeExecutor {
    async fn execute(
        &self,
        node: &PlanNode,
        context: StageExecutionContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        context
            .log
            .message(
                "ТЕСТ",
                format!("executor {}; attempt={}", node.id(), context.attempt),
            )
            .await
            .expect("stage log");
        self.starts
            .lock()
            .expect("starts lock")
            .push(node.id().as_str().to_owned());
        let active = self.active.fetch_add(1, Ordering::SeqCst) + 1;
        self.maximum_active.fetch_max(active, Ordering::SeqCst);
        let _active = ActiveGuard(&self.active);
        let delay = self
            .delays
            .lock()
            .expect("delays lock")
            .get(node.id().as_str())
            .copied()
            .unwrap_or_default();
        tokio::select! {
            () = cancellation.cancelled() => {
                tokio::time::sleep(Duration::from_millis(10)).await;
                StepExecutionOutcome::Cancelled
            }
            () = tokio::time::sleep(delay) => self
                .scripts
                .lock()
                .expect("scripts lock")
                .get_mut(node.id().as_str())
                .and_then(VecDeque::pop_front)
                .unwrap_or(StepExecutionOutcome::Succeeded),
        }
    }

    async fn quiesce_before_retry(
        &self,
        node: &PlanNode,
        _cancellation: CancellationToken,
    ) -> RetryQuiescence {
        self.guard_calls.fetch_add(1, Ordering::SeqCst);
        self.guard_entered.store(true, Ordering::SeqCst);
        let delay = self
            .guard_delays
            .lock()
            .expect("guard delays lock")
            .get(node.id().as_str())
            .copied()
            .unwrap_or_default();
        tokio::time::sleep(delay).await;
        self.guard
            .lock()
            .expect("guard lock")
            .get(node.id().as_str())
            .cloned()
            .unwrap_or(RetryQuiescence::Clean)
    }
}

#[tokio::test]
async fn scheduler_creates_one_complete_root_log_for_every_planned_step() {
    let plan = plan_with_version(
        vec![
            built_in(StepKind::Prepare),
            built_in_with_retry(StepKind::Yaxunit, 1),
            built_in(StepKind::MakeCf),
            built_in(StepKind::ReleasePublish),
            built_in(StepKind::NotifySend),
            built_in(StepKind::Cleanup),
        ],
        2,
    );
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
    ]);
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    Scheduler::new(&mut store, CancellationToken::new())
        .run(&plan, &executor, 2)
        .await
        .unwrap();

    for node in plan.nodes() {
        let name = format!("{}.log", node.id().as_str().replace('.', "_"));
        let text = fs::read_to_string(store.root().join(name)).unwrap();
        assert!(
            text.contains("[ЭТАП] Конец: результат="),
            "missing terminal event for {}",
            node.id()
        );
        assert_eq!(text.matches("[ЗАПУСК] id=").count(), 1);
        assert!(text.contains(&format!("этап={}", node.id())));
        assert!(text.contains("часовой пояс=Europe/Moscow"));
    }
    let retry = fs::read_to_string(store.root().join("v8_test_yaxunit.log")).unwrap();
    assert!(retry.contains("attempt=1"));
    assert!(retry.contains("attempt=2"));
    assert!(retry.contains("[ПОПЫТКА] Начало: 1 из максимум 2"));
    assert!(retry.contains("результат=тесты не пройдены"));
    let skipped = fs::read_to_string(store.root().join("v8_make_cf.log")).unwrap();
    assert!(skipped.contains("результат=пропущено"));
    assert!(!executor.starts().contains(&"v8.make.cf".to_owned()));
}

async fn run(
    plan: &v8_ci::domain::Plan,
    executor: &FakeExecutor,
    max_parallel: usize,
    cancellation: CancellationToken,
) -> (v8_ci::scheduler::RunSummary, serde_json::Value) {
    let temp = tempdir().expect("temporary build root");
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("run store");
    let summary = Scheduler::new(&mut store, cancellation)
        .run(plan, executor, max_parallel)
        .await
        .expect("scheduler run");
    let record = serde_json::from_slice(
        &fs::read(store.root().join("run.json")).expect("durable run record"),
    )
    .expect("run JSON");
    (summary, record)
}

#[tokio::test]
async fn failed_yaxunit_does_not_block_va_and_report() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
    ]);
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.va", StepExecutionOutcome::Succeeded),
    ]);

    let (summary, _) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert_eq!(
        summary
            .start_order()
            .iter()
            .map(StepId::as_str)
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.test.yaxunit",
            "v8.test.va",
            "report.publish"
        ]
    );
    assert_eq!(summary.exit_code(), AppExitCode::Test);
}

#[tokio::test]
async fn skipped_tests_satisfy_report_terminal_fan_in() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
    ]);
    let executor = FakeExecutor::scripted([("v8.prepare", StepExecutionOutcome::InfraFailed)]);

    let (summary, record) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert!(matches!(
        summary.outcome(&StepId::new("v8.test.yaxunit")),
        Some(StepExecutionOutcome::Skipped { cause })
            if cause.code == ReasonCode::Dependency
    ));
    assert!(matches!(
        summary.outcome(&StepId::new("v8.test.va")),
        Some(StepExecutionOutcome::Skipped { cause })
            if cause.code == ReasonCode::Dependency
    ));
    assert_eq!(executor.starts(), ["v8.prepare", "report.publish"]);
    assert_eq!(record["states"]["v8.test.va"]["state"], "skipped");
    assert_eq!(summary.exit_code(), AppExitCode::Infra);
}

#[tokio::test]
async fn ready_nodes_start_in_stable_ordinal_order_under_concurrency() {
    let plan = plan(vec![exec("zero"), exec("one"), exec("two"), exec("three")]);
    let executor = FakeExecutor::default();
    for id in ["exec.0", "exec.1", "exec.2", "exec.3"] {
        executor.delay(id, Duration::from_millis(20));
    }

    let (summary, _) = run(&plan, &executor, 2, CancellationToken::new()).await;

    assert_eq!(executor.starts(), ["exec.0", "exec.1", "exec.2", "exec.3"]);
    assert_eq!(summary.exit_code(), AppExitCode::Success);
}

#[tokio::test]
async fn max_parallel_bounds_active_executions() {
    let plan = plan(vec![exec("zero"), exec("one"), exec("two"), exec("three")]);
    let executor = FakeExecutor::default();
    for id in ["exec.0", "exec.1", "exec.2", "exec.3"] {
        executor.delay(id, Duration::from_millis(20));
    }

    run(&plan, &executor, 2, CancellationToken::new()).await;

    assert_eq!(executor.maximum_active(), 2);
}

#[tokio::test]
async fn partial_results_are_retained_deterministically() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
    ]);
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.va", StepExecutionOutcome::InfraFailed),
    ]);

    let (summary, _) = run(&plan, &executor, 2, CancellationToken::new()).await;

    assert_eq!(
        summary.outcome(&StepId::new("v8.test.yaxunit")),
        Some(&StepExecutionOutcome::TestFailed)
    );
    assert_eq!(
        summary.outcome(&StepId::new("v8.test.va")),
        Some(&StepExecutionOutcome::InfraFailed)
    );
    assert_eq!(
        summary.outcome(&StepId::new("report.publish")),
        Some(&StepExecutionOutcome::Succeeded)
    );
    assert_eq!(summary.exit_code(), AppExitCode::Infra);
}

#[tokio::test]
async fn cancellation_starts_no_new_work_and_awaits_owned_shutdown() {
    let plan = plan(vec![exec("running"), exec("pending")]);
    let executor = FakeExecutor::default();
    executor.delay("exec.0", Duration::from_secs(30));
    let cancellation = CancellationToken::new();
    let trigger = cancellation.clone();
    tokio::spawn(async move {
        tokio::time::sleep(Duration::from_millis(20)).await;
        trigger.cancel();
    });

    let (summary, record) = run(&plan, &executor, 1, cancellation).await;

    assert_eq!(executor.starts(), ["exec.0"]);
    assert_eq!(executor.active.load(Ordering::SeqCst), 0);
    assert_eq!(summary.exit_code(), AppExitCode::Cancelled);
    assert_eq!(record["states"]["exec.0"]["state"], "cancelled");
    assert_eq!(record["states"]["exec.1"]["state"], "cancelled");
}

#[tokio::test]
async fn clean_quiescence_guard_allows_test_retry_to_succeed() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in_with_retry(StepKind::Yaxunit, 1),
    ]);
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.yaxunit", StepExecutionOutcome::Succeeded),
    ]);

    let (summary, record) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert_eq!(
        executor.starts(),
        ["v8.prepare", "v8.test.yaxunit", "v8.test.yaxunit"]
    );
    assert_eq!(executor.guard_calls.load(Ordering::SeqCst), 1);
    assert_eq!(
        record["attempt_history"]["v8.test.yaxunit"]
            .as_array()
            .unwrap()
            .iter()
            .map(|attempt| attempt["outcome"].as_str().unwrap())
            .collect::<Vec<_>>(),
        ["test-failed", "succeeded"]
    );
    assert_eq!(
        record["attempt_history"]["v8.test.yaxunit"][0]["reason"]["code"],
        "attempt.test-failed"
    );
    assert_eq!(
        record["attempt_history"]["v8.test.yaxunit"][0]["reason"]["message"],
        "tests failed"
    );
    assert_eq!(summary.exit_code(), AppExitCode::Success);
}

#[tokio::test]
async fn planner_refuses_retry_for_non_test_steps() {
    let fixture_root = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let env = TestEnv(BTreeMap::from([
        (
            "FILE_SEED".to_owned(),
            fixture_root.join("base.1CD").to_string_lossy().into_owned(),
        ),
        ("FILE_PASSWORD".to_owned(), "test-secret".to_owned()),
    ]));
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env = BTreeSet::from(["FILE_SEED".to_owned(), "FILE_PASSWORD".to_owned()]);
    let raw = load_config(&fixture_root.join("minimal-file.yaml"), &env).expect("load fixture");
    let mut config =
        resolve_config(raw, Selection::default(), &policy).expect("resolve fixture config");
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            execution_mode: Default::default(),
            steps: vec![built_in_with_retry(StepKind::Prepare, 1)],
        },
    );

    assert!(matches!(
        Planner::build(&config, "ci"),
        Err(PlannerError::InvalidRetry { step }) if step == StepId::new("v8.prepare")
    ));
}

#[tokio::test]
async fn fake_orphan_blocks_retry_without_new_materialization() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in_with_retry(StepKind::Yaxunit, 1),
    ]);
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.yaxunit", StepExecutionOutcome::Succeeded),
    ]);
    executor.block_retry("v8.test.yaxunit");

    let (summary, record) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert_eq!(executor.starts(), ["v8.prepare", "v8.test.yaxunit"]);
    assert!(matches!(
        summary.outcome(&StepId::new("v8.test.yaxunit")),
        Some(StepExecutionOutcome::InfraFailedWithReason { reason })
            if reason.code == "retry.quiescence"
    ));
    assert_eq!(record["errors"][0]["code"], "retry.quiescence");
    assert!(
        record["errors"][0]["message"]
            .as_str()
            .unwrap()
            .contains("owned 1cv8 process remains")
    );
    assert_eq!(summary.exit_code(), AppExitCode::Infra);
}

#[tokio::test]
async fn typed_infrastructure_reason_survives_attempt_and_terminal_audit() {
    let plan = plan(vec![built_in(StepKind::Prepare)]);
    let executor = FakeExecutor::scripted([(
        "v8.prepare",
        StepExecutionOutcome::infra("test.provider", "provider materialization failed"),
    )]);

    let (summary, record) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert_eq!(summary.exit_code(), AppExitCode::Infra);
    assert_eq!(
        record["attempt_history"]["v8.prepare"][0]["reason"]["code"],
        "test.provider"
    );
    assert_eq!(record["errors"].as_array().unwrap().len(), 1);
    assert_eq!(record["errors"][0]["code"], "test.provider");
    assert!(
        record["errors"][0]["message"]
            .as_str()
            .unwrap()
            .contains("materialization")
    );
}

#[tokio::test]
async fn executor_skip_is_persisted_with_its_typed_cause() {
    let plan = plan(vec![exec("policy-controlled")]);
    let executor = FakeExecutor::scripted([(
        "exec.0",
        StepExecutionOutcome::Skipped {
            cause: StateReason::new(ReasonCode::Policy, "disabled by host policy"),
        },
    )]);

    let (summary, record) = run(&plan, &executor, 1, CancellationToken::new()).await;

    assert!(matches!(
        summary.outcome(&StepId::new("exec.0")),
        Some(StepExecutionOutcome::Skipped { cause }) if cause.code == ReasonCode::Policy
    ));
    assert_eq!(record["states"]["exec.0"]["state"], "skipped");
    assert_eq!(record["states"]["exec.0"]["reason"]["code"], "policy");
}

#[tokio::test]
async fn cancellation_during_quiescence_does_not_start_a_retry_attempt() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in_with_retry(StepKind::Yaxunit, 1),
    ]);
    let executor = FakeExecutor::scripted([
        ("v8.test.yaxunit", StepExecutionOutcome::TestFailed),
        ("v8.test.yaxunit", StepExecutionOutcome::Succeeded),
    ]);
    executor.delay_guard("v8.test.yaxunit", Duration::from_millis(100));
    let cancellation = CancellationToken::new();
    let trigger = cancellation.clone();
    let guard_entered = &executor.guard_entered;
    let cancellation_future = async move {
        while !guard_entered.load(Ordering::SeqCst) {
            tokio::task::yield_now().await;
        }
        trigger.cancel();
    };
    tokio::pin!(cancellation_future);
    let run_future = run(&plan, &executor, 1, cancellation);
    let ((summary, _), ()) = tokio::join!(run_future, cancellation_future);

    assert_eq!(executor.starts(), ["v8.prepare", "v8.test.yaxunit"]);
    assert_eq!(summary.exit_code(), AppExitCode::Cancelled);
}

struct BlockExecutor {
    fake: FakeExecutor,
}

#[async_trait]
impl v8_ci::scheduler::StoreStepExecutor for BlockExecutor {
    async fn execute(
        &mut self,
        _store: &mut RunStore,
        node: &PlanNode,
        context: StageExecutionContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.fake.execute(node, context, cancellation).await
    }
    fn supports_va_block(&self) -> bool {
        true
    }
    async fn execute_va_block(
        &mut self,
        store: &mut RunStore,
        stages: Vec<v8_ci::scheduler::VaBlockStage>,
        cancellation: CancellationToken,
    ) -> Vec<(StepId, StepExecutionOutcome)> {
        let states = store.state_snapshot();
        assert!(
            stages.iter().all(
                |stage| states.get(stage.node.id()) == Some(&v8_ci::domain::StepState::Running)
            )
        );
        let fake = &self.fake;
        let workers = stages
            .into_iter()
            .map(|stage| {
                let cancellation = cancellation.child_token();
                Box::pin(async move {
                    let outcome = fake.execute(&stage.node, stage.context, cancellation).await;
                    (stage.node.id().clone(), outcome)
                }) as v8_ci::scheduler::VaWorkerFuture<'_>
            })
            .collect();
        v8_ci::scheduler::join_va_workers(workers).await
    }
}

#[tokio::test]
async fn store_scheduler_runs_every_va_group_together_and_waits_after_failure() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        exec("after"),
    ]);
    let fake = FakeExecutor::scripted([("v8.test.va.2", StepExecutionOutcome::TestFailed)]);
    for id in [
        "v8.test.va.1",
        "v8.test.va.2",
        "v8.test.va.3",
        "v8.test.va.4",
        "v8.test.va.5",
    ] {
        fake.delay(id, Duration::from_millis(30));
    }
    let mut executor = BlockExecutor { fake };
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let summary = Scheduler::new(&mut store, CancellationToken::new())
        .run_serial(&plan, &mut executor)
        .await
        .unwrap();
    assert_eq!(executor.fake.maximum_active.load(Ordering::SeqCst), 5);
    assert_eq!(summary.exit_code(), AppExitCode::Test);
    for id in [
        "v8.test.va.1",
        "v8.test.va.3",
        "v8.test.va.4",
        "v8.test.va.5",
        "exec.6",
    ] {
        assert_eq!(
            summary.outcome(&StepId::new(id)),
            Some(&StepExecutionOutcome::Succeeded)
        );
    }
    assert_eq!(executor.fake.starts().last().unwrap(), "exec.6");
}

#[tokio::test]
async fn staged_store_scheduler_runs_the_whole_va_block() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        exec("after"),
    ]);
    let prefix = plan.prefix_through(&StepId::new("v8.test.va")).unwrap();
    let fake = FakeExecutor::default();
    fake.delay("v8.test.va.1", Duration::from_millis(20));
    fake.delay("v8.test.va.2", Duration::from_millis(20));
    let mut executor = BlockExecutor { fake };
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store.write_plan(&plan).unwrap();
    let summary = Scheduler::new(&mut store, CancellationToken::new())
        .run_serial_prefix(&plan, &prefix, &mut executor)
        .await
        .unwrap();
    assert_eq!(executor.fake.maximum_active.load(Ordering::SeqCst), 2);
    assert_eq!(
        summary.outcome(&StepId::new("v8.test.va.1")),
        Some(&StepExecutionOutcome::Succeeded)
    );
    assert_eq!(
        summary.outcome(&StepId::new("v8.test.va.2")),
        Some(&StepExecutionOutcome::Succeeded)
    );
    assert!(summary.outcome(&StepId::new("exec.3")).is_none());
}

#[tokio::test]
async fn legacy_va_with_retry_does_not_repeat_infrastructure_failure() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in_with_retry(StepKind::Va, 2),
    ]);
    assert!(
        plan.node(&StepId::new("v8.test.va"))
            .unwrap()
            .va_group()
            .is_none()
    );
    let fake = FakeExecutor::scripted([
        ("v8.test.va", StepExecutionOutcome::InfraFailed),
        ("v8.test.va", StepExecutionOutcome::Succeeded),
    ]);
    let (summary, record) = run(&plan, &fake, 1, CancellationToken::new()).await;
    assert_eq!(summary.exit_code(), AppExitCode::Infra);
    assert_eq!(fake.starts(), ["v8.prepare", "v8.test.va"]);
    assert_eq!(
        record["attempt_history"]["v8.test.va"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    let mut executor = BlockExecutor {
        fake: FakeExecutor::scripted([
            ("v8.test.va", StepExecutionOutcome::InfraFailed),
            ("v8.test.va", StepExecutionOutcome::Succeeded),
        ]),
    };
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let summary = Scheduler::new(&mut store, CancellationToken::new())
        .run_serial(&plan, &mut executor)
        .await
        .unwrap();
    assert_eq!(summary.exit_code(), AppExitCode::Infra);
    assert_eq!(executor.fake.starts(), ["v8.prepare", "v8.test.va"]);
}

#[tokio::test]
async fn syntax_retries_infrastructure_but_never_confirmed_syntax_errors() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in_with_retry(StepKind::Syntax, 1),
    ]);
    for (first, count, exit) in [
        (StepExecutionOutcome::InfraFailed, 3, AppExitCode::Success),
        (StepExecutionOutcome::TestFailed, 2, AppExitCode::Test),
        (
            StepExecutionOutcome::infra("server.infobase.corrupted", "corrupted"),
            2,
            AppExitCode::Infra,
        ),
    ] {
        let fake = FakeExecutor::scripted([
            ("v8.syntax", first.clone()),
            ("v8.syntax", StepExecutionOutcome::Succeeded),
        ]);
        let (summary, _) = run(&plan, &fake, 1, CancellationToken::new()).await;
        assert_eq!(fake.starts().len(), count);
        assert_eq!(summary.exit_code(), exit);
        let mut serial = BlockExecutor {
            fake: FakeExecutor::scripted([
                ("v8.syntax", first),
                ("v8.syntax", StepExecutionOutcome::Succeeded),
            ]),
        };
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let summary = Scheduler::new(&mut store, CancellationToken::new())
            .run_serial(&plan, &mut serial)
            .await
            .unwrap();
        assert_eq!(serial.fake.starts().len(), count);
        assert_eq!(summary.exit_code(), exit);
    }
}

struct CancellingBlockExecutor {
    trigger: CancellationToken,
}
#[async_trait]
impl v8_ci::scheduler::StoreStepExecutor for CancellingBlockExecutor {
    async fn execute(
        &mut self,
        _store: &mut RunStore,
        _node: &PlanNode,
        _context: StageExecutionContext,
        _cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        StepExecutionOutcome::Succeeded
    }
    fn supports_va_block(&self) -> bool {
        true
    }
    async fn execute_va_block(
        &mut self,
        _store: &mut RunStore,
        stages: Vec<v8_ci::scheduler::VaBlockStage>,
        _cancellation: CancellationToken,
    ) -> Vec<(StepId, StepExecutionOutcome)> {
        self.trigger.cancel();
        stages
            .into_iter()
            .enumerate()
            .map(|(i, s)| {
                (
                    s.node.id().clone(),
                    if i == 0 {
                        StepExecutionOutcome::Succeeded
                    } else {
                        StepExecutionOutcome::Cancelled
                    },
                )
            })
            .collect()
    }
}
#[tokio::test]
async fn va_cancellation_preserves_completed_sibling() {
    let plan = plan(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
    ]);
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let token = CancellationToken::new();
    let summary = Scheduler::new(&mut store, token.clone())
        .run_serial(&plan, &mut CancellingBlockExecutor { trigger: token })
        .await
        .unwrap();
    assert_eq!(
        summary.outcome(&StepId::new("v8.test.va.1")),
        Some(&StepExecutionOutcome::Succeeded)
    );
    assert_eq!(
        summary.outcome(&StepId::new("v8.test.va.2")),
        Some(&StepExecutionOutcome::Cancelled)
    );
    assert_eq!(summary.exit_code(), AppExitCode::Cancelled);
}
