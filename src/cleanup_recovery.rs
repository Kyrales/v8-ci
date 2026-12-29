use crate::ci_context::CiContext;
use crate::config::{
    CanonicalConfigSnapshot, ContinuationPolicy, HostPolicy, PublishMode, RedactionSet, Selection,
    StepKind,
};
use crate::continuation::{
    GenerationLease, GenerationState, GenerationStore, HandoffArtifact, HandoffError,
    HandoffExporter, HandoffManifestV1, RunIdentity,
};
use crate::domain::{
    AppExitCode, Dependency, GatewayBranch, GatewayDecision, Plan, PlanNode, PlanPrefix,
    ReasonCode, StateReason, StepId, StepPayload, StepState,
};
use crate::executor::{DockerExecutionOptions, DockerExecutor, ExecutorLayout};
use crate::integrations::allure::{
    AllurePublisher, RecoveryUpload, ReportProgress, git::BranchSource, recovery::AllureMutation,
};
use crate::integrations::{
    EmailableReport, EmailableUnavailableReason, IntegrationError, ReportPublication, ReportRequest,
};
use crate::run_store::{RECOVERY_HTML_PATH, RecoveryPublication, RunStore};
use crate::{AppError, ManagedCiEnv, SystemProcessPort};
use std::collections::BTreeMap;
use std::future::Future;
use std::path::Path;
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

pub(crate) fn unavailable(error: impl std::fmt::Display) -> AppError {
    AppError::Unavailable(error.to_string())
}

