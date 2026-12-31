use crate::domain::{
    AppExitCode, Dependency, GatewayBranch, Plan, PlanNode, PlanPrefix, ReasonCode, StateReason, StepId,
    StepOrdinal, StepPayload, StepState, aggregate_exit,
};
use crate::progress::{ProgressLevel, ProgressReporter, format_duration};
use crate::run_store::{RunStore, RunStoreAccess, RunStoreError};
use crate::stage_log::{
    StageLogError, StageLogHandle, StageLogWriter, format_human_duration, localized_outcome,
};
use async_trait::async_trait;
use std::collections::{BTreeMap, BTreeSet};
use std::future::{Future, poll_fn};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::task::Poll;
use tokio_util::sync::CancellationToken;

mod gateway;

pub(crate) const UNSAFE_RESOURCE_SKIP: &str = "consumer resources are not confirmed quiescent";
mod graph;
pub(crate) use graph::consumer_stage;
pub use graph::{GraphStage, GraphStepExecutor, GraphWorkerResult};

pub(crate) const PREPARE_RESERVATION_CODE: &str = "prepare.reservation";
const PREPARE_RESERVATION_SKIP: &str = "v8.prepare failed [prepare.reservation]";

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum StepExecutionOutcome {
    Succeeded,
    TestFailed,
    InfraFailed,
    InfraFailedWithReason { reason: FailureReason },
    Cancelled,
    Skipped { cause: StateReason },
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct FailureReason {
    pub code: String,
    pub message: String,
}

impl FailureReason {
    pub fn new(code: impl Into<String>, message: impl Into<String>) -> Self {
        Self {
            code: code.into(),
            message: message.into(),
        }
    }
}

impl StepExecutionOutcome {
    pub(crate) fn is_non_retryable(&self) -> bool {
        matches!(self, Self::InfraFailedWithReason { reason } if reason.code == crate::infobase::INFOBASE_CORRUPTED)
    }

    pub fn infra(code: impl Into<String>, message: impl Into<String>) -> Self {
        Self::InfraFailedWithReason {
            reason: FailureReason::new(code, message),
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum RetryQuiescence {
    Clean,
    OwnedResourcesRemain { cause: StateReason },
}

#[derive(Clone)]
pub struct StageExecutionContext {
    pub attempt: u32,
    pub log: StageLogHandle,
}

#[async_trait]
pub trait StepExecutor: Send + Sync {
    async fn execute(
        &self,
        node: &PlanNode,
        context: StageExecutionContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome;

    async fn quiesce_before_retry(
        &self,
        _node: &PlanNode,
        _cancellation: CancellationToken,
    ) -> RetryQuiescence {
        RetryQuiescence::Clean
    }
}

#[derive(Clone)]
pub struct VaBlockStage {
    pub node: PlanNode,
    pub context: StageExecutionContext,
    pub progress: Option<ProgressReporter>,
    pub completion: Option<VaStageCompletion>,
}

/// Carries the stage journal into its worker without borrowing the scheduler.
#[derive(Clone)]
pub struct VaStageCompletion(Arc<Mutex<VaCompletionState>>);
type VaCompletionResult = (StepExecutionOutcome, Result<(), SchedulerError>);

struct VaCompletionState {
    writer: Option<StageLogWriter>,
    finished: Option<VaCompletionResult>,
}
impl VaStageCompletion {
    fn new(writer: StageLogWriter) -> Self {
        Self(Arc::new(Mutex::new(VaCompletionState {
            writer: Some(writer),
            finished: None,
        })))
    }
    pub(crate) async fn complete(
        &self,
        store: &mut RunStoreAccess<'_>,
        id: &StepId,
        outcome: StepExecutionOutcome,
        progress: Option<&ProgressReporter>,
    ) {
        let writer = self.0.lock().expect("VA completion lock").writer.take();
        if let Some(writer) = writer {
            let result = finish_stage(store, id, &outcome, writer, progress).await;
            self.0.lock().expect("VA completion lock").finished = Some((outcome, result));
        }
    }
    fn take(&self) -> (Option<StageLogWriter>, Option<VaCompletionResult>) {
        let mut state = self.0.lock().expect("VA completion lock");
        (state.writer.take(), state.finished.take())
    }
}

pub(crate) async fn observe_va_attempt(
    id: &StepId,
    attempt: u32,
    maximum: u32,
    log: &StageLogHandle,
    progress: Option<&ProgressReporter>,
    execution: impl Future<Output = StepExecutionOutcome>,
) -> StepExecutionOutcome {
    let started = tokio::time::Instant::now();
    let _ = log
        .message(
            "ПОПЫТКА",
            format!("Начало: {attempt} из максимум {maximum}"),
        )
        .await;
    if let Some(progress) = progress {
        progress.emit(
            ProgressLevel::Info,
            format!(
                "Attempt started: {}; attempt={attempt}/{maximum}",
                id.as_str()
            ),
        );
    }
    tokio::pin!(execution);
    let mut heartbeat = tokio::time::interval(std::time::Duration::from_secs(60));
    heartbeat.tick().await;
    let outcome = loop {
        tokio::select! {
            biased;
            outcome = &mut execution => break outcome,
            _ = heartbeat.tick(), if progress.is_some() => {
                progress.unwrap().emit(ProgressLevel::Info, format!("Step running: {}; attempt={attempt}; elapsed={}", id.as_str(), format_duration(started.elapsed())));
            }
        }
    };
    let _ = log
        .message(
            "ПОПЫТКА",
            format!(
                "Конец: {attempt} из максимум {maximum}; результат={}; длительность={}",
                localized_outcome(outcome_name(&outcome)),
                format_human_duration(started.elapsed())
            ),
        )
        .await;
    if let Some(progress) = progress {
        progress.emit(
            ProgressLevel::Info,
            format!(
                "Attempt completed: {}; attempt={attempt}; outcome={}",
                id.as_str(),
                outcome_name(&outcome)
            ),
        );
    }
    outcome
}

#[cfg(test)]
mod va_progress_tests {
    use super::*;
    use std::io::Write;
    use std::sync::{Arc, Mutex};

    #[derive(Clone, Default)]
    struct Capture(Arc<Mutex<Vec<u8>>>);
    impl Write for Capture {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.0.lock().unwrap().extend_from_slice(bytes);
            Ok(bytes.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    #[tokio::test]
    async fn corruption_completion_is_concise_and_step_specific() {
        for (step, consequence, completion) in [
            (
                "v8.test.va.1",
                ", tests were not started.",
                ". Tests were not started.",
            ),
            ("v8.prepare", ".", ""),
            (
                "v8.syntax",
                ", the syntax check was not started.",
                ". The syntax check was not started.",
            ),
        ] {
            let temp = tempfile::tempdir().unwrap();
            let mut store = RunStore::create(temp.path(), Default::default()).unwrap();
            let id = StepId::new(step);
            let config_path = temp.path().join("v8ci.yaml");
            std::fs::write(&config_path, "version: 2\ninfobase: {type: file}\npipelines:\n  ci:\n    - v8.prepare\n    - v8.syntax\n    - step: v8.test.va\n      tag: one\n    - step: v8.test.va\n      tag: two\n    - v8.cleanup\n").unwrap();
            let config = crate::config::resolve_config(
                crate::config::load_config(&config_path, &crate::config::EmptyEnv).unwrap(),
                Default::default(),
                &crate::config::HostPolicy::deny_all(),
            )
            .unwrap();
            let plan = crate::planner::Planner::build(&config, "ci").unwrap();
            store.write_plan(&plan).unwrap();
            store.transition(&id, StepState::Ready).unwrap();
            store.transition(&id, StepState::Running).unwrap();
            let writer = {
                let mut scheduler = Scheduler::new(&mut store, CancellationToken::new());
                scheduler.prepare_stage_logs(&plan).unwrap();
                scheduler.open_stage_writer(&id).await.unwrap()
            };
            let relative_path = store.activate_stage_log(&id).unwrap().relative_path;
            let artifact_path = store.root().join(relative_path);
            let capture = Capture::default();
            let progress = ProgressReporter::with_writer(capture.clone());
            let explanation = format!(
                "Infobase \"base\" on \"server\" is corrupted; RestoreIB failed{consequence}"
            );
            let outcome = StepExecutionOutcome::infra(
                "server.infobase.corrupted",
                format!("{explanation}\nTechnical platform details"),
            );
            finish_stage(
                &mut RunStoreAccess::new(&mut store),
                &id,
                &outcome,
                writer,
                Some(&progress),
            )
            .await
            .unwrap();
            let text = String::from_utf8(capture.0.lock().unwrap().clone()).unwrap();
            assert!(text.contains(&explanation), "{text}");
            assert!(text.contains(&format!("Step completed: {step}; outcome=infra-failed [server.infobase.corrupted]{completion}")), "{text}");
            assert_eq!(text.lines().count(), 2, "{text}");
            assert!(!text.contains("Technical platform details"));
            let artifact = std::fs::read_to_string(artifact_path).unwrap();
            assert!(artifact.contains("Technical platform details"));
        }
    }

    #[tokio::test(start_paused = true)]
    async fn va_attempt_reports_minutes_and_stops_when_finished() {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("group.log");
        let writer = StageLogWriter::open(path.clone(), Default::default())
            .await
            .unwrap();
        let capture = Capture::default();
        let progress = ProgressReporter::with_writer(capture.clone());
        let id = StepId::new("v8.test.va.2");
        for attempt in 1..=2 {
            let outcome =
                observe_va_attempt(&id, attempt, 2, &writer.handle(), Some(&progress), async {
                    tokio::time::sleep(std::time::Duration::from_secs(if attempt == 1 {
                        125
                    } else {
                        61
                    }))
                    .await;
                    if attempt == 1 {
                        StepExecutionOutcome::TestFailed
                    } else {
                        StepExecutionOutcome::Succeeded
                    }
                })
                .await;
            assert_eq!(
                outcome,
                if attempt == 1 {
                    StepExecutionOutcome::TestFailed
                } else {
                    StepExecutionOutcome::Succeeded
                }
            );
        }
        let before = capture.0.lock().unwrap().clone();
        tokio::time::advance(std::time::Duration::from_secs(180)).await;
        assert_eq!(*capture.0.lock().unwrap(), before);
        let text = String::from_utf8(before).unwrap();
        assert!(text.contains("Step running: v8.test.va.2; attempt=1; elapsed=00:01:00"));
        assert!(text.contains("Step running: v8.test.va.2; attempt=1; elapsed=00:02:00"));
        assert!(text.contains("Step running: v8.test.va.2; attempt=2; elapsed=00:01:00"));
        assert_eq!(text.matches("Step running:").count(), 3);
        assert!(text.contains("Attempt completed: v8.test.va.2; attempt=2; outcome=succeeded"));
        writer.finish("succeeded").await.unwrap();
        let log = std::fs::read_to_string(path).unwrap();
        assert!(log.contains("[ПОПЫТКА] Начало: 2 из максимум 2"));
        assert_eq!(log.matches("[ПОПЫТКА] Конец:").count(), 2);
    }
}

pub type VaWorkerFuture<'worker> =
    Pin<Box<dyn Future<Output = (StepId, StepExecutionOutcome)> + Send + 'worker>>;

/// Drives every group, regardless of a sibling's outcome. There is deliberately
/// no concurrency limit: the YAML block itself determines the worker count.
pub async fn join_va_workers(
    mut workers: Vec<VaWorkerFuture<'_>>,
) -> Vec<(StepId, StepExecutionOutcome)> {
    let mut outcomes = Vec::with_capacity(workers.len());
    while !workers.is_empty() {
        let (position, outcome) = poll_fn(|context| {
            for (position, worker) in workers.iter_mut().enumerate() {
                if let Poll::Ready(outcome) = worker.as_mut().poll(context) {
                    return Poll::Ready((position, outcome));
                }
            }
            Poll::Pending
        })
        .await;
        drop(workers.swap_remove(position));
        outcomes.push(outcome);
    }
    outcomes
}

#[async_trait]
pub trait StoreStepExecutor: Send {
    async fn execute(
        &mut self,
        store: &mut RunStore,
        node: &PlanNode,
        context: StageExecutionContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome;

    fn prepared_for_workers(&self) -> Option<crate::infobase::PreparedInfobase> {
        None
    }

    fn accept_prepared(&mut self, _prepared: crate::infobase::PreparedInfobase) {}

    fn supports_va_block(&self) -> bool {
        false
    }

    async fn execute_va_block(
        &mut self,
        _store: &mut RunStore,
        _stages: Vec<VaBlockStage>,
        _cancellation: CancellationToken,
    ) -> Vec<(StepId, StepExecutionOutcome)> {
        Vec::new()
    }

    async fn quiesce_before_retry(
        &mut self,
        _node: &PlanNode,
        _cancellation: CancellationToken,
    ) -> RetryQuiescence {
        RetryQuiescence::Clean
    }

    fn take_progress_message(&mut self) -> Option<String> {
        None
    }
}

pub struct Scheduler<'store> {
    store: &'store mut RunStore,
    cancellation: CancellationToken,
    progress: Option<ProgressReporter>,
}

impl<'store> Scheduler<'store> {
    pub fn new(store: &'store mut RunStore, cancellation: CancellationToken) -> Self {
        Self {
            store,
            cancellation,
            progress: None,
        }
    }

    pub fn new_with_progress(
        store: &'store mut RunStore,
        cancellation: CancellationToken,
        progress: ProgressReporter,
    ) -> Self {
        Self {
            store,
            cancellation,
            progress: Some(progress),
        }
    }

    pub async fn run(
        &mut self,
        plan: &Plan,
        executor: &dyn StepExecutor,
        max_parallel: usize,
    ) -> Result<RunSummary, SchedulerError> {
        if max_parallel == 0 {
            return Err(SchedulerError::ZeroParallelism);
        }
        self.store.write_plan(plan)?;
        self.prepare_stage_logs(plan)?;
        let mut statuses = plan
            .nodes()
            .iter()
            .map(|node| (node.id().clone(), NodeStatus::Pending))
            .collect::<BTreeMap<_, _>>();
        let mut outcomes = BTreeMap::new();
        let mut ready = BTreeSet::new();
        let mut active = Vec::new();
        let mut start_order = Vec::new();
        let mut cancelled = false;

        loop {
            if self.cancellation.is_cancelled() {
                cancelled = true;
                self.cancel_all(&mut active, &mut statuses, &mut outcomes)
                    .await?;
                break;
            }

            self.update_readiness(plan, &mut statuses, &mut outcomes, &mut ready)
                .await?;
            while active.len() < max_parallel {
                let Some((ordinal, id)) = ready.pop_first() else {
                    break;
                };
                let node = plan
                    .node(&id)
                    .ok_or_else(|| SchedulerError::MissingNode { step: id.clone() })?;
                let writer = self.open_stage_writer(&id).await?;
                let log = writer.handle();
                self.store.transition(&id, StepState::Running)?;
                if let Some(progress) = &self.progress {
                    progress.emit(
                        ProgressLevel::Info,
                        format!("Step started: {}; attempt=1", id.as_str()),
                    );
                }
                statuses.insert(id.clone(), NodeStatus::Running);
                start_order.push(id.clone());
                let token = self.cancellation.child_token();
                active.push(ActiveExecution {
                    id,
                    _ordinal: ordinal,
                    token: token.clone(),
                    future: execute_with_retry(executor, node, log, token, self.progress.clone()),
                    writer,
                });
            }

            if statuses.values().all(NodeStatus::is_terminal) {
                break;
            }
            if active.is_empty() {
                return Err(SchedulerError::Stalled);
            }

            tokio::select! {
                biased;
                () = self.cancellation.cancelled() => {
                    cancelled = true;
                    self.cancel_all(&mut active, &mut statuses, &mut outcomes).await?;
                    break;
                }
                (position, result) = next_completed(&mut active) => {
                    let completed = active.swap_remove(position);
                    self.record_attempts(&completed.id, &result.attempts)?;
                    self.terminalize_with_writer(&completed.id, result.outcome, completed.writer, &mut statuses, &mut outcomes).await?;
                }
            }
        }

        let states = plan
            .nodes()
            .iter()
            .map(|node| {
                outcomes
                    .get(node.id())
                    .map(outcome_state)
                    .unwrap_or(StepState::InfraFailed)
            })
            .collect::<Vec<_>>();
        Ok(RunSummary {
            exit_code: aggregate_exit(cancelled, &states),
            outcomes,
            start_order,
        })
    }

    pub async fn run_serial(
        &mut self,
        plan: &Plan,
        executor: &mut dyn StoreStepExecutor,
    ) -> Result<RunSummary, SchedulerError> {
        self.store.write_plan(plan)?;
        self.prepare_stage_logs(plan)?;
        let mut statuses = plan
            .nodes()
            .iter()
            .map(|node| (node.id().clone(), NodeStatus::Pending))
            .collect::<BTreeMap<_, _>>();
        let mut outcomes = BTreeMap::new();
        let mut ready = BTreeSet::new();
        let mut start_order = Vec::new();
        let mut cancelled = false;

        loop {
            if self.cancellation.is_cancelled() {
                cancelled = true;
                self.cancel_pending(&mut statuses, &mut outcomes).await?;
                break;
            }
            self.update_readiness(plan, &mut statuses, &mut outcomes, &mut ready)
                .await?;
            if statuses.values().all(NodeStatus::is_terminal) {
                break;
            }
            if self
                .try_execute_va_block(
                    plan,
                    executor,
                    &mut statuses,
                    &mut outcomes,
                    &mut ready,
                    &mut start_order,
                )
                .await?
            {
                continue;
            }
            let Some((_ordinal, id)) = ready.pop_first() else {
                return Err(SchedulerError::Stalled);
            };
            let node = plan
                .node(&id)
                .ok_or_else(|| SchedulerError::MissingNode { step: id.clone() })?;
            let writer = self.open_stage_writer(&id).await?;
            let log = writer.handle();
            self.store.transition(&id, StepState::Running)?;
            if let Some(progress) = &self.progress {
                progress.emit(
                    ProgressLevel::Info,
                    format!("Step started: {}; attempt=1", id.as_str()),
                );
            }
            statuses.insert(id.clone(), NodeStatus::Running);
            start_order.push(id.clone());
            let outcome = execute_with_retry_store(
                executor,
                self.store,
                node,
                log,
                self.cancellation.child_token(),
                self.progress.clone(),
            )
            .await;
            if self.cancellation.is_cancelled() {
                cancelled = true;
                self.terminalize_with_writer(
                    &id,
                    StepExecutionOutcome::Cancelled,
                    writer,
                    &mut statuses,
                    &mut outcomes,
                )
                .await?;
                self.cancel_pending(&mut statuses, &mut outcomes).await?;
                break;
            }
            self.terminalize_with_writer(&id, outcome, writer, &mut statuses, &mut outcomes)
                .await?;
        }

        let states = plan
            .nodes()
            .iter()
            .map(|node| {
                outcomes
                    .get(node.id())
                    .map(outcome_state)
                    .unwrap_or(StepState::InfraFailed)
            })
            .collect::<Vec<_>>();
        Ok(RunSummary {
            exit_code: aggregate_exit(cancelled, &states),
            outcomes,
            start_order,
        })
    }

    pub async fn run_serial_prefix(
        &mut self,
        plan: &Plan,
        prefix: &PlanPrefix<'_>,
        executor: &mut dyn StoreStepExecutor,
    ) -> Result<RunSummary, SchedulerError> {
        self.store.reconcile_stage_logs()?;
        self.prepare_stage_logs(plan)?;
        let persisted = self.store.state_snapshot();
        let prefix_ids = prefix
            .nodes
            .iter()
            .map(|node| node.id().clone())
            .collect::<BTreeSet<_>>();
        let mut statuses = BTreeMap::new();
        let mut outcomes = BTreeMap::new();
        let mut ready = BTreeSet::new();
        for node in &prefix.nodes {
            let state = persisted
                .get(node.id())
                .cloned()
                .unwrap_or(StepState::Pending);
            match state {
                StepState::Pending => {
                    statuses.insert(node.id().clone(), NodeStatus::Pending);
                }
                StepState::Ready => {
                    statuses.insert(node.id().clone(), NodeStatus::Ready);
                    ready.insert((node.ordinal(), node.id().clone()));
                }
                StepState::Running => {
                    return Err(SchedulerError::AmbiguousPersistedStep {
                        step: node.id().clone(),
                    });
                }
                terminal => {
                    statuses.insert(node.id().clone(), NodeStatus::Terminal);
                    let reason = self
                        .store
                        .latest_attempt_failure(node.id().as_str())
                        .map(|(code, message)| FailureReason::new(code, message));
                    outcomes.insert(node.id().clone(), persisted_outcome(terminal, reason));
                }
            }
        }
        let mut start_order = Vec::new();
        let mut cancelled = false;
        loop {
            if self.cancellation.is_cancelled() {
                cancelled = true;
                self.cancel_pending(&mut statuses, &mut outcomes).await?;
                break;
            }
            self.update_readiness(plan, &mut statuses, &mut outcomes, &mut ready)
                .await?;
            if statuses.values().all(NodeStatus::is_terminal) {
                break;
            }
            if self
                .try_execute_va_block(
                    plan,
                    executor,
                    &mut statuses,
                    &mut outcomes,
                    &mut ready,
                    &mut start_order,
                )
                .await?
            {
                continue;
            }
            let Some((_ordinal, id)) = ready.pop_first() else {
                return Err(SchedulerError::Stalled);
            };
            if !prefix_ids.contains(&id) {
                return Err(SchedulerError::MissingNode { step: id });
            }
            let node = plan
                .node(&id)
                .ok_or_else(|| SchedulerError::MissingNode { step: id.clone() })?;
            let writer = self.open_stage_writer(&id).await?;
            let log = writer.handle();
            self.store.transition(&id, StepState::Running)?;
            statuses.insert(id.clone(), NodeStatus::Running);
            start_order.push(id.clone());
            let outcome = execute_with_retry_store(
                executor,
                self.store,
                node,
                log,
                self.cancellation.child_token(),
                self.progress.clone(),
            )
            .await;
            self.terminalize_with_writer(&id, outcome, writer, &mut statuses, &mut outcomes)
                .await?;
        }
        let states = outcomes.values().map(outcome_state).collect::<Vec<_>>();
        Ok(RunSummary {
            exit_code: aggregate_exit(cancelled, &states),
            outcomes,
            start_order,
        })
    }

    async fn try_execute_va_block(
        &mut self,
        plan: &Plan,
        executor: &mut dyn StoreStepExecutor,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
        ready: &mut BTreeSet<(StepOrdinal, StepId)>,
        start_order: &mut Vec<StepId>,
    ) -> Result<bool, SchedulerError> {
        if !executor.supports_va_block()
            || !ready
                .first()
                .and_then(|(_, id)| plan.node(id))
                .is_some_and(|node| node.va_group().is_some())
        {
            return Ok(false);
        }
        let groups = ready
            .iter()
            .filter_map(|(_, id)| plan.node(id))
            .filter(|node| node.va_group().is_some())
            .cloned()
            .collect::<Vec<_>>();
        let mut writers = BTreeMap::new();
        let mut stages = Vec::with_capacity(groups.len());
        for node in groups {
            let id = node.id().clone();
            ready.remove(&(node.ordinal(), id.clone()));
            let writer = self.open_stage_writer(&id).await?;
            let log = writer.handle();
            let completion = VaStageCompletion::new(writer);
            stages.push(VaBlockStage {
                node,
                completion: Some(completion.clone()),
                progress: self.progress.clone(),
                context: StageExecutionContext { attempt: 1, log },
            });
            self.store.transition(&id, StepState::Running)?;
            statuses.insert(id.clone(), NodeStatus::Running);
            start_order.push(id.clone());
            if let Some(progress) = &self.progress {
                progress.emit(
                    ProgressLevel::Info,
                    format!("Step started: {}; attempt=1", id.as_str()),
                );
            }
            writers.insert(id, completion);
        }
        let returned = executor
            .execute_va_block(self.store, stages, self.cancellation.child_token())
            .await;
        let returned_len = returned.len();
        let mut returned = returned.into_iter().collect::<BTreeMap<_, _>>();
        let valid = returned_len == writers.len()
            && returned.len() == writers.len()
            && returned.keys().all(|id| writers.contains_key(id));
        let mut first_error = None;
        for (id, completion) in writers {
            let (writer, finished) = completion.take();
            if let Some((outcome, result)) = finished {
                if let Err(error) = result {
                    first_error.get_or_insert(error);
                } else {
                    statuses.insert(id.clone(), NodeStatus::Terminal);
                    outcomes.insert(id.clone(), outcome);
                }
                continue;
            }
            let outcome = if !valid {
                StepExecutionOutcome::infra(
                    "va.worker-contract",
                    "VA block returned an incomplete or duplicate group outcome",
                )
            } else {
                returned.remove(&id).expect("validated VA block outcome")
            };
            if let Some(writer) = writer
                && let Err(error) = self
                    .terminalize_with_writer(&id, outcome, writer, statuses, outcomes)
                    .await
            {
                first_error.get_or_insert(error);
            }
        }
        if let Some(error) = first_error {
            return Err(error);
        }
        Ok(true)
    }

    fn prepare_stage_logs(&mut self, plan: &Plan) -> Result<(), SchedulerError> {
        for node in plan.nodes() {
            self.store
                .begin_stage_log(node.id(), node.ordinal().get())?;
            self.store.activate_stage_log(node.id())?;
        }
        Ok(())
    }

    async fn open_stage_writer(&mut self, id: &StepId) -> Result<StageLogWriter, SchedulerError> {
        let metadata = self.store.activate_stage_log(id)?;
        let path = self.store.root().join(metadata.relative_path);
        let file = self.store.open_stage_log_append(id)?;
        let is_empty = file
            .metadata()
            .map_err(|source| StageLogError::Io {
                operation: "inspect",
                path: path.clone(),
                source,
            })?
            .len()
            == 0;
        let writer = StageLogWriter::from_std_file(path, file, self.store.redactions())?;
        if is_empty {
            let run_id = self
                .store
                .root()
                .file_name()
                .and_then(|name| name.to_str())
                .unwrap_or("unknown");
            writer
                .handle()
                .message(
                    "ЗАПУСК",
                    format!(
                        "id={run_id}; этап={}; часовой пояс=Europe/Moscow",
                        id.as_str()
                    ),
                )
                .await?;
        }
        writer
            .handle()
            .message("ЭТАП", format!("Начало: {}", id.as_str()))
            .await?;
        Ok(writer)
    }

    async fn terminalize_with_writer(
        &mut self,
        id: &StepId,
        outcome: StepExecutionOutcome,
        writer: StageLogWriter,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
    ) -> Result<(), SchedulerError> {
        finish_stage(
            &mut RunStoreAccess::new(self.store),
            id,
            &outcome,
            writer,
            self.progress.as_ref(),
        )
        .await?;
        statuses.insert(id.clone(), NodeStatus::Terminal);
        outcomes.insert(id.clone(), outcome);
        Ok(())
    }

    async fn terminalize_without_execution(
        &mut self,
        id: &StepId,
        outcome: StepExecutionOutcome,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
    ) -> Result<(), SchedulerError> {
        let writer = self.open_stage_writer(id).await?;
        self.terminalize_with_writer(id, outcome, writer, statuses, outcomes)
            .await
    }

    async fn cancel_pending(
        &mut self,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
    ) -> Result<(), SchedulerError> {
        let cancelled_ids = statuses
            .iter()
            .filter_map(|(id, status)| (!status.is_terminal()).then_some(id.clone()))
            .collect::<Vec<_>>();
        for id in cancelled_ids {
            self.terminalize_without_execution(
                &id,
                StepExecutionOutcome::Cancelled,
                statuses,
                outcomes,
            )
            .await?;
            if let Some(progress) = &self.progress {
                progress.emit(
                    ProgressLevel::Error,
                    format!("Step cancelled: {}", id.as_str()),
                );
            }
        }
        Ok(())
    }

    async fn update_readiness(
        &mut self,
        plan: &Plan,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
        ready: &mut BTreeSet<(StepOrdinal, StepId)>,
    ) -> Result<(), SchedulerError> {
        loop {
            let mut changed = false;
            for node in plan.nodes() {
                if statuses.get(node.id()) != Some(&NodeStatus::Pending) {
                    continue;
                }
                match dependency_status(node, statuses, outcomes, |id| self.store.gateway_branch(id)) {
                    DependencyStatus::Waiting => {}
                    DependencyStatus::Ready => {
                        self.store.transition(node.id(), StepState::Ready)?;
                        statuses.insert(node.id().clone(), NodeStatus::Ready);
                        ready.insert((node.ordinal(), node.id().clone()));
                        changed = true;
                    }
                    DependencyStatus::Excluded { controller, branch, via } => {
                        let outcome =
                            gateway::excluded(self.store, plan, &controller, branch, &via, outcomes);
                        self.terminalize_without_execution(node.id(), outcome, statuses, outcomes).await?;
                        changed = true;
                    }
                    DependencyStatus::Blocked(producer) => {
                        let cause = dependency_skip_reason(&producer, outcomes.get(&producer));
                        let reservation_skip = cause.message == PREPARE_RESERVATION_SKIP;
                        let outcome = StepExecutionOutcome::Skipped { cause };
                        self.terminalize_without_execution(node.id(), outcome, statuses, outcomes)
                            .await?;
                        if !reservation_skip && let Some(progress) = &self.progress {
                            progress.emit(
                                ProgressLevel::Info,
                                format!("Step skipped: {}; reason=dependency", node.id().as_str()),
                            );
                        }
                        changed = true;
                    }
                }
            }
            if !changed {
                return Ok(());
            }
        }
    }

    async fn cancel_all(
        &mut self,
        active: &mut Vec<ActiveExecution<'_>>,
        statuses: &mut BTreeMap<StepId, NodeStatus>,
        outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
    ) -> Result<(), SchedulerError> {
        for execution in active.iter() {
            execution.token.cancel();
        }
        while let Some(execution) = active.pop() {
            let result = execution.future.await;
            self.record_attempts(&execution.id, &result.attempts)?;
            self.terminalize_with_writer(
                &execution.id,
                StepExecutionOutcome::Cancelled,
                execution.writer,
                statuses,
                outcomes,
            )
            .await?;
        }
        self.cancel_pending(statuses, outcomes).await
    }

    fn record_attempts(
        &mut self,
        step: &StepId,
        attempts: &[AttemptObservation],
    ) -> Result<(), SchedulerError> {
        for attempt in attempts {
            if let Some(reason) = &attempt.reason {
                self.store
                    .record_attempt_reason(step.as_str(), &reason.code, &reason.message)?;
            }
            self.store.record_attempt(
                step,
                attempt.attempt,
                &attempt.outcome,
                attempt.duration_ms,
            )?;
        }
        Ok(())
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum NodeStatus {
    Pending,
    Ready,
    Running,
    Terminal,
}

impl NodeStatus {
    fn is_terminal(&self) -> bool {
        matches!(self, Self::Terminal)
    }
}

enum DependencyStatus {
    Waiting,
    Ready,
    Blocked(StepId),
    Excluded {
        controller: StepId,
        branch: GatewayBranch,
        via: Vec<StepId>,
    },
}

fn dependency_skip_reason(
    producer: &StepId,
    outcome: Option<&StepExecutionOutcome>,
) -> StateReason {
    let reservation_failure = match outcome {
        Some(StepExecutionOutcome::InfraFailedWithReason { reason }) => {
            producer.as_str() == "v8.prepare" && reason.code == PREPARE_RESERVATION_CODE
        }
        Some(StepExecutionOutcome::Skipped { cause }) => {
            cause.code == ReasonCode::Dependency && cause.message == PREPARE_RESERVATION_SKIP
        }
        _ => false,
    };
    let message = if reservation_failure {
        PREPARE_RESERVATION_SKIP.to_owned()
    } else {
        format!("required artifact from {producer} is unavailable")
    };
    StateReason::new(ReasonCode::Dependency, message)
}

fn dependency_status(
    node: &PlanNode,
    statuses: &BTreeMap<StepId, NodeStatus>,
    outcomes: &BTreeMap<StepId, StepExecutionOutcome>,
    mut route: impl FnMut(&StepId) -> Option<GatewayBranch>,
) -> DependencyStatus {
    for dependency in node.dependencies() {
        if let Dependency::Gateway { controller, branch, via } = dependency {
            if !statuses.get(controller).is_some_and(NodeStatus::is_terminal) {
                return DependencyStatus::Waiting;
            }
            if !dependency.gateway_admits_with(route(controller), |id| {
                matches!(outcomes.get(id), Some(StepExecutionOutcome::Skipped { cause })
                    if cause.code == ReasonCode::Gateway)
            }) {
                return DependencyStatus::Excluded {
                    controller: controller.clone(),
                    branch: *branch,
                    via: via.clone(),
                };
            }
        }
    }
    for dependency in node.dependencies() {
        match dependency {
            Dependency::Gateway { .. } => {}
            Dependency::Artifact { producer, .. } => match statuses.get(producer) {
                Some(NodeStatus::Terminal)
                    if outcomes.get(producer) == Some(&StepExecutionOutcome::Succeeded) => {}
                Some(NodeStatus::Terminal) => return DependencyStatus::Blocked(producer.clone()),
                Some(NodeStatus::Pending | NodeStatus::Ready | NodeStatus::Running) | None => {
                    return DependencyStatus::Waiting;
                }
            },
            Dependency::AllSelectedTestsTerminal { tests } => {
                if !tests
                    .iter()
                    .all(|id| statuses.get(id).is_some_and(NodeStatus::is_terminal))
                {
                    return DependencyStatus::Waiting;
                }
            }
            Dependency::AllSelectedTestsSucceeded { tests } => {
                if tests.iter().any(|id| {
                    statuses.get(id).is_some_and(NodeStatus::is_terminal)
                        && outcomes.get(id) != Some(&StepExecutionOutcome::Succeeded)
                }) {
                    let failed = tests
                        .iter()
                        .find(|id| {
                            statuses.get(*id).is_some_and(NodeStatus::is_terminal)
                                && outcomes.get(*id) != Some(&StepExecutionOutcome::Succeeded)
                        })
                        .expect("failed terminal test exists");
                    return DependencyStatus::Blocked(failed.clone());
                }
                if !tests
                    .iter()
                    .all(|id| outcomes.get(id) == Some(&StepExecutionOutcome::Succeeded))
                {
                    return DependencyStatus::Waiting;
                }
            }
            Dependency::PipelineTerminal { nodes } => {
                if !nodes
                    .iter()
                    .all(|id| statuses.get(id).is_some_and(NodeStatus::is_terminal))
                {
                    return DependencyStatus::Waiting;
                }
            }
        }
    }
    DependencyStatus::Ready
}

type ExecutionFuture<'a> = Pin<Box<dyn Future<Output = ExecutionResult> + Send + 'a>>;

struct ExecutionResult {
    outcome: StepExecutionOutcome,
    attempts: Vec<AttemptObservation>,
}

struct AttemptObservation {
    attempt: u32,
    outcome: String,
    duration_ms: u128,
    reason: Option<FailureReason>,
}

struct ActiveExecution<'a> {
    id: StepId,
    _ordinal: StepOrdinal,
    token: CancellationToken,
    future: ExecutionFuture<'a>,
    writer: StageLogWriter,
}

fn execute_with_retry<'a>(
    executor: &'a dyn StepExecutor,
    node: &'a PlanNode,
    log: StageLogHandle,
    cancellation: CancellationToken,
    progress: Option<ProgressReporter>,
) -> ExecutionFuture<'a> {
    Box::pin(async move {
        let retries = match node.payload() {
            StepPayload::BuiltIn { kind, retry, .. } if kind.is_test() => *retry,
            StepPayload::BuiltIn { .. } | StepPayload::Exec(_) | StepPayload::VaBarrier | StepPayload::Gateway(_) => 0,
        };
        let mut retries_left = retries;
        let mut attempts = Vec::new();
        let mut attempt = 0;
        loop {
            attempt += 1;
            if let Some(progress) = &progress {
                progress.emit(
                    ProgressLevel::Info,
                    format!(
                        "Attempt started: {}; attempt={}/{}",
                        node.id().as_str(),
                        attempt,
                        retries + 1
                    ),
                );
            }
            let started = std::time::Instant::now();
            let context = StageExecutionContext {
                attempt,
                log: log.clone(),
            };
            let _ = log
                .message(
                    "ПОПЫТКА",
                    format!("Начало: {attempt} из максимум {}", retries + 1),
                )
                .await;
            let outcome = if let Some(progress) = &progress {
                let execution = executor.execute(node, context, cancellation.clone());
                tokio::pin!(execution);
                let mut heartbeat = tokio::time::interval(std::time::Duration::from_secs(60));
                heartbeat.tick().await;
                loop {
                    tokio::select! {
                        outcome = &mut execution => break outcome,
                        _ = heartbeat.tick() => progress.emit(ProgressLevel::Info, format!("Step running: {}; attempt={}; elapsed={}", node.id().as_str(), attempt, format_duration(started.elapsed()))),
                    }
                }
            } else {
                executor.execute(node, context, cancellation.clone()).await
            };
            let _ = log
                .message(
                    "ПОПЫТКА",
                    format!(
                        "Конец: {attempt} из максимум {}; результат={}; длительность={}",
                        retries + 1,
                        localized_outcome(outcome_name(&outcome)),
                        format_human_duration(started.elapsed())
                    ),
                )
                .await;
            if let Some(progress) = &progress {
                progress.emit(
                    ProgressLevel::Info,
                    format!(
                        "Attempt completed: {}; attempt={}; outcome={}",
                        node.id().as_str(),
                        attempt,
                        outcome_name(&outcome)
                    ),
                );
            }
            attempts.push(AttemptObservation {
                attempt,
                outcome: outcome_name(&outcome).to_owned(),
                duration_ms: started.elapsed().as_millis(),
                reason: match &outcome {
                    StepExecutionOutcome::InfraFailedWithReason { reason } => Some(reason.clone()),
                    _ => None,
                },
            });
            if !retryable_outcome(node, &outcome) || retries_left == 0 {
                return ExecutionResult { outcome, attempts };
            }
            retries_left -= 1;
            if let Some(progress) = &progress {
                progress.emit(
                    ProgressLevel::Info,
                    format!(
                        "Retry scheduled: {}; next-attempt={}/{}; reason={}",
                        node.id().as_str(),
                        attempt + 1,
                        retries + 1,
                        outcome_name(&outcome)
                    ),
                );
            }
            if cancellation.is_cancelled() {
                return ExecutionResult {
                    outcome: StepExecutionOutcome::Cancelled,
                    attempts,
                };
            }
            let quiescence = executor
                .quiesce_before_retry(node, cancellation.clone())
                .await;
            if cancellation.is_cancelled() {
                return ExecutionResult {
                    outcome: StepExecutionOutcome::Cancelled,
                    attempts,
                };
            }
            match quiescence {
                RetryQuiescence::Clean => {}
                RetryQuiescence::OwnedResourcesRemain { cause } => {
                    return ExecutionResult {
                        outcome: StepExecutionOutcome::infra("retry.quiescence", cause.message),
                        attempts,
                    };
                }
            }
        }
    })
}

async fn execute_with_retry_store(
    executor: &mut dyn StoreStepExecutor,
    store: &mut RunStore,
    node: &PlanNode,
    log: StageLogHandle,
    cancellation: CancellationToken,
    progress: Option<ProgressReporter>,
) -> StepExecutionOutcome {
    let retries = match node.payload() {
        StepPayload::BuiltIn { kind, retry, .. } if kind.is_test() => *retry,
        StepPayload::BuiltIn { .. } | StepPayload::Exec(_) | StepPayload::VaBarrier | StepPayload::Gateway(_) => 0,
    };
    let mut retries_left = retries;
    let mut attempt = 0;
    loop {
        attempt += 1;
        if let Some(progress) = &progress {
            progress.emit(
                ProgressLevel::Info,
                format!(
                    "Attempt started: {}; attempt={}/{}",
                    node.id().as_str(),
                    attempt,
                    retries + 1
                ),
            );
        }
        let started = std::time::Instant::now();
        let context = StageExecutionContext {
            attempt,
            log: log.clone(),
        };
        if log
            .message(
                "ПОПЫТКА",
                format!("Начало: {attempt} из максимум {}", retries + 1),
            )
            .await
            .is_err()
        {
            return StepExecutionOutcome::InfraFailed;
        }
        let outcome = if let Some(progress) = &progress {
            let started = std::time::Instant::now();
            let execution = executor.execute(store, node, context, cancellation.clone());
            tokio::pin!(execution);
            let mut heartbeat = tokio::time::interval(std::time::Duration::from_secs(60));
            heartbeat.tick().await;
            loop {
                tokio::select! {
                    outcome = &mut execution => break outcome,
                    _ = heartbeat.tick() => progress.emit(ProgressLevel::Info, format!("Step running: {}; attempt={attempt}; elapsed={}", node.id().as_str(), format_duration(started.elapsed()))),
                }
            }
        } else {
            executor
                .execute(store, node, context, cancellation.clone())
                .await
        };
        if log
            .message(
                "ПОПЫТКА",
                format!(
                    "Конец: {attempt} из максимум {}; результат={}; длительность={}",
                    retries + 1,
                    localized_outcome(outcome_name(&outcome)),
                    format_human_duration(started.elapsed())
                ),
            )
            .await
            .is_err()
        {
            return StepExecutionOutcome::InfraFailed;
        }
        if let (Some(progress), Some(message)) = (&progress, executor.take_progress_message()) {
            progress.emit(ProgressLevel::Info, message);
        }
        if let Some(progress) = &progress {
            progress.emit(
                ProgressLevel::Info,
                format!(
                    "Attempt completed: {}; attempt={}; outcome={}",
                    node.id().as_str(),
                    attempt,
                    outcome_name(&outcome)
                ),
            );
        }
        if let StepExecutionOutcome::InfraFailedWithReason { reason } = &outcome
            && store
                .record_attempt_reason(node.id().as_str(), &reason.code, &reason.message)
                .is_err()
        {
            return StepExecutionOutcome::InfraFailed;
        }
        if store
            .record_attempt(
                node.id(),
                attempt,
                outcome_name(&outcome),
                started.elapsed().as_millis(),
            )
            .is_err()
        {
            return StepExecutionOutcome::InfraFailed;
        }
        if !retryable_outcome(node, &outcome) || retries_left == 0 {
            return outcome;
        }
        if node.id().as_str() == "v8.syntax" && !store.consumer_resources_quiescent() {
            return StepExecutionOutcome::infra(
                "retry.quiescence",
                "syntax resources are not confirmed quiescent",
            );
        }
        retries_left -= 1;
        if let Some(progress) = &progress {
            progress.emit(
                ProgressLevel::Info,
                format!(
                    "Retry scheduled: {}; next-attempt={}/{}; reason={}",
                    node.id().as_str(),
                    attempt + 1,
                    retries + 1,
                    outcome_name(&outcome)
                ),
            );
        }
        if cancellation.is_cancelled() {
            return StepExecutionOutcome::Cancelled;
        }
        let quiescence = executor
            .quiesce_before_retry(node, cancellation.clone())
            .await;
        if cancellation.is_cancelled() {
            return StepExecutionOutcome::Cancelled;
        }
        match quiescence {
            RetryQuiescence::Clean => {}
            RetryQuiescence::OwnedResourcesRemain { cause } => {
                return StepExecutionOutcome::infra("retry.quiescence", cause.message);
            }
        }
    }
}

fn retryable_outcome(node: &PlanNode, outcome: &StepExecutionOutcome) -> bool {
    if outcome.is_non_retryable() {
        return false;
    }
    if matches!(
        node.payload(),
        StepPayload::BuiltIn {
            kind: crate::config::StepKind::Syntax,
            ..
        }
    ) {
        matches!(
            outcome,
            StepExecutionOutcome::InfraFailed | StepExecutionOutcome::InfraFailedWithReason { .. }
        )
    } else {
        *outcome == StepExecutionOutcome::TestFailed
    }
}

fn outcome_name(outcome: &StepExecutionOutcome) -> &'static str {
    match outcome {
        StepExecutionOutcome::Succeeded => "succeeded",
        StepExecutionOutcome::TestFailed => "test-failed",
        StepExecutionOutcome::InfraFailed => "infra-failed",
        StepExecutionOutcome::InfraFailedWithReason { .. } => "infra-failed",
        StepExecutionOutcome::Cancelled => "cancelled",
        StepExecutionOutcome::Skipped { .. } => "skipped",
    }
}

async fn next_completed(active: &mut [ActiveExecution<'_>]) -> (usize, ExecutionResult) {
    poll_fn(|context| {
        for (position, execution) in active.iter_mut().enumerate() {
            if let Poll::Ready(outcome) = execution.future.as_mut().poll(context) {
                return Poll::Ready((position, outcome));
            }
        }
        Poll::Pending
    })
    .await
}

fn outcome_state(outcome: &StepExecutionOutcome) -> StepState {
    match outcome {
        StepExecutionOutcome::Succeeded => StepState::Succeeded,
        StepExecutionOutcome::TestFailed => StepState::TestFailed,
        StepExecutionOutcome::InfraFailed => StepState::InfraFailed,
        StepExecutionOutcome::InfraFailedWithReason { .. } => StepState::InfraFailed,
        StepExecutionOutcome::Cancelled => StepState::Cancelled {
            reason: cancellation_reason(),
        },
        StepExecutionOutcome::Skipped { cause } => StepState::Skipped {
            reason: cause.clone(),
        },
    }
}

pub(crate) fn va_block_failure(store: &RunStore) -> StepExecutionOutcome {
    va_block_failure_for(store, None)
}

fn va_block_failure_for(store: &RunStore, members: Option<&[StepId]>) -> StepExecutionOutcome {
    let sources = store
        .state_snapshot()
        .into_iter()
        .filter(|(id, state)| {
            members.map_or_else(|| id.as_str().starts_with("v8.test.va."), |members| members.contains(id))
                && matches!(state, StepState::InfraFailed | StepState::TestFailed)
        })
        .map(|(id, state)| {
            let fallback = if state == StepState::TestFailed {
                "test-failed"
            } else {
                "infra-failed"
            };
            let code = store
                .latest_attempt_failure(id.as_str())
                .map_or(fallback, |(code, _)| code);
            format!("{} [{code}]", id.as_str())
        })
        .collect::<Vec<_>>()
        .join(", ");
    StepExecutionOutcome::infra(
        "va.block",
        format!(
            "one or more VA groups failed with an infrastructure error; source groups: {sources}"
        ),
    )
}

fn persisted_outcome(state: StepState, reason: Option<FailureReason>) -> StepExecutionOutcome {
    match state {
        StepState::Succeeded => StepExecutionOutcome::Succeeded,
        StepState::TestFailed => StepExecutionOutcome::TestFailed,
        StepState::InfraFailed => reason.map_or(StepExecutionOutcome::InfraFailed, |reason| {
            StepExecutionOutcome::InfraFailedWithReason { reason }
        }),
        StepState::Cancelled { .. } => StepExecutionOutcome::Cancelled,
        StepState::Skipped { reason } => StepExecutionOutcome::Skipped { cause: reason },
        StepState::Pending | StepState::Ready | StepState::Running => {
            StepExecutionOutcome::InfraFailed
        }
    }
}

async fn finish_stage(
    store: &mut RunStoreAccess<'_>,
    id: &StepId,
    outcome: &StepExecutionOutcome,
    writer: StageLogWriter,
    progress: Option<&ProgressReporter>,
) -> Result<(), SchedulerError> {
    let name = outcome_name(outcome);
    if let StepExecutionOutcome::InfraFailedWithReason { reason } = &outcome {
        store.with(|store| store.record_error(Some(id.as_str()), &reason.code, &reason.message))?;
        writer
            .handle()
            .message("ОШИБКА", format!("{}: {}", reason.code, reason.message))
            .await?;
    } else if let StepExecutionOutcome::Skipped { cause } = &outcome {
        writer
            .handle()
            .message("ЭТАП", format!("Пропущен: {}", cause.message))
            .await?;
    } else if *outcome == StepExecutionOutcome::Cancelled {
        writer
            .handle()
            .message("ЭТАП", "Отменён до завершения")
            .await?;
    }
    let terminal_state = outcome_state(outcome);
    store.with(|store| store.prepare_stage_log_terminal(id, terminal_state.clone()))?;
    writer.finish(name).await?;
    store.with(|store| store.complete_stage_log(id))?;
    store.with(|store| store.transition(id, terminal_state))?;
    store.with(|store| store.clear_stage_log_terminal(id))?;
    if let Some(progress) = progress {
        let mut completion = format!("Step completed: {}; outcome={name}", id.as_str());
        if let StepExecutionOutcome::InfraFailedWithReason { reason } = outcome
            && id.as_str() == "v8.prepare"
            && reason.code == PREPARE_RESERVATION_CODE
        {
            let mut lines = reason.message.lines();
            if let Some(message) = lines.next() {
                progress.emit(
                    ProgressLevel::Error,
                    format!("{id}: [{}] {message}", reason.code),
                );
            }
            for detail in lines {
                progress.emit(ProgressLevel::Info, detail);
            }
            completion.push_str(&format!(" [{}]", reason.code));
        } else if outcome.is_non_retryable()
            && let StepExecutionOutcome::InfraFailedWithReason { reason } = outcome
        {
            progress.emit(
                ProgressLevel::Error,
                reason.message.lines().next().unwrap_or_default(),
            );
            completion.push_str(&format!(" [{}]", reason.code));
            if matches!(
                id.as_str(),
                "v8.test.yaxunit" | "v8.test.va" | "yaxunit" | "va" | "v8-test-va"
            ) || id.as_str().starts_with("v8.test.va.")
            {
                completion.push_str(". Tests were not started.");
            } else if matches!(id.as_str(), "v8.syntax" | "syntax") {
                completion.push_str(". The syntax check was not started.");
            }
        }
        progress.emit(
            if name == "succeeded"
                || matches!(outcome, StepExecutionOutcome::Skipped { cause } if cause.code == ReasonCode::Gateway)
            {
                ProgressLevel::Info
            } else {
                ProgressLevel::Error
            },
            completion,
        );
        if let StepExecutionOutcome::Skipped { cause } = outcome
            && cause.code == ReasonCode::Dependency
            && cause.message == PREPARE_RESERVATION_SKIP
        {
            progress.emit(
                ProgressLevel::Info,
                format!("Step skipped: {id}; reason={}", cause.message),
            );
        }
    }
    Ok(())
}

fn cancellation_reason() -> StateReason {
    StateReason::new(ReasonCode::Cancelled, "pipeline cancellation requested")
}

#[derive(Clone, Debug)]
pub struct RunSummary {
    exit_code: AppExitCode,
    outcomes: BTreeMap<StepId, StepExecutionOutcome>,
    start_order: Vec<StepId>,
}

impl RunSummary {
    pub const fn exit_code(&self) -> AppExitCode {
        self.exit_code
    }

    pub fn outcome(&self, id: &StepId) -> Option<&StepExecutionOutcome> {
        self.outcomes.get(id)
    }

    pub fn outcomes(&self) -> &BTreeMap<StepId, StepExecutionOutcome> {
        &self.outcomes
    }

    pub fn start_order(&self) -> &[StepId] {
        &self.start_order
    }
}

#[derive(Debug, thiserror::Error)]
pub enum SchedulerError {
    #[error("max_parallel must be greater than zero")]
    ZeroParallelism,
    #[error("scheduler plan is missing node {step}")]
    MissingNode { step: StepId },
    #[error("scheduler made no progress on a valid plan")]
    Stalled,
    #[error("persisted step {step} was left running without a reconciled journal")]
    AmbiguousPersistedStep { step: StepId },
    #[error(transparent)]
    Store(#[from] RunStoreError),
    #[error(transparent)]
    StageLog(#[from] StageLogError),
}
