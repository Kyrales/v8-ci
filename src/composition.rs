use crate::ci_context::{CiContext, CiProvider};
use crate::config::{
    ConfigError, Credentials, DbmsKind, ExecutorConfig, InfobaseConfig, InfobaseSource,
    ResolvedConfig, RuntimeProbe, RuntimeVersion, SecretString, SeedLocator, ServerInfobaseConfig,
    StepKind,
};
use crate::continuation::{ReservationError, ReservationIdentity, ReservationResource};
use crate::domain::{PlanNode, StepId, StepPayload};
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext};
use crate::infobase::bsp::{SourceFormat, SourceSet};
use crate::infobase::designer::DesignerAdapter;
use crate::infobase::file::{FileExecutionScope, FileInfobaseProvider, SeedOperations};
use crate::infobase::server::{
    RefProbe, ServerOperationError, ServerOperations, ServerProvider, ServerProviderConfig,
};
use crate::infobase::{InfobaseProvider, PreparedInfobase, StagedInfobase};
use crate::integrations::allure::AllurePublisher;
use crate::integrations::gitflic::GitFlicPublisher;
use crate::integrations::gitlab::GitLabPublisher;
use crate::integrations::telegram::TelegramNotifier;
use crate::integrations::{
    NotificationOutcome, NotificationState, NotificationStep, ReleasePublication, ReportPublication,
};
use crate::integrations::{NotificationRequest, ReleaseFile, ReleaseRequest, ReportRequest};
use crate::process::{
    ProcessError, ProcessLogContext, ProcessSensitivity, ProcessStatus, resolve_executable,
};
use crate::run_store::{
    ArtifactDestination, ArtifactMetadata, DatabasePayloadKind, ExternalPublicationIntent,
    RunStore, RunStoreAccess, RunStoreError, SharedRunStore,
};
use crate::runner::{
    AssignedCredentials, AssignedDbms, AssignedInfobase, CommandOutcome, EffectiveConfigBuilder,
    ProjectSourceLayout, RunnerClient,
};
use crate::scheduler::{
    FailureReason, PREPARE_RESERVATION_CODE, StageExecutionContext, StepExecutionOutcome,
    StoreStepExecutor, VaBlockStage, VaWorkerFuture, join_va_workers,
};
use crate::steps::exec::ExecStep;
use crate::steps::make_cf::{
    CfArtifact, CfBuilder, MakeCfStep, ProjectMatrix, publish_cf_artifacts, release_cf_name,
    resolve_cf_naming_context, restore_cf_artifact,
};
use crate::steps::prepare::{PrepareError, PrepareOperations, PrepareRequest, PrepareStep};
use crate::steps::publish::{PublishExecution, PublishInput, PublishStep};
use crate::steps::test::{TestRequest, TestStep, TestStepExecutor};

#[cfg(test)]
mod corruption_tests;
#[cfg(test)]
mod server_state_tests;
mod graph;
mod sonar;
pub(crate) async fn verify_retained_server_consumers(
    config: &ResolvedConfig,
    executor: &ExecutorContext<'_>,
    store: &mut RunStore,
    resources: &[ReservationResource],
    cancellation: CancellationToken,
) -> Result<(), CompositionError> {
    let InfobaseConfig::Server(server) = &config.infobase else {
        return Err(CompositionError::Server(
            "Не подтверждён исходный сервер баз".into(),
        ));
    };
    let cluster = format!(
        "{:x}",
        Sha256::digest(server_cluster_identity(&server.server).as_bytes())
    );
    let operations = RuntimeServerOperations::new(
        executor,
        project_root(config),
        config.redactions.clone(),
        RuntimeServerConnection::from(server),
        server.cluster_auth.clone(),
        Some(credentials(config)),
        Arc::new(Mutex::new(None)),
    );
    let mut verified = std::collections::BTreeSet::new();
    for resource in resources {
        let ReservationResource::Server {
            cluster_id,
            reference,
        } = resource
        else {
            return Err(CompositionError::Server(
                "Некорректный ресурс сервера".into(),
            ));
        };
        let legacy_cluster = format!(
            "{:x}",
            Sha256::digest(format!("{}:1541", server_cluster_identity(&server.server)).as_bytes())
        );
        if cluster_id != &cluster && cluster_id != &legacy_cluster {
            return Err(CompositionError::Server(
                "Сервер отличается от сохранённого владельца баз".into(),
            ));
        }
        let reference = format!("Srvr={};Ref={reference}", server.server);
        verified.insert(reference.clone());
        let active = operations
            .active_sessions(&reference, cancellation.clone())
            .await
            .map_err(|error| CompositionError::Server(error.to_string()))?;
        if active != 0 {
            return Err(CompositionError::Server(format!(
                "В базе {reference} остаются активные сеансы: {active}"
            )));
        }
    }
    if executor.uses_modern_runner() {
        if let Some(pending) = store.server_barrier().cloned() {
            if !verified.contains(&pending.reference) {
                return Err(CompositionError::Server("База из окна обслуживания отсутствует среди ресурсов запуска".into()));
            }
            operations.allow_sessions(&pending.reference).await
                .map_err(|error| CompositionError::Server(error.to_string()))?;
            store.clear_server_barrier().map_err(|error| CompositionError::Server(error.to_string()))?;
        }
        for (group, pending) in store.group_server_barriers().clone() {
            if !verified.contains(&pending.reference) {
                return Err(CompositionError::Server("База из окна обслуживания отсутствует среди ресурсов запуска".into()));
            }
            operations.allow_sessions(&pending.reference).await
                .map_err(|error| CompositionError::Server(error.to_string()))?;
            store.clear_consumer_server_barrier(&group).map_err(|error| CompositionError::Server(error.to_string()))?;
        }
    }
    Ok(())
}
pub(crate) fn server_resources(
    config: &ResolvedConfig,
    plan: &crate::domain::Plan,
) -> Vec<ReservationResource> {
    let InfobaseConfig::Server(server) = &config.infobase else {
        return Vec::new();
    };
    let cluster_id = format!(
        "{:x}",
        Sha256::digest(server_cluster_identity(&server.server).as_bytes())
    );
    let mut resources = Vec::new();
    let prepare_reference = plan.nodes().iter()
        .find(|node| node.payload().built_in_kind() == Some(StepKind::Prepare))
        .and_then(PlanNode::database_reference);
    for node in plan.nodes() {
        let reference = node.database_reference().or_else(|| match node.payload().built_in_kind() {
            Some(StepKind::Prepare | StepKind::MakeCf | StepKind::MakeCfe) => {
                prepare_reference.or_else(|| (!plan.execution().expanded).then_some(server.databases.prepare.as_str()))
            }
            Some(StepKind::Syntax) => server.databases.syntax.as_deref(),
            Some(StepKind::Yaxunit) => Some(server.databases.yaxunit.as_str()),
            Some(StepKind::Va) => node
                .va_group()
                .and_then(|group| group.database.as_deref())
                .or(Some(server.databases.va.as_str())),
            _ => None,
        });
        if let Some(reference) = reference {
            let resource = ReservationResource::Server {
                cluster_id: cluster_id.clone(),
                reference: reference.trim().to_owned(),
            };
            if !resources.contains(&resource) {
                resources.push(resource);
            }
            // Also reserve the old explicit-default-port identity so retained
            // records made before endpoint normalization cannot be bypassed.
            if server_host_port(&server.server).is_ok_and(|(_, port)| port == 1541) {
                let alias = ReservationResource::Server {
                    cluster_id: format!(
                        "{:x}",
                        Sha256::digest(
                            format!("{}:1541", server_cluster_identity(&server.server)).as_bytes()
                        )
                    ),
                    reference: reference.trim().to_owned(),
                };
                if !resources.contains(&alias) {
                    resources.push(alias);
                }
            }
        }
    }
    resources
}
use async_trait::async_trait;
use camino::Utf8PathBuf;
pub(crate) use graph::GraphPipelineExecutor;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

pub(crate) struct PipelineStepExecutor<'config, 'executor, 'context> {
    config: &'config ResolvedConfig,
    executor: &'executor ExecutorContext<'context>,
    provider: Box<dyn InfobaseProvider + 'executor>,
    seed_operations: Arc<dyn SeedOperations + 'executor>,
    prepared: Option<PreparedInfobase>,
    materialized: Vec<PreparedInfobase>,
    syntax_materialized: Option<PreparedInfobase>,
    attempts: BTreeMap<String, u32>,
    test_artifacts: Vec<ArtifactMetadata>,
    cf_artifact: Option<CfArtifact>,
    progress_message: Option<String>,
    operation_log: Arc<Mutex<Option<ProcessLogContext>>>,
    graph_mode: bool,
    test_stage_ids: BTreeMap<String, StepId>,
    sonar_options: crate::executor::DockerExecutionOptions,
}

impl<'config, 'executor, 'context> PipelineStepExecutor<'config, 'executor, 'context> {
    fn active_stage_log(&self) -> Option<crate::stage_log::StageLogHandle> {
        self.operation_log
            .lock()
            .expect("stage log lock")
            .as_ref()
            .map(|log| log.stage.clone())
    }