pub(crate) fn report_export_redactions(
    snapshot: &CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &CiContext,
) -> Result<RedactionSet, AppError> {
    let raw = snapshot
        .rehydrate(Box::new(ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    crate::config::resolve_report_export_redactions(
        raw,
        Selection {
            profile: snapshot.selected_profile.clone(),
            pipeline: Some(snapshot.selected_pipeline.clone()),
        },
        policy,
    )
    .map_err(crate::config_error)
}

pub(crate) fn reexport_initial_handoff(
    store: &RunStore,
    policy: &ContinuationPolicy,
    identity: &RunIdentity,
    through: &str,
    output: &Path,
) -> Result<AppExitCode, AppError> {
    let recovery = store
        .graph_recovery()
        .filter(|_| store.lifecycle_name() == "cleanup-pending")
        .ok_or_else(|| unavailable("first handoff re-export requires a saved cleanup-pending run"))?;
    let generation = GenerationStore::open(store.root())
        .and_then(|store| store.record())
        .map_err(unavailable)?;
    let initial = recovery
        .initial_handoff
        .as_ref()
        .filter(|initial| initial.target == through)
        .ok_or_else(|| unavailable("no first handoff was recorded for the requested boundary"))?;
    if generation.generation != 1
        || generation.state != GenerationState::Ready
        || store.handoff_target(generation.generation).is_some()
        || !store.has_handoff_manifest(generation.generation)
    {
        return Err(unavailable("no recorded first handoff is available to re-export"));
    }
    store.verify_handoff(&initial.manifest).map_err(unavailable)?;
    let outcomes = store
        .state_snapshot()
        .into_iter()
        .filter(|(_, state)| state.is_terminal())
        .collect();
    HandoffExporter::export_before_publish(
        policy,
        store.root(),
        output,
        identity,
        generation.generation,
        generation.nonce,
        initial.manifest.frontier.clone(),
        outcomes,
        &store.portable_artifact_paths(),
        &RedactionSet::default(),
        Some(&initial.manifest.artifacts),
        |manifest| {
            store
                .verify_handoff(manifest)
                .map_err(|error| std::io::Error::other(error).into())
        },
    )
    .map_err(unavailable)?;
    Ok(recovery.exit)
}

pub(crate) fn validate_target(
    store: &RunStore,
    plan: &Plan,
    prefix: &PlanPrefix<'_>,
    manifest: &HandoffManifestV1,
    output: Option<&Path>,
) -> Result<(), AppError> {
    let node = plan
        .node(prefix.target)
        .ok_or_else(|| unavailable("missing recovery target"))?;
    let states = store.state_snapshot();
    let same_execution = store.handoff_target(manifest.generation) == Some(prefix.target);
    match node.payload().built_in_kind() {
        Some(StepKind::Cleanup) if output.is_none() => ensure_report_resolved(store, plan),
        Some(StepKind::ReportPublish) if output.is_some() => {
            let routes = RecoveryRoutes::from_journal(store, plan)?;
            if !routes.admits(node) {
                return Err(unavailable("partial report requires a selected gateway route"));
            }
            if prefix.nodes.iter().any(|entry| {
                entry.id() != prefix.target
                    && !matches!(entry.payload(), StepPayload::VaBarrier)
                    && !routes.states.get(entry.id()).is_some_and(|state| {
                        state.is_terminal()
                            || (*state == StepState::Pending
                                && store
                                    .latest_completed_attempt(entry.id().as_str())
                                    .is_none())
                    })
            }) {
                return Err(unavailable(
                    "partial report requires a closed test frontier",
                ));
            }
            if matches!(
                states.get(prefix.target),
                Some(StepState::Running | StepState::Succeeded | StepState::InfraFailed)
            ) {
                return Err(unavailable(
                    "existing publication must be reconciled before producing a partial report",
                ));
            }
            Ok(())
        }
        _ if same_execution
            && output.is_some()
            && prefix
                .nodes
                .iter()
                .all(|node| states.get(node.id()).is_some_and(StepState::is_terminal)) =>
        {
            Ok(())
        }
        _ => Err(unavailable(
            "cleanup-pending accepts only a partial report, cleanup, or export of the interrupted segment",
        )),
    }
}

pub(crate) fn check_indexed_cleanup(store: &RunStore) -> Result<(), AppError> {
    if store
        .graph_recovery()
        .is_some_and(|recovery| recovery.cleanup.is_some())
    {
        return Ok(());
    }
    let generation = GenerationStore::open(store.root())
        .and_then(|store| store.record())
        .map_err(unavailable)?;
    if generation.state != GenerationState::Ready {
        return Err(unavailable(
            "finish the active handoff before indexed cleanup",
        ));
    }
    Ok(())
}

struct RecoveryRoutes {
    states: BTreeMap<StepId, StepState>,
    branches: BTreeMap<StepId, GatewayBranch>,
}

impl RecoveryRoutes {
    fn from_journal(store: &RunStore, plan: &Plan) -> Result<Self, AppError> {
        store.validate_gateway_decisions(plan).map_err(unavailable)?;
        let mut states = store.state_snapshot();
        let mut branches = store.completed_gateway_branches(plan, &states).map_err(unavailable)?;
        // The scheduler can skip gateways while it is draining unsafe resources.
        // Resolve routing from saved outcomes without reopening work or changing a handoff.
        for node in plan.nodes() {
            let state = states.get(node.id());
            if (matches!(node.payload(), StepPayload::Gateway(_)) && can_reconsider(state))
                || (state.is_some_and(StepState::skipped_by_gateway)
                    && store.latest_completed_attempt(node.id().as_str()).is_none())
            {
                states.insert(node.id().clone(), StepState::Pending);
            }
        }
        loop {
            let mut advanced = false;
            for node in plan.nodes() {
                if states.get(node.id()) != Some(&StepState::Pending) {
                    continue;
                }
                let state = if node.excluded_by_gateway(
                    |id| states.get(id).is_some_and(StepState::is_terminal),
                    |id| branches.get(id).copied(),
                    |id| states.get(id).is_some_and(StepState::skipped_by_gateway),
                ) && store.latest_completed_attempt(node.id().as_str()).is_none()
                {
                    StepState::Skipped {
                        reason: StateReason::new(ReasonCode::Gateway, "branch excluded during recovery"),
                    }
                } else if !admits_gateway_route(node, &states, &branches)
                    || node.dependencies().iter()
                        .flat_map(Dependency::referenced_ids)
                        .any(|id| !states.get(id).is_some_and(StepState::is_terminal))
                {
                    continue;
                } else if let StepPayload::Gateway(gate) = node.payload() {
                    if let Some(decision) = GatewayDecision::evaluate(gate, &states) {
                        branches.insert(node.id().clone(), decision.branch);
                        StepState::Succeeded
                    } else {
                        StepState::Cancelled {
                            reason: StateReason::new(ReasonCode::Cancelled, "gateway input was cancelled"),
                        }
                    }
                } else if store.graph_recovery().is_some()
                    && store.latest_completed_attempt(node.id().as_str()).is_none()
                {
                    // This segment cannot execute new work. A pending stage with a closed
                    // frontier and no attempt contributes a skipped input to recovery gates.
                    StepState::Skipped {
                        reason: StateReason::new(ReasonCode::Policy, "stage did not start before recovery"),
                    }
                } else {
                    continue;
                };
                states.insert(node.id().clone(), state);
                advanced = true;
            }
            if !advanced {
                break;
            }
        }
        Ok(Self { states, branches })
    }

    fn admits(&self, node: &PlanNode) -> bool {
        admits_gateway_route(node, &self.states, &self.branches)
    }

    fn excludes(&self, node: &PlanNode) -> bool {
        node.excluded_by_gateway(
            |id| self.states.get(id).is_some_and(StepState::is_terminal),
            |id| self.branches.get(id).copied(),
            |id| self.states.get(id).is_some_and(StepState::skipped_by_gateway),
        )
    }
}

fn admits_gateway_route(
    node: &PlanNode,
    states: &BTreeMap<StepId, StepState>,
    branches: &BTreeMap<StepId, GatewayBranch>,
) -> bool {
    node.dependencies().iter().all(|dependency| match dependency {
        Dependency::Gateway { controller, .. } => {
            dependency.gateway_admits_with(branches.get(controller).copied(), |id| {
                states.get(id).is_some_and(StepState::skipped_by_gateway)
            })
        }
        _ => true,
    })
}

fn can_reconsider(state: Option<&StepState>) -> bool {
    matches!(state, Some(StepState::Pending | StepState::Ready))
        || matches!(state, Some(StepState::Skipped { reason })
            if reason.code == ReasonCode::Gateway || (reason.code == ReasonCode::Policy
                && reason.message == crate::scheduler::UNSAFE_RESOURCE_SKIP))
}

fn ensure_report_resolved(store: &RunStore, plan: &Plan) -> Result<(), AppError> {
    let routes = RecoveryRoutes::from_journal(store, plan)?;
    let states = store.state_snapshot();
    let has_report = plan
        .nodes()
        .iter()
        .any(|node| {
            node.payload().built_in_kind() == Some(StepKind::ReportPublish)
                && !(routes.excludes(node)
                    && can_reconsider(states.get(node.id()))
                    && store.latest_completed_attempt(node.id().as_str()).is_none()
                    && store.graph_recovery().is_none_or(|recovery| recovery.report.is_none()))
        });
    if has_report
        && !store
            .graph_recovery()
            .is_some_and(|recovery| matches!(recovery.report, Some(RecoveryPublication::Complete)))
    {
        return Err(uncertain_publication(store)
            .unwrap_or_else(|| unavailable("publish the partial report before cleanup")));
    }
    Ok(())
}

fn uncertain_publication(store: &RunStore) -> Option<AppError> {
    let recovery = store.graph_recovery()?;
    if recovery.reconciliation.is_some() {
        return None;
    }
    let RecoveryPublication::Sending {
        operation,
        project,
        phase,
        unix_ms,
    } = recovery.report.as_ref()?
    else {
        return None;
    };
    let run = store
        .identity()
        .map_or("unknown", |identity| &identity.run_id);
    Some(unavailable(format!(
        "partial Allure publication requires reconciliation: run={run}, project={project}, operation={operation}, phase={phase}, unix_ms_utc={unix_ms}"
    )))
}

fn report_config(
    snapshot: &CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &CiContext,
) -> Result<crate::config::ResolvedConfig, AppError> {
    let raw = snapshot
        .rehydrate(Box::new(ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    crate::config::resolve_config_for_segment(
        raw,
        Selection {
            profile: snapshot.selected_profile.clone(),
            pipeline: Some(snapshot.selected_pipeline.clone()),
        },
        &[StepKind::ReportPublish],
        policy,
    )
    .map_err(crate::config_error)
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn reconcile_allure(
    store: &mut RunStore,
    snapshot: &CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &CiContext,
    operation: Uuid,
    phase: &str,
    outcome: crate::cli::ReconciliationOutcome,
    report_url: Option<&str>,
) -> Result<(), AppError> {
    use crate::cli::ReconciliationOutcome::{Applied, Unknown};
    if matches!(
        AllureMutation::parse(phase),
        None | Some(AllureMutation::DeleteProject)
    ) {
        return Err(AppError::Config(
            "invalid Allure publication phase".to_owned(),
        ));
    }
    let generating = phase == "generate-report" && outcome == Applied;
    if generating != report_url.is_some() {
        return Err(AppError::Config(
            "provide --report-url only when confirming successful report generation".to_owned(),
        ));
    }
    if outcome == Unknown {
        return store
            .reconcile_recovery_publication(operation, phase, outcome, None)
            .map_err(unavailable);
    }
    let config = report_config(snapshot, policy, context)?;
    let allure = config
        .allure
        .filter(|allure| allure.publish_mode == PublishMode::Live)
        .ok_or_else(|| unavailable("no live Allure publication in the saved plan"))?;
    store.set_redactions(config.redactions);
    let checkpoint = store
        .graph_recovery()
        .and_then(|recovery| recovery.publication_checkpoint.as_ref())
        .ok_or_else(|| unavailable("saved publication has no verified Allure target"))?;
    if !store.identity().is_some_and(|identity| Uuid::parse_str(&identity.run_id) == Ok(checkpoint.plan.owner))
        || checkpoint.plan.scope
        != crate::integrations::allure::publication_scope(&allure.service_url, &allure.project_id)
    {
        return Err(unavailable(
            "Allure target differs from the saved publication",
        ));
    }
    let publication = if let Some(report_url) = report_url {
        if !crate::integrations::allure::verified_report_url(report_url, &allure.service_url, &allure.project_id)
            || store
                .redactions()
                .contains_secret_bytes(report_url.as_bytes())
        {
            return Err(AppError::Config(
                "use a concrete report URL for the configured Allure project without credentials"
                    .to_owned(),
            ));
        }
        let files = store.load_recovery_publication_plan().map_err(unavailable)?
            .ok_or_else(|| unavailable("missing saved Allure plan"))?.names();
        if files.is_empty() {
            return Err(unavailable(
                "no verified results for the Allure publication",
            ));
        }
        Some(ReportPublication::Published {
            project_id: allure.project_id,
            report_url: report_url.to_owned(),
            files,
            emailable: EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::Cancelled,
            },
        })
    } else {
        None
    };
    store
        .reconcile_recovery_publication(operation, phase, outcome, publication)
        .map_err(unavailable)
}

fn stage_results(
    store: &RunStore,
    plan: &Plan,
    policy: &ContinuationPolicy,
) -> Result<(tempfile::TempDir, Vec<std::path::PathBuf>), AppError> {
    let artifact_limit = policy.max_handoff_file_bytes;
    let total_limit = policy.max_handoff_bytes;
    let staging = tempfile::tempdir().map_err(unavailable)?;
    #[cfg(windows)]
    crate::runner::effective::secure_windows_acl(staging.path()).map_err(unavailable)?;
    let mut files = Vec::new();
    let mut size = 0u64;
    for artifact in store.artifact_metadata_with_prefix("results/tests/") {
        let Some((step, attempt)) = crate::composition::test_artifact_attempt(&artifact) else {
            continue;
        };
        let mut matched = plan.nodes().iter().filter(|node| {
            if let Some(group) = node.va_group() {
                return step == format!("v8.test.va.{}", group.index + 1);
            }
            node.payload()
                .built_in_kind()
                .is_some_and(|kind| kind.identity() == step)
        });
        let Some(node) = matched.next() else { continue };
        if matched.next().is_some()
            || !store.recovery_attempt_is_usable(node.id().as_str(), attempt)
        {
            continue;
        }
        size = size.saturating_add(artifact.size);
        if artifact.size > artifact_limit || size > total_limit {
            return Err(unavailable("partial report exceeds the handoff size limit"));
        }
        let bytes = store
            .recovery_artifact_bytes(&artifact)
            .map_err(unavailable)?;
        let target = staging.path().join(&artifact.relative_path);
        let parent = target
            .parent()
            .ok_or_else(|| unavailable("invalid recovery artifact path"))?;
        std::fs::create_dir_all(parent).map_err(unavailable)?;
        std::fs::write(&target, bytes).map_err(unavailable)?;
        files.push(target);
    }
    Ok((staging, files))
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn report(
    store: &mut RunStore,
    plan: &Plan,
    target: &StepId,
    snapshot: &CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &CiContext,
    cancellation: CancellationToken,
) -> Result<AppExitCode, AppError> {
    let recovery = store
        .graph_recovery()
        .ok_or_else(|| unavailable("missing graph recovery record"))?;
    let exit = recovery.exit;
    if !matches!(recovery.report, Some(RecoveryPublication::Sending { .. }))
        && (recovery.report.is_some() || recovery.result_sha256.is_some())
    {
        store.set_redactions(report_export_redactions(snapshot, policy, context)?);
    }
    let recovery = store.graph_recovery().expect("graph recovery record");
    match &recovery.report {
        Some(RecoveryPublication::Sending { .. })
            if recovery.reconciliation.is_none() || recovery.publication_checkpoint.is_none() =>
        {
            return Err(uncertain_publication(store).unwrap_or_else(|| {
                unavailable("saved publication has no resumable Allure checkpoint")
            }));
        }
        Some(RecoveryPublication::Complete) => {
            store.verify_completed_recovery_result().map_err(unavailable)?;
            return Ok(exit);
        }
        _ => {}
    }
    if store.resume_recovery_result().map_err(unavailable)? {
        return Ok(exit);
    }
    let recovery = store.graph_recovery().expect("graph recovery record");
    if let Some(RecoveryPublication::Generated(publication)) = &recovery.report {
        if let (Some(checkpoint), Some(reconciliation)) = (
            recovery
                .publication_checkpoint
                .as_ref()
                .filter(|checkpoint| checkpoint.plan.guarded),
            recovery.reconciliation.as_ref(),
        ) {
            if !store.identity().is_some_and(|identity| Uuid::parse_str(&identity.run_id) == Ok(checkpoint.plan.owner)) {
                return Err(unavailable("Allure publication belongs to another run"));
            }
            let config = report_config(snapshot, policy, context)?;
            let allure = config
                .allure
                .ok_or_else(|| unavailable("no Allure configuration for reconciled report"))?;
            let publisher = AllurePublisher::new(
                allure.service_url,
                allure.project_id,
                allure.locks.root,
                allure.request_timeout,
                allure.locks.timeout,
            )
            .map_err(unavailable)?
            .with_lock_mode(allure.locks.mode)
            .with_recovery_source(policy);
            publisher
                .release_reconciled_generation(
                    checkpoint,
                    reconciliation.operation,
                    reconciliation.previous_revision,
                    &cancellation,
                    tokio::time::Instant::now() + allure.request_timeout,
                )
                .await
                .map_err(unavailable)?;
        }
        let mut publication = publication.clone();
        if let ReportPublication::Published { emailable, .. } = &mut publication {
            let path = RECOVERY_HTML_PATH;
            if store
                .registered_artifact_path(path)
                .map_err(unavailable)?
                .is_some()
            {
                *emailable = crate::integrations::EmailableReport::Available {
                    bytes: Vec::new(),
                    artifact: Some(path.to_owned()),
                };
            }
        }
        let result = serde_json::json!({"partial": true, "publication": publication});
        complete_recovery_report(store, policy.continuation(), target, &result)?;
        return Ok(exit);
    }
    let config = report_config(snapshot, policy, context)?;
    store.set_redactions(config.redactions.clone());
    let recovery = store.graph_recovery().expect("graph recovery record");
    let checkpoint = recovery.publication_checkpoint.clone();
    if checkpoint
        .as_ref()
        .is_some_and(|checkpoint| !checkpoint.plan.guarded)
        && recovery
            .reconciliation
            .as_ref()
            .is_some_and(|decision| decision.phase == "clean-results")
    {
        return Err(unavailable(
            "Allure results verification is required to resume publication",
        ));
    }
    let saved_publication_plan = store.load_recovery_publication_plan().map_err(unavailable)?;
    let reconciliation = recovery
        .reconciliation
        .as_ref()
        .map(|decision| (
            decision.operation,
            decision.outcome == crate::cli::ReconciliationOutcome::Applied,
            decision.previous_revision,
        ));
    if checkpoint.is_some()
        && !config
            .allure
            .as_ref()
            .is_some_and(|allure| allure.publish_mode == PublishMode::Live)
    {
        return Err(unavailable(
            "restore the live Allure configuration to recover the saved publication",
        ));
    }
    let result = match config.allure {
        None => serde_json::json!({"partial": true, "publication": ReportPublication::Disabled}),
        Some(allure) if allure.publish_mode == PublishMode::Disabled => {
            serde_json::json!({"partial": true, "publication": ReportPublication::Disabled})
        }
        Some(allure) => {
            let (staging, files) = stage_results(store, plan, policy.continuation())?;
            if files.is_empty() {
                if checkpoint.is_some() {
                    return Err(unavailable("saved Allure publication files are missing"));
                }
                serde_json::json!({"partial": true, "status": "no-results"})
            } else {
                if allure.publish_mode == PublishMode::Live {
                    let minimum = minimum_publication_result(store, &allure.project_id,
                        crate::integrations::allure::file_names(&files));
                    ensure_recovery_report_fits(store, policy.continuation(), target, &minimum)?;
                }
                let publisher = AllurePublisher::new(
                    allure.service_url,
                    allure.project_id.clone(),
                    allure.locks.root,
                    allure.request_timeout,
                    allure.locks.timeout,
                )
                .map_err(unavailable)?
                .with_lock_mode(allure.locks.mode)
                .with_recovery_source(policy)
                .with_auth(allure.auth)
                .with_provenance(
                    BranchSource::new(
                        &snapshot.project_root,
                        allure
                            .branch_context
                            .as_ref()
                            .and_then(|(_, remote)| remote.clone()),
                    ),
                    allure
                        .branch_context
                        .as_ref()
                        .map(|(branch, _)| branch.clone()),
                );
                let upload = RecoveryUpload {
                    owner: store
                        .identity()
                        .and_then(|identity| Uuid::parse_str(&identity.run_id).ok())
                        .ok_or_else(|| {
                            unavailable("invalid managed run ID for Allure publication")
                        })?,
                    checkpoint,
                    plan: saved_publication_plan,
                    reconciliation,
                };
                let project = allure.project_id.clone();
                let mut observer = |progress: ReportProgress<'_>| {
                    let result = match progress {
                        ReportProgress::Planned(plan, revision) => {
                            if store.graph_recovery().is_some_and(|recovery| recovery.publication_checkpoint.is_none()) {
                                store.plan_recovery_publication(plan, revision)
                                    .map_err(|error| IntegrationError::Io(std::io::Error::other(error)))?;
                            }
                            let minimum = minimum_publication_result(store, &project, plan.names());
                            return ensure_recovery_report_fits(store, policy.continuation(), target, &minimum)
                                .map_err(|error| IntegrationError::Io(std::io::Error::other(error)));
                        },
                        ReportProgress::Sending(operation, phase) => {
                            store.recovery_report(RecoveryPublication::Sending {
                                operation,
                                project: project.clone(),
                                phase: phase.phase(),
                                unix_ms: SystemTime::now()
                                    .duration_since(UNIX_EPOCH)
                                    .unwrap_or_default()
                                    .as_millis()
                                    .try_into()
                                    .unwrap_or(u64::MAX),
                            })
                        }
                        ReportProgress::Generated(operation, result) => store
                            .observe_recovery_mutation(
                                operation,
                                AllureMutation::GenerateReport,
                                true,
                                Some(result),
                            ),
                        ReportProgress::Confirmed(operation, phase) => {
                            store.observe_recovery_mutation(operation, phase, true, None)
                        }
                        ReportProgress::RejectedWithoutMutation(operation, phase) => {
                            store.observe_recovery_mutation(operation, phase, false, None)
                        }
                    };
                    result.map_err(|error| IntegrationError::Io(std::io::Error::other(error)))
                };
                let mut publication = publisher
                    .publish_report(
                        ReportRequest {
                            results_root: staging.path().to_path_buf(),
                            results: files,
                        },
                        allure.publish_mode,
                        cancellation,
                        tokio::time::Instant::now() + allure.request_timeout,
                        Some((upload, &mut observer)),
                    )
                    .await
                    .map_err(|error| {
                        uncertain_publication(store).unwrap_or_else(|| unavailable(error))
                    })?;
                attach_recovery_html(store, policy.continuation(), target, &mut publication)?;
                if matches!(publication, ReportPublication::Published { .. }) {
                    // Keep the actual remote result if the handoff budget check rejects it.
                    store
                        .recovery_report(RecoveryPublication::Generated(publication.clone()))
                        .map_err(unavailable)?;
                }
                store.redact_recovery_publication(&mut publication);
                serde_json::json!({"partial": true, "publication": publication})
            }
        }
    };
    complete_recovery_report(store, policy.continuation(), target, &result)?;
    Ok(exit)
}

fn complete_recovery_report(
    store: &mut RunStore,
    policy: &ContinuationPolicy,
    frontier: &StepId,
    result: &serde_json::Value,
) -> Result<(), AppError> {
    if report_fits_handoff(store, policy, frontier, None, result)? {
        return store.publish_recovery_result(result).map_err(unavailable);
    }
    if result["publication"]["outcome"] == "published"
        && result["publication"]["report_url"].as_str().is_some_and(|url| !url.is_empty())
    {
        let mut compact = result.clone();
        compact["publication"]["report_url"] = "".into();
        compact["report_url_omitted"] = true.into();
        ensure_recovery_report_fits(store, policy, frontier, &compact)?;
        store.save_full_recovery_report(result).map_err(unavailable)?;
        return store.publish_recovery_result(&compact).map_err(unavailable);
    }
    Err(unavailable("partial report result exceeds the handoff budget"))
}

fn minimum_publication_result(store: &RunStore, project: &str, files: Vec<String>) -> serde_json::Value {
    let mut minimum = ReportPublication::Published {
        project_id: project.to_owned(),
        report_url: String::new(),
        files,
        emailable: EmailableReport::Unavailable { reason: EmailableUnavailableReason::SensitiveContent },
    };
    store.redact_recovery_publication(&mut minimum);
    serde_json::json!({"partial": true, "publication": minimum, "report_url_omitted": true})
}

fn ensure_recovery_report_fits(
    store: &RunStore,
    policy: &ContinuationPolicy,
    frontier: &StepId,
    result: &serde_json::Value,
) -> Result<(), AppError> {
    if report_fits_handoff(store, policy, frontier, None, result)? {
        return Ok(());
    }
    Err(unavailable("partial report result exceeds the handoff budget"))
}

fn attach_recovery_html(
    store: &mut RunStore,
    policy: &ContinuationPolicy,
    frontier: &StepId,
    publication: &mut ReportPublication,
) -> Result<(), AppError> {
    let ReportPublication::Published { emailable, .. } = publication else {
        return Ok(());
    };
    let EmailableReport::Available { bytes, .. } = emailable else {
        return Ok(());
    };
    let bytes = std::mem::take(bytes);
    *emailable = EmailableReport::Available {
        bytes: Vec::new(),
        artifact: Some(RECOVERY_HTML_PATH.to_owned()),
    };
    let mut redacted = publication.clone();
    store.redact_recovery_publication(&mut redacted);
    let result = serde_json::json!({"partial": true, "publication": redacted});
    let reason = if store.redactions().contains_secret_bytes(&bytes) {
        EmailableUnavailableReason::SensitiveContent
    } else if report_fits_handoff(store, policy, frontier, Some(bytes.len() as u64), &result)? {
        store.publish_recovery_html(&bytes).map_err(unavailable)?;
        return Ok(());
    } else {
        EmailableUnavailableReason::Oversized
    };
    if let ReportPublication::Published { emailable, .. } = publication {
        *emailable = EmailableReport::Unavailable { reason };
    }
    Ok(())
}

fn report_fits_handoff(
    store: &RunStore,
    policy: &ContinuationPolicy,
    frontier: &StepId,
    html_size: Option<u64>,
    result: &serde_json::Value,
) -> Result<bool, AppError> {
    if html_size.is_some_and(|size| size > policy.max_handoff_file_bytes) {
        return Ok(false);
    }
    let (outputs, projected_run) = store
        .projected_recovery_export(html_size, result)
        .map_err(unavailable)?;
    if projected_run.len() as u64 > policy.max_handoff_file_bytes {
        return Ok(false);
    }
    let mut artifacts = match HandoffExporter::source_artifacts_with_diagnostic(
        policy,
        store.root(),
        &store.portable_artifact_paths(),
        Some(&projected_run),
    ) {
        Ok(artifacts) => artifacts,
        Err(HandoffError::LimitExceeded) => return Ok(false),
        Err(error) => return Err(unavailable(error)),
    };
    for output in outputs {
        if output.size > policy.max_handoff_file_bytes {
            return Ok(false);
        }
        let path = Path::new(&output.relative_path).to_path_buf();
        artifacts.retain(|entry| entry.path != path);
        artifacts.push(HandoffArtifact {
            path,
            size: output.size,
            sha256: output.sha256,
        });
    }
    if artifacts.len() + 1 > policy.max_handoff_files as usize {
        return Ok(false);
    }
    let manifest = HandoffManifestV1 {
        version: 1,
        run_id: Uuid::nil(),
        identity_sha256: "0".repeat(64),
        generation: u64::MAX,
        nonce: Uuid::nil().to_string(),
        frontier: frontier.clone(),
        outcomes: store
            .state_snapshot()
            .into_iter()
            .filter(|(_, state)| state.is_terminal())
            .collect(),
        artifacts,
        docker_image_id: store.docker_identity().map(|identity| identity.image_id.clone()),
    };
    let manifest_size = serde_json::to_vec_pretty(&manifest).map_err(unavailable)?.len() as u64;
    let total = manifest.artifacts.iter().fold(manifest_size, |size, artifact| {
        size.saturating_add(artifact.size)
    });
    Ok(manifest_size <= policy.max_handoff_file_bytes && total <= policy.max_handoff_bytes)
}

#[cfg(test)]
#[test]
fn cleanup_waits_until_a_conditional_report_is_actually_excluded() {
    let raw = serde_yaml::from_str(
        r#"
version: 2
default_pipeline: ci
infobase: {type: file}
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
      - {id: gate, step: gateway, phase: result, needs: [unit], then: [report]}
      - {id: report, step: report.publish}
      - {id: cleanup, step: v8.cleanup}
"#,
    )
    .unwrap();
    let config =
        crate::config::resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let plan = crate::planner::Planner::build(&config, "ci").unwrap();
    let gate_id = StepId::new("gate");
    let report_id = StepId::new("report");
    let StepPayload::Gateway(gate) = plan.node(&gate_id).unwrap().payload() else {
        unreachable!();
    };

    for (outcome, excluded) in [(StepState::Succeeded, false), (StepState::TestFailed, true)] {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.write_plan(&plan).unwrap();
        assert!(ensure_report_resolved(&store, &plan).is_err());
        for (id, terminal) in [("prep", StepState::Succeeded), ("unit", outcome)] {
            let id = StepId::new(id);
            for state in [StepState::Ready, StepState::Running, terminal] {
                store.transition(&id, state).unwrap();
            }
        }
        assert_eq!(ensure_report_resolved(&store, &plan).is_ok(), excluded);
        let decision = GatewayDecision::evaluate(gate, &store.state_snapshot()).unwrap();
        store.transition(&gate_id, StepState::Ready).unwrap();
        store.begin_stage_log(&gate_id, plan.node(&gate_id).unwrap().ordinal().get()).unwrap();
        store.activate_stage_log(&gate_id).unwrap();
        store.prepare_gateway_terminal(&gate_id, decision).unwrap();
        store.transition(&gate_id, StepState::Succeeded).unwrap();
        assert_eq!(ensure_report_resolved(&store, &plan).is_ok(), excluded);
        if excluded {
            store.transition(&report_id, StepState::Skipped {
                reason: StateReason::new(ReasonCode::Gateway, "Исключён выход отчёта"),
            }).unwrap();
            assert!(ensure_report_resolved(&store, &plan).is_ok());
        }
    }
}

#[cfg(test)]
#[test]
fn partial_report_preserves_the_link_but_omits_html_with_a_secret() {
    let temp = tempfile::tempdir().unwrap();
    let redactions = RedactionSet::from_secrets([crate::config::SecretString::new("hidden-value")]);
    let mut store = RunStore::create(temp.path(), redactions).unwrap();
    store.defer_graph_cleanup(AppExitCode::Infra).unwrap();
    let mut publication = ReportPublication::Published {
        project_id: "example".into(),
        report_url: "https://reports.invalid/example".into(),
        files: Vec::new(),
        emailable: EmailableReport::Available {
            bytes: b"<html>hidden-value</html>".to_vec(),
            artifact: None,
        },
    };
    attach_recovery_html(
        &mut store,
        &ContinuationPolicy::default(),
        &StepId::new("report.publish"),
        &mut publication,
    )
    .unwrap();
    assert!(matches!(
        publication,
        ReportPublication::Published {
            report_url,
            emailable: EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::SensitiveContent,
            },
            ..
        } if report_url == "https://reports.invalid/example"
    ));
    assert!(!store.root().join(RECOVERY_HTML_PATH).exists());
}

#[allow(clippy::too_many_arguments)]
pub(crate) async fn finish(
    store: &mut RunStore,
    plan: &Plan,
    snapshot: &CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &CiContext,
    options: &DockerExecutionOptions,
    cleanup: &StepId,
    cancellation: CancellationToken,
) -> Result<AppExitCode, AppError> {
    ensure_report_resolved(store, plan)?;
    if store
        .graph_recovery()
        .is_some_and(|recovery| recovery.cleanup.is_some())
    {
        return store.finish_recovery_cleanup(cleanup).map_err(unavailable);
    }
    let observations = store.recovery_containers().map_err(unavailable)?;
    store.verify_reservation().map_err(unavailable)?;
    if !observations.is_empty() {
        let identity = store
            .identity()
            .ok_or_else(|| unavailable("missing managed run identity"))?;
        let docker = store
            .docker_identity()
            .cloned()
            .ok_or_else(|| unavailable("missing Docker identity"))?;
        let pinned = options
            .pin_cleanup(Some(&docker))
            .map_err(crate::executor_bootstrap_error)?;
        let port = SystemProcessPort::new();
        let executor = DockerExecutor::prepare_workspace_cleanup(
            docker,
            policy.clone(),
            ExecutorLayout {
                project_root: store.root().to_path_buf(),
                run_root: store.root().to_path_buf(),
                docker_executable: crate::executable_from_env("V8_CI_DOCKER", "docker"),
                runner_executable: crate::executable_from_env("V8_CI_RUNNER", "v8-runner"),
                run_id: identity.run_id.clone(),
            },
            &port,
            cancellation.clone(),
            pinned,
        )
        .await
        .map_err(crate::executor_bootstrap_error)?;
        executor
            .reconcile_test_containers(&observations, store, cancellation.clone())
            .await
            .map_err(unavailable)?;
    }
    crate::reconcile_cleanup_external_state(
        store,
        plan,
        snapshot,
        policy,
        context,
        options,
        cancellation.clone(),
    )
    .await?;
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled("cleanup cancellation requested".into()));
    }
    let enabled = snapshot
        .canonical
        .get("cleanup")
        .and_then(|value| value.get("enabled"))
        .and_then(serde_json::Value::as_bool)
        .unwrap_or(true);
    store
        .begin_recovery_cleanup(cleanup, enabled)
        .map_err(unavailable)?;
    store.finish_recovery_cleanup(cleanup).map_err(unavailable)
}

pub(crate) async fn with_heartbeat<T, F: Future<Output = Result<T, AppError>>>(
    generations: &GenerationStore,
    lease: &GenerationLease,
    policy: &HostPolicy,
    cancellation: &CancellationToken,
    action: impl FnOnce(CancellationToken) -> F,
) -> Result<T, AppError> {
    let token = cancellation.child_token();
    let operation = action(token.clone());
    tokio::pin!(operation);
    let period = (policy.continuation().process_lease / 3).max(Duration::from_secs(1));
    let mut heartbeat = tokio::time::interval_at(tokio::time::Instant::now() + period, period);
    loop {
        tokio::select! {
            result = &mut operation => return result,
            _ = heartbeat.tick() => {
                if let Err(error) = generations.renew(lease, policy.continuation().process_lease) {
                    token.cancel();
                    let _ = operation.await;
                    return Err(unavailable(error));
                }
            }
        }
    }
}
