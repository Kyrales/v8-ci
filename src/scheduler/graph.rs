use super::*;
use crate::infobase::PreparedInfobase;
use crate::run_store::SharedRunStore;
use std::time::Instant;

pub(crate) fn consumer_stage(node: &PlanNode) -> Option<String> {
    let kind = node.payload().built_in_kind().filter(|kind| kind.is_test())?;
    Some(match node.va_group() {
        Some(group) => format!("v8.test.va.{}", group.index + 1),
        None => kind.identity().to_owned(),
    })
}

#[cfg(test)]
mod progress_tests;

pub struct GraphStage {
    pub node: PlanNode,
    pub context: StageExecutionContext,
    pub prepared: Option<PreparedInfobase>,
}

pub struct GraphWorkerResult {
    pub id: StepId,
    pub outcome: StepExecutionOutcome,
    pub resources_quiescent: bool,
    pub materialized: Vec<PreparedInfobase>,
    pub prepared: Option<PreparedInfobase>,
    pub progress_message: Option<String>,
}

#[async_trait]
pub trait GraphStepExecutor: Send + Sync {
    async fn execute(
        &self,
        store: &mut RunStoreAccess<'_>,
        stage: GraphStage,
        cancellation: CancellationToken,
    ) -> GraphWorkerResult;
}

