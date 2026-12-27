use super::{
    BoundedHttpClient, EmailableReport, EmailableUnavailableReason, IntegrationError,
    PublicationEvidence, ReportPublication, ReportPublisher, ReportRequest, reject_reparse_chain,
};
mod auth;
mod cleanup;
pub(crate) mod git;
pub(crate) mod provenance;
pub(crate) mod recovery;
use crate::config::{AllureAuth, AllureRecoverySource, HostPolicy, LockMode, PublishMode};
use crate::infobase::lock::{
    DatabaseLockKey, DatabaseLockLease, LockAccessMode, LockOwner, acquire_with_mode,
    inspect_shared_lock_dir, inspect_shared_protocol_files, verify_exclusive_semantics_with_mode,
};
use async_trait::async_trait;
pub(crate) use auth::check_connection;
use recovery::{AllureMutation, ProjectJournal, ProjectRevision, PublicationCheckpoint, PublicationPlan, UploadBody};
use reqwest::Method;
use reqwest::multipart::{Form, Part};
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::io::ReaderStream;
use tokio_util::sync::CancellationToken;
use url::Url;
use uuid::Uuid;

#[derive(Clone)]
pub struct AllurePublisher {
    auth: Option<AllureAuth>,
    client: BoundedHttpClient,
    endpoint: Url,
    project_id: String,
    lock_root: PathBuf,
    lock_timeout: Duration,
    lock_mode: LockMode,
    provenance: Option<(git::BranchSource, Option<String>)>,
    cleanup_enabled: bool,
    cleanup_log: Option<crate::stage_log::StageLogHandle>,
    recovery_source: Option<AllureRecoverySource>,
}

pub(crate) enum ReportProgress<'a> {
    Planned(&'a PublicationPlan, Option<ProjectRevision>),
    Sending(Uuid, AllureMutation),
    Confirmed(Uuid, AllureMutation),
    RejectedWithoutMutation(Uuid, AllureMutation),
    Generated(Uuid, &'a ReportPublication),
}

type ReportObserver<'a> = dyn FnMut(ReportProgress<'_>) -> Result<(), IntegrationError> + Send + 'a;

pub(crate) struct RecoveryUpload {
    pub(crate) owner: Uuid,
    pub(crate) checkpoint: Option<PublicationCheckpoint>,
    pub(crate) plan: Option<PublicationPlan>,
    pub(crate) reconciliation: Option<(Uuid, bool, Option<ProjectRevision>)>,
}

struct MutationLog<'a, 'observer> {
    owner: Uuid,
    journal: Option<ProjectJournal<'a>>,
    observer: Option<&'a mut ReportObserver<'observer>>,
    budget: recovery::ScanBudget,
}

impl MutationLog<'_, '_> {
    fn begin(&mut self, phase: AllureMutation) -> Result<Uuid, IntegrationError> {
        self.budget.check()?;
        let operation = Uuid::new_v4();
        if let Some(observer) = &mut self.observer {
            observer(ReportProgress::Sending(operation, phase))?;
        }
        self.journal
            .as_mut()
            .map(|journal| journal.begin(self.owner, operation, phase, self.observer.is_some()))
            .transpose()?;
        Ok(operation)
    }

    fn finish(
        &mut self,
        operation: Uuid,
        event: ReportProgress<'_>,
    ) -> Result<(), IntegrationError> {
        let applied = !matches!(event, ReportProgress::RejectedWithoutMutation(..));
        self.journal
            .as_mut()
            .map(|journal| journal.finish(self.owner, operation, applied))
            .transpose()?;
        if let Some(observer) = &mut self.observer {
            observer(event)?;
        }
        Ok(())
    }

    fn check_status(
        &mut self,
        operation: Uuid,
        phase: AllureMutation,
        status: reqwest::StatusCode,
        auth: bool,
    ) -> Result<(), IntegrationError> {
        if status.is_success() {
            return Ok(());
        }
        if matches!(
            status,
            reqwest::StatusCode::UNAUTHORIZED | reqwest::StatusCode::FORBIDDEN
        ) {
            self.finish(
                operation,
                ReportProgress::RejectedWithoutMutation(operation, phase),
            )?;
        }
        Err(auth::status_error(status, auth))
    }
}