    pub(crate) fn new(
        config: &'config ResolvedConfig,
        executor: &'executor ExecutorContext<'context>,
        run_id: String,
    ) -> Result<Self, CompositionError> {
        let scope = match config.executor {
            ExecutorConfig::Local(_) => FileExecutionScope::Local,
            ExecutorConfig::Docker(_) => FileExecutionScope::Docker,
        };
        let operation_log = Arc::new(Mutex::new(None));
        let seed_operations: Arc<dyn SeedOperations + 'executor> =
            Arc::new(RuntimeSeedOperations {
                executor,
                designer: configured_executable("V8_CI_DESIGNER", "1cv8"),
                project_root: project_root(config),
                redactions: config.redactions.clone(),
                log: operation_log.clone(),
            });
        let provider: Box<dyn InfobaseProvider + 'executor> = match &config.infobase {
            InfobaseConfig::File(_) => {
                Box::new(FileInfobaseProvider::new(scope, seed_operations.clone()))
            }
            InfobaseConfig::Server(server) => {
                let operations = Arc::new(RuntimeServerOperations::new(
                    executor,
                    project_root(config),
                    config.redactions.clone(),
                    RuntimeServerConnection::from(server),
                    server.cluster_auth.clone(),
                    Some(credentials(config)),
                    operation_log.clone(),
                ));
                Box::new(
                    ServerProvider::new_borrowed(
                        ServerProviderConfig {
                            cluster_endpoint: server.server.clone(),
                            assignments: server.databases.clone(),
                            locks: server.locks.clone(),
                            policy: config.policy.clone(),
                            shared_lock_semantics_attested: true,
                            cluster_auth: server.cluster_auth.clone(),
                            run_id,
                            host: host_name(),
                        },
                        operations,
                        config.assignments_from_plan,
                    )
                    .map_err(|error| CompositionError::Server(error.to_string()))?,
                )
            }
        };
        Ok(Self {
            config,
            executor,
            provider,
            seed_operations,
            prepared: None,
            materialized: Vec::new(),
            syntax_materialized: None,
            attempts: BTreeMap::new(),
            test_artifacts: Vec::new(),
            cf_artifact: None,
            progress_message: None,
            operation_log,
            graph_mode: false,
            test_stage_ids: BTreeMap::new(),
            sonar_options: crate::executor::DockerExecutionOptions {
                context: executor.docker_identity().map(|id| id.context.clone()),
                expected_endpoint: executor.docker_identity().map(|id| id.endpoint.clone()),
                expected_image_id: None,
            },
        })
    }

    pub(crate) fn new_continuation(
        config: &'config ResolvedConfig,
        executor: &'executor ExecutorContext<'context>,
        run_id: String,
        store: &mut RunStore,
        plan: &crate::domain::Plan,
    ) -> Result<Self, CompositionError> {
        let mut value = Self::new(config, executor, run_id)?;
        value.test_stage_ids = test_stage_ids(plan);
        value.test_artifacts = restored_store_test_artifacts(store, &value.test_stage_ids);
        let states = store.state_snapshot();
        if plan.nodes().iter().any(|node| {
            node.payload().built_in_kind() == Some(StepKind::MakeCf)
                && states.get(node.id()) == Some(&crate::domain::StepState::Succeeded)
        }) {
            let naming = resolve_cf_naming_context(
                store,
                &config.project,
                config
                    .gitflic
                    .as_ref()
                    .map(|gitflic| gitflic.project.as_str()),
            )
            .map_err(|error| CompositionError::Server(error.to_string()))?;
            let cf_name = release_cf_name(&naming)
                .map_err(|error| CompositionError::Server(error.to_string()))?;
            value.cf_artifact = restore_cf_artifact(store, &cf_name)
                .map_err(|error| CompositionError::Server(error.to_string()))?;
        }
        value.prepared = value
            .provider
            .hydrate_prepared(store)
            .map_err(|error| CompositionError::Server(error.to_string()))?;
        Ok(value)
    }

    pub(crate) async fn reconcile_cleanup_external_state(
        &mut self,
        store: &mut RunStore,
    ) -> Result<(), CompositionError> {
        if let ExecutorContext::Docker(docker) = self.executor {
            crate::executor::docker_prepare::DockerPrepareWorkspace::reconcile(docker, store)
                .await
                .map_err(|error| CompositionError::Server(error.to_string()))?;
        }
        self.provider
            .reconcile_external_state(store)
            .await
            .map_err(|error| CompositionError::Server(error.to_string()))
    }

    async fn prepare(
        &mut self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.prepare_access(&mut RunStoreAccess::new(store), timeout, log, cancellation)
            .await
    }

    async fn prepare_access(
        &mut self,
        store: &mut RunStoreAccess<'_>,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let mut server_mutation = false;
        if let InfobaseConfig::Server(server) = &self.config.infobase {
            let resource = ReservationResource::Server {
                cluster_id: format!(
                    "{:x}",
                    Sha256::digest(server_cluster_identity(&server.server).as_bytes())
                ),
                reference: server.databases.prepare.clone(),
            };
            let profile = self.config.selected_profile.as_deref().unwrap_or("server");
            if let Err(error) = store.with(|store| {
                store.claim_reservation(profile, resource)?;
                store.begin_reservation_mutation("server-prepare")
            }) {
                let ci = store.with(|store| store.ci_context()).ok().flatten();
                return prepare_reservation_failure(
                    &server.databases.prepare,
                    &error,
                    ci.as_ref(),
                    &self.config.redactions,
                );
            }
            server_mutation = true;
        }
        let mut workspace = None;
        let mut scoped_context = None;
        let mut bsp_mode = None;
        if crate::executor::docker_prepare::should_use_workspace(
            cfg!(windows),
            matches!(self.executor, ExecutorContext::Docker(_)),
            matches!(self.config.infobase, InfobaseConfig::File(_)),
        ) {
            let ExecutorContext::Docker(docker) = self.executor else {
                unreachable!()
            };
            let mut prepare_inputs = Vec::new();
            let mut add_host_seed = |source: &crate::config::InfobaseSource| match source {
                crate::config::InfobaseSource::File1Cd(crate::config::SeedLocator::Host(path))
                | crate::config::InfobaseSource::DumpDt(crate::config::SeedLocator::Host(path)) => {
                    prepare_inputs.push(path.clone())
                }
                _ => {}
            };
            match &self.config.infobase {
                crate::config::InfobaseConfig::File(file) => add_host_seed(&file.seed),
                crate::config::InfobaseConfig::Server(server) => add_host_seed(&server.seed),
            }
            if self.config.syntax.exception_bytes().is_some() {
                prepare_inputs.push(store.root().join("inputs/syntax-exceptions.txt"));
            }
            if let Some(crate::config::SeedLocator::Host(path)) =
                &self.config.prepare.migration.close_epf
            {
                prepare_inputs.push(path.clone());
            }
            match Box::pin(
                crate::executor::docker_prepare::DockerPrepareWorkspace::create_logged_shared(
                    docker,
                    store,
                    1,
                    cancellation.clone(),
                    Some(log.clone()),
                    Some(&self.config.project),
                    &prepare_inputs,
                ),
            )
            .await
            {
                Ok(mut prepared_workspace) => {
                    match prepared_workspace
                        .freeze_project(docker, &self.config.project, cancellation.clone())
                        .await
                    {
                        Ok((_format, mode)) => {
                            bsp_mode = Some(mode);
                        }
                        Err(error) => {
                            return prepare_workspace_failure(
                                &self.config.redactions,
                                "prepare.snapshot-config",
                                error,
                            );
                        }
                    }
                    scoped_context = Some(prepared_workspace.scoped_executor(docker));
                    workspace = Some(prepared_workspace);
                }
                Err(error) => {
                    return prepare_workspace_failure(
                        &self.config.redactions,
                        "prepare.workspace",
                        error,
                    );
                }
            }
        }
        let executor = scoped_context.as_ref().unwrap_or(self.executor);
        let source_layout = match ProjectSourceLayout::for_executor(&self.config.project, executor)
        {
            Ok(layout) => layout,
            Err(error) => return infra(&self.config.redactions, "prepare.source-layout", error),
        };
        let root = store.root().join("steps/v8-prepare");
        if let Err(error) = std::fs::create_dir_all(&root) {
            return infra(&self.config.redactions, "prepare.root", error);
        }
        let mapped_root = match executor.map_path(&root) {
            Ok(path) => path,
            Err(error) => return infra(&self.config.redactions, "prepare.map-root", error),
        };
        let mapped_config = match executor.map_path(&self.config.project) {
            Ok(path) => path,
            Err(error) => return infra(&self.config.redactions, "prepare.map-config", error),
        };
        let close_epf = match self.config.prepare.migration.close_epf.as_ref() {
            Some(SeedLocator::Host(path)) => executor.map_path(path).ok(),
            Some(SeedLocator::Image(path)) => Some(path.clone()),
            None => None,
        };
        let source = source(self.config);
        let operations = RuntimePrepareOperations {
            executor,
            primary: self.config.project.clone(),
            step_root: root.clone(),
            assigned: Mutex::new(None),
            redactions: self.config.redactions.clone(),
            project_root: project_root(self.config),
            credentials: credentials(self.config),
            dbms: assigned_dbms(self.config),
            runner_timeout: timeout,
            log: log.clone(),
        };
        let request = PrepareRequest {
            bsp_mode,
            source: source.clone(),
            source_set: SourceSet::configuration(
                &source_layout.configuration_path,
                source_layout.format,
            ),
            effective_config: mapped_config,
            close_epf,
            executor_step_root: mapped_root,
            host_step_root: root,
            migration_timeout: self.config.prepare.migration.timeout,
            use_hw_licenses: self.config.prepare.migration.use_hw_licenses,
            after: self.config.prepare.after.clone(),
        };
        let scoped_operations: Arc<dyn SeedOperations + '_> = Arc::new(RuntimeSeedOperations {
            executor,
            designer: configured_executable("V8_CI_DESIGNER", "1cv8"),
            project_root: project_root(self.config),
            redactions: self.config.redactions.clone(),
            log: self.operation_log.clone(),
        });
        let project = project_root(self.config);
        let scoped_provider = workspace.as_ref().map(|workspace| {
            crate::infobase::docker_file::DockerFileInfobaseProvider {
                executor,
                workspace,
                operations: scoped_operations,
                project_root: &project,
                redactions: self.config.redactions.clone(),
            }
        });
        let provider: &dyn InfobaseProvider = match &scoped_provider {
            Some(provider) => provider,
            None => &*self.provider,
        };
        let mut result = PrepareStep::new(provider, &operations)
            .execute_shared(store, &request, cancellation)
            .await;
        let primary_corruption = match &result {
            Err(PrepareError::Infobase(error)) => {
                crate::steps::infobase_corruption_reason(error, ".", &self.config.redactions)
            }
            _ => None,
        };
        let preserve_primary = |store: &mut RunStoreAccess<'_>| {
            if let Some(reason) = &primary_corruption {
                store.with(|store| {
                    store.record_error(Some("v8.prepare"), &reason.code, &reason.message)
                })?;
            }
            Ok::<(), crate::run_store::RunStoreError>(())
        };
        if workspace.is_some() {
            let ExecutorContext::Docker(docker) = self.executor else {
                unreachable!()
            };
            if let Err(error) =
                crate::executor::docker_prepare::DockerPrepareWorkspace::reconcile_logged_shared(
                    docker,
                    store,
                    Some(log.clone()),
                )
                .await
            {
                let message = match &result {
                    // Keep the typed primary in the run even if cleanup replaces the terminal error.
                    Ok(_) => error.to_string(),
                    Err(primary) => format!("{primary}; workspace cleanup: {error}"),
                };
                if let Err(error) = preserve_primary(store) {
                    return infra(&self.config.redactions, "prepare.primary-record", error);
                }
                let _ = store.with(|store| {
                    store.record_error(
                        Some("v8.prepare"),
                        "prepare.workspace",
                        &self.config.redactions.redact(&message),
                    )
                });
                result = Err(PrepareError::Configuration {
                    operation: "prepare workspace cleanup",
                    message,
                });
            }
        }
        if server_mutation {
            if let Err(primary) = &result
                && let Err(error) = self.provider.reconcile_external_state_shared(store).await
            {
                if let Err(error) = preserve_primary(store) {
                    return infra(&self.config.redactions, "prepare.primary-record", error);
                }
                return infra(
                    &self.config.redactions,
                    "prepare.reconcile",
                    format!("{primary}; server mutation reconciliation failed: {error}"),
                );
            }
            if let Err(error) = store.with(|store| store.complete_reservation_mutation()) {
                if let Err(error) = preserve_primary(store) {
                    return infra(&self.config.redactions, "prepare.primary-record", error);
                }
                return infra(&self.config.redactions, PREPARE_RESERVATION_CODE, error);
            }
        }
        match result {
            Ok(prepared) => {
                if matches!(prepared, PreparedInfobase::File(_))
                    && let Some(run_id) =
                        store.with(|store| store.identity().map(|identity| identity.run_id.clone()))
                {
                    let profile = self.config.selected_profile.as_deref().unwrap_or("file");
                    if let Err(error) = store.with(|store| {
                        store.claim_reservation(
                            profile,
                            ReservationResource::File {
                                resource_id: format!("{run_id}-prepared"),
                            },
                        )
                    }) {
                        return infra(&self.config.redactions, PREPARE_RESERVATION_CODE, error);
                    }
                }
                self.prepared = Some(prepared);
                StepExecutionOutcome::Succeeded
            }
            Err(PrepareError::Cancelled) => StepExecutionOutcome::Cancelled,
            Err(PrepareError::Infobase(error)) => {
                match crate::steps::infobase_corruption_reason(&error, ".", &self.config.redactions)
                {
                    Some(reason) => StepExecutionOutcome::InfraFailedWithReason { reason },
                    None => infra(&self.config.redactions, "prepare.failed", error),
                }
            }
            Err(error) => infra(&self.config.redactions, "prepare.failed", error),
        }
    }

    #[allow(clippy::too_many_arguments)] // Stage runtime inputs match the shared worker adapter.
    async fn test(
        &mut self,
        store: &mut RunStore,
        id: &str,
        step: TestStep,
        selection: Option<crate::config::VaStepSelection>,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.test_access(
            &mut RunStoreAccess::new(store),
            id,
            step,
            selection,
            timeout,
            log,
            cancellation,
        )
        .await
    }

    async fn run_va_group(
        &mut self,
        store: &mut RunStoreAccess<'_>,
        node: &PlanNode,
        log: ProcessLogContext,
        cancellation: CancellationToken,
        progress: Option<crate::progress::ProgressReporter>,
    ) -> StepExecutionOutcome {
        let id = node.id().clone();
        let timeout = match node.payload() {
            StepPayload::BuiltIn { timeout, .. } => timeout.unwrap_or(Duration::from_secs(300)),
            _ => Duration::from_secs(300),
        };
        let retries = match node.payload() {
            StepPayload::BuiltIn { retry, .. } => *retry,
            _ => 0,
        };
        let mut attempt = 1;

        loop {
            let started = std::time::Instant::now();
            let attempt_cancellation = cancellation.child_token();
            let outcome = crate::scheduler::observe_va_attempt(&id, attempt, u32::from(retries) + 1, &log.stage, progress.as_ref(), async {
                let execution = self.test_access(
                    store,
                    id.as_str(),
                    TestStep::Vanessa,
                    node.va_group().and_then(|group| group.selection.clone()),
                    timeout,
                    log.clone(),
                    attempt_cancellation.clone(),
                );
                tokio::pin!(execution);
                tokio::select! {
                    outcome = &mut execution => outcome,
                    _ = tokio::time::sleep(timeout) => {
                        attempt_cancellation.cancel();
                        // Keep ownership until process and restore cleanup finish.
                        let drained = execution.await;
                        if drained.is_non_retryable() || matches!(&drained, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "test.cleanup-uncertain") { drained }
                        else if cancellation.is_cancelled() { StepExecutionOutcome::Cancelled }
                        else { StepExecutionOutcome::infra("va.timeout", "VA group exceeded its execution timeout") }
                    }
                }
            }).await;
            let name = match &outcome {
                StepExecutionOutcome::Succeeded => "succeeded",
                StepExecutionOutcome::TestFailed => "test-failed",
                StepExecutionOutcome::Cancelled => "cancelled",
                StepExecutionOutcome::Skipped { .. } => "skipped",
                _ => "infra-failed",
            };
            let recorded = store.with(|store| {
                if let StepExecutionOutcome::InfraFailedWithReason { reason } = &outcome {
                    store.record_attempt_reason(id.as_str(), &reason.code, &reason.message)?;
                }
                store.record_attempt(&id, attempt, name, started.elapsed().as_millis())
            });
            if let Err(error) = recorded {
                break StepExecutionOutcome::infra("va.attempt-record", error.to_string());
            }
            let retryable = matches!(
                outcome,
                StepExecutionOutcome::TestFailed
                    | StepExecutionOutcome::InfraFailed
                    | StepExecutionOutcome::InfraFailedWithReason { .. }
            );
            if outcome.is_non_retryable()
                || !retryable
                || attempt > u32::from(retries)
                || cancellation.is_cancelled()
            {
                break outcome;
            }
            if matches!(&outcome, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "test.cleanup-uncertain")
            {
                break StepExecutionOutcome::infra(
                    "retry.quiescence",
                    "VA process/container cleanup was not confirmed",
                );
            }
            if store.with(|store| store.group_server_barriers().contains_key(id.as_str())) {
                break StepExecutionOutcome::infra(
                    "retry.quiescence",
                    "VA group has an uncleared server operation",
                );
            }
            self.materialized.clear();
            if let Err(error) = store.with(|store| store.cleanup_va_group_infobases(id.as_str())) {
                let _ = store.with(|store| store.mark_va_group_unsafe(id.as_str()));
                break StepExecutionOutcome::infra("retry.quiescence", error.to_string());
            }
            if log
                .stage
                .message(
                    "ПОВТОР",
                    format!("{}: следующая попытка={}", id.as_str(), attempt + 1),
                )
                .await
                .is_err()
            {
                break StepExecutionOutcome::infra("va.stage-log", "failed to log VA retry");
            }
            attempt += 1;
        }
    }

    #[allow(clippy::too_many_arguments)] // Preserve the serial/shared execution contract.
    async fn test_access(
        &mut self,
        store: &mut RunStoreAccess<'_>,
        id: &str,
        step: TestStep,
        selection: Option<crate::config::VaStepSelection>,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        if let Err(error) = store.with(|store| store.verify_reservation()) {
            return StepExecutionOutcome::infra("test.reservation", error.to_string());
        }
        let Some(prepared) = self.prepared.as_ref() else {
            return StepExecutionOutcome::infra(
                "test.precondition",
                "prepared infobase is unavailable",
            );
        };
        let safe_id = if id.starts_with("v8.test.va.") {
            id.to_owned()
        } else {
            match (&self.config.infobase, step) {
                (InfobaseConfig::Server(_), TestStep::Yaxunit) => "yaxunit".to_owned(),
                (InfobaseConfig::Server(_), TestStep::Vanessa) => "va".to_owned(),
                (InfobaseConfig::File(_), _) => id.replace('.', "-"),
            }
        };
        let attempt = self.attempts.entry(safe_id.clone()).or_default();
        *attempt += 1;
        let result = TestStepExecutor::new(
            &*self.provider,
            self.executor,
            self.config.redactions.clone(),
        )
        .with_timeout(timeout)
        .with_log(log.clone())
        .with_consumer_stage(StepId::new(&log.stage_id))
        .with_telegram_diagnostics(self.config.telegram.as_ref().is_some_and(|config| {
            config.publish_mode != crate::config::PublishMode::Disabled
        }))
        .execute_with_store_access(
            store,
            TestRequest {
                selection,
                id: &safe_id,
                attempt: *attempt,
                step,
                prepared,
                primary_config: self.config.project.clone(),
                credentials: Some(credentials(self.config)),
                dbms: assigned_dbms(self.config),
            },
            cancellation,
        )
        .await;
        self.progress_message = result
            .summary
            .map(|summary| format!("Test summary: {id}; {summary}"));
        if let Some(summary) = result.summary {
            let name = match step {
                TestStep::Yaxunit => "YAxUnit",
                TestStep::Vanessa => "Vanessa Automation",
            };
            if log
                .stage
                .message(
                    "ТЕСТЫ",
                    format!(
                        "{name}: всего={}; успешно={}; не пройдено={}; ошибок={}; пропущено={}",
                        summary.total,
                        summary.passed,
                        summary.failed,
                        summary.errors,
                        summary.skipped
                    ),
                )
                .await
                .is_err()
            {
                return StepExecutionOutcome::InfraFailed;
            }
        }
        if let Some(summary) = result.summary
            && let Err(error) = store.with(|store| {
                store.record_test_statistics(
                    &log.stage_id,
                    crate::run_store::TestStatistics {
                        total: summary.total,
                        passed: summary.passed,
                        failed: summary.failed,
                        skipped: summary.skipped,
                        errors: summary.errors,
                    },
                )
            })
        {
            return infra(&self.config.redactions, "test.statistics", error);
        }
        self.test_artifacts
            .extend(restored_test_artifacts(result.artifacts.clone()));
        if let Some(materialized) = result.materialized {
            self.materialized.push(materialized);
        }
        match result.failure {
            Some(reason) => StepExecutionOutcome::InfraFailedWithReason { reason },
            None => result.outcome.into(),
        }
    }

    async fn syntax(
        &mut self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.syntax_access(&mut RunStoreAccess::new(store), timeout, log, cancellation)
            .await
    }

    async fn syntax_access(
        &mut self,
        store: &mut RunStoreAccess<'_>,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        if let Err(error) = store.with(|store| store.verify_reservation()) {
            return infra(&self.config.redactions, "syntax.reservation", error);
        }
        if self.syntax_materialized.is_some() {
            if !store.with(|store| store.consumer_stage_resources_quiescent("v8.syntax")) {
                return StepExecutionOutcome::infra(
                    "retry.quiescence",
                    "syntax resources are not confirmed quiescent",
                );
            }
            // Release the previous attempt's server lease before reacquiring
            // the same syntax database. Other consumers keep their leases.
            self.syntax_materialized = None;
            if let Err(error) = store.with(|store| store.cleanup_consumer_infobases("v8.syntax")) {
                let _ = store.with(|store| store.mark_consumer_unsafe("v8.syntax"));
                return infra(&self.config.redactions, "retry.quiescence", error);
            }
        }
        let Some(prepared) = self.prepared.as_ref() else {
            return StepExecutionOutcome::infra(
                "syntax.precondition",
                "prepared infobase is unavailable",
            );
        };
        let attempt = self.attempts.entry("syntax".into()).or_default();
        *attempt += 1;
        let result = crate::steps::syntax::SyntaxStepExecutor::new(
            &*self.provider,
            self.executor,
            self.config.redactions.clone(),
        )
        .with_timeout(timeout)
        .with_log(log.clone())
        .execute_with_store_access(
            store,
            crate::steps::syntax::SyntaxRequest {
                id: "syntax",
                attempt: *attempt,
                prepared,
                primary_config: self.config.project.clone(),
                credentials: Some(credentials(self.config)),
                dbms: assigned_dbms(self.config),
                options: &self.config.syntax,
            },
            cancellation,
        )
        .await;
        // Retain ownership even when publishing statistics or logs fails.
        self.syntax_materialized = result.materialized;
        self.test_artifacts
            .extend(restored_test_artifacts(result.artifacts));
        if let Some(summary) = result.summary {
            if let Err(error) = store.with(|store| {
                store.record_test_statistics(
                    &log.stage_id,
                    crate::run_store::TestStatistics {
                        total: summary.total,
                        passed: summary.passed,
                        failed: summary.failed,
                        skipped: summary.skipped,
                        errors: summary.errors,
                    },
                )
            }) {
                return infra(&self.config.redactions, "syntax.statistics", error);
            }
            self.progress_message = Some(format!("Test summary: v8.syntax; {summary}"));
            if log
                .stage
                .message("ТЕСТЫ", format!("Синтаксическая проверка: {summary}"))
                .await
                .is_err()
            {
                return StepExecutionOutcome::infra(
                    "syntax.stage-log",
                    "failed to write syntax summary",
                );
            }
        }
        match result.failure {
            Some(reason) => StepExecutionOutcome::InfraFailedWithReason { reason },
            None => result.outcome,
        }
    }

    async fn make_cf(
        &mut self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let naming = match resolve_cf_naming_context(
            store,
            &self.config.project,
            self.config
                .gitflic
                .as_ref()
                .map(|gitflic| gitflic.project.as_str()),
        ) {
            Ok(context) => context,
            Err(error) => return infra(&self.config.redactions, "make-cf.context", error),
        };
        let cf_name = match release_cf_name(&naming) {
            Ok(name) => name,
            Err(error) => return infra(&self.config.redactions, "make-cf.name", error),
        };
        if let Err(error) = store.verify_reservation() {
            return StepExecutionOutcome::infra("make-cf.reservation", error.to_string());
        }
        if self.modern_runner() && !matches!(self.prepared, Some(PreparedInfobase::Server(_))) {
            let staged = server_cf_staging_path(store);
            let result = self
                .make_with_modern_runner(store, timeout, log, cancellation.clone(), &[(&staged, None)])
                .await
                .and_then(|()| publish_cf_artifacts(store, &staged, &cf_name).map_err(|error| error.to_string()));
            return match result {
                Ok(artifact) => self.complete_cf(artifact),
                Err(_) if cancellation.is_cancelled() => StepExecutionOutcome::Cancelled,
                Err(error) => infra(&self.config.redactions, "make-cf.failed", error),
            };
        }
        if let Some(prepared @ PreparedInfobase::Server(_)) = self.prepared.as_ref() {
            let staged = server_cf_staging_path(store);
            if let Err(error) = self
                .provider
                .export_prepared_cf(store, prepared, &staged, cancellation)
                .await
            {
                return infra(&self.config.redactions, "make-cf.server-export", error);
            }
            let artifact = match publish_cf_artifacts(store, &staged, &cf_name) {
                Ok(artifact) => artifact,
                Err(error) => return infra(&self.config.redactions, "make-cf.publish", error),
            };
            return self.complete_cf(artifact);
        }
        if let Some(PreparedInfobase::File(file)) = self.prepared.as_ref() {
            let ibcmd = match executor_executable(self.config, "V8_CI_IBCMD", "ibcmd") {
                Ok(executable) => executable,
                Err(error) => return infra(&self.config.redactions, "make-cf.executable", error),
            };
            let result = MakeCfStep::new(self.executor, ibcmd, self.config.redactions.clone())
                .with_credentials(credentials(self.config))
                .with_timeout(timeout)
                .with_log(log.clone())
                .execute_prepared_file(store, file.database(), cancellation, &cf_name)
                .await;
            return match result {
                Ok(artifact) => self.complete_cf(artifact),
                Err(error) => infra(&self.config.redactions, "make-cf.failed", error),
            };
        }
        let step_root = store.root().join("steps/v8-make-cf");
        let infobase = step_root.join("infobase");
        let database = infobase.join("1Cv8.1CD");
        if let Err(error) =
            store.allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
        {
            return infra(&self.config.redactions, "make-cf.allocate", error);
        }
        if let Err(error) = self
            .seed_operations
            .initialize_empty(&database, cancellation.clone())
            .await
        {
            return if cancellation.is_cancelled() {
                StepExecutionOutcome::Cancelled
            } else {
                infra(&self.config.redactions, "make-cf.initialize", error)
            };
        }
        if let Err(error) = store.verify_file_infobase(&database) {
            return infra(&self.config.redactions, "make-cf.verify", error);
        }
        let config = match EffectiveConfigBuilder::for_step(
            self.config.project.clone(),
            step_root,
            AssignedInfobase::File {
                database: database.clone(),
            },
        )
        .without_credentials()
        .build_for_loading(self.executor, cancellation.clone())
        .await
        {
            Ok(config) => config,
            Err(_) if cancellation.is_cancelled() => return StepExecutionOutcome::Cancelled,
            Err(error) => return infra(&self.config.redactions, "make-cf.effective-config", error),
        };
        let source_layout = match ProjectSourceLayout::read(config.path()) {
            Ok(layout) => layout,
            Err(error) => return infra(&self.config.redactions, "make-cf.source-layout", error),
        };
        let (matrix, ibcmd) = match source_layout.format {
            SourceFormat::Designer => (
                ProjectMatrix::designer(CfBuilder::Designer),
                configured_executable("V8_CI_IBCMD", "ibcmd"),
            ),
            SourceFormat::Edt => {
                let ibcmd = match executor_executable(self.config, "V8_CI_IBCMD", "ibcmd") {
                    Ok(executable) => executable,
                    Err(error) => {
                        return infra(&self.config.redactions, "make-cf.executable", error);
                    }
                };
                (ProjectMatrix::edt(CfBuilder::Ibcmd), ibcmd)
            }
        };
        match MakeCfStep::new(self.executor, ibcmd, self.config.redactions.clone())
            .with_timeout(timeout)
            .with_log(log)
            .execute(store, matrix, &database, config, cancellation, &cf_name)
            .await
        {
            Ok(artifact) => self.complete_cf(artifact),
            Err(error) => infra(&self.config.redactions, "make-cf.failed", error),
        }
    }

    fn complete_cf(&mut self, artifact: CfArtifact) -> StepExecutionOutcome {
        self.cf_artifact = Some(artifact);
        StepExecutionOutcome::Succeeded
    }

    fn modern_runner(&self) -> bool {
        crate::executor::runner_contract(&self.executor.identity().version)
            == Some(crate::executor::RunnerContract::Modern)
    }

    async fn make_with_modern_runner(
        &self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
        exports: &[(&std::path::Path, Option<&str>)],
    ) -> Result<(), String> {
        use crate::runner::RunnerCommand;
        use std::ffi::OsString;

        let stage = log.stage_id.clone();
        let stage_root = store.root().join("steps").join(&stage);
        let step_root = (1..=u32::MAX)
            .map(|attempt| stage_root.join(format!("attempt-{attempt}")))
            .find(|path| !path.exists())
            .ok_or("no available release attempt directory")?;
        let temporary = self.prepared.is_none();
        let database = match self.prepared.as_ref() {
            None => {
                let path = step_root.join("infobase/1Cv8.1CD");
                store.allocate_file_infobase(DatabasePayloadKind::StepInfobase, &path)
                    .map_err(|error| error.to_string())?;
                path
            }
            Some(PreparedInfobase::File(file)) => {
                store.verify_file_infobase(file.database()).map_err(|error| error.to_string())?;
                file.database().to_path_buf()
            }
            Some(PreparedInfobase::Server(_)) => return Err("file infobase required".into()),
        };
        let mut builder = EffectiveConfigBuilder::for_step(
            self.config.project.clone(),
            step_root,
            AssignedInfobase::File { database: database.clone() },
        );
        let retained_project = store.root().join("v8project.yaml");
        let layout = if !temporary
            && self.config.project == retained_project
            && let Some(project) = store.prepared_release_project()
        {
            let platform = &project["tools"]["platform"];
            if let Some(path) = platform["path"].as_str()
                && self.executor.map_path(std::path::Path::new(path)).is_err()
            {
                return Err(format!(
                    "configured 1C platform path is unavailable to the continuation: {path}"
                ));
            }
            if platform["version"].as_str() == Some("sources") {
                return Err("continued CF/CFE export requires an explicit 1C platform version when the project selects its version from sources".into());
            }
            let primary_yaml = serde_yaml::to_string(project)
                .map_err(|error| error.to_string())?
                .into_bytes();
            let layout = ProjectSourceLayout::from_layers(&retained_project, &primary_yaml, None)
                .map_err(|error| error.to_string())?;
            builder = builder.with_frozen_layers(Arc::new(crate::runner::FrozenProjectLayers {
                primary: retained_project,
                primary_yaml,
                local_yaml: None,
            }));
            layout
        } else {
            ProjectSourceLayout::for_executor(&self.config.project, self.executor)
                .map_err(|error| error.to_string())?
        };
        let config = if temporary {
            builder.for_temporary_release().build_for_loading(self.executor, cancellation.clone()).await
        } else {
            builder.with_credentials(credentials(self.config)).build(self.executor)
        }.map_err(|error| error.to_string())?;

        if temporary {
            let data = config.path().parent().ok_or("missing release config directory")?
                .join("runner-work/ibcmd-data");
            std::fs::create_dir(&data).map_err(|error| error.to_string())?;
            store.register_infobase(DatabasePayloadKind::IbcmdData, &data)
                .map_err(|error| error.to_string())?;
            let create_args: &[_] = match layout.format {
                SourceFormat::Designer => &["--empty"],
                SourceFormat::Edt => &[],
            };
            for (command, suffix, args) in [
                (RunnerCommand::CreateFileInfobase, "create", create_args),
                (RunnerCommand::Push, "push", &["--force"][..]),
            ] {
                let result = RunnerClient::new(self.executor, store, self.config.redactions.clone())
                    .with_optional_log(Some(log.clone()))
                    .with_timeout(timeout)
                    .release_command(
                        &format!("{stage}-runner-{suffix}"),
                        &config,
                        command,
                        &args.iter().map(OsString::from).collect::<Vec<_>>(),
                        cancellation.clone(),
                    )
                    .await
                    .map_err(|error| error.to_string())?;
                if result != CommandOutcome::Succeeded {
                    return Err(format!("v8-runner {suffix} failed: {result:?}"));
                }
                store.verify_file_infobase(&database).map_err(|error| error.to_string())?;
            }
        }

        for (index, (artifact, extension)) in exports.iter().enumerate() {
            let parent = artifact.parent().ok_or("missing release output directory")?;
            std::fs::create_dir_all(parent).map_err(|error| error.to_string())?;
            let mapped = self.executor.map_path(artifact).map_err(|error| error.to_string())?;
            let mut args = match extension {
                Some(name) => vec![OsString::from("--extension"), OsString::from(name)],
                None => vec![OsString::from(layout.configuration_set.as_deref().ok_or("missing main source-set name")?)],
            };
            args.extend([OsString::from("--output"), mapped.as_os_str().to_owned()]);
            let result = RunnerClient::new(self.executor, store, self.config.redactions.clone())
                .with_optional_log(Some(log.clone()))
                .with_timeout(timeout)
                .release_command(
                    &format!("{stage}-runner-download-{index}"),
                    &config,
                    RunnerCommand::Download,
                    &args,
                    cancellation.clone(),
                )
                .await
                .map_err(|error| error.to_string())?;
            if result != CommandOutcome::Succeeded {
                return Err(format!("v8-runner download failed: {result:?}"));
            }
            let file = std::fs::symlink_metadata(artifact).map_err(|error| error.to_string())?;
            if !file.is_file() || file.file_type().is_symlink() || file.len() == 0 {
                return Err("v8-runner did not produce a regular, nonempty release artifact".into());
            }
        }
        Ok(())
    }

    async fn make_cfe(
        &self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let operation = cancellation.child_token();
        let execution = self.export_extensions(store, timeout, log, operation.clone());
        tokio::pin!(execution);
        let result = tokio::select! {
            result = &mut execution => result,
            _ = tokio::time::sleep(timeout) => {
                operation.cancel();
                // Keep the run lease until the platform command and session cleanup exit.
                let _ = execution.await;
                return if cancellation.is_cancelled() {
                    StepExecutionOutcome::Cancelled
                } else {
                    StepExecutionOutcome::infra("make-cfe.timeout", "CFE build exceeded its execution timeout")
                };
            }
        };
        match result {
            Ok(()) => StepExecutionOutcome::Succeeded,
            Err(_) if cancellation.is_cancelled() => StepExecutionOutcome::Cancelled,
            Err(error) => infra(&self.config.redactions, "make-cfe.failed", error),
        }
    }

    async fn export_extensions(
        &self,
        store: &mut RunStore,
        timeout: Duration,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        use crate::steps::make_cfe::{commit_cfe_manifest, release_cfe_name};
        let extensions = store
            .release_extensions()
            .ok_or("missing extension selection for this run")?
            .to_vec();
        let names: std::collections::BTreeSet<_> = extensions
            .iter()
            .map(|name| release_cfe_name(name))
            .collect();
        if names.len() != extensions.len() {
            return Err("extension output names collide".into());
        }
        store.verify_reservation().map_err(|err| err.to_string())?;
        let attempt = uuid::Uuid::new_v4().to_string();
        let staging = store.root().join("staging/cfe").join(&attempt);
        std::fs::create_dir_all(&staging).map_err(|err| err.to_string())?;
        if self.modern_runner() && !matches!(self.prepared, Some(PreparedInfobase::Server(_))) {
            let outputs = extensions.iter()
                .map(|name| (staging.join(release_cfe_name(name)), name))
                .collect::<Vec<_>>();
            let exports = outputs.iter()
                .map(|(path, name)| (path.as_path(), Some(name.as_str())))
                .collect::<Vec<_>>();
            self.make_with_modern_runner(store, timeout, log, cancellation.clone(), &exports)
                .await?;
        } else if let Some(prepared @ PreparedInfobase::Server(_)) = self.prepared.as_ref() {
            self.provider
                .reconcile_external_state(store)
                .await
                .map_err(|err| err.to_string())?;
            for name in &extensions {
                self.provider
                    .export_prepared_cfe(
                        store,
                        prepared,
                        &staging.join(release_cfe_name(name)),
                        name,
                        cancellation.clone(),
                    )
                    .await
                    .map_err(|err| format!("extension '{name}': {err}"))?;
            }
        } else {
            let ibcmd = executor_executable(self.config, "V8_CI_IBCMD", "ibcmd")
                .map_err(|err| err.to_string())?;
            let mut exporter =
                MakeCfStep::new(self.executor, ibcmd, self.config.redactions.clone())
                    .with_timeout(timeout)
                    .with_log(log.clone());
            let database = if let Some(PreparedInfobase::File(file)) = self.prepared.as_ref() {
                exporter = exporter.with_credentials(credentials(self.config));
                file.database().to_owned()
            } else {
                let step_root = store.root().join("steps/v8-make-cfe");
                let database = step_root.join("infobase/1Cv8.1CD");
                store
                    .allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
                    .map_err(|err| err.to_string())?;
                exporter
                    .initialize_extension_database(store, &database, cancellation.clone())
                    .await
                    .map_err(|err| err.to_string())?;
                let generated = EffectiveConfigBuilder::for_step(
                    self.config.project.clone(),
                    step_root,
                    AssignedInfobase::File {
                        database: database.clone(),
                    },
                )
                .without_credentials()
                .build_for_loading(self.executor, cancellation.clone())
                .await
                .map_err(|err| err.to_string())?;
                let outcome =
                    RunnerClient::new(self.executor, store, self.config.redactions.clone())
                        .with_optional_log(Some(log))
                        .with_timeout(timeout)
                        .push("make-cfe-push", generated, cancellation.clone())
                        .await
                        .map_err(|err| err.to_string())?;
                if outcome != CommandOutcome::Succeeded {
                    return Err(format!("CFE source load failed: {outcome:?}"));
                }
                database
            };
            for name in &extensions {
                exporter
                    .export_file(
                        store,
                        &database,
                        &staging.join(release_cfe_name(name)),
                        Some(name),
                        cancellation.clone(),
                    )
                    .await
                    .map_err(|err| format!("extension '{name}': {err}"))?;
            }
        }
        if cancellation.is_cancelled() {
            return Err("extension export cancelled".into());
        }
        commit_cfe_manifest(store, &staging, &extensions).map_err(|err| err.to_string())?;
        Ok(())
    }

    async fn report(
        &mut self,
        store: &mut RunStore,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.test_artifacts = restored_store_test_artifacts(store, &self.test_stage_ids);
        let Some(config) = &self.config.allure else {
            return persist_disabled_publication(
                store,
                "report.publish",
                crate::steps::publish::PublishOutcome::Report(ReportPublication::Disabled),
                &self.config.redactions,
            );
        };
        let publisher = match AllurePublisher::new(
            config.service_url.clone(),
            config.project_id.clone(),
            config.locks.root.clone(),
            config.request_timeout,
            config.locks.timeout,
        ) {
            Ok(publisher) => publisher
                .with_lock_mode(config.locks.mode)
                .with_recovery_source(&self.config.policy)
                .with_auth(config.auth.clone())
                .with_provenance(
                    crate::integrations::allure::git::BranchSource::new(
                        &project_root(self.config),
                        config
                            .branch_context
                            .as_ref()
                            .and_then(|(_, remote)| remote.clone()),
                    ),
                    config
                        .branch_context
                        .as_ref()
                        .map(|(branch, _)| branch.clone()),
                )
                .with_cleanup(self.active_stage_log()),
            Err(error) => return infra(&self.config.redactions, "report.configure", error),
        };
        let request = ReportRequest {
            results_root: store.root().to_path_buf(),
            results: self
                .test_artifacts
                .iter()
                .map(|artifact| store.root().join(&artifact.relative_path))
                .collect(),
        };
        let operation_started = std::time::Instant::now();
        if let Some(log) = self.active_stage_log() {
            let _ = log.message("ОПЕРАЦИЯ", "Публикация Allure начата").await;
        }
        let execution = PublishStep::Report(Box::new(publisher))
            .execute(
                PublishInput::Report {
                    request,
                    required: true,
                },
                config.publish_mode,
                cancellation,
                tokio::time::Instant::now() + config.request_timeout,
            )
            .await;
        if let Some(log) = self.active_stage_log() {
            let _ = log
                .message(
                    "ОПЕРАЦИЯ",
                    format!(
                        "Публикация Allure завершена; длительность={:.3} сек",
                        operation_started.elapsed().as_secs_f64()
                    ),
                )
                .await;
        }
        if let Some(crate::steps::publish::PublishOutcome::Report(ReportPublication::Published {
            project_id,
            report_url,
            ..
        })) = execution.publication.as_ref()
        {
            if crate::gui_protocol::events_enabled() {
                eprintln!("Report publication: published; project={project_id}; url={report_url}");
            } else {
                println!("Report publication: published; project={project_id}; url={report_url}");
            }
        }
        finish_publication(store, "report.publish", &execution, &self.config.redactions)
    }

    fn release_files(&self, store: &RunStore, node: &PlanNode) -> Result<Vec<ReleaseFile>, String> {
        use crate::domain::{ArtifactKind, Dependency};
        use crate::run_store::ArtifactMetadata;
        let mut files = Vec::new();
        let mut append = |metadata: &ArtifactMetadata, display_name| -> Result<(), String> {
            let path = store
                .registered_artifact_path(&metadata.relative_path)
                .map_err(|err| err.to_string())?
                .ok_or_else(|| format!("missing release file '{}'", metadata.relative_path))?;
            let bytes = std::fs::read(path).map_err(|err| err.to_string())?;
            if bytes.len() as u64 != metadata.size
                || format!("{:x}", Sha256::digest(&bytes)) != metadata.sha256
            {
                return Err(format!(
                    "release file '{}' has changed",
                    metadata.relative_path
                ));
            }
            files.push(ReleaseFile {
                metadata: metadata.clone(),
                bytes,
                display_name,
            });
            Ok(())
        };
        for dependency in node.dependencies() {
            match dependency {
                Dependency::Artifact {
                    artifact: ArtifactKind::CfArtifact | ArtifactKind::ReleaseArchive,
                    ..
                } => {
                    let artifact = self
                        .cf_artifact
                        .as_ref()
                        .ok_or("release CF artifact is unavailable")?;
                    append(&artifact.metadata, None)?;
                    append(&artifact.checksum, None)?;
                }
                Dependency::Artifact {
                    artifact: ArtifactKind::CfeArtifacts,
                    ..
                } => {
                    let extensions = store
                        .release_extensions()
                        .ok_or("missing extension selection for this run")?;
                    let manifest = crate::steps::make_cfe::restore_cfe_artifacts(store, extensions)
                        .map_err(|err| err.to_string())?;
                    for artifact in manifest.artifacts {
                        append(
                            &artifact.metadata,
                            Some(format!("{}.cfe", artifact.extension)),
                        )?;
                        append(
                            &artifact.checksum,
                            Some(format!("{}.cfe.sha256", artifact.extension)),
                        )?;
                    }
                }
                _ => {}
            }
        }
        if files.is_empty() {
            return Err("release artifact set is empty".into());
        }
        Ok(files)
    }

    async fn release(
        &mut self,
        store: &mut RunStore,
        node: &PlanNode,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let Some(config) = self.config.gitflic.as_ref().or(self.config.gitlab.as_ref()) else {
            return persist_disabled_publication(
                store,
                "release.publish",
                crate::steps::publish::PublishOutcome::Release(ReleasePublication::Disabled),
                &self.config.redactions,
            );
        };
        let files = match self.release_files(store, node) {
            Ok(files) => files,
            Err(error) => return infra(&self.config.redactions, "release.artifact", error),
        };
        let context = match store.ci_context() {
            Ok(Some(context)) => context,
            Ok(None) if config.publish_mode != crate::config::PublishMode::Live => {
                let provider = if self.config.gitlab.is_some() {
                    crate::ci_context::CiProvider::Gitlab
                } else {
                    crate::ci_context::CiProvider::Gitflic
                };
                match local_publication_context(config, store, &self.config.project, provider) {
                    Ok(context) => context,
                    Err(error) => {
                        return infra(&self.config.redactions, "release.context", error);
                    }
                }
            }
            Ok(None) => {
                return StepExecutionOutcome::infra(
                    "release.context",
                    "normalized CI context is unavailable",
                );
            }
            Err(error) => return infra(&self.config.redactions, "release.context", error),
        };
        let publisher: Box<dyn crate::integrations::ReleasePublisher> = match context.provider {
            crate::ci_context::CiProvider::Gitflic => match GitFlicPublisher::new(
                config.api_url.clone(),
                config.project.clone(),
                config.token.expose_secret().to_owned(),
                config.connect_timeout,
            ) {
                Ok(publisher) => Box::new(
                    publisher
                        .with_registry_token(config.registry_token.expose_secret().to_owned())
                        .with_snapshot_retention(config.snapshot_retention)
                        .with_log(
                            self.operation_log
                                .lock()
                                .expect("stage log lock")
                                .clone()
                                .expect("active stage log"),
                        ),
                ),
                Err(error) => return infra(&self.config.redactions, "release.configure", error),
            },
            crate::ci_context::CiProvider::Gitlab => {
                match GitLabPublisher::new_with_tls_verification(
                    config.api_url.clone(),
                    config.project.clone(),
                    config.token.expose_secret().to_owned(),
                    config.registry_token.expose_secret().to_owned(),
                    config.connect_timeout,
                    config.insecure_skip_tls_verify,
                ) {
                    Ok(publisher) => {
                        Box::new(publisher.with_snapshot_retention(config.snapshot_retention))
                    }
                    Err(error) => {
                        return infra(&self.config.redactions, "release.configure", error);
                    }
                }
            }
        };
        let request = ReleaseRequest {
            files,
            title: context.ref_name.clone(),
            context: context.clone(),
        };
        let deadline = tokio::time::Instant::now() + config.request_timeout;
        let _release_lock = if config.publish_mode == crate::config::PublishMode::Live
            && store.identity().is_some()
        {
            let root = self
                .config
                .policy
                .continuation()
                .durable_lock_root
                .join("releases");
            let endpoint = config.api_url.origin().ascii_serialization();
            let key = match crate::infobase::lock::DatabaseLockKey::new(&endpoint, &config.project)
            {
                Ok(key) => key,
                Err(error) => return infra(&self.config.redactions, "release.lock", error),
            };
            let owner = crate::infobase::lock::LockOwner {
                run_id: store
                    .identity()
                    .map(|identity| identity.run_id.clone())
                    .unwrap_or_default(),
                host: host_name(),
            };
            let timeout = config.request_timeout;
            let token = cancellation.clone();
            match tokio::task::spawn_blocking(move || {
                crate::infobase::lock::acquire_cancellable(&root, &key, &owner, timeout, &token)
            })
            .await
            {
                Ok(Ok(lock)) => Some(lock),
                Ok(Err(_)) if cancellation.is_cancelled() => {
                    return StepExecutionOutcome::Cancelled;
                }
                Ok(Err(error)) => return infra(&self.config.redactions, "release.lock", error),
                Err(error) => return infra(&self.config.redactions, "release.lock", error),
            }
        } else {
            None
        };
        if config.publish_mode == crate::config::PublishMode::Live {
            let operation_id = match context.ref_kind {
                crate::ci_context::RefKind::Branch => format!(
                    "snapshot-{}",
                    context.commit_sha.get(..12).unwrap_or(&context.commit_sha)
                ),
                crate::ci_context::RefKind::Tag => context.ref_name.clone(),
            };
            let request_sha256 = format!(
                "{:x}",
                Sha256::digest(
                    serde_json::to_vec(&serde_json::json!({
                        "operation_id": &operation_id,
                        "commit_id": &context.commit_sha,
                        "files": request.files.iter().map(|file| &file.metadata).collect::<Vec<_>>(),
                    }))
                    .unwrap_or_default()
                )
            );
            if let Err(error) = store.begin_external_publication(ExternalPublicationIntent {
                provider: match context.provider {
                    crate::ci_context::CiProvider::Gitflic => "gitflic",
                    crate::ci_context::CiProvider::Gitlab => "gitlab",
                }
                .into(),
                operation_id,
                request_sha256,
            }) {
                return infra(&self.config.redactions, "release.intent", error);
            }
        }
        let operation_started = std::time::Instant::now();
        if let Some(log) = self.active_stage_log() {
            let _ = log.message("ОПЕРАЦИЯ", "Публикация релиза начата").await;
        }
        let execution = PublishStep::Release(publisher)
            .execute(
                PublishInput::Release {
                    request: Box::new(request),
                    required: true,
                },
                config.publish_mode,
                cancellation,
                deadline,
            )
            .await;
        if let Some(log) = self.active_stage_log() {
            let _ = log
                .message(
                    "ОПЕРАЦИЯ",
                    format!(
                        "Публикация релиза завершена; длительность={:.3} сек",
                        operation_started.elapsed().as_secs_f64()
                    ),
                )
                .await;
        }
        if config.publish_mode == crate::config::PublishMode::Live
            && matches!(
                execution.publication,
                Some(crate::steps::publish::PublishOutcome::Release(
                    ReleasePublication::Published { .. }
                ))
            )
            && let Err(error) = store.clear_external_publication()
        {
            return infra(&self.config.redactions, "release.intent", error);
        }
        finish_publication(
            store,
            "release.publish",
            &execution,
            &self.config.redactions,
        )
    }

    async fn notify(
        &mut self,
        store: &mut RunStore,
        stage_id: &StepId,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let Some(config) = &self.config.telegram else {
            crate::va_diagnostics::clear(store.root());
            return persist_disabled_publication(
                store,
                "notify.send",
                crate::steps::publish::PublishOutcome::Notify(NotificationOutcome::Disabled),
                &self.config.redactions,
            );
        };
        let notifier = match TelegramNotifier::new(
            config.api_url.clone(),
            config.chat_id.clone(),
            config.token.expose_secret().to_owned(),
            self.config.redactions.clone(),
            config.request_timeout,
            crate::va_diagnostics::ZIP_LIMIT as usize,
        ) {
            Ok(notifier) => notifier,
            Err(error) => {
                return infra(&self.config.redactions, "notification.configure", error);
            }
        };
        let report_html = match store
            .registered_artifact_path("results/publications/report.publish/report.html")
        {
            Ok(path) => path,
            Err(error) => return infra(&self.config.redactions, "notification.report", error),
        };
        let steps = match store.notification_steps() {
            Ok(steps) => steps,
            Err(error) => return infra(&self.config.redactions, "notify.steps", error),
        };
        let state = NotificationState {
            title: self.config.notification.title.clone(),
            locale: self.config.notification.locale.clone(),
            timezone: self.config.notification.timezone.clone(),
            context: match store.ci_context() {
                Ok(context) => context,
                Err(error) => return infra(&self.config.redactions, "notify.context", error),
            },
            started_unix_ms: store.notification_started_unix_ms(),
            duration_ms: store.notification_duration_ms(),
            steps: steps
                .into_iter()
                .map(
                    |(id, state, duration_ms, statistics, va_group)| NotificationStep {
                        id,
                        state,
                        duration_ms,
                        statistics,
                        va_group,
                    },
                )
                .collect(),
            cf: self.cf_artifact.clone(),
        };
        let bundle_result = (|| {
            let parent = store.root().join("staging/notifications");
            if config.publish_mode == crate::config::PublishMode::Live
                && let Some((id, manifest)) = store.notification_bundle()
            {
                return reopen_notification_bundle(&parent, id, manifest, report_html.as_deref());
            }
            let id = uuid::Uuid::new_v4();
            std::fs::create_dir_all(&parent)?;
            let pending = tempfile::tempdir_in(&parent)?;
            let parts = self.build_notification_bundle(store, stage_id, pending.path())?;
            let destination = parent.join(id.to_string());
            std::fs::rename(pending.path(), &destination)?;
            let parts = parts.into_iter().map(|path| {
                destination.join(path.file_name().expect("diagnostics filename"))
            }).collect();
            Ok((id, parts))
        })();
        let (bundle_id, diagnostics_archives) = match bundle_result {
            Ok(bundle) => bundle,
            Err(error) => {
                crate::va_diagnostics::clear(store.root());
                return infra(&self.config.redactions, "notification.archive", error);
            }
        };
        let mut manifest_paths = report_html.iter().cloned().collect::<Vec<_>>();
        manifest_paths.extend(diagnostics_archives.iter().cloned());
        let manifest = manifest_paths
            .iter()
            .map(|path| notification_manifest_entry(path))
            .collect::<Result<Vec<_>, _>>();
        let manifest = match manifest {
            Ok(manifest) => manifest,
            Err(error) => return infra(&self.config.redactions, "notification.manifest", error),
        };
        let rendered_notification = crate::integrations::telegram::render_notification(&state);
        let stable_summary = if config.publish_mode == crate::config::PublishMode::Live {
            let operation_id = store.root().file_name().and_then(|name| name.to_str()).unwrap_or("run").to_owned();
            let request_sha256 = format!(
                "{:x}",
                Sha256::digest(serde_json::to_vec(&serde_json::json!({
                    "message": &rendered_notification,
                    "attachments": &manifest,
                })).unwrap_or_default())
            );
            let stable = match store.prepare_notification_bundle(
                ExternalPublicationIntent { provider: "telegram".into(), operation_id, request_sha256 },
                rendered_notification, manifest, Some(bundle_id), Some(stage_id),
            ) {
                Ok(stable) => stable,
                Err(error) => return infra(&self.config.redactions, "notify.intent", error),
            };
            if let (_, Some(index)) = store.notification_delivery_checkpoint() {
                return StepExecutionOutcome::infra(
                    "notification.ambiguous",
                    format!("Telegram batch {index} may already have been delivered; automatic resend stopped"),
                );
            }
            stable
        } else {
            rendered_notification
        };
        crate::va_diagnostics::clear(store.root());
        self.deliver_notification(store, notifier, config, stable_summary, report_html, diagnostics_archives, cancellation).await
    }

    fn build_notification_bundle(
        &self,
        store: &RunStore,
        stage_id: &StepId,
        notification_root: &Path,
    ) -> std::io::Result<Vec<PathBuf>> {
        let logs = store.completed_stage_logs_before(stage_id).map_err(std::io::Error::other)?;
        let source_root = notification_root.join("logs");
        std::fs::create_dir(&source_root)?;
        let mut sources = Vec::with_capacity(logs.len());
        for metadata in logs {
            let step = StepId::new(metadata.step_id);
            let mut input = store.open_stage_log_read(&step).map_err(std::io::Error::other)?;
            let destination = source_root.join(metadata.relative_path);
            let mut output = std::fs::OpenOptions::new().write(true).create_new(true).open(&destination)?;
            std::io::copy(&mut input, &mut output)?;
            output.sync_all()?;
            sources.push(destination);
        }
        let reports = crate::va_diagnostics::reports(store, &self.config.redactions);
        let parts = crate::diagnostics::build_va_archives(
            notification_root, &sources, &reports, crate::va_diagnostics::ZIP_LIMIT,
        ).map_err(std::io::Error::other)?;
        std::fs::remove_dir_all(source_root)?;
        Ok(parts)
    }

    #[allow(clippy::too_many_arguments)]
    async fn deliver_notification(
        &self,
        store: &mut RunStore,
        notifier: TelegramNotifier,
        config: &crate::config::TelegramConfig,
        stable_summary: String,
        report_html: Option<PathBuf>,
        diagnostics_archives: Vec<PathBuf>,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let operation_started = std::time::Instant::now();
        if let Some(log) = self.active_stage_log() {
            let _ = log.message("ОПЕРАЦИЯ", "Отправка Telegram начата").await;
        }
        let deadline = tokio::time::Instant::now() + config.request_timeout;
        let summary = stable_summary;
        let mut batches = Vec::new();
        let mut remaining = diagnostics_archives.into_iter();
        let first_capacity = if report_html.is_some() { 9 } else { 10 };
        batches.push((
            report_html,
            remaining.by_ref().take(first_capacity).collect::<Vec<_>>(),
        ));
        loop {
            let archives = remaining.by_ref().take(10).collect::<Vec<_>>();
            if archives.is_empty() {
                break;
            }
            batches.push((None, archives));
        }
        let acknowledged = store.notification_delivery_checkpoint().0 as usize;
        let mut execution = None;
        for (index, (batch_report, batch_archives)) in
            batches.into_iter().enumerate().skip(acknowledged)
        {
            if config.publish_mode == crate::config::PublishMode::Live
                && let Err(error) = store.mark_notification_batch_in_flight(index as u32)
            {
                return infra(&self.config.redactions, "notify.checkpoint", error);
            }
            let current = PublishStep::Notify(Box::new(notifier.clone()))
                .execute(
                    PublishInput::Notify(Box::new(NotificationRequest {
                        summary: summary.clone(),
                        state: None,
                        report_html: batch_report,
                        diagnostics_archive: None,
                        diagnostics_archives: batch_archives,
                    })),
                    config.publish_mode,
                    cancellation.clone(),
                    deadline,
                )
                .await;
            let sent = matches!(
                current.publication.as_ref(),
                Some(crate::steps::publish::PublishOutcome::Notify(
                    NotificationOutcome::Sent
                ))
            );
            let definite_rejection = matches!(
                current.publication.as_ref(),
                Some(crate::steps::publish::PublishOutcome::Notify(
                    NotificationOutcome::Rejected { .. } | NotificationOutcome::Oversized
                ))
            );
            if config.publish_mode == crate::config::PublishMode::Live {
                let checkpoint = if sent {
                    store.acknowledge_notification_batch(index as u32)
                } else if definite_rejection {
                    store.reject_notification_batch(index as u32)
                } else {
                    Ok(())
                };
                if let Err(error) = checkpoint {
                    return infra(&self.config.redactions, "notify.checkpoint", error);
                }
            }
            let stop = current.command != CommandOutcome::Succeeded;
            execution = Some(current);
            if stop {
                break;
            }
        }
        let execution = execution.unwrap_or(PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Notify(
                NotificationOutcome::Sent,
            )),
            failure: None,
        });
        if let Some(log) = self.active_stage_log() {
            let _ = log
                .message(
                    "ОПЕРАЦИЯ",
                    format!(
                        "Отправка Telegram завершена; длительность={:.3} сек",
                        operation_started.elapsed().as_secs_f64()
                    ),
                )
                .await;
        }
        if config.publish_mode == crate::config::PublishMode::Live
            && matches!(
                execution.publication.as_ref(),
                Some(crate::steps::publish::PublishOutcome::Notify(outcome))
                    if notification_intent_completed(outcome)
                        && !matches!(outcome, NotificationOutcome::Sent)
            )
            && store.notification_bundle().is_none_or(|(bundle, _)| bundle.is_none())
            && let Err(error) = store.clear_notification_intent()
        {
            return infra(&self.config.redactions, "notify.intent", error);
        }
        finish_publication(store, "notify.send", &execution, &self.config.redactions)
    }

    async fn cleanup(&mut self, store: &mut RunStore) -> StepExecutionOutcome {
        let operation_started = std::time::Instant::now();
        if let Some(log) = self.active_stage_log() {
            let _ = log.message("ОПЕРАЦИЯ", "Очистка начата").await;
        }
        if let Err(error) = self.reconcile_cleanup_external_state(store).await {
            return infra(&self.config.redactions, "cleanup.external-state", error);
        }
        let outcome = if self.config.cleanup.enabled {
            crate::steps::cleanup::execute(store)
        } else {
            crate::steps::cleanup::retain(store)
        };
        if let Some(log) = self.active_stage_log() {
            let _ = log
                .message(
                    "ОПЕРАЦИЯ",
                    format!(
                        "Очистка завершена; длительность={:.3} сек",
                        operation_started.elapsed().as_secs_f64()
                    ),
                )
                .await;
        }
        outcome
    }
}