impl Scheduler<'_> {
    pub async fn run_graph(
        &mut self,
        plan: &Plan,
        prefix: Option<&PlanPrefix<'_>>,
        checks: &dyn GraphStepExecutor,
        serial: &mut dyn StoreStepExecutor,
    ) -> Result<RunSummary, SchedulerError> {
        if prefix.is_none() {
            self.store.write_plan(plan)?;
        } else {
            self.store.reconcile_stage_logs()?;
        }
        self.store.validate_gateway_decisions(plan)?;
        self.prepare_stage_logs(plan)?;
        let selected = prefix.map(|p| {
            p.nodes
                .iter()
                .map(|node| node.id().clone())
                .collect::<BTreeSet<_>>()
        });
        let persisted = self.store.state_snapshot();
        let mut statuses = BTreeMap::new();
        let mut outcomes = BTreeMap::new();
        let mut ready = BTreeSet::new();
        for node in plan
            .nodes()
            .iter()
            .filter(|node| selected.as_ref().is_none_or(|ids| ids.contains(node.id())))
        {
            match persisted
                .get(node.id())
                .cloned()
                .unwrap_or(StepState::Pending)
            {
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
        // Own every completed consumer until all scoped workers have drained.
        let mut retained = Vec::new();
        let mut unsafe_resources = !self.store.consumer_resources_quiescent();
        while !statuses.values().all(NodeStatus::is_terminal) {
            if self.cancellation.is_cancelled() {
                self.cancel_pending(&mut statuses, &mut outcomes).await?;
                break;
            }
            self.update_readiness(plan, &mut statuses, &mut outcomes, &mut ready)
                .await?;
            if statuses.values().all(NodeStatus::is_terminal) {
                break;
            }
            let (_, id) = ready.first().cloned().ok_or(SchedulerError::Stalled)?;
            let node = plan
                .node(&id)
                .ok_or_else(|| SchedulerError::MissingNode { step: id.clone() })?;
            let kind = node.payload().built_in_kind();
            if unsafe_resources && kind != Some(crate::config::StepKind::NotifySend) {
                ready.pop_first();
                self.terminalize_without_execution(
                    &id,
                    StepExecutionOutcome::Skipped {
                        cause: StateReason::new(
                            ReasonCode::Policy,
                            UNSAFE_RESOURCE_SKIP,
                        ),
                    },
                    &mut statuses,
                    &mut outcomes,
                )
                .await?;
                continue;
            }
            if let StepPayload::Gateway(gate) = node.payload() {
                ready.pop_first();
                let writer = self.open_stage_writer(&id).await?;
                let outcome = gateway::evaluate(&mut RunStoreAccess::new(self.store), node, gate, writer).await?;
                statuses.insert(id.clone(), NodeStatus::Terminal);
                outcomes.insert(id.clone(), outcome);
                start_order.push(id);
                continue;
            }
            if is_worker(node) {
                let mut prepared = serial.prepared_for_workers();
                let shared = SharedRunStore::new(self.store);
                unsafe_resources |= run_epoch(
                    &shared,
                    plan,
                    checks,
                    &mut prepared,
                    &self.cancellation,
                    self.progress.as_ref(),
                    &mut statuses,
                    &mut outcomes,
                    &mut ready,
                    &mut start_order,
                    &mut retained,
                )
                .await?;
                drop(shared);
                if let Some(prepared) = prepared {
                    serial.accept_prepared(prepared);
                }
                continue;
            }
            ready.pop_first();
            let writer = self.open_stage_writer(&id).await?;
            let log = writer.handle();
            self.store.transition(&id, StepState::Running)?;
            statuses.insert(id.clone(), NodeStatus::Running);
            start_order.push(id.clone());
            if kind == Some(crate::config::StepKind::Cleanup) && !unsafe_resources {
                retained.clear();
            }
            let outcome = execute_with_retry_store(
                serial,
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
        // Drain workers and persist their terminal states before closing the running lifecycle.
        let exit_code = aggregate_exit(self.cancellation.is_cancelled(), &states);
        if unsafe_resources {
            if self.store.identity().is_some() {
                self.store.defer_graph_cleanup(exit_code)?;
            } else {
                self.store.mark_cleanup_pending("graph.cleanup-uncertain", "worker resources require reconciliation")?;
            }
        }
        Ok(RunSummary {
            exit_code,
            outcomes,
            start_order,
        })
    }
}

fn va_barrier_members(node: &PlanNode) -> &[StepId] {
    match node.dependencies() {
        [crate::domain::Dependency::AllSelectedTestsTerminal { tests }] => tests,
        _ => &[],
    }
}

fn va_barrier_state(node: &PlanNode, outcomes: &BTreeMap<StepId, StepExecutionOutcome>) -> StepState {
    let states = || va_barrier_members(node).iter()
        .filter_map(|member| outcomes.get(member)).map(outcome_state);
    if states().any(|state| matches!(state, StepState::InfraFailed)) {
        StepState::InfraFailed
    } else if states().any(|state| matches!(state, StepState::TestFailed)) {
        StepState::TestFailed
    } else {
        StepState::Succeeded
    }
}

fn is_worker(node: &PlanNode) -> bool {
    matches!(node.payload(), StepPayload::BuiltIn { kind, .. } if kind.is_test() || matches!(kind, crate::config::StepKind::Prepare | crate::config::StepKind::SonarScan))
}

type WorkerFuture<'a> = Pin<Box<dyn Future<Output = GraphWorkerResult> + Send + 'a>>;
struct Active<'a> {
    id: StepId,
    attempt: u32,
    writer: StageLogWriter,
    started: Instant,
    future: WorkerFuture<'a>,
}

async fn observe_worker(
    store: &mut RunStoreAccess<'_>,
    stage: GraphStage,
    cancellation: CancellationToken,
    executor: &dyn GraphStepExecutor,
    progress: Option<&ProgressReporter>,
) -> GraphWorkerResult {
    let Some(progress) = progress else {
        return executor.execute(store, stage, cancellation).await;
    };
    let id = stage.node.id().clone();
    let attempt = stage.context.attempt;
    let started = tokio::time::Instant::now();
    let execution = executor.execute(store, stage, cancellation);
    tokio::pin!(execution);
    let period = std::time::Duration::from_secs(60);
    let mut heartbeat = tokio::time::interval_at(started + period, period);
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    loop {
        tokio::select! {
            biased;
            result = &mut execution => return result,
            _ = heartbeat.tick() => progress.emit(
                ProgressLevel::Info,
                format!("Step running: {}; attempt={attempt}; elapsed={}", id.as_str(), format_duration(started.elapsed())),
            ),
        }
    }
}

async fn open_writer(
    store: &mut RunStoreAccess<'_>,
    id: &StepId,
) -> Result<StageLogWriter, SchedulerError> {
    let metadata = store.with(|store| store.activate_stage_log(id))?;
    let path = store.root().join(metadata.relative_path);
    let file = store.with(|store| store.open_stage_log_append(id))?;
    let empty = file.metadata().is_ok_and(|metadata| metadata.len() == 0);
    let redactions = store.with(|store| store.redactions());
    let writer = StageLogWriter::from_std_file(path, file, redactions)?;
    if empty {
        let run_id = store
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

#[allow(clippy::too_many_arguments)]
async fn run_epoch(
    shared: &SharedRunStore<'_>,
    plan: &Plan,
    checks: &dyn GraphStepExecutor,
    prepared: &mut Option<PreparedInfobase>,
    cancellation: &CancellationToken,
    progress: Option<&ProgressReporter>,
    statuses: &mut BTreeMap<StepId, NodeStatus>,
    outcomes: &mut BTreeMap<StepId, StepExecutionOutcome>,
    ready: &mut BTreeSet<(StepOrdinal, StepId)>,
    start_order: &mut Vec<StepId>,
    retained: &mut Vec<PreparedInfobase>,
) -> Result<bool, SchedulerError> {
    let mut store = shared.access();
    let mut active: Vec<Active<'_>> = Vec::new();
    let stop = cancellation.child_token();
    let mut unsafe_resources = false;
    let mut error = None;
    loop {
        let mut advanced_barrier = false;
        if error.is_none() && !stop.is_cancelled() && !unsafe_resources {
            let refresh: Result<(), SchedulerError> = async {
                for node in plan.nodes() {
                    if statuses.get(node.id()) != Some(&NodeStatus::Pending) {
                        continue;
                    }
                    match dependency_status(node, statuses, outcomes, |id| store.with(|store| store.gateway_branch(id))) {
                        DependencyStatus::Waiting => {}
                        DependencyStatus::Ready => {
                            store.with(|store| store.transition(node.id(), StepState::Ready))?;
                            statuses.insert(node.id().clone(), NodeStatus::Ready);
                            ready.insert((node.ordinal(), node.id().clone()));
                        }
                        blocked @ (DependencyStatus::Blocked(_) | DependencyStatus::Excluded { .. }) => {
                            let outcome = match blocked {
                                DependencyStatus::Blocked(producer) => StepExecutionOutcome::Skipped {
                                    cause: dependency_skip_reason(&producer, outcomes.get(&producer)),
                                },
                                DependencyStatus::Excluded { controller, branch, via } => store.with(|store| {
                                    gateway::excluded(store, plan, &controller, branch, &via, outcomes)
                                }),
                                _ => unreachable!(),
                            };
                            let writer = open_writer(&mut store, node.id()).await?;
                            finish_stage(&mut store, node.id(), &outcome, writer, progress).await?;
                            statuses.insert(node.id().clone(), NodeStatus::Terminal);
                            outcomes.insert(node.id().clone(), outcome);
                        }
                    }
                }
                loop {
                    if stop.is_cancelled() {
                        break;
                    }
                    let Some(entry) = ready.iter().find(|(_, id)| plan.node(id)
                        .is_some_and(|node| matches!(node.payload(), StepPayload::Gateway(_))))
                        .or_else(|| ready.first()).cloned() else {
                        break;
                    };
                    let id = entry.1.clone();
                    let node = plan
                        .node(&id)
                        .ok_or_else(|| SchedulerError::MissingNode { step: id.clone() })?;
                    if let StepPayload::Gateway(gate) = node.payload() {
                        ready.remove(&entry);
                        let writer = open_writer(&mut store, &id).await?;
                        let outcome = gateway::evaluate(&mut store, node, gate, writer).await?;
                        statuses.insert(id.clone(), NodeStatus::Terminal);
                        outcomes.insert(id.clone(), outcome);
                        start_order.push(id);
                        advanced_barrier = true;
                        break;
                    }
                    if active.len() >= plan.execution().max_parallel {
                        break;
                    }
                    if matches!(node.payload(), StepPayload::VaBarrier) {
                        ready.pop_first();
                        let writer = open_writer(&mut store, &id).await?;
                        store.with(|store| store.transition(&id, StepState::Running))?;
                        start_order.push(id.clone());
                        let outcome = match va_barrier_state(node, outcomes) {
                            StepState::InfraFailed => store.with(|store| {
                                va_block_failure_for(store, Some(va_barrier_members(node)))
                            }),
                            StepState::TestFailed => StepExecutionOutcome::TestFailed,
                            _ => StepExecutionOutcome::Succeeded,
                        };
                        store.with(|store| {
                            if let StepExecutionOutcome::InfraFailedWithReason { reason } = &outcome
                            {
                                store.record_attempt_reason(
                                    id.as_str(),
                                    &reason.code,
                                    &reason.message,
                                )?;
                            }
                            store.record_attempt(&id, 1, outcome_name(&outcome), 0)
                        })?;
                        finish_stage(&mut store, &id, &outcome, writer, progress).await?;
                        statuses.insert(id.clone(), NodeStatus::Terminal);
                        outcomes.insert(id, outcome);
                        advanced_barrier = true;
                        break;
                    }
                    if !is_worker(node) {
                        break;
                    }
                    ready.pop_first();
                    let writer = open_writer(&mut store, &id).await?;
                    let context = StageExecutionContext {
                        attempt: 1,
                        log: writer.handle(),
                    };
                    store.with(|store| store.transition(&id, StepState::Running))?;
                    statuses.insert(id.clone(), NodeStatus::Running);
                    start_order.push(id.clone());
                    if let Some(progress) = progress {
                        progress.emit(
                            ProgressLevel::Info,
                            format!("Step started: {}; attempt=1", id.as_str()),
                        );
                    }
                    let mut access = shared.access();
                    let stage = GraphStage {
                        node: node.clone(),
                        context,
                        prepared: prepared.clone(),
                    };
                    let token = stop.child_token();
                    active.push(Active {
                        id,
                        attempt: 1,
                        writer,
                        started: Instant::now(),
                        future: Box::pin(async move {
                            observe_worker(&mut access, stage, token, checks, progress).await
                        }),
                    });
                }
                Ok(())
            }
            .await;
            if let Err(failure) = refresh {
                error = Some(failure);
                stop.cancel();
            }
        }
        if advanced_barrier && error.is_none() {
            continue;
        }
        if active.is_empty() {
            break;
        }
        let (index, result) = poll_fn(|cx| {
            for (index, active) in active.iter_mut().enumerate() {
                match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    active.future.as_mut().poll(cx)
                })) {
                    Ok(Poll::Ready(result)) => return Poll::Ready((index, result)),
                    Ok(Poll::Pending) => {}
                    Err(_) => {
                        return Poll::Ready((
                            index,
                            GraphWorkerResult {
                                id: active.id.clone(),
                                outcome: StepExecutionOutcome::infra(
                                    "graph.worker-panic",
                                    "check worker panicked",
                                ),
                                resources_quiescent: false,
                                materialized: Vec::new(),
                                prepared: None,
                                progress_message: None,
                            },
                        ));
                    }
                }
            }
            Poll::Pending
        })
        .await;
        let finished = active.remove(index);
        if let Some(value) = result.prepared {
            *prepared = Some(value);
        }
        if !result.resources_quiescent {
            unsafe_resources = true;
            stop.cancel();
        }
        let outcome = if !result.resources_quiescent {
            if let StepExecutionOutcome::InfraFailedWithReason { reason } = &result.outcome
                && let Err(failure) = store.with(|store| {
                    store.record_error(Some(finished.id.as_str()), &reason.code, &reason.message)
                })
                && error.is_none()
            {
                error = Some(failure.into());
            }
            if let Err(failure) = store.with(|store| {
                let node = plan.node(&finished.id);
                let consumer = node.and_then(consumer_stage);
                if store.identity().is_some() {
                    store.record_cleanup_blocker(
                    &finished.id,
                    finished.attempt,
                    consumer.as_deref(),
                    matches!(&result.outcome, StepExecutionOutcome::InfraFailedWithReason { reason }
                            if reason.code == "test.cleanup-uncertain"),
                    node.and_then(|node| node.payload().built_in_kind()) == Some(crate::config::StepKind::Prepare),
                    )?;
                }
                if let Some(consumer) = consumer {
                    store.mark_consumer_unsafe(&consumer)
                } else {
                    store.record_error(
                        Some(finished.id.as_str()),
                        "graph.cleanup-uncertain",
                        "worker resources require reconciliation",
                    )
                }
            }) && error.is_none()
            {
                error = Some(failure.into());
            }
            StepExecutionOutcome::infra(
                "graph.cleanup-uncertain",
                "check resources are not confirmed quiescent",
            )
        } else if cancellation.is_cancelled() {
            StepExecutionOutcome::Cancelled
        } else {
            result.outcome
        };
        if let (Some(progress), Some(message)) = (progress, result.progress_message) {
            progress.emit(ProgressLevel::Info, message);
        }
        let finish: Result<(), SchedulerError> = async {
            if let StepExecutionOutcome::InfraFailedWithReason { reason } = &outcome {
                store.with(|store| {
                    store.record_attempt_reason(finished.id.as_str(), &reason.code, &reason.message)
                })?;
            }
            store.with(|store| {
                store.record_attempt(
                    &finished.id,
                    finished.attempt,
                    outcome_name(&outcome),
                    finished.started.elapsed().as_millis(),
                )
            })?;
            Ok(())
        }
        .await;
        if let Err(failure) = finish {
            if error.is_none() {
                error = Some(failure);
            }
            stop.cancel();
        }
        let node = plan
            .node(&finished.id)
            .expect("active node belongs to plan");
        let retry = match node.payload() {
            StepPayload::BuiltIn { retry, .. } => *retry,
            _ => 0,
        };
        let retryable = !outcome.is_non_retryable()
            && (retryable_outcome(node, &outcome)
                || matches!(
                    node.payload(),
                    StepPayload::BuiltIn {
                        kind: crate::config::StepKind::Va,
                        ..
                    }
                ) && matches!(
                    outcome,
                    StepExecutionOutcome::InfraFailed
                        | StepExecutionOutcome::InfraFailedWithReason { .. }
                ));
        if error.is_none()
            && !stop.is_cancelled()
            && result.resources_quiescent
            && retryable
            && finished.attempt <= u32::from(retry)
        {
            // Release this completed attempt's locks before restoring a fresh
            // consumer. Other active workers and the prepared lease stay owned.
            drop(result.materialized);
            let cleanup = match consumer_stage(node) {
                Some(consumer) => store.with(|store| {
                    store.cleanup_consumer_infobases(&consumer)?;
                    store.clear_test_statistics(finished.id.as_str())
                }),
                None => Ok(()),
            };
            match cleanup {
                Ok(()) => {
                    let attempt = finished.attempt + 1;
                    let stage = GraphStage {
                        node: node.clone(),
                        context: StageExecutionContext {
                            attempt,
                            log: finished.writer.handle(),
                        },
                        prepared: prepared.clone(),
                    };
                    let mut access = shared.access();
                    let token = stop.child_token();
                    active.push(Active {
                        id: finished.id,
                        attempt,
                        writer: finished.writer,
                        started: Instant::now(),
                        future: Box::pin(async move {
                            observe_worker(&mut access, stage, token, checks, progress).await
                        }),
                    });
                    continue;
                }
                Err(failure) => {
                    error = Some(failure.into());
                    stop.cancel();
                }
            }
        } else {
            retained.extend(result.materialized);
        }
        let finish: Result<(), SchedulerError> = async {
            finish_stage(
                &mut store,
                &finished.id,
                &outcome,
                finished.writer,
                progress,
            )
            .await?;
            statuses.insert(finished.id.clone(), NodeStatus::Terminal);
            outcomes.insert(finished.id, outcome);
            Ok(())
        }
        .await;
        if let Err(failure) = finish {
            if error.is_none() {
                error = Some(failure);
            }
            stop.cancel();
        }
    }
    if let Some(error) = error {
        Err(error)
    } else {
        Ok(unsafe_resources)
    }
}

#[cfg(test)]
mod expanded_barrier_tests {
    use super::*;
    use crate::domain::{Dependency, StepOrdinal};

    #[test]
    fn vanessa_barrier_ignores_failures_from_other_blocks() {
        let own = StepId::new("smoke");
        let other = StepId::new("sales");
        let barrier = PlanNode::new(
            StepId::new("v8.test.va.barrier.basic"),
            StepOrdinal::new(1),
            StepPayload::VaBarrier,
            vec![Dependency::all_selected_tests_terminal(vec![own.clone()])],
        );
        let outcomes = BTreeMap::from([
            (own.clone(), StepExecutionOutcome::TestFailed),
            (other, StepExecutionOutcome::InfraFailed),
        ]);
        assert_eq!(va_barrier_members(&barrier), &[own]);
        assert_eq!(va_barrier_state(&barrier, &outcomes), StepState::TestFailed);
    }
}