impl AllurePublisher {
    pub fn new(
        endpoint: Url,
        project_id: String,
        lock_root: PathBuf,
        connect_timeout: Duration,
        lock_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            auth: None,
            client: BoundedHttpClient::new(allure_api_base(endpoint.clone()), connect_timeout)?,
            endpoint: allure_api_base(endpoint),
            project_id,
            lock_root,
            lock_timeout,
            lock_mode: LockMode::Shared,
            provenance: None,
            cleanup_enabled: false,
            cleanup_log: None,
            recovery_source: None,
        })
    }

    pub fn with_auth(mut self, auth: Option<AllureAuth>) -> Self {
        self.auth = auth;
        self
    }

    pub fn with_lock_mode(mut self, mode: LockMode) -> Self {
        self.lock_mode = mode;
        self
    }

    pub(crate) fn with_recovery_source(mut self, policy: &HostPolicy) -> Self {
        self.recovery_source = policy
            .allure_recovery
            .as_ref()
            .filter(|source| allure_api_base(source.service_url.clone()) == self.endpoint)
            .cloned();
        self
    }

    pub(crate) fn with_cleanup(mut self, log: Option<crate::stage_log::StageLogHandle>) -> Self {
        self.cleanup_enabled = true;
        self.cleanup_log = log;
        self
    }

    pub(crate) fn with_provenance(
        mut self,
        source: git::BranchSource,
        branch: Option<String>,
    ) -> Self {
        self.provenance = Some((source, branch));
        self
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        project_id: String,
        lock_root: PathBuf,
        connect_timeout: Duration,
        lock_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            auth: None,
            client: BoundedHttpClient::for_local_test(
                allure_api_base(endpoint.clone()),
                connect_timeout,
            )?,
            endpoint: allure_api_base(endpoint),
            project_id,
            lock_root,
            lock_timeout,
            lock_mode: LockMode::Local,
            provenance: None,
            cleanup_enabled: false,
            cleanup_log: None,
            recovery_source: None,
        })
    }
}