fn is_va_group_id(id: &str) -> bool {
    id.strip_prefix("v8.test.va.")
        .is_some_and(|ordinal| !ordinal.is_empty() && ordinal.bytes().all(|b| b.is_ascii_digit()))
}

fn safe_va_collection(
    store: &RunStore,
    states: &BTreeMap<StepId, crate::domain::StepState>,
) -> bool {
    store.va_resources_quiescent() && safe_va_states(states)
}

fn safe_va_states(states: &BTreeMap<StepId, crate::domain::StepState>) -> bool {
    states.iter().all(|(id, state)| match state {
        crate::domain::StepState::Cancelled { .. } => false,
        crate::domain::StepState::InfraFailed => {
            is_va_group_id(id.as_str()) || id.as_str() == "v8.test.va.barrier"
        }
        _ => true,
    })
}

fn server_cf_staging_path(store: &RunStore) -> PathBuf {
    store
        .server_barrier()
        .map(|barrier| store.root().join(&barrier.destination))
        .unwrap_or_else(|| {
            store
                .root()
                .join("staging/cf")
                .join(uuid::Uuid::new_v4().to_string())
                .join("release.cf")
        })
}

fn reopen_notification_bundle(
    parent: &Path,
    bundle: Option<uuid::Uuid>,
    manifest: &[String],
    report: Option<&Path>,
) -> std::io::Result<(uuid::Uuid, Vec<PathBuf>)> {
    let invalid = || std::io::Error::other("stored Telegram attachments are missing or changed");
    let names = match report {
        Some(path) if manifest.first() == Some(&notification_manifest_entry(path)?) => &manifest[1..],
        Some(_) => return Err(invalid()),
        None => manifest,
    };
    let find_parts = |id: uuid::Uuid| -> Option<Vec<PathBuf>> {
        let directory = parent.join(id.to_string());
        let mut parts = Vec::new();
        for expected in names {
            let (name, _) = expected.split_once(':')?;
            if name != "diagnostics.zip"
                && !name.strip_prefix("diagnostics.part-")
                    .and_then(|suffix| suffix.strip_suffix(".zip"))
                    .is_some_and(|number| !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit()))
            {
                return None;
            }
            let path = directory.join(name);
            crate::runner::validate_external_log_chain(parent, Path::new(&id.to_string()).join(name).as_path()).ok()?;
            if notification_manifest_entry(&path).ok().as_ref() != Some(expected) {
                return None;
            }
            parts.push(path);
        }
        Some(parts)
    };
    if let Some(id) = bundle {
        return find_parts(id).map(|paths| (id, paths)).ok_or_else(invalid);
    }
    if names.is_empty() {
        return Ok((uuid::Uuid::nil(), Vec::new()));
    }
    let mut ids: Vec<_> = std::fs::read_dir(parent)?.flatten()
        .filter_map(|entry| uuid::Uuid::parse_str(entry.file_name().to_str()?).ok())
        .collect();
    ids.sort_unstable();
    ids.into_iter().find_map(|id| find_parts(id).map(|paths| (id, paths))).ok_or_else(invalid)
}

fn notification_manifest_entry(path: &Path) -> Result<String, std::io::Error> {
    use std::io::Read as _;
    let mut file = std::fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut size = 0_u64;
    // Keep this heap-backed: this helper is part of an already large async
    // pipeline future on Windows, where another 64 KiB stack field can make
    // test threads overflow before the child process is even started.
    let mut buffer = vec![0_u8; 64 * 1024];
    loop {
        let count = file.read(&mut buffer)?;
        if count == 0 {
            break;
        }
        size += count as u64;
        hasher.update(&buffer[..count]);
    }
    Ok(format!(
        "{}:{size}:{:x}",
        path.file_name()
            .and_then(|name| name.to_str())
            .unwrap_or_default(),
        hasher.finalize()
    ))
}

fn restored_test_artifacts(artifacts: Vec<ArtifactMetadata>) -> Vec<ArtifactMetadata> {
    let mut latest = BTreeMap::new();
    for artifact in &artifacts {
        if let Some((step, attempt)) = test_artifact_attempt(artifact) {
            let current = latest.entry(step).or_insert(0);
            *current = (*current).max(attempt);
        }
    }
    artifacts
        .into_iter()
        .filter(|artifact| {
            test_artifact_attempt(artifact)
                .is_some_and(|(step, attempt)| latest.get(&step) == Some(&attempt))
        })
        .collect()
}

pub(crate) fn test_artifact_attempt(artifact: &ArtifactMetadata) -> Option<(String, u32)> {
    let parts = artifact.relative_path.split('/').collect::<Vec<_>>();
    if parts.first() != Some(&"results") || parts.get(1) != Some(&"tests") {
        return None;
    }
    let (step, index) = match parts.as_slice() {
        [_, _, "syntax", _, "junit.xml"] => ("v8.syntax".to_owned(), 3),
        [_, _, "yaxunit", _, "junit.xml"] => ("v8.test.yaxunit".to_owned(), 3),
        [_, _, "va", _, _] => ("v8.test.va".to_owned(), 3),
        [_, _, "va", group, _, _]
            if group
                .strip_prefix("v8.test.va.")
                .is_some_and(|ordinal| ordinal.parse::<u32>().is_ok_and(|n| n > 0)) =>
        {
            ((*group).to_owned(), 4)
        }
        _ => return None,
    };
    let attempt = parts[index].strip_prefix("attempt-")?.parse::<u32>().ok()?;
    (attempt > 0).then_some((step, attempt))
}

fn test_stage_ids(plan: &crate::domain::Plan) -> BTreeMap<String, StepId> {
    plan.nodes().iter()
        .filter_map(|node| crate::scheduler::consumer_stage(node).map(|key| (key, node.id().clone())))
        .collect()
}

fn restored_store_test_artifacts(store: &RunStore, stages: &BTreeMap<String, StepId>) -> Vec<ArtifactMetadata> {
    restored_test_artifacts(store.artifact_metadata_with_prefix("results/tests/"))
        .into_iter()
        .filter(|artifact| {
            test_artifact_attempt(artifact).is_some_and(|(step, attempt)| {
                // A later failed attempt may have no artifacts; do not resurrect an earlier success.
                store
                    .latest_completed_attempt(stages.get(&step).map_or(step.as_str(), StepId::as_str))
                    .is_none_or(|latest| attempt == latest)
            })
        })
        .collect()
}

#[async_trait]
impl StoreStepExecutor for PipelineStepExecutor<'_, '_, '_> {
    fn accept_prepared(&mut self, prepared: PreparedInfobase) {
        self.prepared = Some(prepared);
    }
    fn prepared_for_workers(&self) -> Option<PreparedInfobase> {
        self.prepared.clone()
    }

    async fn execute(
        &mut self,
        store: &mut RunStore,
        node: &PlanNode,
        context: StageExecutionContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.progress_message = None;
        if self.graph_mode {
            self.test_artifacts = restored_store_test_artifacts(store, &self.test_stage_ids);
        }
        if cancellation.is_cancelled() {
            return StepExecutionOutcome::Cancelled;
        }
        let states = store.state_snapshot();
        let diagnostic_va_collection = match node.payload() {
            StepPayload::VaBarrier => safe_va_collection(store, &states),
            StepPayload::BuiltIn {
                kind: StepKind::ReportPublish,
                ..
            } => {
                store.consumer_resources_quiescent()
                    && states.iter().all(|(id, state)| match state {
                        crate::domain::StepState::Cancelled { .. } => false,
                        crate::domain::StepState::InfraFailed => {
                            id.as_str() == "v8.syntax"
                                || id.as_str() == "v8.test.va.barrier"
                                || is_va_group_id(id.as_str())
                        }
                        _ => true,
                    })
            }
            _ => false,
        };
        if !self.graph_mode
            && !diagnostic_va_collection
            && !crate::domain::continuation_allows(node.id().as_str(), states.into_values())
        {
            return StepExecutionOutcome::Skipped {
                cause: crate::domain::StateReason::new(
                    crate::domain::ReasonCode::Policy,
                    "ambiguous infrastructure outcome permits only diagnostic notification and cleanup",
                ),
            };
        }
        let process_log = ProcessLogContext {
            stage_id: node.id().as_str().to_owned(),
            process_id: node.id().as_str().to_owned(),
            command: node.id().as_str().to_owned(),
            stage: context.log.clone(),
            redactions: self.config.redactions.clone(),
        };
        *self.operation_log.lock().expect("stage log lock") = Some(process_log.clone());
        let outcome = match node.payload() {
            StepPayload::Gateway(_) => StepExecutionOutcome::infra("gateway.execution", "gateway must be evaluated by the graph scheduler"),
            StepPayload::VaBarrier => {
                let states = store.state_snapshot();
                if states.iter().any(|(id, state)| {
                    is_va_group_id(id.as_str())
                        && matches!(state, crate::domain::StepState::InfraFailed)
                }) {
                    crate::scheduler::va_block_failure(store)
                } else if states.iter().any(|(id, state)| {
                    is_va_group_id(id.as_str())
                        && matches!(state, crate::domain::StepState::TestFailed)
                }) {
                    StepExecutionOutcome::TestFailed
                } else {
                    StepExecutionOutcome::Succeeded
                }
            }
            StepPayload::Exec(spec) => {
                let result = ExecStep::new(
                    self.executor,
                    project_root(self.config),
                    self.config.redactions.clone(),
                )
                .with_log(process_log.clone())
                .execute(spec, cancellation)
                .await;
                map_command(result, &self.config.redactions, "exec.failed")
            }
            StepPayload::BuiltIn { kind, timeout, .. } => match kind {
                StepKind::SonarScan => {
                    self.sonar_scan(
                        store,
                        context.attempt,
                        *timeout,
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::Syntax => {
                    self.syntax(
                        store,
                        timeout.unwrap_or(Duration::from_secs(1200)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::Prepare => {
                    self.prepare(
                        store,
                        timeout.unwrap_or(Duration::from_secs(300)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::Yaxunit => {
                    self.test(
                        store,
                        node.id().as_str(),
                        TestStep::Yaxunit,
                        None,
                        timeout.unwrap_or(Duration::from_secs(300)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::Va => {
                    self.test(
                        store,
                        node.id().as_str(),
                        TestStep::Vanessa,
                        node.va_group().and_then(|group| group.selection.clone()),
                        timeout.unwrap_or(Duration::from_secs(300)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::ReportPublish => self.report(store, cancellation).await,
                StepKind::MakeCf => {
                    self.make_cf(
                        store,
                        timeout.unwrap_or(Duration::from_secs(300)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::MakeCfe => {
                    self.make_cfe(
                        store,
                        timeout.unwrap_or(Duration::from_secs(300)),
                        process_log.clone(),
                        cancellation,
                    )
                    .await
                }
                StepKind::ReleasePublish => self.release(store, node, cancellation).await,
                StepKind::NotifySend => self.notify(store, node.id(), cancellation).await,
                StepKind::Cleanup => self.cleanup(store).await,
            },
        };
        *self.operation_log.lock().expect("stage log lock") = None;
        outcome
    }

    fn supports_va_block(&self) -> bool {
        true
    }

    async fn execute_va_block(
        &mut self,
        store: &mut RunStore,
        stages: Vec<VaBlockStage>,
        cancellation: CancellationToken,
    ) -> Vec<(StepId, StepExecutionOutcome)> {
        if cancellation.is_cancelled() {
            return stages
                .into_iter()
                .map(|stage| (stage.node.id().clone(), StepExecutionOutcome::Cancelled))
                .collect();
        }
        if !safe_va_states(&store.state_snapshot()) {
            return stages
                .into_iter()
                .map(|stage| {
                    (
                        stage.node.id().clone(),
                        StepExecutionOutcome::Skipped {
                            cause: crate::domain::StateReason::new(
                                crate::domain::ReasonCode::Policy,
                                "previous non-VA failure blocks database operations",
                            ),
                        },
                    )
                })
                .collect();
        }
        let shared = SharedRunStore::new(store);
        let completed = Mutex::new(Vec::new());
        let run_id = shared
            .access()
            .root()
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .to_string();
        let mut workers: Vec<VaWorkerFuture<'_>> = Vec::new();
        for stage in stages {
            let mut config = self.config.clone();
            if let InfobaseConfig::Server(server) = &mut config.infobase
                && let Some(database) = stage
                    .node
                    .va_group()
                    .and_then(|group| group.database.as_ref())
            {
                server.databases.va = database.clone();
            }
            let mut access = shared.access();
            let prepared = self.prepared.clone();
            let executor = self.executor;
            let completed = &completed;
            let cancellation = cancellation.child_token();
            let run_id = run_id.clone();
            workers.push(Box::pin(async move {
                let id = stage.node.id().clone();
                let completion = stage.completion.clone();
                let progress = stage.progress.clone();
                let outcome = async {
                    let mut worker = match PipelineStepExecutor::new(&config, executor, run_id) {
                        Ok(worker) => worker,
                        Err(error) => {
                            return StepExecutionOutcome::infra(
                                "va.worker-config",
                                error.to_string(),
                            );
                        }
                    };
                    worker.prepared = prepared;
                    let log = ProcessLogContext {
                        stage_id: id.as_str().to_owned(),
                        process_id: id.as_str().to_owned(),
                        command: id.as_str().to_owned(),
                        stage: stage.context.log,
                        redactions: config.redactions.clone(),
                    };
                    *worker.operation_log.lock().expect("worker log lock") = Some(log.clone());
                    let outcome = worker
                        .run_va_group(&mut access, &stage.node, log, cancellation, stage.progress)
                        .await;
                    completed.lock().expect("completed workers lock").push((
                        worker.test_artifacts,
                        worker.materialized,
                        worker.attempts,
                    ));
                    outcome
                }
                .await;
                if let Some(completion) = completion {
                    completion
                        .complete(&mut access, &id, outcome.clone(), progress.as_ref())
                        .await;
                }
                (id, outcome)
            }));
        }
        let outcomes = if matches!(self.config.executor, ExecutorConfig::Local(_)) {
            let mut outcomes = Vec::with_capacity(workers.len());
            for worker in workers {
                outcomes.push(worker.await);
            }
            outcomes
        } else {
            join_va_workers(workers).await
        };
        for (artifacts, materialized, attempts) in
            completed.into_inner().expect("completed workers lock")
        {
            self.test_artifacts.extend(artifacts);
            self.materialized.extend(materialized);
            self.attempts.extend(attempts);
        }
        outcomes
    }

    fn take_progress_message(&mut self) -> Option<String> {
        self.progress_message.take()
    }
}

struct RuntimeSeedOperations<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    designer: PathBuf,
    project_root: PathBuf,
    redactions: crate::config::RedactionSet,
    log: Arc<Mutex<Option<ProcessLogContext>>>,
}

impl RuntimeSeedOperations<'_, '_> {
    async fn seed_with_runner(
        &self,
        target: &Path,
        source: Option<&SeedLocator>,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        let parent = target.parent().ok_or("missing infobase directory")?;
        let mapped = self.executor.map_path(parent).map_err(|error| error.to_string())?;
        let directory = self.executor.run_root().join("steps/v8-prepare/private/seed-runner");
        let mut project = serde_json::json!({
            "format": "DESIGNER", "workPath": "work", "localPath": "state",
            "providers": {"infobase.create":"designer", "infobase.restore":"designer"}
        });
        apply_runner_platform(&mut project, self.executor, &self.designer)?;
        let config = crate::runner::managed::ManagedConfig::create(
            &directory,
            serde_yaml::to_value(project).map_err(|error| error.to_string())?,
            serde_yaml::to_value(serde_json::json!({"connection":format!("File={mapped}")}))
                .map_err(|error| error.to_string())?,
        )?;
        let (operation, args) = if let Some(source) = source {
            let source = self.executor.map_locator(source).map_err(|error| error.to_string())?;
            (
                "infobase.restore",
                vec!["infobase".into(), "restore".into(), "--create".into(), "--input".into(), source.as_str().into()],
            )
        } else {
            ("infobase create", vec!["infobase".into(), "create".into(), "--empty".into()])
        };
        let log = self.log.lock().expect("stage log lock").clone();
        let reply = config.invoke(self.executor, operation, args, self.redactions.clone(), log, None, cancellation)
            .await.map_err(|error| error.to_string())?;
        let confirmed = if source.is_some() {
            reply.data["restored"].as_bool() == Some(true)
                && reply.data["execution"]["status"].as_str() == Some("succeeded")
        } else {
            reply.data["ok"].as_bool() == Some(true)
                && reply.data["steps"].as_array().is_some_and(|steps| steps.iter().any(|step| {
                    step["target"].as_str() == Some("infobase")
                        && step["action"].as_str() == Some("create")
                        && step["status"].as_str() == Some("ok")
                }))
        };
        if confirmed {
            Ok(())
        } else {
            Err(format!("v8-runner {operation} did not confirm the infobase"))
        }
    }

    fn designer(&self) -> Result<PathBuf, String> {
        if matches!(self.executor, ExecutorContext::Local(_)) {
            resolve_executable(&self.designer).map_err(|error| error.to_string())
        } else {
            Ok(self.designer.clone())
        }
    }
}

#[async_trait]
impl SeedOperations for RuntimeSeedOperations<'_, '_> {
    async fn initialize_empty(
        &self,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        if cancellation.is_cancelled() {
            return Err("cancelled".into());
        }
        if crate::executor::runner_contract(&self.executor.identity().version)
            == Some(crate::executor::RunnerContract::Modern)
        {
            return self.seed_with_runner(target, None, cancellation).await;
        }
        let log = self.log.lock().expect("stage log lock").clone();
        DesignerAdapter::new(
            self.executor,
            self.designer()?,
            self.project_root.clone(),
            Duration::from_secs(600),
            self.redactions.clone(),
        )
        .with_log(log)
        .initialize_empty(target, cancellation)
        .await
        .map_err(|error| error.to_string())
    }

    async fn restore_dump(
        &self,
        source: &SeedLocator,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        if crate::executor::runner_contract(&self.executor.identity().version)
            == Some(crate::executor::RunnerContract::Modern)
        {
            return self.seed_with_runner(target, Some(source), cancellation).await;
        }
        let log = self.log.lock().expect("stage log lock").clone();
        DesignerAdapter::new(
            self.executor,
            self.designer()?,
            self.project_root.clone(),
            Duration::from_secs(600),
            self.redactions.clone(),
        )
        .with_log(log)
        .restore(source, target.parent().unwrap_or(target), cancellation)
        .await
        .map_err(|error| error.to_string())
    }

    async fn copy_image_onecd(
        &self,
        source: &Utf8PathBuf,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String> {
        let target = self
            .executor
            .map_path(target)
            .map_err(|error| error.to_string())?;
        let log = self.log.lock().expect("stage log lock").clone();
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: configured_executable("V8_CI_IMAGE_COPY", "cp"),
                    args: vec![source.as_str().into(), target.as_str().into()],
                    cwd: self.project_root.clone(),
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(300),
                    sensitivity: ProcessSensitivity::normal(self.redactions.clone()),
                    id: ExecutionId::new("prepare-image-seed", 0),
                    log,
                },
                cancellation,
            )
            .await
            .map_err(|error| error.to_string())?;
        if output.status == ProcessStatus::Exited(0) {
            Ok(())
        } else {
            Err(format!("image seed copy failed: {:?}", output.status))
        }
    }
}

struct RuntimePrepareOperations<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    primary: PathBuf,
    step_root: PathBuf,
    assigned: Mutex<Option<AssignedInfobase>>,
    redactions: crate::config::RedactionSet,
    project_root: PathBuf,
    credentials: AssignedCredentials,
    dbms: Option<AssignedDbms>,
    runner_timeout: Duration,
    log: ProcessLogContext,
}

#[async_trait]
impl PrepareOperations for RuntimePrepareOperations<'_, '_> {
    async fn build(
        &self,
        store: &mut RunStore,
        staged: &StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        self.build_shared(&mut RunStoreAccess::new(store), staged, cancellation)
            .await
    }

    async fn build_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        staged: &StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        let assigned =
            staged_assignment(staged, self.dbms.clone()).ok_or(PrepareError::OperationFailed {
                operation: "missing server DBMS assignment",
                outcome: CommandOutcome::InfraFailed,
            })?;
        *self.assigned.lock().map_err(|_| PrepareError::Cancelled)? = Some(assigned.clone());
        let config = EffectiveConfigBuilder::for_step(
            self.primary.clone(),
            self.step_root.join("build"),
            assigned,
        )
        .with_credentials(self.credentials.clone())
        .build_for_loading(self.executor, cancellation.clone())
        .await
        .map_err(|error| {
            if cancellation.is_cancelled() {
                PrepareError::Cancelled
            } else {
                PrepareError::Configuration {
                    operation: "effective config",
                    message: error.to_string(),
                }
            }
        })?;
        let mut runner = RunnerClient::with_store_access(self.executor, store.reborrow(), self.redactions.clone())
            .with_timeout(self.runner_timeout)
            .with_log(self.log.clone());
        let outcome = if self.executor.uses_modern_runner() {
            use crate::runner::RunnerCommand;
            let layout = ProjectSourceLayout::read(config.path()).map_err(|error| PrepareError::Configuration {
                operation: "runner source layout",
                message: error.to_string(),
            })?;
            if layout.format == SourceFormat::Edt {
                let bootstrap = (1..=u32::MAX)
                    .map(|attempt| self.step_root.join(format!("attempt-{attempt}")))
                    .find(|path| !path.exists())
                    .ok_or(PrepareError::OperationFailed {
                        operation: "allocate runner EDT workspace",
                        outcome: CommandOutcome::InfraFailed,
                    })?;
                let database = bootstrap.join("infobase/1Cv8.1CD");
                runner.register_temporary_file_database(&database).map_err(|error| PrepareError::Configuration {
                    operation: "allocate runner EDT workspace",
                    message: error.to_string(),
                })?;
                let temporary = self.executor.map_path(&bootstrap.join("infobase"))
                    .map_err(|error| PrepareError::Configuration {
                        operation: "runner workspace path",
                        message: error.to_string(),
                    })?;
                let setup = runner.release_command("v8-prepare/edt-workspace", &config,
                    RunnerCommand::CreateFileInfobase, &["--infobase".into(), format!("File={temporary}").into()],
                    cancellation.clone()).await;
                match setup {
                    Ok(CommandOutcome::Succeeded) => {}
                    Ok(outcome) => return Ok(outcome),
                    Err(error) => return Err(PrepareError::Configuration {
                        operation: "runner EDT workspace",
                        message: self.redactions.redact(&error.to_string()),
                    }),
                }
            }
            runner.release_command("v8-prepare/push", &config, RunnerCommand::Push, &["--force".into()], cancellation).await
        } else {
            runner.push("v8-prepare/push", config, cancellation).await
        };
        let outcome = outcome.map_err(|error| PrepareError::Configuration {
                operation: "runner push",
                message: self.redactions.redact(&error.to_string()),
            })?;
        if outcome == CommandOutcome::InfraFailed
            && let Some(message) = runner.failure_message()
        {
            return Err(PrepareError::Configuration {
                operation: "runner push",
                message: message.to_owned(),
            });
        }
        Ok(outcome)
    }

    async fn migrate(
        &self,
        store: &mut RunStoreAccess<'_>,
        argv: &[OsString],
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        let assigned = self
            .assigned
            .lock()
            .map_err(|_| PrepareError::Cancelled)?
            .clone()
            .ok_or(PrepareError::OperationFailed {
                operation: "missing staged assignment",
                outcome: CommandOutcome::InfraFailed,
            })?;
        let config = EffectiveConfigBuilder::for_step(
            self.primary.clone(),
            self.step_root.join("migration"),
            assigned,
        )
        .with_credentials(self.credentials.clone())
        .build(self.executor)
        .map_err(|error| PrepareError::Configuration {
            operation: "migration effective config",
            message: error.to_string(),
        })?;
        let mapped =
            self.executor
                .map_path(config.path())
                .map_err(|_| PrepareError::OperationFailed {
                    operation: "map migration config",
                    outcome: CommandOutcome::InfraFailed,
                })?;
        let mut args = argv.get(1..).unwrap_or_default().to_vec();
        if args.len() > 1 {
            args[1] = mapped.as_str().into();
        }
        let executable = self
            .executor
            .identity()
            .executable
            .clone()
            .unwrap_or_else(|| PathBuf::from("v8-runner"));
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable,
                    args,
                    cwd: self.project_root.clone(),
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(600),
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("v8-prepare-migration", 0),
                    log: Some(self.log.clone()),
                },
                cancellation,
            )
            .await;
        RunnerClient::with_store_access(self.executor, store.reborrow(), self.redactions.clone())
            .with_log(self.log.clone())
            .import_external_logs(
                "v8-prepare/migration",
                &self.step_root.join("migration"),
                None,
            )
            .await
            .map_err(|error| PrepareError::Configuration {
                operation: "migration logs",
                message: self.redactions.redact(&error.to_string()),
            })?;
        let message = output.as_ref().ok().and_then(|output|
            crate::runner::runner_failure_message(&output.stdout.text, &self.redactions));
        let outcome = process_outcome(output);
        if outcome == CommandOutcome::InfraFailed && let Some(message) = message {
            return Err(PrepareError::Configuration { operation: "migration external_epf_wait", message });
        }
        Ok(outcome)
    }

    async fn run_after(
        &self,
        spec: &crate::config::ExecSpec,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        ExecStep::new(
            self.executor,
            self.project_root.clone(),
            self.redactions.clone(),
        )
        .with_log(self.log.clone())
        .execute(spec, cancellation)
        .await
        .map_err(|_| PrepareError::OperationFailed {
            operation: "prepare.after",
            outcome: CommandOutcome::InfraFailed,
        })
    }
}

fn source(config: &ResolvedConfig) -> InfobaseSource {
    match &config.infobase {
        InfobaseConfig::File(file) => file.seed.clone(),
        InfobaseConfig::Server(server) => server.seed.clone(),
    }
}

fn credentials(config: &ResolvedConfig) -> AssignedCredentials {
    match &config.infobase {
        InfobaseConfig::File(file) => AssignedCredentials {
            user: file.user.clone().unwrap_or_default(),
            password: file
                .password
                .as_ref()
                .map(|password| password.expose_secret().to_owned()),
        },
        InfobaseConfig::Server(server) => AssignedCredentials {
            user: server.user.clone(),
            password: server
                .password
                .as_ref()
                .map(|password| password.expose_secret().to_owned()),
        },
    }
}

fn staged_assignment(
    staged: &StagedInfobase,
    dbms: Option<AssignedDbms>,
) -> Option<AssignedInfobase> {
    match staged {
        StagedInfobase::File(file) => Some(AssignedInfobase::File {
            database: file.database().to_path_buf(),
        }),
        StagedInfobase::Server(server) => Some(AssignedInfobase::Server {
            connection: server.reference().to_owned(),
            database_name: server.database_name().to_owned(),
            dbms: dbms?,
        }),
    }
}

fn assigned_dbms(config: &ResolvedConfig) -> Option<AssignedDbms> {
    let InfobaseConfig::Server(server) = &config.infobase else {
        return None;
    };
    Some(AssignedDbms {
        kind: match server.dbms.kind {
            DbmsKind::Postgresql => "PostgreSQL",
            DbmsKind::Mssql => "MSSQLServer",
        }
        .to_owned(),
        server: server.dbms.server.clone(),
        user: server.dbms.user.clone(),
        password: server.dbms.password.clone(),
    })
}

fn project_root(config: &ResolvedConfig) -> PathBuf {
    config
        .project
        .parent()
        .unwrap_or_else(|| Path::new("."))
        .to_path_buf()
}

fn local_publication_context(
    config: &crate::config::GitFlicConfig,
    store: &RunStore,
    project_path: &Path,
    provider: crate::ci_context::CiProvider,
) -> Result<crate::ci_context::CiContext, String> {
    let naming = resolve_cf_naming_context(store, project_path, Some(&config.project))
        .map_err(|error| error.to_string())?;
    let (namespace, project) = config
        .project
        .rsplit_once('/')
        .ok_or_else(|| "release project must be namespace/project".to_owned())?;
    let project = crate::ci_context::ProjectIdentity::new(
        &config.api_url.origin().ascii_serialization(),
        namespace,
        project,
    )
    .map_err(|error| error.to_string())?;
    Ok(crate::ci_context::CiContext {
        provider,
        project,
        pipeline_id: store
            .root()
            .file_name()
            .and_then(|value| value.to_str())
            .unwrap_or("local")
            .to_owned(),
        pipeline_number: None,
        logical_job_name: None,
        commit_sha: "0".repeat(40),
        ref_name: naming.ref_name,
        ref_kind: naming.ref_kind,
        source: Some("local".into()),
        actor: None,
        pipeline_url: None,
    })
}

fn configured_executable(variable: &str, fallback: &str) -> PathBuf {
    std::env::var_os(variable)
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(fallback))
}

fn apply_runner_platform(
    project: &mut serde_json::Value,
    executor: &ExecutorContext<'_>,
    designer: &Path,
) -> Result<(), String> {
    let bin = match executor {
        ExecutorContext::Local(_) if designer.is_absolute() => {
            designer.parent().and_then(Path::to_str).map(str::to_owned)
        }
        ExecutorContext::Local(_) => {
            match resolve_executable(designer) {
                Ok(path) => path.parent().and_then(Path::to_str).map(|path| {
                    if let Some(unc) = path.strip_prefix(r"\\?\UNC\") {
                        format!(r"\\{unc}")
                    } else {
                        path.strip_prefix(r"\\?\").unwrap_or(path).to_owned()
                    }
                }),
                Err(_) if designer == Path::new("1cv8") => None,
                Err(error) => return Err(format!("V8_CI_DESIGNER: {error}")),
            }
        }
        ExecutorContext::Docker(_) => designer
            .to_str()
            .filter(|path| path.starts_with('/'))
            .and_then(|path| path.rsplit_once('/'))
            .map(|(bin, _)| if bin.is_empty() { "/" } else { bin }.to_owned()),
    };
    if let Some(bin) = bin {
        project["tools"]["platform"]["path"] = serde_json::Value::String(bin);
    }
    Ok(())
}

fn executor_executable(
    config: &ResolvedConfig,
    variable: &'static str,
    fallback: &'static str,
) -> Result<PathBuf, CompositionError> {
    let executable = configured_executable(variable, fallback);
    match config.executor {
        ExecutorConfig::Local(_) => resolve_host_executable(variable, executable),
        ExecutorConfig::Docker(_) => Ok(executable),
    }
}

fn resolve_host_executable(
    variable: &'static str,
    executable: PathBuf,
) -> Result<PathBuf, CompositionError> {
    resolve_executable(&executable)
        .map_err(|source| CompositionError::Executable { variable, source })
}

fn process_outcome(
    result: Result<crate::process::ProcessOutput, crate::executor::ExecutorError>,
) -> CommandOutcome {
    match result {
        Ok(output) if output.status == ProcessStatus::Exited(0) => CommandOutcome::Succeeded,
        Err(crate::executor::ExecutorError::Process(ProcessError::Cancelled)) => {
            CommandOutcome::Cancelled
        }
        Ok(_) | Err(_) => CommandOutcome::InfraFailed,
    }
}

fn map_command<E: std::fmt::Display>(
    result: Result<CommandOutcome, E>,
    redactions: &crate::config::RedactionSet,
    code: &'static str,
) -> StepExecutionOutcome {
    match result {
        Ok(CommandOutcome::Succeeded) => StepExecutionOutcome::Succeeded,
        Ok(CommandOutcome::TestFailed) => StepExecutionOutcome::TestFailed,
        Ok(CommandOutcome::InfraFailed) => {
            StepExecutionOutcome::infra(code, "command reported infrastructure failure")
        }
        Err(error) => infra(redactions, code, error),
        Ok(CommandOutcome::Cancelled) => StepExecutionOutcome::Cancelled,
    }
}

fn notification_intent_completed(outcome: &NotificationOutcome) -> bool {
    matches!(
        outcome,
        NotificationOutcome::Sent
            | NotificationOutcome::Rejected { .. }
            | NotificationOutcome::Oversized
    )
}

fn prepare_workspace_failure(
    redactions: &crate::config::RedactionSet,
    code: &str,
    error: crate::executor::ExecutorError,
) -> StepExecutionOutcome {
    match error {
        crate::executor::ExecutorError::Process(ProcessError::Cancelled) => {
            StepExecutionOutcome::Cancelled
        }
        error => infra(redactions, code, error),
    }
}

fn infra(
    redactions: &crate::config::RedactionSet,
    code: impl Into<String>,
    error: impl std::fmt::Display,
) -> StepExecutionOutcome {
    StepExecutionOutcome::InfraFailedWithReason {
        reason: FailureReason::new(code, redactions.redact(&error.to_string())),
    }
}

fn finish_publication(
    store: &mut RunStore,
    step: &str,
    execution: &PublishExecution,
    redactions: &crate::config::RedactionSet,
) -> StepExecutionOutcome {
    if let Err(error) = persist_publication(store, step, execution, redactions) {
        return infra(redactions, "publication.persist", error);
    }
    match (&execution.command, &execution.failure) {
        (CommandOutcome::InfraFailed, Some(reason)) => {
            infra(redactions, &reason.code, &reason.message)
        }
        (CommandOutcome::InfraFailed, None) => {
            StepExecutionOutcome::infra("publication.required", "required publication failed")
        }
        _ => execution.command.into(),
    }
}

fn persist_publication(
    store: &mut RunStore,
    step: &str,
    execution: &PublishExecution,
    redactions: &crate::config::RedactionSet,
) -> Result<(), crate::run_store::RunStoreError> {
    let mut execution = execution.clone();
    persist_emailable_report(store, step, &mut execution)?;
    if let Some(evidence) = publication_evidence(&execution) {
        let destination =
            ArtifactDestination::new(Path::new("results/evidence").join(&evidence.file_name))?;
        let staging = store
            .root()
            .join("staging/publication-evidence")
            .join(uuid::Uuid::new_v4().to_string());
        std::fs::create_dir_all(&staging).map_err(|source| {
            crate::run_store::RunStoreError::Io {
                operation: "stage publication evidence",
                path: staging.clone(),
                source,
            }
        })?;
        let staged = staging.join("evidence.json");
        let evidence = redactions.redact(&String::from_utf8_lossy(&evidence.bytes));
        std::fs::write(&staged, evidence.as_bytes()).map_err(|source| {
            crate::run_store::RunStoreError::Io {
                operation: "stage publication evidence",
                path: staged.clone(),
                source,
            }
        })?;
        store.publish_artifact(&staged, &destination)?;
    }
    let staging = store
        .root()
        .join("staging/publications")
        .join(uuid::Uuid::new_v4().to_string());
    std::fs::create_dir_all(&staging).map_err(|source| crate::run_store::RunStoreError::Io {
        operation: "stage publication outcome",
        path: staging.clone(),
        source,
    })?;
    let staged = staging.join("result.json");
    let json = serde_json::to_string_pretty(&execution)?;
    std::fs::write(&staged, redactions.redact(&json)).map_err(|source| {
        crate::run_store::RunStoreError::Io {
            operation: "write publication outcome",
            path: staged.clone(),
            source,
        }
    })?;
    let destination = ArtifactDestination::new(
        Path::new("results/publications")
            .join(step)
            .join("result.json"),
    )?;
    store.publish_artifact(&staged, &destination)?;
    Ok(())
}

fn persist_emailable_report(
    store: &mut RunStore,
    step: &str,
    execution: &mut PublishExecution,
) -> Result<(), crate::run_store::RunStoreError> {
    let Some(crate::steps::publish::PublishOutcome::Report(ReportPublication::Published {
        emailable: crate::integrations::EmailableReport::Available { bytes, artifact },
        ..
    })) = execution.publication.as_mut()
    else {
        return Ok(());
    };
    let staging = store
        .root()
        .join("staging/publications")
        .join(uuid::Uuid::new_v4().to_string());
    std::fs::create_dir_all(&staging).map_err(|source| crate::run_store::RunStoreError::Io {
        operation: "stage emailable report",
        path: staging.clone(),
        source,
    })?;
    let staged = staging.join("report.html");
    std::fs::write(&staged, bytes).map_err(|source| crate::run_store::RunStoreError::Io {
        operation: "write emailable report",
        path: staged.clone(),
        source,
    })?;
    let destination = ArtifactDestination::new(
        Path::new("results/publications")
            .join(step)
            .join("report.html"),
    )?;
    let metadata = store.publish_artifact(&staged, &destination)?;
    *artifact = Some(metadata.relative_path);
    Ok(())
}

fn publication_evidence(
    execution: &PublishExecution,
) -> Option<&crate::integrations::PublicationEvidence> {
    match execution.publication.as_ref()? {
        crate::steps::publish::PublishOutcome::Report(ReportPublication::DryRun { evidence })
        | crate::steps::publish::PublishOutcome::Release(ReleasePublication::DryRun { evidence })
        | crate::steps::publish::PublishOutcome::Notify(NotificationOutcome::DryRun { evidence }) => {
            Some(evidence)
        }
        _ => None,
    }
}

fn persist_disabled_publication(
    store: &mut RunStore,
    step: &str,
    publication: crate::steps::publish::PublishOutcome,
    redactions: &crate::config::RedactionSet,
) -> StepExecutionOutcome {
    let execution = PublishExecution {
        command: CommandOutcome::Succeeded,
        publication: Some(publication),
        failure: None,
    };
    finish_publication(store, step, &execution, redactions)
}

pub(crate) async fn validate_runtime(
    config: &ResolvedConfig,
    executor: &ExecutorContext<'_>,
    cancellation: CancellationToken,
) -> Result<(), ConfigError> {
    crate::config::validate_runtime(
        config,
        &CompositionProbe {
            executor,
            server_operations: match &config.infobase {
                InfobaseConfig::Server(server) => Some(RuntimeServerOperations::new(
                    executor,
                    project_root(config),
                    crate::config::RedactionSet::default(),
                    RuntimeServerConnection::from(server),
                    server.cluster_auth.clone(),
                    None,
                    Arc::new(Mutex::new(None)),
                )),
                InfobaseConfig::File(_) => None,
            },
        },
        cancellation,
    )
    .await
}

struct CompositionProbe<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    server_operations: Option<RuntimeServerOperations<'executor, 'context>>,
}

#[async_trait]
impl RuntimeProbe for CompositionProbe<'_, '_> {
    async fn runner_version(
        &self,
        executor: &ExecutorConfig,
        cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        self.executor.runner_version(executor, cancellation).await
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        let operations =
            self.server_operations
                .as_ref()
                .ok_or_else(|| ConfigError::RuntimeProbe {
                    message: "server runtime probe requires a server configuration".into(),
                })?;
        operations
            .probe_ref(reference, cancellation)
            .await
            .map(|probe| probe.reference == reference)
            .map_err(|error| ConfigError::RuntimeProbe {
                message: error.to_string(),
            })
    }

    async fn image_path_exists(
        &self,
        executor: &crate::config::DockerExecutorConfig,
        path: &camino::Utf8Path,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        self.executor
            .image_path_exists(executor, path, cancellation)
            .await
    }
}

struct RuntimeServerOperations<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    cwd: PathBuf,
    redactions: crate::config::RedactionSet,
    rac: PathBuf,
    designer: PathBuf,
    server: String,
    cluster_host: String,
    ras_endpoint: String,
    cluster_auth: Option<Credentials>,
    infobase_credentials: Option<AssignedCredentials>,
    permission_code: SecretString,
    catalog: Mutex<Option<RacCatalog>>,
    log: Arc<Mutex<Option<ProcessLogContext>>>,
}

struct RuntimeServerConnection {
    server: String,
    cluster_host: String,
    ras_port: u16,
}

impl From<&ServerInfobaseConfig> for RuntimeServerConnection {
    fn from(config: &ServerInfobaseConfig) -> Self {
        Self {
            server: config.server.clone(),
            cluster_host: config
                .cluster_host
                .clone()
                .unwrap_or_else(|| config.server.clone()),
            ras_port: config.ras_port,
        }
    }
}

#[derive(Clone)]
struct RacCatalog {
    cluster: String,
    infobases: BTreeMap<String, String>,
}

impl<'executor, 'context> RuntimeServerOperations<'executor, 'context> {
    fn new(
        executor: &'executor ExecutorContext<'context>,
        cwd: PathBuf,
        mut redactions: crate::config::RedactionSet,
        connection: RuntimeServerConnection,
        cluster_auth: Option<Credentials>,
        infobase_credentials: Option<AssignedCredentials>,
        log: Arc<Mutex<Option<ProcessLogContext>>>,
    ) -> Self {
        if let Some(credentials) = &cluster_auth {
            redactions.insert(credentials.password.clone());
        }
        if let Some(password) = infobase_credentials
            .as_ref()
            .and_then(|credentials| credentials.password.as_ref())
        {
            redactions.insert(SecretString::new(password.clone()));
        }
        let permission_code = SecretString::new(uuid::Uuid::new_v4().simple().to_string());
        redactions.insert(permission_code.clone());
        let RuntimeServerConnection {
            server,
            cluster_host,
            ras_port,
        } = connection;
        Self {
            executor,
            cwd,
            redactions,
            rac: configured_executable("V8_CI_RAC", "rac"),
            designer: configured_executable("V8_CI_DESIGNER", "1cv8"),
            ras_endpoint: ras_endpoint(&server, ras_port),
            server,
            cluster_host,
            cluster_auth,
            infobase_credentials,
            permission_code,
            catalog: Mutex::new(None),
            log,
        }
    }

    fn append_infobase_credentials(&self, args: &mut Vec<OsString>) {
        let Some(credentials) = &self.infobase_credentials else {
            return;
        };
        args.extend([OsString::from("/N"), OsString::from(&credentials.user)]);
        if let Some(password) = &credentials.password {
            if password.is_empty() {
                return;
            }
            args.extend([OsString::from("/P"), OsString::from(password)]);
        }
    }

    fn append_designer_output(&self, args: &mut Vec<OsString>) {
        if matches!(self.executor, ExecutorContext::Docker(_)) {
            args.extend([OsString::from("/Out"), OsString::from("/dev/stderr")]);
        }
    }

    fn append_permission_code(&self, args: &mut Vec<OsString>) {
        args.extend([
            OsString::from("/UC"),
            OsString::from(self.permission_code.expose_secret()),
        ]);
    }

    fn designer_target(&self, reference: &str) -> Result<OsString, ServerOperationError> {
        Ok(OsString::from(format!(
            "{}\\{}",
            self.server,
            reference_name(reference)?
        )))
    }

    fn append_rac_infobase_credentials(&self, args: &mut Vec<OsString>) {
        let Some(credentials) = &self.infobase_credentials else {
            return;
        };
        args.extend([
            OsString::from("--infobase-user"),
            OsString::from(&credentials.user),
        ]);
        if let Some(password) = &credentials.password {
            if password.is_empty() {
                return;
            }
            args.extend([OsString::from("--infobase-pwd"), OsString::from(password)]);
        }
    }

    async fn rac(
        &self,
        operation: &'static str,
        mut args: Vec<OsString>,
        authenticated: bool,
        cancellation: CancellationToken,
    ) -> Result<crate::process::ProcessOutput, ServerOperationError> {
        if authenticated && let Some(credentials) = &self.cluster_auth {
            args.extend([
                OsString::from("--cluster-user"),
                OsString::from(&credentials.user),
                OsString::from("--cluster-pwd"),
                OsString::from(credentials.password.expose_secret()),
            ]);
        }
        args.push(OsString::from(&self.ras_endpoint));
        self.command(operation, self.rac.clone(), args, cancellation)
            .await
    }

    async fn catalog(
        &self,
        cancellation: CancellationToken,
    ) -> Result<RacCatalog, ServerOperationError> {
        if let Some(catalog) = self.catalog.lock().expect("RAC catalog lock").clone() {
            return Ok(catalog);
        }
        let clusters = self
            .rac(
                "server-clusters",
                vec!["cluster".into(), "list".into()],
                false,
                cancellation.clone(),
            )
            .await?;
        let (_, expected_port) = server_host_port(&self.server)?;
        let (expected_host, _) = server_host_port(&self.cluster_host)?;
        let matching = parse_rac_records(&clusters.stdout.text)?
            .into_iter()
            .filter(|record| {
                record
                    .get("host")
                    .is_some_and(|host| host.eq_ignore_ascii_case(&expected_host))
                    && record.get("port").and_then(|port| port.parse::<u16>().ok())
                        == Some(expected_port)
            })
            .filter_map(|record| record.get("cluster").cloned())
            .collect::<Vec<_>>();
        let [cluster] = matching.as_slice() else {
            return Err(ServerOperationError::Failed {
                message: format!(
                    "RAC cluster discovery expected one match for {}:{expected_port}, found {}",
                    expected_host,
                    matching.len()
                ),
            });
        };
        let summaries = self
            .rac(
                "server-infobases",
                vec![
                    "infobase".into(),
                    "summary".into(),
                    "list".into(),
                    format!("--cluster={cluster}").into(),
                ],
                true,
                cancellation,
            )
            .await?;
        let mut infobases = BTreeMap::new();
        for record in parse_rac_records(&summaries.stdout.text)? {
            let (Some(name), Some(id)) = (record.get("name"), record.get("infobase")) else {
                continue;
            };
            if infobases
                .insert(name.to_ascii_lowercase(), id.clone())
                .is_some()
            {
                return Err(ServerOperationError::Failed {
                    message: format!("RAC returned duplicate infobase name: {name}"),
                });
            }
        }
        let catalog = RacCatalog {
            cluster: cluster.clone(),
            infobases,
        };
        *self.catalog.lock().expect("RAC catalog lock") = Some(catalog.clone());
        Ok(catalog)
    }

    async fn ids(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(String, String), ServerOperationError> {
        let name = reference_name(reference)?;
        let catalog = self.catalog(cancellation).await?;
        let infobase = catalog
            .infobases
            .get(&name.to_ascii_lowercase())
            .cloned()
            .ok_or_else(|| ServerOperationError::Failed {
                message: format!("assigned database Ref is missing or ambiguous: {reference}"),
            })?;
        Ok((catalog.cluster, infobase))
    }

    async fn update_sessions_denied(
        &self,
        reference: &str,
        denied: bool,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let (cluster, infobase) = self.ids(reference, cancellation.clone()).await?;
        let mut args = vec![
            "infobase".into(),
            "update".into(),
            format!("--cluster={cluster}").into(),
            format!("--infobase={infobase}").into(),
            format!("--sessions-deny={}", if denied { "on" } else { "off" }).into(),
        ];
        if denied {
            args.push(format!("--permission-code={}", self.permission_code.expose_secret()).into());
        }
        self.append_rac_infobase_credentials(&mut args);
        self.rac("server-session-access", args, true, cancellation)
            .await
            .map(|_| ())
    }

    async fn sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(String, Vec<String>), ServerOperationError> {
        let (cluster, infobase) = self.ids(reference, cancellation.clone()).await?;
        let output = self
            .rac(
                "server-sessions",
                vec![
                    "session".into(),
                    "list".into(),
                    format!("--cluster={cluster}").into(),
                    format!("--infobase={infobase}").into(),
                ],
                true,
                cancellation,
            )
            .await?;
        let sessions = parse_rac_records(&output.stdout.text)?
            .into_iter()
            .filter_map(|record| record.get("session").cloned())
            .collect();
        Ok((cluster, sessions))
    }

    async fn command_output(
        &self,
        operation: &'static str,
        executable: PathBuf,
        args: Vec<OsString>,
        cancellation: CancellationToken,
    ) -> Result<crate::process::ProcessOutput, ServerOperationError> {
        let executable = if matches!(self.executor, ExecutorContext::Local(_)) {
            resolve_executable(&executable).map_err(|error| ServerOperationError::Failed {
                message: error.to_string(),
            })?
        } else {
            executable
        };
        let log = self.log.lock().expect("stage log lock").clone();
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable,
                    args,
                    cwd: self.cwd.clone(),
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(300),
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new(operation, 0),
                    log,
                },
                cancellation,
            )
            .await
            .map_err(|error| match error {
                crate::executor::ExecutorError::Process(ProcessError::Cancelled) => {
                    ServerOperationError::Cancelled
                }
                crate::executor::ExecutorError::CleanupAfterFailure { .. }
                | crate::executor::ExecutorError::CleanupUncertain { .. }
                | crate::executor::ExecutorError::ContainerStillPresent { .. }
                | crate::executor::ExecutorError::ContainerOwnershipMismatch { .. }
                | crate::executor::ExecutorError::Process(ProcessError::Shutdown { .. }) => {
                    ServerOperationError::Uncertain {
                        message: error.to_string(),
                    }
                }
                error => ServerOperationError::Failed {
                    message: error.to_string(),
                },
            })?;
        Ok(output)
    }

    async fn command(
        &self,
        operation: &'static str,
        executable: PathBuf,
        args: Vec<OsString>,
        cancellation: CancellationToken,
    ) -> Result<crate::process::ProcessOutput, ServerOperationError> {
        let output = self
            .command_output(operation, executable, args, cancellation)
            .await?;
        if output.status == ProcessStatus::Exited(0) {
            Ok(output)
        } else {
            Err(ServerOperationError::Failed {
                message: server_command_failure(operation, &output, &self.redactions),
            })
        }
    }

    async fn restore_command(
        &self,
        operation: &'static str,
        reference: &str,
        args: Vec<OsString>,
        cancellation: CancellationToken,
    ) -> Result<crate::process::ProcessOutput, ServerOperationError> {
        let output = self
            .command_output(operation, self.designer.clone(), args, cancellation)
            .await?;
        if output.status == ProcessStatus::Exited(0) {
            return Ok(output);
        }
        let message = server_command_failure(operation, &output, &self.redactions);
        if let ProcessStatus::Exited(exit_code) = output.status
            && matches!(
                operation,
                "server-restore" | "server-restore-unauthenticated"
            )
            && [&output.stdout.text, &output.stderr.text]
                .into_iter()
                .any(|text| text.contains("Информационная база разрушена"))
        {
            return Err(ServerOperationError::InfobaseCorrupted {
                failure: crate::infobase::InfobaseCorruption {
                    server: self.server.clone(),
                    reference: reference_name(reference)?.to_owned(),
                    operation,
                    exit_code,
                    diagnostic: message,
                },
            });
        }
        Err(ServerOperationError::Failed { message })
    }
}

fn server_command_failure(
    operation: &str,
    output: &crate::process::ProcessOutput,
    redactions: &crate::config::RedactionSet,
) -> String {
    let details = [
        (&output.stdout.text, output.stdout.truncated),
        (&output.stderr.text, output.stderr.truncated),
    ]
    .into_iter()
    .filter(|(text, _)| !text.trim().is_empty())
    .map(|(text, truncated)| redactions.redact_output(text.trim(), truncated))
    .collect::<Vec<_>>()
    .join("; ");
    if details.is_empty() {
        format!("{operation} exited with {:?}", output.status)
    } else {
        format!("{operation} exited with {:?}: {details}", output.status)
    }
}

fn ras_endpoint(server: &str, ras_port: u16) -> String {
    let host = server_host_port(server)
        .map(|(host, _)| host)
        .unwrap_or_else(|_| server.trim().to_owned());
    format!("{host}:{ras_port}")
}

fn server_cluster_identity(server: &str) -> String {
    let value = server.trim().to_ascii_lowercase();
    value.strip_suffix(":1541").unwrap_or(&value).to_owned()
}

fn prepare_reservation_failure(
    prepare_reference: &str,
    error: &RunStoreError,
    ci: Option<&CiContext>,
    redactions: &crate::config::RedactionSet,
) -> StepExecutionOutcome {
    let (reference, source) = match error {
        RunStoreError::Reservation { reference, source } => (reference.as_str(), Some(source)),
        _ => (prepare_reference, None),
    };
    let name = reference_name(reference)
        .ok()
        .map(|name| name.split(';').next().unwrap_or_default().trim())
        .filter(|name| !name.is_empty());
    let base = match name {
        Some(name) => format!("Infobase {:?}", redactions.redact(name)),
        None => "The configured infobase".to_owned(),
    };
    let consequence = "DT restore was not started. Dependent tests were not started.";
    let log_value = |value: &str| reservation_log_value(&redactions.redact(value));
    let message = match source {
        Some(ReservationError::ForeignOwner { path, owner }) => {
            let (description, url) = match owner.as_ref() {
                ReservationIdentity::Managed { run } => {
                    let url = ci
                        .filter(|ci| {
                            ci.provider == CiProvider::Gitlab
                                && ci.project == run.project
                                && ci.validate().is_ok()
                                && !run.pipeline_id.is_empty()
                                && run.pipeline_id.bytes().all(|byte| byte.is_ascii_digit())
                        })
                        .map(|ci| {
                            format!("{}/-/pipelines/{}", ci.project.as_str(), run.pipeline_id)
                        });
                    (
                        format!(
                            "pipeline {} (run {})",
                            log_value(&run.pipeline_id),
                            log_value(&run.run_id)
                        ),
                        url,
                    )
                }
                ReservationIdentity::Ordinary { local_run } => {
                    (format!("local run {}", log_value(&local_run.run_id)), None)
                }
            };
            let mut message = format!("{base} is reserved by {description}. {consequence}");
            if let Some(url) = url {
                message.push_str(&format!("\nOwner pipeline: {url}"));
            }
            message.push_str(&format!(
                "\nReservation file: {}\nBefore removing the reservation JSON file, verify that the owning run has finished and that no lock or lease is active.",
                log_value(&path.to_string_lossy())
            ));
            message
        }
        Some(ReservationError::Missing) => {
            format!("{base}: No reservation was found for this run. {consequence}")
        }
        Some(ReservationError::AmbiguousOwners) => {
            format!(
                "{base}: Multiple reservation records match this infobase; the owner could not be determined. {consequence}"
            )
        }
        _ => format!("{base}: Reservation verification failed. {consequence}"),
    };
    StepExecutionOutcome::infra(PREPARE_RESERVATION_CODE, redactions.redact(&message))
}

fn reservation_log_value(value: &str) -> String {
    let mut escaped = String::with_capacity(value.len());
    for character in value.chars() {
        if character.is_control() {
            escaped.extend(character.escape_default());
        } else {
            escaped.push(character);
        }
    }
    escaped
}

fn server_host_port(server: &str) -> Result<(String, u16), ServerOperationError> {
    let server = server.trim();
    if server.is_empty() {
        return Err(ServerOperationError::Failed {
            message: "1C server host is empty".to_owned(),
        });
    }
    if let Some((host, port)) = server.rsplit_once(':')
        && !host.is_empty()
        && !port.is_empty()
        && port.chars().all(|value| value.is_ascii_digit())
    {
        return port
            .parse::<u16>()
            .map(|port| (host.to_owned(), port))
            .map_err(|error| ServerOperationError::Failed {
                message: format!("invalid 1C server port: {error}"),
            });
    }
    Ok((server.to_owned(), 1541))
}

fn reference_name(reference: &str) -> Result<&str, ServerOperationError> {
    if !reference.contains(';') && !reference.trim().is_empty() {
        return Ok(reference.trim());
    }
    reference
        .split_once(";Ref=")
        .map(|(_, name)| name)
        .filter(|name| !name.is_empty())
        .ok_or_else(|| ServerOperationError::Failed {
            message: format!("invalid server infobase reference: {reference}"),
        })
}

fn server_runner_state(root: &Path, server: &str, reference: &str) -> Result<PathBuf, ServerOperationError> {
    let name = reference_name(reference)?;
    let legacy = root.join("state");
    let failed = |message| ServerOperationError::Failed { message };
    // Older runs keep their maintenance records here for later recovery.
    if legacy.try_exists().map_err(|error| failed(error.to_string()))? {
        return Ok(legacy);
    }
    let key = crate::infobase::lock::DatabaseLockKey::new(server, name)
        .map_err(|error| failed(error.to_string()))?;
    Ok(root.join("databases").join(key.file_name()).join("state"))
}

fn parse_rac_records(output: &str) -> Result<Vec<BTreeMap<String, String>>, ServerOperationError> {
    let mut records = Vec::new();
    let mut record = BTreeMap::new();
    for line in output.lines().chain(std::iter::once("")) {
        let line = line.trim();
        if line.is_empty() {
            if !record.is_empty() {
                records.push(std::mem::take(&mut record));
            }
            continue;
        }
        let (key, value) = line
            .split_once(':')
            .ok_or_else(|| ServerOperationError::Failed {
                message: format!("invalid RAC response line: {line}"),
            })?;
        let key = key.trim().to_ascii_lowercase();
        if key.is_empty()
            || record
                .insert(key.clone(), value.trim().to_owned())
                .is_some()
        {
            return Err(ServerOperationError::Failed {
                message: format!("invalid duplicate RAC response field: {key}"),
            });
        }
    }
    Ok(records)
}

#[async_trait]
impl ServerOperations for RuntimeServerOperations<'_, '_> {
    async fn probe_ref(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<RefProbe, ServerOperationError> {
        if self.executor.uses_modern_runner() {
            self.modern_session_count(reference, cancellation).await?;
        } else {
            self.ids(reference, cancellation).await?;
        }
        Ok(RefProbe {
            reference: reference.to_owned(),
            protected: false,
        })
    }

    async fn deny_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        if self.executor.uses_modern_runner() {
            return self.modern_session_access(reference, true, cancellation).await;
        }
        self.update_sessions_denied(reference, true, cancellation)
            .await
    }

    async fn terminate_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        if self.executor.uses_modern_runner() {
            let reply = self.modern_server_command(reference, "sessions terminate",
                vec!["sessions".into(), "terminate".into(), "--all".into()], false, cancellation).await?;
            if reply["errors"].as_array().is_none_or(Vec::is_empty) {
                return Ok(());
            }
            return Err(ServerOperationError::Failed { message: "v8-runner could not terminate all requested sessions".into() });
        }
        let (cluster, sessions) = self.sessions(reference, cancellation.clone()).await?;
        for session in sessions {
            self.rac(
                "server-terminate",
                vec![
                    "session".into(),
                    "terminate".into(),
                    format!("--cluster={cluster}").into(),
                    format!("--session={session}").into(),
                ],
                true,
                cancellation.clone(),
            )
            .await?;
        }
        Ok(())
    }

    async fn active_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<usize, ServerOperationError> {
        if self.executor.uses_modern_runner() {
            return self.modern_session_count(reference, cancellation).await;
        }
        self.sessions(reference, cancellation)
            .await
            .map(|(_, sessions)| sessions.len())
    }

    async fn allow_sessions(&self, reference: &str) -> Result<(), ServerOperationError> {
        if self.executor.uses_modern_runner() {
            return self.modern_session_access(reference, false, CancellationToken::new()).await;
        }
        self.update_sessions_denied(reference, false, CancellationToken::new())
            .await
    }

    async fn restore(
        &self,
        reference: &str,
        dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let dump =
            self.executor
                .map_locator(dump)
                .map_err(|error| ServerOperationError::Failed {
                    message: error.to_string(),
                })?;
        if self.executor.uses_modern_runner() {
            let reply = self.modern_server_command(reference, "infobase.restore",
                vec!["infobase".into(), "restore".into(), "--replace".into(), "--input".into(), dump.as_str().into()],
                true, cancellation).await?;
            if reply["restored"].as_bool() == Some(true)
                && reply["target_state"].as_str() == Some("replaced")
                && reply["execution"]["status"].as_str() == Some("succeeded")
            {
                return Ok(());
            }
            return Err(ServerOperationError::Uncertain { message: "v8-runner did not confirm the restore".into() });
        }
        let target = self.designer_target(reference)?;
        let args = |authenticated: bool| {
            let mut args = vec!["DESIGNER".into(), "/S".into(), target.clone()];
            if authenticated {
                self.append_infobase_credentials(&mut args);
            }
            self.append_permission_code(&mut args);
            args.extend([
                "/RestoreIB".into(),
                dump.as_str().into(),
                "/DisableStartupMessages".into(),
                "/DisableStartupDialogs".into(),
            ]);
            self.append_designer_output(&mut args);
            args
        };
        let authenticated = self.infobase_credentials.is_some();
        match self
            .restore_command(
                "server-restore",
                reference,
                args(authenticated),
                cancellation.clone(),
            )
            .await
        {
            Ok(_) => Ok(()),
            Err(ServerOperationError::Cancelled) => Err(ServerOperationError::Cancelled),
            Err(uncertain @ ServerOperationError::Uncertain { .. }) => Err(uncertain),
            Err(corrupted @ ServerOperationError::InfobaseCorrupted { .. }) => Err(corrupted),
            Err(primary) if authenticated => self
                .restore_command(
                    "server-restore-unauthenticated",
                    reference,
                    args(false),
                    cancellation,
                )
                .await
                .map(|_| ())
                .map_err(|fallback| match fallback {
                    uncertain @ ServerOperationError::Uncertain { .. } => uncertain,
                    ServerOperationError::InfobaseCorrupted { mut failure } => {
                        failure.diagnostic = format!("authenticated restore failed: {primary}; {}", failure.diagnostic);
                        ServerOperationError::InfobaseCorrupted { failure }
                    },
                    error => ServerOperationError::Failed { message: format!("authenticated restore failed: {primary}; unauthenticated restore failed: {error}") },
                }),
            Err(error) => Err(error),
        }
    }

    async fn dump(
        &self,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let destination =
            self.executor
                .map_path(destination)
                .map_err(|error| ServerOperationError::Failed {
                    message: error.to_string(),
                })?;
        if self.executor.uses_modern_runner() {
            return self.modern_export(reference, destination.as_str(), None, "dt", cancellation).await;
        }
        let mut args = vec![
            "DESIGNER".into(),
            "/S".into(),
            self.designer_target(reference)?,
        ];
        self.append_infobase_credentials(&mut args);
        self.append_permission_code(&mut args);
        args.extend([
            "/DumpIB".into(),
            destination.as_str().into(),
            "/DisableStartupMessages".into(),
            "/DisableStartupDialogs".into(),
        ]);
        self.append_designer_output(&mut args);
        self.command("server-dump", self.designer.clone(), args, cancellation)
            .await
            .map(|_| ())
    }

    async fn export_cf(
        &self,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.export_configuration(reference, destination, None, cancellation)
            .await
    }

    async fn export_cfe(
        &self,
        reference: &str,
        destination: &Path,
        extension: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        self.export_configuration(reference, destination, Some(extension), cancellation)
            .await
    }
}

impl RuntimeServerOperations<'_, '_> {
    async fn modern_export(
        &self,
        reference: &str,
        destination: &str,
        extension: Option<&str>,
        kind: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let (operation, mut args) = if kind == "dt" {
            ("infobase.dump", vec!["infobase".into(), "dump".into()])
        } else {
            ("download", vec!["download".into()])
        };
        if let Some(name) = extension {
            args.extend(["--extension".into(), name.into()]);
        }
        args.extend(["--output".into(), destination.into()]);
        let reply = self.modern_server_command(reference, operation, args, true, cancellation).await?;
        if reply["published"].as_bool() == Some(true)
            && reply["artifact_kind"].as_str() == Some(kind)
            && reply["execution"]["status"].as_str() == Some("succeeded")
            && reply["output"].as_str().is_some_and(|path| {
                crate::runner::normalize_runner_path(path) == crate::runner::normalize_runner_path(destination)
            })
            && extension.is_none_or(|name| reply["subject"]["name"].as_str() == Some(name))
        {
            Ok(())
        } else {
            Err(ServerOperationError::Failed { message: format!("v8-runner {operation} did not confirm the requested output") })
        }
    }

    async fn modern_server_command(
        &self,
        reference: &str,
        operation: &'static str,
        args: Vec<OsString>,
        owned: bool,
        cancellation: CancellationToken,
    ) -> Result<serde_json::Value, ServerOperationError> {
        let failed = |message| ServerOperationError::Failed { message };
        let root = self.executor.run_root().join("steps/v8-prepare/private/server-runner");
        let state = self.executor.map_path(&server_runner_state(&root, &self.server, reference)?)
            .map_err(|error| failed(error.to_string()))?;
        let (server_host, _) = server_host_port(&self.server)?;
        let (cluster_host, _) = server_host_port(&self.cluster_host)?;
        if !cluster_host.eq_ignore_ascii_case(&server_host) {
            return Err(failed(format!("v8-runner cannot use a different cluster_host ({cluster_host}) from the database server ({server_host})")));
        }
        let connection = format!("Srvr={};Ref={}", self.server, reference_name(reference)?);
        let mut infobase = serde_json::json!({"connection": connection, "cluster":{"ras":self.ras_endpoint}});
        if let Some(auth) = &self.cluster_auth {
            infobase["cluster"]["user"] = serde_json::json!(auth.user);
            infobase["cluster"]["password"] = serde_json::json!(auth.password.expose_secret());
        }
        if let Some(credentials) = &self.infobase_credentials {
            if !credentials.user.is_empty() {
                infobase["user"] = serde_json::json!(credentials.user);
            }
            if let Some(password) = &credentials.password {
                infobase["password"] = serde_json::json!(password);
            }
        }
        let mut project = serde_json::json!({
            "format":"DESIGNER", "workPath":"work", "localPath":state.as_str(),
            "providers":{"download":"designer","infobase.dump":"designer","infobase.restore":"designer"}
        });
        apply_runner_platform(&mut project, self.executor, &self.designer).map_err(failed)?;
        let config = crate::runner::managed::ManagedConfig::create(
            &root.join("commands"),
            serde_yaml::to_value(project).map_err(|error| failed(error.to_string()))?,
            serde_yaml::to_value(infobase).map_err(|error| failed(error.to_string()))?,
        ).map_err(failed)?;
        let owner = owned.then(|| crate::runner::managed::maintenance_code(&root)).transpose().map_err(failed)?;
        let mut redactions = self.redactions.clone();
        if let Some(code) = &owner {
            redactions.insert(code.clone());
        }
        let log = self.log.lock().expect("stage log lock").clone();
        let result = config.invoke(self.executor, operation, args, redactions, log, owner, cancellation).await;
        result.map(|reply| reply.data).map_err(|error| {
            use crate::executor::ExecutorError;
            use crate::runner::managed::ManagedError;
            match error {
                ManagedError::Rejected { code, .. } if code == "cancelled" && operation != "infobase.restore" => {
                    ServerOperationError::Cancelled
                }
                ManagedError::Rejected { message, exit_code: Some(exit_code), .. }
                    if operation == "infobase.restore" && message.contains("Информационная база разрушена") => {
                    ServerOperationError::InfobaseCorrupted {
                        failure: crate::infobase::InfobaseCorruption {
                            server: self.server.clone(),
                            reference: reference_name(reference).unwrap_or(reference).to_owned(),
                            operation,
                            exit_code,
                            diagnostic: message,
                        },
                    }
                }
                ManagedError::Rejected { ref state, .. }
                    if operation == "infobase.restore" && state.as_deref() != Some("unchanged") =>
                {
                    ServerOperationError::Uncertain { message: error.to_string() }
                }
                ManagedError::Executor(ExecutorError::Process(ProcessError::Cancelled)) =>
                    ServerOperationError::Cancelled,
                ManagedError::Executor(_) | ManagedError::Receipt { .. }
                    if operation == "infobase.restore" => ServerOperationError::Uncertain { message: error.to_string() },
                _ => failed(error.to_string()),
            }
        })
    }

    async fn modern_session_count(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<usize, ServerOperationError> {
        let reply = self.modern_server_command(reference, "sessions list",
            vec!["sessions".into(), "list".into()], false, cancellation).await?;
        reply["sessions"].as_array().map(Vec::len).ok_or_else(|| ServerOperationError::Failed {
            message: "v8-runner returned no session list".into(),
        })
    }

    async fn modern_session_access(
        &self,
        reference: &str,
        denied: bool,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let (command, args) = if denied {
            ("sessions deny", vec!["sessions".into(), "deny".into(), "--jobs".into()])
        } else {
            ("sessions allow", vec!["sessions".into(), "allow".into()])
        };
        let reply = self.modern_server_command(reference, command, args, true, cancellation).await?;
        if reply["sessions_denied"].as_bool() == Some(denied) {
            Ok(())
        } else {
            Err(ServerOperationError::Failed { message: format!("{command} did not confirm the requested state") })
        }
    }

    async fn export_configuration(
        &self,
        reference: &str,
        destination: &Path,
        extension: Option<&str>,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        let destination =
            self.executor
                .map_path(destination)
                .map_err(|error| ServerOperationError::Failed {
                    message: error.to_string(),
                })?;
        if self.executor.uses_modern_runner() {
            let kind = if extension.is_some() { "cfe" } else { "cf" };
            return self.modern_export(reference, destination.as_str(), extension, kind, cancellation).await;
        }
        let mut args = vec![
            "DESIGNER".into(),
            "/S".into(),
            self.designer_target(reference)?,
        ];
        self.append_infobase_credentials(&mut args);
        self.append_permission_code(&mut args);
        args.extend(["/DumpCfg".into(), destination.as_str().into()]);
        if let Some(extension) = extension {
            args.extend(["-Extension".into(), extension.into()]);
        }
        args.extend([
            "/DisableStartupMessages".into(),
            "/DisableStartupDialogs".into(),
        ]);
        self.append_designer_output(&mut args);
        self.command(
            if extension.is_some() {
                "server-export-cfe"
            } else {
                "server-export-cf"
            },
            self.designer.clone(),
            args,
            cancellation,
        )
        .await
        .map(|_| ())
    }
}

fn host_name() -> String {
    std::env::var("COMPUTERNAME")
        .or_else(|_| std::env::var("HOSTNAME"))
        .unwrap_or_else(|_| "local".to_owned())
}

impl From<CommandOutcome> for StepExecutionOutcome {
    fn from(outcome: CommandOutcome) -> Self {
        match outcome {
            CommandOutcome::Succeeded => Self::Succeeded,
            CommandOutcome::TestFailed => Self::TestFailed,
            CommandOutcome::InfraFailed => Self::InfraFailed,
            CommandOutcome::Cancelled => Self::Cancelled,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::RedactionSet;
    use crate::integrations::{
        NotificationOutcome, PublicationEvidence, ReleasePublication, ReportPublication,
    };
    use sha2::{Digest, Sha256};

    #[tokio::test]
    async fn managed_runner_keeps_the_selected_designer_installation() {
        use crate::config::{HostPolicy, LocalExecutorConfig};
        use crate::executor::{ExecutorLayout, RunnerRequirement};
        let root = tempfile::tempdir().unwrap();
        let selected = root.path().join("1C").join("8.5.1.1522").join("bin");
        let other = root.path().join("1C").join("8.5.1.1621").join("bin");
        for bin in [&selected, &other] {
            std::fs::create_dir_all(bin).unwrap();
            std::fs::write(bin.join("1cv8"), "").unwrap();
        }
        let process = crate::process::SystemProcessPort::new();
        let executor = ExecutorContext::prepare_scoped(
            ExecutorConfig::Local(LocalExecutorConfig { env: BTreeMap::new() }),
            HostPolicy::deny_all(),
            ExecutorLayout {
                project_root: root.path().into(),
                run_root: root.path().into(),
                docker_executable: "unused".into(),
                runner_executable: "unused".into(),
                run_id: "platform-selection".into(),
            },
            &process,
            CancellationToken::new(),
            None,
            RunnerRequirement::NotRequired,
        )
        .await
        .unwrap();
        let mut project = serde_json::json!({"format": "DESIGNER"});
        apply_runner_platform(&mut project, &executor, &selected.join("1cv8")).unwrap();
        assert_eq!(project["tools"]["platform"]["path"], serde_json::json!(selected));
    }

    #[tokio::test]
    async fn migration_platform_errors_reach_stage_log_and_telegram_archive() {
        use crate::config::{
            EnvSource, HostPolicy, LocalExecutorConfig, Selection, load_config, resolve_config,
        };
        use crate::executor::{ExecutorLayout, RunnerRequirement};
        use crate::process::{ProcessPort, ProcessRequest};
        use std::fs;
        struct Env;
        impl EnvSource for Env {
            fn get(&self, _: &str) -> Result<Option<String>, crate::config::EnvError> {
                Ok(None)
            }
            fn clone_box(&self) -> Box<dyn EnvSource> {
                Box::new(Env)
            }
        }
        struct MigrationPort {
            step: PathBuf,
            exit: i32,
        }
        #[async_trait]
        impl ProcessPort for MigrationPort {
            async fn run(
                &self,
                _: ProcessRequest,
                _: CancellationToken,
            ) -> Result<crate::process::ProcessOutput, ProcessError> {
                fs::write(self.step.join("platform.out.log"), "\u{feff}ERROR: несуществующая роль рт_ЧтениеФактическихТрудозатрат; migration-secret\n").unwrap();
                fs::write(
                    self.step.join("platform.stderr.log"),
                    "Ошибка обновления БСП\n",
                )
                .unwrap();
                if self.exit == -1 {
                    return Err(ProcessError::Timeout);
                }
                if self.exit == -2 {
                    return Err(ProcessError::Cancelled);
                }
                Ok(crate::process::ProcessOutput {
                    status: ProcessStatus::Exited(self.exit),
                    stdout: crate::process::CapturedOutput {
                        text: if self.exit == 1 {
                            serde_json::json!({"ok":false,"error":{"message":"external EPF failed migration-secret"}}).to_string()
                        } else { String::new() },
                        truncated: false,
                    },
                    stderr: Default::default(),
                    duration: Duration::ZERO,
                })
            }
        }
        for exit in [0, 1, -1, -2] {
            let temp = tempfile::tempdir().unwrap();
            let primary = temp.path().join("v8project.yaml");
            fs::write(&primary, "basePath: .\n").unwrap();
            let config = temp.path().join("v8ci.yaml");
            fs::write(&config, "version: 2\ninfobase: {type: file}\npipelines: {ci: [v8.prepare, notify.send, v8.cleanup]}\n").unwrap();
            let resolved = resolve_config(
                load_config(&config, &Env).unwrap(),
                Selection::default(),
                &HostPolicy::deny_all(),
            )
            .unwrap();
            let plan = crate::planner::Planner::build(&resolved, "ci").unwrap();
            let redactions =
                RedactionSet::from_secrets([crate::config::SecretString::new("migration-secret")]);
            let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
            store.write_plan(&plan).unwrap();
            store
                .begin_stage_log(&StepId::new("v8.prepare"), 0)
                .unwrap();
            store
                .activate_stage_log(&StepId::new("v8.prepare"))
                .unwrap();
            let log_path = store.root().join("v8_prepare.log");
            let writer =
                crate::stage_log::StageLogWriter::open(log_path.clone(), redactions.clone())
                    .await
                    .unwrap();
            let step = store.root().join("steps/v8-prepare");
            fs::create_dir_all(&step).unwrap();
            let port = MigrationPort {
                step: step.clone(),
                exit,
            };
            let executor = ExecutorContext::prepare_scoped(
                ExecutorConfig::Local(LocalExecutorConfig {
                    env: BTreeMap::new(),
                }),
                HostPolicy::deny_all(),
                ExecutorLayout {
                    project_root: temp.path().into(),
                    run_root: store.root().into(),
                    docker_executable: "unused".into(),
                    runner_executable: "unused".into(),
                    run_id: "migration".into(),
                },
                &port,
                CancellationToken::new(),
                None,
                RunnerRequirement::NotRequired,
            )
            .await
            .unwrap();
            let operations = RuntimePrepareOperations {
                executor: &executor,
                primary,
                step_root: step.clone(),
                assigned: Mutex::new(Some(AssignedInfobase::File {
                    database: step.join("infobase/1Cv8.1CD"),
                })),
                redactions: redactions.clone(),
                project_root: temp.path().into(),
                credentials: AssignedCredentials {
                    user: String::new(),
                    password: None,
                },
                dbms: None,
                runner_timeout: Duration::from_secs(60),
                log: ProcessLogContext {
                    stage_id: "v8.prepare".into(),
                    process_id: "migration".into(),
                    command: "migration".into(),
                    stage: writer.handle(),
                    redactions,
                },
            };
            let outcome = operations
                .migrate(
                    &mut RunStoreAccess::new(&mut store),
                    &[
                        "v8-runner".into(),
                        "--config".into(),
                        "unused".into(),
                        "launch".into(),
                    ],
                    CancellationToken::new(),
                )
                .await;
            if exit == 1 {
                let message = outcome.unwrap_err().to_string();
                assert!(message.contains("external EPF failed"));
                assert!(!message.contains("migration-secret"));
            } else {
                assert_eq!(outcome.unwrap(), match exit {
                    0 => CommandOutcome::Succeeded,
                    -2 => CommandOutcome::Cancelled,
                    _ => CommandOutcome::InfraFailed,
                });
            }
            writer.finish("infra-failed").await.unwrap();
            assert!(!step.join("result.exit").exists());
            let archives = crate::diagnostics::build_diagnostics_archives(
                &temp.path().join("telegram"),
                &[log_path],
                1024 * 1024,
            )
            .unwrap();
            let mut archive = zip::ZipArchive::new(fs::File::open(&archives[0]).unwrap()).unwrap();
            let mut text = String::new();
            std::io::Read::read_to_string(
                &mut archive.by_name("v8_prepare.log").unwrap(),
                &mut text,
            )
            .unwrap();
            assert!(
                text.contains("несуществующая роль рт_ЧтениеФактическихТрудозатрат"),
                "missing primary error: {text}"
            );
            assert!(text.contains("Ошибка обновления БСП"));
            assert!(!text.contains("migration-secret"));
        }
    }

    #[test]
    fn prepare_reservation_failure_uses_observed_evidence() {
        let mut redactions = RedactionSet::default();
        redactions.insert(SecretString::new("secret\nvalue"));
        let local_owner = ReservationError::ForeignOwner {
            path: PathBuf::from("/locks/observed.json"),
            owner: Box::new(ReservationIdentity::Ordinary {
                local_run: crate::continuation::OrdinaryRunIdentity {
                    run_id: "local\nescape\x1bsecret\nvalue".to_owned(),
                    run_root: PathBuf::from("/run"),
                    registry_root: PathBuf::from("/locks"),
                },
            }),
        };
        for (source, expected) in [
            (
                ReservationError::Missing,
                "No reservation was found for this run.",
            ),
            (
                ReservationError::Invalid,
                "Reservation verification failed.",
            ),
            (local_owner, "local run local\\nescape\\u{1b}[REDACTED]"),
        ] {
            let error = RunStoreError::Reservation {
                reference:
                    "Srvr=private.example;Usr=private-user;Ref=checked_base;Pwd=private-password"
                        .to_owned(),
                source,
            };
            let StepExecutionOutcome::InfraFailedWithReason { reason } =
                prepare_reservation_failure("prepare_base", &error, None, &redactions)
            else {
                panic!("expected reservation failure");
            };
            assert_eq!(reason.code, PREPARE_RESERVATION_CODE);
            assert!(reason.message.starts_with("Infobase \"checked_base\""));
            assert!(!reason.message.contains("private-"));
            assert!(!reason.message.contains("private.example"));
            assert!(reason.message.contains(expected), "{}", reason.message);
            assert!(!reason.message.contains("Owner pipeline:"));
            assert_eq!(
                reason
                    .message
                    .contains("Reservation file: /locks/observed.json"),
                matches!(
                    error,
                    RunStoreError::Reservation {
                        source: ReservationError::ForeignOwner { .. },
                        ..
                    }
                ),
            );
        }
    }

    #[tokio::test]
    async fn local_server_probe_resolves_tools_without_runner_identity() {
        use crate::executor::{ExecutorLayout, RunnerRequirement};
        use crate::process::{ProcessPort, ProcessRequest};
        struct AbsolutePort;
        #[async_trait]
        impl ProcessPort for AbsolutePort {
            async fn run(
                &self,
                request: ProcessRequest,
                _: CancellationToken,
            ) -> Result<crate::process::ProcessOutput, ProcessError> {
                assert!(
                    request.executable.is_absolute(),
                    "local tool was not resolved: {:?}",
                    request.executable
                );
                assert_eq!(
                    request.executable.canonicalize().unwrap(),
                    request.executable
                );
                Ok(crate::process::ProcessOutput {
                    status: ProcessStatus::Exited(0),
                    stdout: Default::default(),
                    stderr: Default::default(),
                    duration: Duration::ZERO,
                })
            }
        }
        let temp = tempfile::tempdir().unwrap();
        let port = AbsolutePort;
        let executor = ExecutorContext::prepare_scoped(
            ExecutorConfig::Local(crate::config::LocalExecutorConfig {
                env: BTreeMap::new(),
            }),
            crate::config::HostPolicy::deny_all(),
            ExecutorLayout {
                project_root: temp.path().into(),
                run_root: temp.path().into(),
                docker_executable: "unused-docker".into(),
                runner_executable: "missing-runner".into(),
                run_id: "probe".into(),
            },
            &port,
            CancellationToken::new(),
            None,
            RunnerRequirement::NotRequired,
        )
        .await
        .unwrap();
        assert!(executor.identity().executable.is_none());
        let mut operations = RuntimeServerOperations::new(
            &executor,
            temp.path().into(),
            RedactionSet::default(),
            RuntimeServerConnection {
                server: "host".into(),
                cluster_host: "host".into(),
                ras_port: 1545,
            },
            None,
            None,
            Arc::new(Mutex::new(None)),
        );
        let tool = PathBuf::from(if cfg!(windows) { "cmd.exe" } else { "sh" });
        operations.rac = tool.clone();
        operations
            .rac("probe", vec![], false, CancellationToken::new())
            .await
            .unwrap();
        let mut output = vec![];
        operations.append_designer_output(&mut output);
        assert!(output.is_empty(), "local Designer must not use /dev/stderr");
        let seed = RuntimeSeedOperations {
            executor: &executor,
            designer: tool,
            project_root: temp.path().into(),
            redactions: RedactionSet::default(),
            log: Arc::new(Mutex::new(None)),
        };
        assert!(seed.designer().unwrap().is_absolute());
    }

    #[tokio::test]
    async fn validation_reuses_server_catalog_for_all_assignments() {
        use crate::executor::ExecutorLayout;
        use crate::process::{ProcessPort, ProcessRequest};
        struct CatalogPort(Mutex<Vec<String>>);
        #[async_trait]
        impl ProcessPort for CatalogPort {
            async fn run(
                &self,
                request: ProcessRequest,
                _: CancellationToken,
            ) -> Result<crate::process::ProcessOutput, ProcessError> {
                let args = request
                    .args
                    .iter()
                    .map(|a| a.to_string_lossy())
                    .collect::<Vec<_>>();
                let text = if args.iter().any(|a| a == "version") {
                    include_str!("../tests/fixtures/runner/version-ok.json").to_owned()
                } else if args.iter().any(|a| a == "cluster") {
                    self.0.lock().unwrap().push("clusters".into());
                    "cluster : 11111111-1111-4111-8111-111111111111\nhost : host\nport : 1541\n"
                        .into()
                } else if args.iter().any(|a| a == "infobase") {
                    self.0.lock().unwrap().push("infobases".into());
                    ["prepare", "yaxunit", "va1", "va2"]
                        .iter()
                        .enumerate()
                        .map(|(i, name)| {
                            format!("infobase : 22222222-2222-4222-8222-{i:012}\nname : {name}\n\n")
                        })
                        .collect()
                } else if args.iter().any(|a| a == "image") {
                    "sha256:test-catalog-image".into()
                } else if args.iter().any(|a| a == "ps") {
                    String::new()
                } else {
                    panic!("Unexpected probe: {args:?}")
                };
                Ok(crate::process::ProcessOutput {
                    status: ProcessStatus::Exited(0),
                    stdout: crate::process::CapturedOutput {
                        text,
                        truncated: false,
                    },
                    stderr: Default::default(),
                    duration: Duration::from_millis(1),
                })
            }
        }
        let temp = tempfile::tempdir().unwrap();
        let seed = temp.path().join("seed.dt");
        std::fs::write(&seed, b"seed").unwrap();
        let mut config = crate::config::resolve_config(serde_yaml::from_str(&
            "version: 1\ninfobase:\n  type: server\n  seed: seed.dt\n  server: host\n  user: test\n  password: test\n  dbms: {kind: postgresql, server: pg, user: test, password: test}\n  databases: {prepare: prepare, yaxunit: yaxunit, va: 'va1,va2'}\n  locks: {mode: local, root: locks, timeout: 30s}\npipelines:\n  ci: [v8.prepare, v8.test.yaxunit, v8.test.va, v8.test.va]\n".replace("seed.dt", &format!("'{}'", seed.display()))
        ).unwrap(), crate::config::Selection::default(), &crate::config::HostPolicy::deny_all()).unwrap();
        config.project = temp.path().join("v8project.yaml");
        let port = CatalogPort(Mutex::new(vec![]));
        config.executor = ExecutorConfig::Docker(crate::config::DockerExecutorConfig {
            image: "catalog-test".into(),
            env: BTreeMap::new(),
            extra_hosts: BTreeMap::new(),
            mounts: vec![],
        });
        config.policy.mount_roots.push(temp.path().into());
        let ExecutorConfig::Docker(docker) = &config.executor else {
            panic!("docker")
        };
        let context = ExecutorContext::Docker(
            crate::executor::DockerExecutor::prepare(
                docker.clone(),
                config.policy.clone(),
                ExecutorLayout {
                    project_root: temp.path().into(),
                    run_root: temp.path().into(),
                    docker_executable: temp.path().join("docker.exe"),
                    runner_executable: temp.path().join("runner.exe"),
                    run_id: "validate".into(),
                },
                &port,
                CancellationToken::new(),
            )
            .await
            .unwrap(),
        );
        validate_runtime(&config, &context, CancellationToken::new())
            .await
            .unwrap();
        assert_eq!(*port.0.lock().unwrap(), ["clusters", "infobases"]);
        if let InfobaseConfig::Server(server) = &mut config.infobase {
            server.databases.va = "va1,missing".into();
        }
        assert!(
            validate_runtime(&config, &context, CancellationToken::new())
                .await
                .is_err()
        );
        assert_eq!(
            *port.0.lock().unwrap(),
            ["clusters", "infobases", "clusters", "infobases"]
        );
    }

    #[test]
    fn prepare_workspace_and_snapshot_cancellation_keep_cancelled_outcome() {
        for code in ["prepare.workspace", "prepare.snapshot-config"] {
            assert_eq!(
                prepare_workspace_failure(
                    &RedactionSet::default(),
                    code,
                    crate::executor::ExecutorError::Process(ProcessError::Cancelled)
                ),
                StepExecutionOutcome::Cancelled,
            );
            let result = prepare_workspace_failure(
                &RedactionSet::default(),
                code,
                crate::executor::ExecutorError::PrepareWorkspace("copy failure".into()),
            );
            assert!(
                matches!(result, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == code)
            );
        }
    }

    #[test]
    fn resumed_server_cf_uses_the_durable_barrier_destination() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let persisted = store.root().join("staging/cf/exact/release.cf");
        store
            .begin_server_barrier("Srvr=host;Ref=prepare", &persisted)
            .unwrap();

        assert_eq!(server_cf_staging_path(&store), persisted);
    }

    #[test]
    fn report_does_not_resurrect_old_success_when_latest_attempt_has_no_artifact() {
        use std::fs;
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let source = store.root().join("staging/junit.xml");
        fs::create_dir_all(source.parent().unwrap()).unwrap();
        fs::write(&source, "<testsuite/>").unwrap();
        store
            .publish_artifact(
                &source,
                &ArtifactDestination::new("results/tests/syntax/attempt-1/junit.xml").unwrap(),
            )
            .unwrap();
        store
            .record_attempt(&StepId::new("v8.syntax"), 1, "succeeded", 1)
            .unwrap();
        assert_eq!(restored_store_test_artifacts(&store, &BTreeMap::new()).len(), 1);
        store
            .record_attempt(&StepId::new("v8.syntax"), 2, "infra-failed", 1)
            .unwrap();
        assert!(restored_store_test_artifacts(&store, &BTreeMap::new()).is_empty());
    }

    #[test]
    fn report_drops_artifacts_from_old_attempts_of_renamed_checks() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let source = store.root().join("staging/report");
        std::fs::create_dir_all(source.parent().unwrap()).unwrap();
        std::fs::write(&source, "{}").unwrap();
        let stages = BTreeMap::from([
            ("v8.test.yaxunit".to_owned(), StepId::new("unit")),
            ("v8.test.va.1".to_owned(), StepId::new("smoke")),
        ]);
        for (alias, path) in [
            ("unit", "results/tests/yaxunit/attempt-1/junit.xml"),
            ("smoke", "results/tests/va/v8.test.va.1/attempt-1/old-result.json"),
        ] {
            std::fs::write(&source, "{}").unwrap();
            store.publish_artifact(&source, &ArtifactDestination::new(path).unwrap()).unwrap();
            store.record_attempt(&StepId::new(alias), 1, "test-failed", 1).unwrap();
        }
        assert_eq!(restored_store_test_artifacts(&store, &stages).len(), 2);
        store.record_attempt(&StepId::new("unit"), 2, "infra-failed", 1).unwrap();
        store.record_attempt(&StepId::new("smoke"), 2, "succeeded", 1).unwrap();
        assert!(restored_store_test_artifacts(&store, &stages).is_empty());
    }

    #[test]
    fn allure_excludes_old_attempts_and_diagnostic_files() {
        let paths = [
            "results/tests/syntax/attempt-1/junit.xml",
            "results/tests/syntax/attempt-2/junit.xml",
            "results/tests/yaxunit/attempt-1/junit.xml",
            "results/tests/va/v8.test.va.1/attempt-1/old-result.json",
            "results/tests/va/v8.test.va.1/attempt-3/new-result.json",
            "results/tests/va/v8.test.va.1/attempt-3/attachment.txt",
            "results/tests/va/v8.test.va.2/attempt-1/result.json",
            "results/tests/syntax/attempt-invalid/junit.xml",
            "results/diagnostics/syntax/attempt-2/summary.json",
        ];
        let artifacts = paths
            .iter()
            .map(|path| ArtifactMetadata {
                relative_path: (*path).into(),
                size: 1,
                sha256: "a".repeat(64),
            })
            .collect();
        let selected = restored_test_artifacts(artifacts)
            .into_iter()
            .map(|a| a.relative_path)
            .collect::<Vec<_>>();
        assert_eq!(selected, [paths[1], paths[2], paths[4], paths[5], paths[6]]);
    }

    #[test]
    fn continuation_restores_only_public_test_results() {
        let artifact = |relative_path: &str| ArtifactMetadata {
            relative_path: relative_path.to_owned(),
            size: 1,
            sha256: "a".repeat(64),
        };
        let artifacts = vec![
            artifact("steps/v8-test-yaxunit/attempt-1/effective-connection.json"),
            artifact("results/tests/yaxunit/attempt-1/junit.xml"),
            artifact("steps/v8-test-va/attempt-1/effective-connection.json"),
            artifact("results/tests/va/attempt-1/result.json"),
            artifact("results/tests/va/v8.test.va.1/attempt-2/result.json"),
            artifact("results/tests/va/invalid/attempt-1/result.json"),
            artifact("results/diagnostics/va/v8.test.va.1/attempt-1/errors/same-error.txt"),
        ];

        assert_eq!(
            restored_test_artifacts(artifacts)
                .into_iter()
                .map(|artifact| artifact.relative_path)
                .collect::<Vec<_>>(),
            [
                "results/tests/yaxunit/attempt-1/junit.xml",
                "results/tests/va/attempt-1/result.json",
                "results/tests/va/v8.test.va.1/attempt-2/result.json",
            ]
        );
    }

    #[test]
    fn failed_server_command_reports_redacted_process_output() {
        let redactions = RedactionSet::from_secrets([SecretString::new("hidden-secret")]);
        let output = crate::process::ProcessOutput {
            status: ProcessStatus::Exited(255),
            stdout: crate::process::CapturedOutput::default(),
            stderr: crate::process::CapturedOutput {
                text: "restore rejected: hidden-secret".to_owned(),
                truncated: false,
            },
            duration: Duration::from_millis(1),
        };

        let message = server_command_failure("server-restore", &output, &redactions);

        assert!(message.contains("restore rejected: [REDACTED]"));
        assert!(!message.contains("hidden-secret"));
    }

    #[test]
    fn publication_persistence_registers_typed_result_and_dry_run_evidence() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let evidence = store.root().join("results/evidence/report.json");
        let execution = PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Report(
                ReportPublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "report.json".to_owned(),
                        bytes: b"{\"evidence\":true}".to_vec(),
                    },
                },
            )),
            failure: None,
        };

        assert!(
            !evidence.exists(),
            "adapter DTO must not touch final evidence"
        );

        persist_publication(
            &mut store,
            "report.publish",
            &execution,
            &RedactionSet::default(),
        )
        .unwrap();

        let record: serde_json::Value =
            serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
        for path in [
            "results/publications/report.publish/result.json",
            "results/evidence/report.json",
        ] {
            assert_eq!(
                record["artifacts"][path]["sha256"].as_str().unwrap().len(),
                64
            );
        }
        assert_eq!(
            record["artifacts"]["results/evidence/report.json"]["sha256"],
            format!("{:x}", Sha256::digest(b"{\"evidence\":true}"))
        );
        assert_eq!(std::fs::read(evidence).unwrap(), b"{\"evidence\":true}");
    }

    #[test]
    fn publication_evidence_is_redacted_before_staging_hash_and_final_write() {
        let temp = tempfile::tempdir().unwrap();
        let secret = "evidence-secret";
        let redactions = RedactionSet::from_secrets([crate::config::SecretString::new(secret)]);
        let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
        let execution = PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Report(
                ReportPublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "redacted.json".to_owned(),
                        bytes: format!("{{\"token\":\"{secret}\"}}").into_bytes(),
                    },
                },
            )),
            failure: None,
        };

        persist_publication(&mut store, "report.publish", &execution, &redactions).unwrap();

        let final_bytes =
            std::fs::read(store.root().join("results/evidence/redacted.json")).unwrap();
        assert!(
            !final_bytes
                .windows(secret.len())
                .any(|part| part == secret.as_bytes())
        );
        assert!(String::from_utf8_lossy(&final_bytes).contains("[REDACTED]"));
        let journal = std::fs::read_to_string(store.root().join("run.json")).unwrap();
        assert!(!journal.contains(secret));
        let record: serde_json::Value = serde_json::from_str(&journal).unwrap();
        assert_eq!(
            record["artifacts"]["results/evidence/redacted.json"]["sha256"],
            format!("{:x}", Sha256::digest(&final_bytes))
        );
    }

    #[test]
    fn ambiguous_notification_outcomes_keep_the_durable_intent() {
        assert!(notification_intent_completed(&NotificationOutcome::Sent));
        for outcome in [
            NotificationOutcome::Deadline,
            NotificationOutcome::Cancelled,
        ] {
            assert!(!notification_intent_completed(&outcome));
        }
    }

    #[test]
    fn publication_persistence_hashes_live_shaped_typed_results() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let executions = [
            (
                "report.publish",
                crate::steps::publish::PublishOutcome::Report(ReportPublication::Published {
                    project_id: "project".into(),
                    report_url: "https://reports.example/run/1".into(),
                    files: vec!["result.json".into()],
                    emailable: crate::integrations::EmailableReport::Available {
                        bytes: b"<html>exact report</html>".to_vec(),
                        artifact: None,
                    },
                }),
            ),
            (
                "release.publish",
                crate::steps::publish::PublishOutcome::Release(ReleasePublication::Published {
                    release_id: "release-1".into(),
                    uploaded: true,
                    retention: Default::default(),
                }),
            ),
            (
                "notify.send",
                crate::steps::publish::PublishOutcome::Notify(NotificationOutcome::Sent),
            ),
        ];
        for (step, publication) in executions {
            persist_publication(
                &mut store,
                step,
                &PublishExecution {
                    command: CommandOutcome::Succeeded,
                    publication: Some(publication),
                    failure: None,
                },
                &RedactionSet::default(),
            )
            .unwrap();
        }

        let record: serde_json::Value =
            serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
        for step in ["report.publish", "release.publish", "notify.send"] {
            let path = format!("results/publications/{step}/result.json");
            let bytes = std::fs::read(store.root().join(&path)).unwrap();
            assert_eq!(
                record["artifacts"][&path]["sha256"],
                format!("{:x}", Sha256::digest(bytes))
            );
        }
        let html_path = "results/publications/report.publish/report.html";
        assert_eq!(
            std::fs::read(store.root().join(html_path)).unwrap(),
            b"<html>exact report</html>"
        );
        assert_eq!(
            record["artifacts"][html_path]["sha256"],
            format!("{:x}", Sha256::digest(b"<html>exact report</html>"))
        );
        let result = std::fs::read_to_string(
            store
                .root()
                .join("results/publications/report.publish/result.json"),
        )
        .unwrap();
        assert!(result.contains(html_path));
        assert!(!result.contains("exact report"));
    }

    #[test]
    fn unavailable_emailable_report_creates_no_html_artifact() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let execution = PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Report(
                ReportPublication::Published {
                    project_id: "project".into(),
                    report_url: "https://reports.example/run/1".into(),
                    files: vec![],
                    emailable: crate::integrations::EmailableReport::Unavailable {
                        reason: crate::integrations::EmailableUnavailableReason::ContentType,
                    },
                },
            )),
            failure: None,
        };

        persist_publication(
            &mut store,
            "report.publish",
            &execution,
            &RedactionSet::default(),
        )
        .unwrap();

        let html_path = "results/publications/report.publish/report.html";
        assert!(!store.root().join(html_path).exists());
        let record: serde_json::Value =
            serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
        assert!(record["artifacts"].get(html_path).is_none());
        let result = std::fs::read_to_string(
            store
                .root()
                .join("results/publications/report.publish/result.json"),
        )
        .unwrap();
        assert!(result.contains("content-type"));
        assert!(!result.contains("report.html"));
    }

    #[test]
    fn emailable_registration_failure_writes_no_result_path() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let outside = temp.path().join("outside-html");
        std::fs::create_dir(&outside).unwrap();
        let publications = store.root().join("results/publications");
        std::fs::create_dir_all(&publications).unwrap();
        create_directory_link(&outside, &publications.join("report.publish"));
        let execution = PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Report(
                ReportPublication::Published {
                    project_id: "project".into(),
                    report_url: "https://reports.example/run/1".into(),
                    files: vec![],
                    emailable: crate::integrations::EmailableReport::Available {
                        bytes: b"<html>private</html>".to_vec(),
                        artifact: None,
                    },
                },
            )),
            failure: None,
        };

        assert!(
            persist_publication(
                &mut store,
                "report.publish",
                &execution,
                &RedactionSet::default(),
            )
            .is_err()
        );
        assert!(!outside.join("report.html").exists());
        assert!(!outside.join("result.json").exists());
    }

    #[test]
    fn publication_evidence_rejects_reparse_destination_without_touching_target() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let outside = temp.path().join("outside");
        std::fs::create_dir(&outside).unwrap();
        let results = store.root().join("results");
        std::fs::create_dir_all(&results).unwrap();
        create_directory_link(&outside, &results.join("evidence"));
        let execution = PublishExecution {
            command: CommandOutcome::Succeeded,
            publication: Some(crate::steps::publish::PublishOutcome::Report(
                ReportPublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "allure-dry-run.json".to_owned(),
                        bytes: b"private evidence".to_vec(),
                    },
                },
            )),
            failure: None,
        };

        assert!(
            persist_publication(
                &mut store,
                "report.publish",
                &execution,
                &RedactionSet::default(),
            )
            .is_err()
        );
        assert!(!outside.join("allure-dry-run.json").exists());
        let record: serde_json::Value =
            serde_json::from_slice(&std::fs::read(store.root().join("run.json")).unwrap()).unwrap();
        assert!(record["artifacts"].as_object().unwrap().is_empty());
    }

    #[test]
    fn exec_mapping_keeps_a_redacted_typed_failure_reason() {
        let redactions =
            RedactionSet::from_secrets([crate::config::SecretString::new("exec-secret")]);
        let outcome = map_command(
            Err::<CommandOutcome, _>(crate::steps::exec::ExecError::DeniedPath(PathBuf::from(
                "exec-secret/tool",
            ))),
            &redactions,
            "exec.failed",
        );

        let StepExecutionOutcome::InfraFailedWithReason { reason } = outcome else {
            panic!("typed infrastructure outcome")
        };
        assert_eq!(reason.code, "exec.failed");
        assert!(reason.message.contains("[REDACTED]"));
        assert!(!reason.message.contains("exec-secret"));
    }

    #[cfg(unix)]
    fn create_directory_link(target: &Path, link: &Path) {
        std::os::unix::fs::symlink(target, link).unwrap();
    }

    #[cfg(windows)]
    fn create_directory_link(target: &Path, link: &Path) {
        let status = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .status()
            .unwrap();
        assert!(status.success());
    }
}