#[async_trait]
impl ReportPublisher for AllurePublisher {
    async fn publish(
        &self,
        request: ReportRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReportPublication, IntegrationError> {
        self.publish_report(request, mode, cancellation, deadline, None)
            .await
    }
}

impl AllurePublisher {
    pub(crate) async fn publish_report(
        &self,
        request: ReportRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
        recovery: Option<(RecoveryUpload, &mut ReportObserver<'_>)>,
    ) -> Result<ReportPublication, IntegrationError> {
        let files = collect_result_files(&request.results_root, &request.results)?;
        match mode {
            PublishMode::Disabled => return Ok(ReportPublication::Disabled),
            PublishMode::DryRun => {
                let bytes = serde_json::to_vec_pretty(&DryRunEvidence {
                    action: "allure-report",
                    project_id: &self.project_id,
                    files: file_names(&files),
                })?;
                return Ok(ReportPublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "allure-dry-run.json".to_owned(),
                        bytes,
                    },
                });
            }
            PublishMode::Live => {}
        }
        let (recovery_upload, observer) = match recovery {
            Some((upload, observer)) => (Some(upload), Some(observer)),
            None => (None, None),
        };
        let owner = recovery_upload.as_ref().map_or_else(Uuid::new_v4, |upload| upload.owner);
        let saved = recovery_upload.as_ref().and_then(|upload| upload.checkpoint.as_ref());
        let saved_plan = recovery_upload.as_ref().and_then(|upload| upload.plan.as_ref());
        let source = self.recovery_source.as_ref();
        let scope = self.project_scope(&self.project_id);
        if let Some(saved) = saved {
            if saved.plan.scope != scope || saved.plan.owner != owner || saved.plan.guarded != source.is_some() {
                return Err(IntegrationError::Allure("Allure target or recovery policy changed"));
            }
            if source.is_none() && (saved.touched || saved.changed_results()) {
                return Err(IntegrationError::Allure("Allure results verification is required to resume publication"));
            }
        }
        let lease = self.acquire_project_lock(&cancellation, deadline).await?;
        let mut log = MutationLog {
            owner, journal: self.open_project_journal(&lease, &self.project_id)?, observer,
            budget: recovery::ScanBudget::new(&cancellation, deadline),
        };
        if let Some(journal) = &mut log.journal {
            if let Some((operation, applied, previous)) =
                recovery_upload.as_ref().and_then(|upload| upload.reconciliation)
            {
                journal.reconcile(owner, operation, applied, previous)?;
            }
            journal.require_idle()?;
            if saved.is_some_and(|saved| journal.revision() != saved.revision) {
                return Err(IntegrationError::Allure("Allure project ownership cannot be verified"));
            }
        }
        let mut session = self.clone();
        if let Some(auth) = &self.auth {
            auth::login(&mut session.client, auth, &cancellation, deadline).await?;
        }
        if recovery_upload.is_some() && source.is_some() {
            session.verify_recovery_capability(&cancellation, deadline).await?;
        }
        let exists = session.project_exists(&cancellation, deadline).await?;
        if source.is_none() && saved.is_some() && exists {
            return Err(IntegrationError::Allure(
                "Allure results verification is required to resume publication",
            ));
        }
        if !exists && saved.is_some_and(PublicationCheckpoint::changed_results) {
            return Err(IntegrationError::Allure("saved Allure project is missing"));
        }
        let mut observed = None;
        if recovery_upload.is_some()
            && let Some(source) = source
        {
            let root = source.projects_root.clone();
            let project = self.project_id.clone();
            let results = recovery::scan(&cancellation, deadline, move |budget| {
                recovery::read_results(&root, &project, budget)
            })
            .await?;
            if results.is_some() != exists
                || saved.zip(saved_plan).is_some_and(|(saved, plan)| !saved.matches_results(plan, results.clone()))
            {
                return Err(IntegrationError::Allure(
                    "Allure project results no longer match the saved publication",
                ));
            }
            observed = results;
        }
        let created = if exists {
            false
        } else if log.observer.is_none() {
            session.create_project(&cancellation, deadline, &mut log).await?
        } else {
            true
        };
        let project = urlencoding(&self.project_id);
        let path = files.iter().find(|path| provenance::is_properties(path));
        let properties = if let Some((source, branch)) = &self.provenance {
            let metadata_deadline = deadline.min(Instant::now() + Duration::from_secs(3));
            let mut evidence = None;
            if let Some(branch) = branch.as_ref().filter(|branch| git::valid_branch(branch))
                && let Some(repository) = source.resolve(&cancellation, metadata_deadline).await
            {
                let expected = provenance::Provenance {
                    repository: repository.identity,
                    branch: branch.clone(),
                };
                if created
                    || session
                        .project_provenance(&self.project_id, &cancellation, metadata_deadline)
                        .await
                        .as_ref()
                        == Some(&expected)
                {
                    evidence = Some(expected);
                }
            }
            provenance::attach(path.map(PathBuf::as_path), evidence.as_ref()).await
        } else {
            None
        };
        let properties = if let Some(plan) = saved_plan {
            Some(plan.properties()?)
        } else if log.observer.is_some() {
            let mut bytes = match properties {
                Some(bytes) => bytes,
                None => provenance::attach(path.map(PathBuf::as_path), None)
                    .await
                    .ok_or(IntegrationError::InvalidResponse(
                        "invalid partial report properties",
                    ))?,
            };
            bytes.extend_from_slice(b"\n\nv8ci.run.partial=true\n");
            Some(bytes)
        } else {
            properties
        };
        let mut checkpoint = saved.cloned();
        let mut recovery_batches = None;
        let mut upload_plan = None;
        if let Some(observer) = &mut log.observer {
            let bytes = properties
                .as_ref()
                .expect("recovery always has properties")
                .clone();
            let baseline = saved_plan.map_or(observed, |saved| saved.baseline.clone());
            let root = request.results_root.clone();
            let upload_files = files.clone();
            let guarded = source.is_some();
            let (plan, batches) = recovery::scan(&cancellation, deadline, move |budget| {
                recovery::prepare_upload(
                    &root,
                    &upload_files,
                    &bytes,
                    scope,
                    owner,
                    guarded,
                    baseline,
                    budget,
                )
            })
            .await?;
            if let Some(saved) = saved_plan {
                if saved != &plan {
                    return Err(IntegrationError::Allure(
                        "Allure publication files differ from the saved plan",
                    ));
                }
            } else {
                let revision = log.journal.as_ref().and_then(ProjectJournal::revision);
                checkpoint = Some(PublicationCheckpoint {
                    plan: plan.reference()?,
                    created: false,
                    cleaned: false,
                    batches: 0,
                    touched: false,
                    revision,
                });
            }
            observer(ReportProgress::Planned(&plan, checkpoint.as_ref().and_then(|checkpoint| checkpoint.revision)))?;
            upload_plan = Some(plan);
            recovery_batches = Some(batches);
        }
        if !exists && log.observer.is_some() {
            session
                .create_project(&cancellation, deadline, &mut log)
                .await?;
            if let Some(checkpoint) = &mut checkpoint {
                checkpoint.created = true;
                session
                    .verify_results(
                        checkpoint,
                        upload_plan.as_ref().expect("recovery has a plan"),
                        &cancellation,
                        deadline,
                    )
                    .await?;
            }
        }
        if !checkpoint
            .as_ref()
            .is_some_and(|checkpoint| checkpoint.cleaned)
        {
            let phase = AllureMutation::CleanResults;
            let operation = log.begin(phase)?;
            let (status, body) = session
                .client
                .request(
                    Method::GET,
                    &format!("allure-docker-service/clean-results?project_id={project}"),
                    None,
                    None,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            log.check_status(operation, phase, status, self.auth.is_some())?;
            session.verify_mutation_reply(&self.project_id, status, &body, phase)?;
            if let Some(checkpoint) = &mut checkpoint {
                checkpoint.cleaned = true;
                session
                    .verify_results(
                        checkpoint,
                        upload_plan.as_ref().expect("recovery has a plan"),
                        &cancellation,
                        deadline,
                    )
                    .await?;
            }
            log.finish(operation, ReportProgress::Confirmed(operation, phase))?;
        }
        if let Some(batches) = recovery_batches {
            let checkpoint = checkpoint.as_mut().expect("recovery has a checkpoint");
            let properties = properties.expect("recovery has prepared properties");
            for (index, batch) in batches.into_iter().enumerate().skip(checkpoint.batches) {
                let mut form = Form::new();
                for file in batch {
                    let part = match file.body {
                        UploadBody::File(path) => {
                            let file_handle = tokio::fs::File::open(path).await?;
                            let body = reqwest::Body::wrap_stream(ReaderStream::new(file_handle));
                            Part::stream_with_length(body, file.size)
                        }
                        UploadBody::Properties => Part::bytes(properties.clone()),
                    };
                    form = form.part("files[]", part.file_name(file.name));
                }
                let phase = batch_phase(index);
                let operation = log.begin(phase)?;
                session
                    .upload(
                        &project,
                        form,
                        false,
                        &cancellation,
                        deadline,
                        &mut log,
                        operation,
                        phase,
                    )
                    .await?;
                checkpoint.batches = index + 1;
                session
                    .verify_results(
                        checkpoint,
                        upload_plan.as_ref().expect("recovery has a plan"),
                        &cancellation,
                        deadline,
                    )
                    .await?;
                log.finish(operation, ReportProgress::Confirmed(operation, phase))?;
            }
        } else {
            session
                .upload_regular_batches(
                    &project,
                    &files,
                    properties,
                    &cancellation,
                    deadline,
                    &mut log,
                )
                .await?;
        }
        let phase = AllureMutation::GenerateReport;
        let operation = log.begin(phase)?;
        let (status, body) = session
            .client
            .request(
                Method::GET,
                &format!("allure-docker-service/generate-report?project_id={project}"),
                None,
                None,
                cancellation.clone(),
                deadline,
            )
            .await?;
        log.check_status(operation, phase, status, self.auth.is_some())?;
        session.verify_mutation_reply(&self.project_id, status, &body, phase)?;
        let report_url = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|value| {
                value
                    .pointer("/data/report_url")
                    .and_then(|value| value.as_str())
                    .filter(|value| {
                        Url::parse(value).is_ok_and(|url| {
                            matches!(url.scheme(), "http" | "https")
                                && url.username().is_empty()
                                && url.password().is_none()
                                && url.query().is_none()
                                && url.fragment().is_none()
                        }) && !session.contains_session_data(value)
                    })
                    .map(str::to_owned)
            })
            .ok_or(IntegrationError::InvalidResponse("missing data.report_url"))?;
        if source.is_some() && !verified_report_url(&report_url, &self.endpoint, &self.project_id) {
            return Err(IntegrationError::InvalidResponse("Allure returned an unrelated or non-versioned report URL"));
        }
        let reported_files = upload_plan.as_ref().map_or_else(|| file_names(&files), PublicationPlan::names);
        log.finish(
            operation,
            ReportProgress::Generated(
                operation,
                &ReportPublication::Published {
                    project_id: self.project_id.clone(),
                    report_url: report_url.clone(),
                    files: reported_files.clone(),
                    emailable: EmailableReport::Unavailable {
                        reason: EmailableUnavailableReason::Cancelled,
                    },
                },
            ),
        )?;
        drop(log);
        let emailable = session
            .fetch_emailable(&project, &cancellation, deadline)
            .await;
        drop(lease);
        if self.cleanup_enabled && recovery_upload.is_none() {
            session.cleanup(&cancellation).await;
        }
        Ok(ReportPublication::Published {
            project_id: self.project_id.clone(),
            report_url,
            files: reported_files,
            emailable,
        })
    }
}

impl AllurePublisher {
    fn contains_session_data(&self, text: &str) -> bool {
        if self.auth.as_ref().is_some_and(|auth| {
            let secret = auth.password.expose_secret();
            !secret.is_empty() && (text.contains(secret) || text.contains(&urlencoding(secret)))
        }) {
            return true;
        }
        self.client.headers.iter().any(|(name, value)| {
            let Ok(value) = value.to_str() else {
                return true;
            };
            let secret = if name == reqwest::header::COOKIE {
                value.strip_prefix("access_token_cookie=").unwrap_or(value)
            } else {
                value
            };
            !secret.is_empty() && text.contains(secret)
        })
    }

    async fn fetch_emailable(
        &self,
        project: &str,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> EmailableReport {
        const MAX_EMAILABLE_HTML: usize = 10 * 1024 * 1024;
        let response = self
            .client
            .request_bounded_with_content_type(
                Method::GET,
                &format!("allure-docker-service/emailable-report/export?project_id={project}"),
                MAX_EMAILABLE_HTML,
                cancellation.clone(),
                deadline,
            )
            .await;
        let (status, content_type, bytes) = match response {
            Ok(response) => response,
            Err(IntegrationError::BodyTooLarge) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Oversized,
                };
            }
            Err(IntegrationError::Cancelled) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Cancelled,
                };
            }
            Err(IntegrationError::Deadline) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Deadline,
                };
            }
            Err(_) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::HttpStatus,
                };
            }
        };
        if !status.is_success() || self.contains_session_data(&String::from_utf8_lossy(&bytes)) {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::HttpStatus,
            };
        }
        if !content_type.as_deref().is_some_and(|value| {
            value.eq_ignore_ascii_case("text/html")
                || value.to_ascii_lowercase().starts_with("text/html;")
        }) {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::ContentType,
            };
        }
        if bytes.is_empty() {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::Empty,
            };
        }
        EmailableReport::Available {
            bytes,
            artifact: None,
        }
    }

    async fn acquire_project_lock(
        &self,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<DatabaseLockLease, IntegrationError> {
        let lock_root = self.lock_root.clone();
        let access_mode = LockAccessMode::from(self.lock_mode);
        let normalized_project = self.project_id.trim().to_ascii_lowercase();
        let key = DatabaseLockKey::new("allure", &normalized_project)?;
        let owner = LockOwner {
            run_id: format!("allure-{}", std::process::id()),
            host: "local".into(),
        };
        let timeout = self.lock_timeout;
        let lock_cancel = cancellation.child_token();
        let worker_cancel = lock_cancel.clone();
        let mut acquisition = tokio::task::spawn_blocking(move || {
            if access_mode == LockAccessMode::Shared {
                inspect_shared_lock_dir(&lock_root)?;
                inspect_shared_protocol_files(&lock_root)?;
                verify_exclusive_semantics_with_mode(&lock_root, LockAccessMode::Shared)?;
            }
            acquire_with_mode(
                &lock_root,
                &key,
                &owner,
                timeout,
                Some(&worker_cancel),
                access_mode,
            )
        });
        tokio::select! {
            _ = cancellation.cancelled() => {
                lock_cancel.cancel();
                return Err(IntegrationError::Cancelled);
            }
            _ = tokio::time::sleep_until(deadline) => {
                lock_cancel.cancel();
                return Err(IntegrationError::Deadline);
            }
            result = &mut acquisition => Ok(result.map_err(|_| IntegrationError::LockWorker)??),
        }
    }

    fn project_scope(&self, project: &str) -> String {
        publication_scope(&self.endpoint, project)
    }

    fn open_project_journal<'a>(
        &self,
        lease: &'a DatabaseLockLease,
        project: &str,
    ) -> Result<Option<ProjectJournal<'a>>, IntegrationError> {
        let Some(source) = &self.recovery_source else {
            return Ok(None);
        };
        if !provenance::valid_project_id(project) {
            return Err(IntegrationError::Allure(
                "invalid Allure project ID for the shared journal",
            ));
        }
        if self.lock_mode != LockMode::Shared
            || self.lock_root.canonicalize()? != source.lock_root.canonicalize()?
        {
            return Err(IntegrationError::Allure(
                "Allure recovery requires the configured shared lock root",
            ));
        }
        Ok(Some(ProjectJournal::open(
            lease,
            self.project_scope(project),
        )?))
    }

    pub(crate) async fn release_reconciled_generation(
        &self,
        checkpoint: &PublicationCheckpoint,
        operation: Uuid,
        previous: Option<ProjectRevision>,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<(), IntegrationError> {
        if checkpoint.plan.scope != self.project_scope(&self.project_id) {
            return Err(IntegrationError::Allure(
                "Allure target changed before recording the confirmed report",
            ));
        }
        let lease = self.acquire_project_lock(cancellation, deadline).await?;
        let mut journal = self.open_project_journal(&lease, &self.project_id)?.ok_or(
            IntegrationError::Allure(
                "restore the Allure recovery source to finalize the reconciled operation",
            ),
        )?;
        journal.finish_reconciled_report(checkpoint.plan.owner, operation, previous)
    }

    async fn verify_recovery_capability(
        &self,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<(), IntegrationError> {
        let body = self
            .expect_success(
                Method::GET,
                "allure-docker-service/config",
                None,
                cancellation,
                deadline,
            )
            .await?;
        let config: serde_json::Value = serde_json::from_slice(&body)?;
        if config
            .pointer("/data/version")
            .and_then(serde_json::Value::as_str)
            != Some("2.44.0")
            || config
                .pointer("/data/check_results_every_seconds")
                .and_then(serde_json::Value::as_str)
                != Some("NONE")
        {
            return Err(IntegrationError::Allure(
                "unsupported Allure version or background generation for recovery",
            ));
        }
        Ok(())
    }

    async fn verify_results(
        &self,
        checkpoint: &PublicationCheckpoint,
        plan: &PublicationPlan,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<(), IntegrationError> {
        if let Some(source) = &self.recovery_source {
            let root = source.projects_root.clone();
            let project = self.project_id.clone();
            let results = recovery::scan(cancellation, deadline, move |budget| {
                recovery::read_results(&root, &project, budget)
            })
            .await?;
            if !checkpoint.matches_results(plan, results) {
                return Err(IntegrationError::Allure(
                    "Allure project results do not match the confirmed operation",
                ));
            }
        }
        Ok(())
    }

    async fn project_exists(
        &self,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<bool, IntegrationError> {
        let body = self
            .expect_success(
                Method::GET,
                "allure-docker-service/projects",
                None,
                cancellation,
                deadline,
            )
            .await?;
        let projects = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|value| value.pointer("/data/projects").cloned())
            .and_then(|projects| projects.as_object().cloned());
        let projects = projects.ok_or(IntegrationError::InvalidResponse(
            "missing Allure project list",
        ))?;
        Ok(projects.contains_key(&self.project_id))
    }

    fn verify_mutation_reply(
        &self,
        project_id: &str,
        status: reqwest::StatusCode,
        body: &[u8],
        phase: AllureMutation,
    ) -> Result<(), IntegrationError> {
        if self.recovery_source.is_none() {
            return Ok(());
        }
        let reply: serde_json::Value = serde_json::from_slice(body)?;
        let message = reply.pointer("/meta_data/message").and_then(serde_json::Value::as_str);
        let expected = match phase {
            AllureMutation::CreateProject => {
                if status == reqwest::StatusCode::CREATED
                    && reply
                        .pointer("/data/id")
                        .and_then(serde_json::Value::as_str)
                        == Some(project_id)
                    && message == Some("Project successfully created")
                {
                    return Ok(());
                }
                return Err(IntegrationError::InvalidResponse("Allure did not confirm the project identity"));
            }
            AllureMutation::CleanResults => "Results successfully cleaned",
            AllureMutation::SendBatch(_) => "Results successfully sent",
            AllureMutation::GenerateReport => "Report successfully generated",
            AllureMutation::DeleteProject => {
                if status == reqwest::StatusCode::OK
                    && message
                        == Some(format!("project_id: '{project_id}' successfully removed").as_str())
                {
                    return Ok(());
                }
                return Err(IntegrationError::InvalidResponse(
                    "Allure did not confirm project deletion",
                ));
            }
        };
        if status != reqwest::StatusCode::OK
            || message != Some(format!("{expected} for project_id '{project_id}'").as_str())
        {
            return Err(IntegrationError::InvalidResponse("unexpected Allure success response"));
        }
        Ok(())
    }

    async fn create_project(
        &self,
        cancellation: &CancellationToken,
        deadline: Instant,
        log: &mut MutationLog<'_, '_>,
    ) -> Result<bool, IntegrationError> {
        let payload = serde_json::to_vec(&serde_json::json!({ "id": self.project_id }))?;
        let phase = AllureMutation::CreateProject;
        let operation = log.begin(phase)?;
        let (status, body) = self
            .client
            .request_json(
                Method::POST,
                "allure-docker-service/projects",
                payload,
                cancellation.clone(),
                deadline,
            )
            .await?;
        log.check_status(operation, phase, status, self.auth.is_some())?;
        if log.observer.is_some() && status != reqwest::StatusCode::CREATED {
            return Err(IntegrationError::InvalidResponse("Allure did not confirm project creation"));
        }
        self.verify_mutation_reply(&self.project_id, status, &body, phase)?;
        log.finish(operation, ReportProgress::Confirmed(operation, phase))?;
        Ok(status == reqwest::StatusCode::CREATED)
    }

    #[allow(clippy::too_many_arguments)]
    async fn upload(
        &self,
        project: &str,
        form: Form,
        force_creation: bool,
        cancellation: &CancellationToken,
        deadline: Instant,
        log: &mut MutationLog<'_, '_>,
        operation: Uuid,
        phase: AllureMutation,
    ) -> Result<(), IntegrationError> {
        let path = format!(
            "allure-docker-service/send-results?project_id={project}&force_project_creation={force_creation}"
        );
        let (status, body) = self
            .client
            .request_multipart(Method::POST, &path, form, cancellation.clone(), deadline)
            .await?;
        log.check_status(operation, phase, status, self.auth.is_some())?;
        self.verify_mutation_reply(&self.project_id, status, &body, phase)
    }

    async fn upload_regular_batches(
        &self,
        project: &str,
        files: &[PathBuf],
        properties: Option<Vec<u8>>,
        cancellation: &CancellationToken,
        deadline: Instant,
        log: &mut MutationLog<'_, '_>,
    ) -> Result<(), IntegrationError> {
        let mut properties = properties;
        let existing_properties = files.iter().any(|path| provenance::is_properties(path));
        let append_properties = properties.is_some() && !existing_properties;
        let batch_count = (files.len() + usize::from(append_properties)).div_ceil(100);
        for batch_index in 0..batch_count {
            let mut form = Form::new();
            for path in files.iter().skip(batch_index * 100).take(100) {
                if provenance::is_properties(path)
                    && let Some(bytes) = properties.take()
                {
                    form = form.part(
                        "files[]",
                        Part::bytes(bytes).file_name(provenance::properties_name()),
                    );
                    continue;
                }
                let name = result_file_name(path);
                let length = fs::metadata(path)?.len();
                let file = tokio::fs::File::open(path).await?;
                let body = reqwest::Body::wrap_stream(ReaderStream::new(file));
                let part = Part::stream_with_length(body, length).file_name(name);
                form = form.part("files[]", part);
            }
            if append_properties
                && batch_index + 1 == batch_count
                && let Some(bytes) = properties.take()
            {
                form = form.part(
                    "files[]",
                    Part::bytes(bytes).file_name(provenance::properties_name()),
                );
            }
            let phase = batch_phase(batch_index);
            let operation = log.begin(phase)?;
            self.upload(
                project,
                form,
                true,
                cancellation,
                deadline,
                log,
                operation,
                phase,
            )
            .await?;
            log.finish(operation, ReportProgress::Confirmed(operation, phase))?;
        }
        Ok(())
    }

    async fn expect_success(
        &self,
        method: Method,
        path: &str,
        body: Option<Vec<u8>>,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<u8>, IntegrationError> {
        let (status, body) = self
            .client
            .request(method, path, body, None, cancellation.clone(), deadline)
            .await?;
        if !status.is_success() {
            return Err(auth::status_error(status, self.auth.is_some()));
        }
        Ok(body)
    }
}

pub(crate) async fn project_journal(
    policy: &HostPolicy,
    project: &str,
    action: &crate::cli::AllureProjectJournalCommand,
    cancellation: &CancellationToken,
) -> Result<Option<serde_json::Value>, IntegrationError> {
    use crate::cli::AllureProjectJournalCommand;
    let source = policy
        .allure_recovery
        .as_ref()
        .ok_or(IntegrationError::Allure(
            "configure allure_recovery in the host policy",
        ))?;
    if !provenance::valid_project_id(project) {
        return Err(IntegrationError::Allure(
            "invalid Allure project ID for the shared journal",
        ));
    }
    let timeout = Duration::from_secs(30);
    let publisher = AllurePublisher::new(
        source.service_url.clone(),
        project.to_owned(),
        source.lock_root.clone(),
        timeout,
        timeout,
    )?
    .with_recovery_source(policy);
    let lease = publisher
        .acquire_project_lock(cancellation, Instant::now() + timeout)
        .await?;
    let mut journal = publisher
        .open_project_journal(&lease, project)?
        .expect("publisher was configured with this recovery source");
    match action {
        AllureProjectJournalCommand::List => Ok(Some(journal.pending_requests())),
        AllureProjectJournalCommand::Resolve {
            owner,
            operation,
            phase,
            outcome,
        } => {
            let phase = AllureMutation::parse(phase).ok_or(IntegrationError::Allure(
                "invalid Allure project operation phase",
            ))?;
            journal.reconcile_project(*owner, *operation, phase, *outcome)?;
            Ok(None)
        }
    }
}

fn batch_phase(index: usize) -> AllureMutation {
    AllureMutation::SendBatch(
        std::num::NonZeroUsize::new(index + 1).expect("one-based Allure batch"),
    )
}

pub fn collect_result_files(
    root: &Path,
    candidates: &[PathBuf],
) -> Result<Vec<PathBuf>, IntegrationError> {
    let original_root = root;
    let root = root
        .canonicalize()
        .map_err(|_| IntegrationError::UnsafeResult(root.to_path_buf()))?;
    let mut names = BTreeSet::new();
    let mut result = Vec::new();
    for candidate in candidates {
        reject_reparse_chain(original_root, candidate)?;
        let metadata = fs::symlink_metadata(candidate)
            .map_err(|_| IntegrationError::UnsafeResult(candidate.clone()))?;
        let path = candidate
            .canonicalize()
            .map_err(|_| IntegrationError::UnsafeResult(candidate.clone()))?;
        if !path.starts_with(&root) || !metadata.is_file() || metadata.file_type().is_symlink() {
            return Err(IntegrationError::UnsafeResult(candidate.clone()));
        }
        let name = result_file_name(&path);
        if !names.insert(name.clone()) {
            return Err(IntegrationError::DuplicateResult(name));
        }
        result.push(path);
    }
    Ok(result)
}

pub(crate) fn file_names(files: &[PathBuf]) -> Vec<String> {
    files.iter().map(|path| result_file_name(path)).collect()
}

fn result_file_name(path: &Path) -> String {
    let name = path.file_name().unwrap().to_string_lossy().into_owned();
    // Allure receives a flat directory; each JUnit retry must keep its own XML.
    // Keep other names intact because Allure JSON can reference attachments by name.
    if name == "junit.xml" {
        let digest = Sha256::digest(path.as_os_str().as_encoded_bytes());
        format!("junit-{digest:x}.xml")
    } else {
        name
    }
}
fn urlencoding(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

fn allure_api_base(mut endpoint: Url) -> Url {
    if !endpoint.path().ends_with('/') {
        let path = format!("{}/", endpoint.path());
        endpoint.set_path(&path);
    }
    endpoint
}

pub(crate) fn verified_report_url(raw: &str, endpoint: &Url, project: &str) -> bool {
    let Ok(url) = Url::parse(raw) else {
        return false;
    };
    let Some(suffix) = url
        .path()
        .strip_prefix(endpoint.path().trim_end_matches('/'))
    else {
        return false;
    };
    let report_path = format!("/allure-docker-service/projects/{project}/reports/");
    let Some(number) = suffix
        .strip_prefix(&report_path)
        .and_then(|path| path.strip_suffix("/index.html"))
    else {
        return false;
    };
    url.origin() == endpoint.origin()
        && matches!(url.scheme(), "http" | "https")
        && url.username().is_empty()
        && url.password().is_none()
        && url.query().is_none()
        && url.fragment().is_none()
        && !number.is_empty()
        && number.bytes().all(|byte| byte.is_ascii_digit())
        && number.parse::<u64>().is_ok()
}

pub(crate) fn publication_scope(endpoint: &Url, project: &str) -> String {
    let endpoint = allure_api_base(endpoint.clone());
    format!(
        "{:x}",
        Sha256::digest(format!("{endpoint}\n{project}").as_bytes())
    )
}

#[derive(Serialize)]
struct DryRunEvidence<'a> {
    action: &'static str,
    project_id: &'a str,
    files: Vec<String>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recovery_retains_last_checkpoint_on_denied_or_interrupted_mutation() {
        let root = tempfile::tempdir().unwrap();
        let key = DatabaseLockKey::new("allure", "ci-test").unwrap();
        let lease = crate::infobase::lock::acquire(
            root.path(),
            &key,
            &LockOwner {
                run_id: "test".into(),
                host: "test".into(),
            },
            Duration::from_secs(1),
        ).unwrap();
        let owner = Uuid::new_v4();
        let mut saved_pending = None;
        let mut observer = |event: ReportProgress<'_>| match event {
            ReportProgress::Sending(operation, _) => {
                saved_pending = Some(operation);
                Ok(())
            }
            ReportProgress::Confirmed(_, _) => {
                Err(IntegrationError::Io(std::io::Error::other("write failed")))
            }
            ReportProgress::RejectedWithoutMutation(_, _) => {
                saved_pending = None;
                Ok(())
            }
            _ => panic!("unexpected report event"),
        };
        let mut log = MutationLog {
            owner,
            journal: Some(ProjectJournal::open(&lease, "scope".into()).unwrap()),
            observer: Some(&mut observer),
            budget: recovery::ScanBudget::new(
                &CancellationToken::new(),
                Instant::now() + Duration::from_secs(30),
            ),
        };
        let phase = batch_phase(0);
        let denied = log.begin(phase).unwrap();
        assert!(log.check_status(denied, phase, reqwest::StatusCode::FORBIDDEN, true).is_err());
        assert!(log.journal.as_ref().unwrap().revision().is_none());
        let accepted = log.begin(phase).unwrap();
        assert_ne!(denied, accepted);
        assert!(log.finish(accepted, ReportProgress::Confirmed(accepted, phase)).is_err());
        assert_eq!(log.journal.as_ref().unwrap().revision().unwrap().operation, accepted);
        drop(log);
        assert_eq!(saved_pending, Some(accepted));
    }
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::sync::{Arc, Mutex};

    fn idle_recording_server() -> (Url, Arc<Mutex<Vec<String>>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let addr = listener.local_addr().unwrap();
        let trace = Arc::new(Mutex::new(Vec::new()));
        let trace_clone = Arc::clone(&trace);
        std::thread::spawn(move || {
            for _ in 0..40 {
                if let Ok((mut stream, _)) = listener.accept() {
                    let mut buf = [0_u8; 1024];
                    let n = stream.read(&mut buf).unwrap_or(0);
                    trace_clone
                        .lock()
                        .unwrap()
                        .push(String::from_utf8_lossy(&buf[..n]).into_owned());
                    let _ = stream.write_all(
                        b"HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n",
                    );
                    break;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        });
        (Url::parse(&format!("http://{addr}")).unwrap(), trace)
    }

    #[tokio::test]
    async fn allure_shared_lock_validates_root_before_http_requests() {
        let temp = tempfile::tempdir().unwrap();
        let result = temp.path().join("result.json");
        fs::write(&result, b"{}").unwrap();
        let request = ReportRequest {
            results_root: temp.path().to_path_buf(),
            results: vec![result],
        };

        let missing_root = temp.path().join("missing-shared-locks");
        let (endpoint, trace) = idle_recording_server();
        let publisher = AllurePublisher::new(
            endpoint,
            "shared-project".into(),
            missing_root.clone(),
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .unwrap();

        assert_eq!(
            publisher
                .publish(
                    request.clone(),
                    PublishMode::Disabled,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .unwrap(),
            ReportPublication::Disabled
        );
        assert!(matches!(
            publisher
                .publish(
                    request.clone(),
                    PublishMode::DryRun,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .unwrap(),
            ReportPublication::DryRun { .. }
        ));
        assert!(!missing_root.exists());
        assert!(trace.lock().unwrap().is_empty());

        let err = publisher
            .publish(
                request.clone(),
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(2),
            )
            .await
            .expect_err("missing shared lock root must fail before HTTP calls");
        assert!(
            err.to_string().contains("missing-shared-locks"),
            "error must include path: {err}"
        );
        assert!(
            !missing_root.exists(),
            "shared Allure publish must not create missing lock root"
        );
        assert!(
            trace.lock().unwrap().is_empty(),
            "no HTTP requests may be issued when shared lock validation fails"
        );

        let file_root = temp.path().join("file-shared-locks");
        fs::write(&file_root, b"not-a-dir").unwrap();
        let file_publisher = AllurePublisher::new(
            Url::parse("http://127.0.0.1:9").unwrap(),
            "shared-project".into(),
            file_root,
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .unwrap();
        let err = file_publisher
            .publish(
                request.clone(),
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(2),
            )
            .await
            .expect_err("non-directory shared lock root must fail");
        assert!(err.to_string().contains("file-shared-locks"), "{err}");

        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let perm_root = temp.path().join("perm-shared-locks");
            fs::create_dir_all(&perm_root).unwrap();
            fs::set_permissions(&perm_root, fs::Permissions::from_mode(0o700)).unwrap();
            let key = DatabaseLockKey::new("allure", "shared-project").unwrap();
            let lock_file = perm_root.join(format!("{}.lock", key.file_name()));
            fs::write(&lock_file, b"").unwrap();
            fs::set_permissions(&lock_file, fs::Permissions::from_mode(0o600)).unwrap();
            let (perm_endpoint, perm_trace) = idle_recording_server();
            let perm_publisher = AllurePublisher::for_local_test(
                perm_endpoint,
                "shared-project".into(),
                perm_root,
                Duration::from_secs(1),
                Duration::from_secs(1),
            )
            .unwrap()
            .with_lock_mode(LockMode::Shared);
            let err = perm_publisher
                .publish(
                    request,
                    PublishMode::Live,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .expect_err("0600 existing shared lock file must fail before HTTP");
            assert!(err.to_string().contains(key.file_name()), "{err}");
            assert!(perm_trace.lock().unwrap().is_empty());
        }
    }
}