#[derive(Debug, Error)]
pub(crate) enum CompositionError {
    #[error("server composition failed: {0}")]
    Server(String),
    #[error("{variable} executable is invalid: {source}")]
    Executable {
        variable: &'static str,
        #[source]
        source: ProcessError,
    },
}

#[cfg(test)]
mod va_block_tests {
    use super::*;
    use crate::executor::{DockerExecutor, ExecutorLayout, LocalExecutor};
    use crate::infobase::{FileInfobase, ResourceLease};
    use crate::process::{CapturedOutput, ProcessOutput, ProcessPort, ProcessRequest};
    use crate::scheduler::VaBlockStage;
    use std::fs;

    struct OverlappingRunner {
        barrier: tokio::sync::Barrier,
        invocations: Mutex<Vec<(String, String)>>,
        mode: u8,
        run_root: PathBuf,
        containers: Mutex<BTreeMap<String, (String, String)>>,
        container_counter: std::sync::atomic::AtomicUsize,
        seen_names: Mutex<Vec<String>>,
        cleaned: std::sync::atomic::AtomicUsize,
    }
    #[async_trait]
    impl ProcessPort for OverlappingRunner {
        async fn run(
            &self,
            request: ProcessRequest,
            cancellation: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            let mut args = request
                .args
                .iter()
                .map(|arg| arg.to_string_lossy().to_string())
                .collect::<Vec<_>>();
            if args.first().is_some_and(|arg| arg == "--config") {
                args.drain(..2);
            }
            let control_output = match args.first().map(String::as_str) {
                Some("image") => Some("sha256:test-worker-image".to_owned()),
                Some("ps") => {
                    let filter =
                        args[args.iter().position(|arg| arg == "--filter").unwrap() + 1].as_str();
                    Some(
                        self.containers
                            .lock()
                            .unwrap()
                            .iter()
                            .filter(|(id, (name, _))| {
                                filter == format!("id={id}") || filter == format!("name=^/{name}$")
                            })
                            .map(|(id, _)| id.clone())
                            .collect::<Vec<_>>()
                            .join("\n"),
                    )
                }
                Some("inspect") => {
                    let id = args.last().unwrap();
                    let containers = self.containers.lock().unwrap();
                    Some(format!("{id}|overlap|{}", containers[id].1))
                }
                Some("rm") => {
                    if self.mode != 8 {
                        self.containers.lock().unwrap().remove(args.last().unwrap());
                    }
                    Some(String::new())
                }
                _ => None,
            };
            if self.mode == 8 && args.first().is_some_and(|arg| arg == "rm") {
                return Ok(ProcessOutput {
                    status: ProcessStatus::Exited(1),
                    stdout: CapturedOutput::default(),
                    stderr: CapturedOutput::default(),
                    duration: Duration::from_millis(1),
                });
            }
            if let Some(text) = control_output {
                return Ok(ProcessOutput {
                    status: ProcessStatus::Exited(0),
                    stdout: CapturedOutput {
                        text,
                        truncated: false,
                    },
                    stderr: CapturedOutput::default(),
                    duration: Duration::from_millis(1),
                });
            }
            let stdout = if request.args.iter().any(|arg| arg == "version") {
                include_str!("../tests/fixtures/runner/version-ok.json")
            } else {
                let position = request
                    .args
                    .iter()
                    .rposition(|arg| arg == "--config")
                    .expect("effective config argument");
                let mapped_config = request.args[position + 1].to_string_lossy();
                let config_path = if let Some(relative) = mapped_config.strip_prefix("/v8-ci-run") {
                    self.run_root.join(relative.trim_start_matches(['/', '\\']))
                } else {
                    PathBuf::from(&request.args[position + 1])
                };
                let container_id = if args.first().is_some_and(|arg| arg == "run") {
                    let name =
                        args[args.iter().position(|arg| arg == "--name").unwrap() + 1].clone();
                    let step = args
                        .iter()
                        .find_map(|arg| arg.strip_prefix("v8-ci.step="))
                        .unwrap()
                        .to_owned();
                    let id = format!(
                        "{:064x}",
                        self.container_counter
                            .fetch_add(1, std::sync::atomic::Ordering::SeqCst)
                            + 1
                    );
                    let mut containers = self.containers.lock().unwrap();
                    assert!(
                        !containers.values().any(|(existing, _)| existing == &name),
                        "duplicate container name"
                    );
                    self.seen_names.lock().unwrap().push(name.clone());
                    containers.insert(id.clone(), (name, step));
                    Some(id)
                } else {
                    None
                };
                let config: serde_yaml::Value = serde_yaml::from_slice(
                    &fs::read(config_path.parent().unwrap().join("v8project.local.yaml"))
                        .unwrap_or_else(|error| {
                            panic!("mapped={mapped_config}; host={config_path:?}; {error}")
                        }),
                )
                .unwrap();
                self.invocations.lock().unwrap().push((
                    config_path.to_string_lossy().to_string(),
                    config["infobases"]["origin"]["connection"]
                        .as_str()
                        .unwrap()
                        .to_owned(),
                ));
                let private = config_path.parent().unwrap();
                let output = private.join("build/out/allure/bdd");
                fs::create_dir_all(&output).unwrap();
                fs::write(output.join("shared-result.json"), b"{}").unwrap();
                if matches!(self.mode, 12 | 14) {
                    let errors = private.join("build/out/errors");
                    fs::create_dir_all(&errors).unwrap();
                    fs::write(errors.join("same-error.txt"), b"diagnostic").unwrap();
                }
                if self.mode == 14 {
                    let screenshots = private.join("build/out/screenshots");
                    fs::create_dir_all(&screenshots).unwrap();
                    fs::write(screenshots.join("same.png"), b"\x89PNG\r\n\x1a\nimage").unwrap();
                    fs::write(screenshots.join("second.png"), b"\x89PNG\r\n\x1a\nsecond").unwrap();
                    fs::write(screenshots.join("unrelated.png"), b"\x89PNG\r\n\x1a\nunrelated").unwrap();
                    let large = screenshots.join("large.png");
                    fs::write(&large, b"\x89PNG\r\n\x1a\n").unwrap();
                    fs::OpenOptions::new().write(true).open(large).unwrap()
                        .set_len(crate::va_diagnostics::ZIP_LIMIT + 1).unwrap();
                    let error = serde_json::json!({
                        "ИмяСценария": "Проведение заявки",
                        "ИмяШага": "Когда я провожу заявку",
                        "НомерСтрокиВФиче": 212,
                        "ТекстОшибки": "Форма недоступна",
                        "ОписаниеОшибкиПодробно": "Стек исключения",
                        "МассивСкриншотов": [
                            {"ИмяФайла": "/v8-ci-run/private/screenshots/same.png"},
                            {"ИмяФайла": "/v8-ci-run/private/screenshots/second.png"},
                            {"ИмяФайла": "/v8-ci-run/private/screenshots/large.png"}
                        ]
                    });
                    fs::write(private.join("build/out/errors/Error_1.json"), error.to_string()).unwrap();
                    let runner_output = private.join("runner-work/temp/all/runs/01");
                    fs::create_dir_all(&runner_output).unwrap();
                    fs::write(runner_output.join("runner.log"), concat!(
                        "Фича: /workspace/features/Создание заявки.feature\n",
                        "ИмяСценария: Проведение заявки\n",
                        "НомерСтрокиФичи: 212\n",
                        "ПолныйПутьКФиче: /workspace/features/Создание заявки.feature\n",
                    )).unwrap();
                }
                let initial = config_path.to_string_lossy().contains("attempt-1");
                if initial && self.mode != 7 {
                    tokio::time::timeout(Duration::from_secs(3), self.barrier.wait())
                        .await
                        .expect("production workers must overlap");
                }
                let first = config_path.to_string_lossy().contains("v8.test.va.1");
                let effective: serde_yaml::Value =
                    serde_yaml::from_slice(&fs::read(&config_path).unwrap()).unwrap();
                assert_eq!(
                    effective["tests"]["va"]["profiles"]["default"]["filter_tags"][0].as_str(),
                    Some(if first { "first" } else { "second" })
                );
                if self.mode == 13 && !first {
                    let observed = tokio::time::timeout(Duration::from_secs(2), async {
                        loop {
                            let record: serde_json::Value = serde_json::from_slice(
                                &fs::read(self.run_root.join("run.json")).unwrap(),
                            )
                            .unwrap();
                            if record["states"]["v8.test.va.1"]["state"] == "succeeded" {
                                assert_eq!(record["states"]["v8.test.va.2"]["state"], "running");
                                assert_eq!(
                                    record["stage_logs"]["v8.test.va.1"]["lifecycle"],
                                    "completed"
                                );
                                break;
                            }
                            tokio::time::sleep(Duration::from_millis(10)).await;
                        }
                    })
                    .await;
                    assert!(
                        observed.is_ok(),
                        "completed sibling stays running until the whole block ends"
                    );
                }
                if self.mode == 2 && first
                    || self.mode == 3
                    || matches!(self.mode, 5 | 8) && first && initial
                {
                    cancellation.cancelled().await;
                    tokio::time::sleep(Duration::from_millis(20)).await;
                    self.cleaned
                        .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    return Err(ProcessError::Cancelled);
                }
                if let Some(id) = container_id {
                    self.containers.lock().unwrap().remove(&id);
                }
                if self.mode == 1 && first || matches!(self.mode, 4 | 6) && first && initial {
                    "invalid runner envelope"
                } else {
                    include_str!("../tests/fixtures/runner/test-ok.json")
                }
            };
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
    }

    #[tokio::test]
    async fn production_va_completed_group_is_persisted_before_sibling_finishes() {
        run_workers(13).await;
    }
    #[tokio::test]
    async fn production_va_diagnostics_do_not_break_allure_publication() {
        run_workers(12).await;
    }
    #[tokio::test]
    async fn production_va_screenshots_reach_notification_zip_from_two_groups() {
        run_workers(14).await;
    }
    #[tokio::test]
    async fn production_va_workers_overlap_and_merge_isolated_artifacts() {
        run_workers(0).await;
    }
    #[tokio::test]
    async fn production_va_failure_keeps_sibling_results() {
        run_workers(1).await;
    }
    #[tokio::test]
    async fn production_va_timeout_waits_for_cleanup_and_keeps_sibling_results() {
        run_workers(2).await;
    }
    #[tokio::test]
    async fn production_va_global_cancellation_waits_for_each_worker_cleanup() {
        run_workers(3).await;
    }

    #[tokio::test]
    async fn production_va_retries_only_failed_group_on_fresh_database() {
        run_workers(4).await;
    }
    #[tokio::test]
    async fn production_va_timeout_retries_after_cleanup() {
        run_workers(5).await;
    }
    #[tokio::test]
    async fn production_va_retry_is_blocked_by_uncleared_group_barrier() {
        run_workers(6).await;
    }

    #[tokio::test]
    async fn production_va_local_groups_execute_in_pipeline_order() {
        run_workers(7).await;
    }

    #[tokio::test]
    async fn production_va_uncertain_container_cleanup_blocks_retry_only_for_its_group() {
        run_workers(8).await;
    }

    #[tokio::test]
    async fn production_va_block_does_not_start_after_unsafe_prepare_failure() {
        run_workers(11).await;
    }

    async fn run_workers(mode: u8) {
        let temp = tempfile::tempdir().unwrap();
        let project = temp.path().join("project");
        fs::create_dir_all(&project).unwrap();
        let primary = project.join("v8project.yaml");
        fs::write(&primary, "basePath: .\nworkPath: build\ninfobase: {connection: old}\ntests:\n  va:\n    params_path: VAParams.json\n").unwrap();
        let parameters = if mode == 14 {
            r#"{"КаталогВыгрузкиСкриншотов":"./screenshots","ИмяКаталогаЛогОшибок":"./errors"}"#
        } else {
            "{}"
        };
        fs::write(project.join("VAParams.json"), parameters).unwrap();
        let seed = project.join("seed.1CD");
        std::fs::write(&seed, b"seed").unwrap();
        let yaml = format!(
            "version: 1\ninfobase: {{ type: file, seed: '{}' }}\npipelines:\n  ci:\n    - v8.prepare\n    - {{ step: v8.test.va, tag: first }}\n    - {{ step: v8.test.va, tag: second }}\n    - report.publish\n",
            seed.display()
        );
        let yaml = if mode == 14 { format!("{yaml}    - notify.send\n") } else { yaml };
        let mut config = crate::config::resolve_config(
            serde_yaml::from_str(&yaml).unwrap(),
            crate::config::Selection::default(),
            &crate::config::HostPolicy::deny_all(),
        )
        .unwrap();
        config.project = primary;
        if mode == 14 {
            config.telegram = Some(crate::config::TelegramConfig {
                api_url: "http://127.0.0.1:1".parse().unwrap(),
                chat_id: "1".into(),
                token: crate::config::SecretString::new("test-token"),
                request_timeout: Duration::from_secs(2),
                publish_mode: crate::config::PublishMode::DryRun,
            });
        }
        if mode != 7 {
            config.executor = ExecutorConfig::Docker(crate::config::DockerExecutorConfig {
                image: "worker-test-image".to_owned(),
                env: BTreeMap::new(),
                extra_hosts: BTreeMap::new(),
                mounts: vec![],
            });
        }
        if matches!(mode, 2 | 5 | 8)
            && let crate::config::StepSpec::BuiltIn { timeout, .. } =
                &mut config.pipelines.get_mut("ci").unwrap().steps[1]
        {
            *timeout = Some(Duration::from_millis(150));
        }
        if matches!(mode, 4 | 5 | 6 | 8)
            && let crate::config::StepSpec::BuiltIn { retry, .. } =
                &mut config.pipelines.get_mut("ci").unwrap().steps[1]
        {
            *retry = 1;
        }
        let plan = crate::planner::Planner::build(&config, "ci").unwrap();
        let mut store = RunStore::create(temp.path(), config.redactions.clone()).unwrap();
        store.write_plan(&plan).unwrap();
        if mode == 11 {
            let prepare = StepId::new("v8.prepare");
            store
                .transition(&prepare, crate::domain::StepState::Ready)
                .unwrap();
            store
                .transition(&prepare, crate::domain::StepState::Running)
                .unwrap();
            store
                .transition(&prepare, crate::domain::StepState::InfraFailed)
                .unwrap();
        }
        if mode == 6 {
            let marker = store.root().join("staging/cf/v8.test.va.1/barrier.cf");
            store
                .begin_group_server_barrier("v8.test.va.1", "Srvr=host;Ref=first", &marker)
                .unwrap();
        }
        let prepared = store.root().join("prepared/1Cv8.1CD");
        fs::create_dir_all(prepared.parent().unwrap()).unwrap();
        store
            .allocate_file_infobase(DatabasePayloadKind::PreparedOneCd, &prepared)
            .unwrap();
        fs::write(&prepared, b"prepared").unwrap();
        let port = OverlappingRunner {
            barrier: tokio::sync::Barrier::new(2),
            invocations: Mutex::new(vec![]),
            mode,
            run_root: store.root().to_owned(),
            containers: Mutex::new(BTreeMap::new()),
            container_counter: std::sync::atomic::AtomicUsize::new(0),
            seen_names: Mutex::new(Vec::new()),
            cleaned: std::sync::atomic::AtomicUsize::new(0),
        };
        let layout = ExecutorLayout {
            project_root: project.clone(),
            run_root: store.root().to_owned(),
            run_id: "overlap".into(),
            runner_executable: temp.path().join("runner.exe"),
            docker_executable: temp.path().join("docker.exe"),
        };
        let mut policy = config.policy.clone();
        policy.mount_roots.push(project);
        let context = match &config.executor {
            ExecutorConfig::Local(local) => ExecutorContext::Local(
                LocalExecutor::prepare(
                    local.clone(),
                    policy,
                    layout,
                    &port,
                    CancellationToken::new(),
                )
                .await
                .unwrap(),
            ),
            ExecutorConfig::Docker(docker) => ExecutorContext::Docker(
                DockerExecutor::prepare(
                    docker.clone(),
                    policy,
                    layout,
                    &port,
                    CancellationToken::new(),
                )
                .await
                .unwrap(),
            ),
        };
        let mut executor = PipelineStepExecutor::new(&config, &context, "overlap".into()).unwrap();
        executor.prepared = Some(PreparedInfobase::File(FileInfobase::new(
            prepared,
            ResourceLease::new(vec![]),
        )));
        if mode == 13 {
            let prepare = StepId::new("v8.prepare");
            store
                .transition(&prepare, crate::domain::StepState::Ready)
                .unwrap();
            store
                .transition(&prepare, crate::domain::StepState::Running)
                .unwrap();
            store
                .transition(&prepare, crate::domain::StepState::Succeeded)
                .unwrap();
            let prefix = plan.prefix_through(&StepId::new("v8.test.va")).unwrap();
            let summary = crate::scheduler::Scheduler::new(&mut store, CancellationToken::new())
                .run_serial_prefix(&plan, &prefix, &mut executor)
                .await
                .unwrap();
            assert_eq!(
                summary.outcome(&StepId::new("v8.test.va.1")),
                Some(&StepExecutionOutcome::Succeeded)
            );
            assert_eq!(
                summary.outcome(&StepId::new("v8.test.va.2")),
                Some(&StepExecutionOutcome::Succeeded)
            );
            assert!(summary.outcome(&StepId::new("report.publish")).is_none());
            return;
        }
        let mut writers = vec![];
        let mut stages = vec![];
        for node in plan.nodes().iter().filter(|node| node.va_group().is_some()) {
            let writer = crate::stage_log::StageLogWriter::open(
                store.root().join(format!("{}.log", node.id().as_str())),
                config.redactions.clone(),
            )
            .await
            .unwrap();
            stages.push(VaBlockStage {
                completion: None,
                node: node.clone(),
                progress: None,
                context: StageExecutionContext {
                    attempt: 1,
                    log: writer.handle(),
                },
            });
            writers.push(writer);
        }
        let cancellation = CancellationToken::new();
        if mode == 3 {
            let token = cancellation.clone();
            tokio::spawn(async move {
                tokio::time::sleep(Duration::from_millis(150)).await;
                token.cancel();
            });
        }
        let outcomes = executor
            .execute_va_block(&mut store, stages, cancellation)
            .await;
        assert_eq!(outcomes.len(), 2);
        if mode == 11 {
            assert!(
                outcomes
                    .iter()
                    .all(|(_, outcome)| matches!(outcome, StepExecutionOutcome::Skipped { .. }))
            );
            assert!(port.invocations.lock().unwrap().is_empty());
            for writer in writers {
                writer.finish("skipped").await.unwrap();
            }
            return;
        }
        assert_eq!(
            port.containers.lock().unwrap().len(),
            if mode == 8 { 1 } else { 0 }
        );
        if mode == 0 {
            let record: serde_json::Value =
                serde_json::from_slice(&fs::read(store.root().join("run.json")).unwrap()).unwrap();
            let mut names = Vec::new();
            for group in ["v8.test.va.1", "v8.test.va.2"] {
                let attempt = &record["va_group_executions"][group][0];
                assert_eq!(attempt["attempt"], 1);
                assert!(attempt["database"].as_str().unwrap().contains(group));
                names.push(attempt["container"].as_str().unwrap().to_owned());
            }
            names.sort();
            let mut actual = port.seen_names.lock().unwrap().clone();
            actual.sort();
            assert_eq!(names, actual, "history must store the actual Docker names");
        }
        let first = &outcomes
            .iter()
            .find(|(id, _)| id.as_str() == "v8.test.va.1")
            .unwrap()
            .1;
        let second = &outcomes
            .iter()
            .find(|(id, _)| id.as_str() == "v8.test.va.2")
            .unwrap()
            .1;
        if mode == 3 {
            assert_eq!(*first, StepExecutionOutcome::Cancelled);
            assert_eq!(*second, StepExecutionOutcome::Cancelled);
            assert_eq!(port.cleaned.load(std::sync::atomic::Ordering::SeqCst), 2);
        } else {
            assert_eq!(*second, StepExecutionOutcome::Succeeded);
            if matches!(mode, 0 | 4 | 5 | 7 | 12 | 14) {
                assert_eq!(*first, StepExecutionOutcome::Succeeded);
            } else {
                assert!(
                    matches!(
                        first,
                        StepExecutionOutcome::InfraFailed
                            | StepExecutionOutcome::InfraFailedWithReason { .. }
                    ),
                    "{outcomes:?}"
                );
            }
            if matches!(mode, 6 | 8) {
                assert!(
                    matches!(first, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "retry.quiescence")
                );
            }
            if mode == 2 {
                assert!(
                    matches!(first, StepExecutionOutcome::InfraFailedWithReason { reason } if reason.code == "va.timeout")
                );
                assert_eq!(port.cleaned.load(std::sync::atomic::Ordering::SeqCst), 1);
            }
        }
        let run: serde_json::Value =
            serde_json::from_slice(&fs::read(store.root().join("run.json")).unwrap()).unwrap();
        for id in ["v8.test.va.1", "v8.test.va.2"] {
            assert_eq!(
                run["attempt_history"][id].as_array().unwrap().len(),
                if matches!(mode, 4 | 5) && id == "v8.test.va.1" {
                    2
                } else {
                    1
                }
            );
        }
        if mode == 12 {
            let candidates = executor
                .test_artifacts
                .iter()
                .map(|a| store.root().join(&a.relative_path))
                .collect::<Vec<_>>();
            let collected =
                crate::integrations::allure::collect_result_files(store.root(), &candidates);
            assert!(
                collected.is_ok(),
                "publication rejected diagnostics: {collected:?}"
            );
            assert_eq!(collected.unwrap().len(), 2);
            assert_eq!(
                store
                    .artifact_metadata_with_prefix("results/diagnostics/")
                    .len(),
                2
            );
        }
        assert_eq!(executor.materialized.len(), 2);
        assert_eq!(
            executor.test_artifacts.len(),
            if matches!(mode, 4 | 5) { 3 } else { 2 }
        );
        for (id, outcome) in &outcomes {
            store
                .transition(id, crate::domain::StepState::Ready)
                .unwrap();
            store
                .transition(id, crate::domain::StepState::Running)
                .unwrap();
            let state = match outcome {
                StepExecutionOutcome::Succeeded => crate::domain::StepState::Succeeded,
                StepExecutionOutcome::Cancelled => crate::domain::StepState::Cancelled {
                    reason: crate::domain::StateReason::new(
                        crate::domain::ReasonCode::Policy,
                        "user cancelled",
                    ),
                },
                StepExecutionOutcome::TestFailed => crate::domain::StepState::TestFailed,
                _ => crate::domain::StepState::InfraFailed,
            };
            store.transition(id, state).unwrap();
        }
        if mode == 14 {
            let stage = StepId::new("notify.send");
            let staging = store.root().join(crate::va_diagnostics::STAGING);
            for group in ["v8.test.va.1", "v8.test.va.2"] {
                let attempt = staging.join(group).join("attempt-1");
                assert!(attempt.join("omitted.json").is_file());
                assert_eq!(fs::read_dir(attempt.join("screenshots")).unwrap().count(), 2);
            }
            let outcome = executor.notify(&mut store, &stage, CancellationToken::new()).await;
            assert_eq!(outcome, StepExecutionOutcome::Succeeded);
            assert!(!store.root().join(crate::va_diagnostics::STAGING).exists());
            let parent = store.root().join("staging/notifications");
            let folder = fs::read_dir(&parent).unwrap().next().unwrap().unwrap().path();
            let artifact = folder.join("diagnostics.zip");
            let mut archive = zip::ZipArchive::new(fs::File::open(&artifact).unwrap()).unwrap();
            for group in ["va-1", "va-2"] {
                for index in 1..=2 {
                    let name = format!("screenshots/{group}/СозданиеЗаявки_212_ПроведениеЗаявки_{index:02}.png");
                    assert!(archive.by_name(&name).is_ok(), "{name}");
                }
                let markdown = std::io::read_to_string(
                    archive.by_name(&format!("screenshots/{group}/errors.md")).unwrap()
                ).unwrap();
                assert!(markdown.contains("Форма недоступна"));
                assert!(markdown.contains("Стек исключения"));
                assert!(markdown.contains("Скриншот 3 — превышает лимит ZIP."));
                assert!(!markdown.contains("unrelated.png"));
            }
            assert_eq!(archive.file_names().filter(|name| name.ends_with(".png")).count(), 4);
            assert!(!store.root().join("steps/v8.test.va.1/attempt-1/private").exists());
            drop(archive);
            let bundle_id = uuid::Uuid::parse_str(folder.file_name().unwrap().to_str().unwrap()).unwrap();
            let manifest = vec![notification_manifest_entry(&artifact).unwrap()];
            assert_eq!(reopen_notification_bundle(&parent, Some(bundle_id), &manifest, None).unwrap().1.len(), 1);
            fs::write(artifact, b"modified").unwrap();
            assert!(reopen_notification_bundle(&parent, Some(bundle_id), &manifest, None).is_err());
        }
        let barrier = plan
            .nodes()
            .iter()
            .find(|node| node.id().as_str() == "v8.test.va.barrier")
            .unwrap();
        let barrier_writer = crate::stage_log::StageLogWriter::open(
            store.root().join("barrier-test.log"),
            config.redactions.clone(),
        )
        .await
        .unwrap();
        let joined = executor
            .execute(
                &mut store,
                barrier,
                StageExecutionContext {
                    attempt: 1,
                    log: barrier_writer.handle(),
                },
                CancellationToken::new(),
            )
            .await;
        let state = if matches!(mode, 3 | 6 | 8) {
            assert!(matches!(joined, StepExecutionOutcome::Skipped { .. }));
            crate::domain::StepState::Skipped {
                reason: crate::domain::StateReason::new(
                    crate::domain::ReasonCode::Policy,
                    "unsafe VA block",
                ),
            }
        } else if matches!(mode, 1 | 2) {
            assert!(matches!(
                joined,
                StepExecutionOutcome::InfraFailedWithReason { .. }
            ));
            crate::domain::StepState::InfraFailed
        } else {
            assert_eq!(joined, StepExecutionOutcome::Succeeded);
            crate::domain::StepState::Succeeded
        };
        store
            .transition(barrier.id(), crate::domain::StepState::Ready)
            .unwrap();
        store
            .transition(barrier.id(), crate::domain::StepState::Running)
            .unwrap();
        store.transition(barrier.id(), state).unwrap();
        barrier_writer.finish("finished").await.unwrap();
        let report = plan
            .nodes()
            .iter()
            .find(|node| node.id().as_str() == "report.publish")
            .unwrap();
        let report_writer = crate::stage_log::StageLogWriter::open(
            store.root().join("report-test.log"),
            config.redactions.clone(),
        )
        .await
        .unwrap();
        let published = executor
            .execute(
                &mut store,
                report,
                StageExecutionContext {
                    attempt: 1,
                    log: report_writer.handle(),
                },
                CancellationToken::new(),
            )
            .await;
        if matches!(mode, 3 | 6 | 8) {
            assert!(matches!(published, StepExecutionOutcome::Skipped { .. }));
        } else {
            assert_eq!(
                published,
                StepExecutionOutcome::Succeeded,
                "safe group failure must permit report publication"
            );
        }
        report_writer.finish("finished").await.unwrap();
        {
            let invocations = port.invocations.lock().unwrap();
            assert_eq!(invocations.len(), if matches!(mode, 4 | 5) { 3 } else { 2 });
            if mode == 7 {
                assert!(invocations[0].0.contains("v8.test.va.1"));
                assert!(invocations[1].0.contains("v8.test.va.2"));
            }
            assert_ne!(invocations[0].0, invocations[1].0);
            assert_ne!(invocations[0].1, invocations[1].1);
        }
        for writer in writers {
            writer.finish("succeeded").await.unwrap();
        }
        for id in ["v8.test.va.1", "v8.test.va.2"] {
            let text = fs::read_to_string(store.root().join(format!("{id}.log"))).unwrap();
            let attempts = run["attempt_history"][id].as_array().unwrap().len();
            assert_eq!(text.matches("[ПОПЫТКА] Начало:").count(), attempts);
            assert_eq!(text.matches("[ПОПЫТКА] Конец:").count(), attempts);
        }
        if !matches!(mode, 6 | 8) {
            assert_eq!(
                executor.cleanup(&mut store).await,
                StepExecutionOutcome::Succeeded
            );
            for path in [
                "prepared/1Cv8.1CD",
                "steps/v8.test.va.1/attempt-1/infobase",
                "steps/v8.test.va.2/attempt-1/infobase",
            ] {
                assert!(
                    !store.root().join(path).exists(),
                    "database remains after pipeline cleanup: {path}"
                );
            }
            assert!(
                !store
                    .root()
                    .join("steps/v8.test.va.1/attempt-2/infobase")
                    .exists()
            );
        }
    }
}
