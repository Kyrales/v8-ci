use crate::config::RedactionSet;
use crate::executor::ExecutorContext;
use crate::infobase::{InfobaseError, InfobaseProvider, PreparedInfobase};
use crate::run_store::{ArtifactDestination, ArtifactMetadata, RunStore, RunStoreAccess};
use crate::runner::{
    AssignedCredentials, AssignedDbms, AssignedInfobase, CommandOutcome, EffectiveConfigBuilder,
    RunnerClient, TestSummary,
};
use crate::scheduler::{FailureReason, StepExecutionOutcome};
use cap_fs_ext::{DirExt, FollowSymlinks, OpenOptionsFollowExt};
use cap_std::{ambient_authority, fs::OpenOptions as CapOpenOptions};
use std::ffi::OsString;
use std::fs;
use std::io::Read;
#[cfg(windows)]
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum TestStep {
    Yaxunit,
    Vanessa,
}

impl TestStep {
    pub fn command_suffix(self, junit: &Path) -> Vec<OsString> {
        match self {
            Self::Yaxunit => vec![
                "test".into(),
                "--no-push".into(),
                "yaxunit".into(),
                "--junit-output".into(),
                junit.as_os_str().to_owned(),
                "all".into(),
            ],
            Self::Vanessa => vec!["test".into(), "--no-push".into(), "va".into()],
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum TestOutcome {
    Succeeded,
    TestFailed,
    InfraFailed,
    Cancelled,
}

impl From<TestOutcome> for StepExecutionOutcome {
    fn from(value: TestOutcome) -> Self {
        match value {
            TestOutcome::Succeeded => Self::Succeeded,
            TestOutcome::TestFailed => Self::TestFailed,
            TestOutcome::InfraFailed => Self::InfraFailed,
            TestOutcome::Cancelled => Self::Cancelled,
        }
    }
}

pub struct TestRequest<'prepared> {
    pub id: &'prepared str,
    pub attempt: u32,
    pub step: TestStep,
    pub prepared: &'prepared PreparedInfobase,
    pub primary_config: PathBuf,
    pub credentials: Option<AssignedCredentials>,
    pub dbms: Option<AssignedDbms>,
    pub selection: Option<crate::config::VaStepSelection>,
}

#[derive(Debug)]
pub struct TestResult {
    pub outcome: TestOutcome,
    pub failure: Option<FailureReason>,
    pub attempt_root: PathBuf,
    pub artifacts: Vec<ArtifactMetadata>,
    pub materialized: Option<PreparedInfobase>,
    pub summary: Option<TestSummary>,
}

pub struct TestStepExecutor<'provider, 'executor, 'context> {
    provider: &'provider dyn InfobaseProvider,
    executor: &'executor ExecutorContext<'context>,
    redactions: RedactionSet,
    timeout: Duration,
    log: Option<crate::process::ProcessLogContext>,
    consumer_stage: Option<crate::domain::StepId>,
    telegram_diagnostics: bool,
}

impl<'provider, 'executor, 'context> TestStepExecutor<'provider, 'executor, 'context> {
    pub fn new(
        provider: &'provider dyn InfobaseProvider,
        executor: &'executor ExecutorContext<'context>,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            provider,
            executor,
            redactions,
            timeout: Duration::from_secs(300),
            log: None,
            consumer_stage: None,
            telegram_diagnostics: false,
        }
    }

    pub fn with_timeout(mut self, timeout: Duration) -> Self {
        self.timeout = timeout;
        self
    }

    pub fn with_log(mut self, log: crate::process::ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    pub(crate) fn with_consumer_stage(mut self, stage: crate::domain::StepId) -> Self {
        self.consumer_stage = Some(stage);
        self
    }

    pub(crate) fn with_telegram_diagnostics(mut self, enabled: bool) -> Self {
        self.telegram_diagnostics = enabled;
        self
    }

    pub async fn execute(
        &self,
        store: &mut RunStore,
        request: TestRequest<'_>,
        cancellation: CancellationToken,
    ) -> TestResult {
        self.execute_with_store_access(&mut RunStoreAccess::new(store), request, cancellation)
            .await
    }

    pub async fn execute_with_store_access(
        &self,
        store: &mut RunStoreAccess<'_>,
        request: TestRequest<'_>,
        cancellation: CancellationToken,
    ) -> TestResult {
        let attempt_root = match attempt_root(store, request.id, request.attempt) {
            Some(root) => root,
            None => {
                return TestResult::infra(
                    store.root().to_path_buf(),
                    "test.request",
                    "invalid test attempt identity",
                );
            }
        };
        if cancellation.is_cancelled() {
            return TestResult::cancelled(attempt_root);
        }
        if fs::create_dir_all(&attempt_root).is_err() {
            return TestResult::infra(
                attempt_root,
                "test.attempt-root",
                "failed to create test attempt directory",
            );
        }
        let identity = format!("{}/attempt-{}", request.id, request.attempt);
        let materialized = match self
            .provider
            .materialize_for_test_shared(store, request.prepared, &identity, cancellation.clone())
            .await
        {
            Ok(value) => value,
            Err(InfobaseError::Cancelled) => return TestResult::cancelled(attempt_root),
            Err(error) => {
                if let Some(reason) = super::infobase_corruption_reason(
                    &error,
                    ", tests were not started.",
                    &self.redactions,
                ) {
                    return TestResult::infra(attempt_root, reason.code, reason.message);
                }
                return TestResult::infra(
                    attempt_root,
                    "test.provider",
                    self.redactions.redact(&error.to_string()),
                );
            }
        };
        if request.step == TestStep::Vanessa {
            let default_step = if matches!(request.id, "va" | "v8-test-va") {
                "v8.test.va"
            } else {
                request.id
            };
            let step = self.log.as_ref()
                .filter(|log| store.with(|store| store.has_stage(&log.stage_id)))
                .map_or(default_step, |log| log.stage_id.as_str());
            let database = match &materialized {
                PreparedInfobase::File(file) => file
                    .database()
                    .strip_prefix(store.root())
                    .unwrap_or(file.database())
                    .to_string_lossy()
                    .replace('\\', "/"),
                PreparedInfobase::Server(server) => server.database_name().to_owned(),
            };
            if let Err(error) =
                store.with(|store| store.begin_va_execution(step, request.attempt, &database))
            {
                return TestResult {
                    outcome: TestOutcome::InfraFailed,
                    failure: Some(FailureReason::new(
                        "test.history",
                        self.redactions.redact(&error.to_string()),
                    )),
                    attempt_root,
                    artifacts: Vec::new(),
                    materialized: Some(materialized),
                    summary: None,
                };
            }
        }
        if cancellation.is_cancelled() {
            return TestResult {
                outcome: TestOutcome::Cancelled,
                failure: None,
                attempt_root,
                artifacts: Vec::new(),
                materialized: Some(materialized),
                summary: None,
            };
        }
        let assigned = match assignment(&materialized, request.dbms) {
            Ok(assigned) => assigned,
            Err(message) => return TestResult::infra(attempt_root, "test.request", message),
        };
        let mut builder =
            EffectiveConfigBuilder::for_step(request.primary_config, &attempt_root, assigned);
        let retained_yaxunit = request.step == TestStep::Yaxunit
            && crate::executor::runner_contract(&self.executor.identity().version)
                == Some(crate::executor::RunnerContract::Modern);
        if retained_yaxunit {
            builder = builder.with_retained_junit();
        }
        if request.step == TestStep::Vanessa {
            builder = if matches!(materialized, PreparedInfobase::Server(_)) {
                builder.with_server_va_licenses_disabled()
            } else {
                builder.with_va_params()
            };
        }
        if let Some(selection) = request.selection {
            builder = builder.with_va_selection(selection);
        }
        if let Some(credentials) = request.credentials {
            builder = builder.with_credentials(credentials);
        }
        let config = match builder.build(self.executor) {
            Ok(config) => config,
            Err(error) => {
                return TestResult {
                    outcome: TestOutcome::InfraFailed,
                    failure: Some(FailureReason::new(
                        "test.effective-config",
                        self.redactions.redact(&error.to_string()),
                    )),
                    attempt_root,
                    artifacts: Vec::new(),
                    materialized: Some(materialized),
                    summary: None,
                };
            }
        };
        let diagnostic_step = format!("{}/attempt-{}", request.id, request.attempt);
        let junit_stage = store
            .root()
            .join("scratch/test-junit")
            .join(Uuid::new_v4().to_string());
        let junit = junit_stage.join("junit.xml");
        if let Err(error) = fs::create_dir_all(&junit_stage) {
            return TestResult::infra(
                attempt_root,
                "test.artifact",
                format!("failed to create JUnit staging directory: {error}"),
            );
        }
        let va_outputs = config.va_outputs;
        let (runner_outcome, summary, confirmed_empty_selection, resources_quiescent, runner_failure) = {
            let mut runner = RunnerClient::with_store_access(
                self.executor,
                store.reborrow(),
                self.redactions.clone(),
            )
            .with_timeout(self.timeout);
            if let Some(stage) = &self.consumer_stage {
                runner = runner.with_test_attempt(stage.clone(), request.attempt);
            }
            if let Some(log) = self.log.clone() {
                runner = runner.with_log(log);
            }
            let outcome = match request.step {
                TestStep::Yaxunit => {
                    runner
                        .test_yaxunit(&diagnostic_step, config, &junit, cancellation)
                        .await
                }
                TestStep::Vanessa => {
                    runner
                        .test_va(
                            &diagnostic_step,
                            config,
                            matches!(materialized, PreparedInfobase::Server(_)),
                            cancellation,
                        )
                        .await
                }
            };
            (
                outcome,
                runner.test_summary(),
                runner.confirmed_empty_selection(),
                runner.resources_quiescent(),
                runner.failure_message().map(str::to_owned),
            )
        };
        let confirmed_va_failure = request.step == TestStep::Vanessa
            && matches!(&runner_outcome, Ok(CommandOutcome::InfraFailed))
            && allure_has_confirmed_failure(&attempt_root);
        if request.step == TestStep::Vanessa
            && self.telegram_diagnostics
            && resources_quiescent
            && let Err(error) = crate::va_diagnostics::stage_attempt(
                store.root(),
                &attempt_root.join("private"),
                self.consumer_stage.as_ref().map_or(request.id, |stage| stage.as_str()),
                request.attempt,
                va_outputs,
                confirmed_va_failure || matches!(&runner_outcome, Ok(CommandOutcome::TestFailed)),
                &self.redactions,
            )
            && let Some(log) = &self.log
        {
            let _ = log.stage.message("ДИАГНОСТИКА", self.redactions.redact(&error.to_string())).await;
        }
        let mut outcome = match runner_outcome {
            Ok(CommandOutcome::Succeeded) => TestOutcome::Succeeded,
            Ok(CommandOutcome::TestFailed) => TestOutcome::TestFailed,
            Ok(CommandOutcome::InfraFailed) | Err(_) => TestOutcome::InfraFailed,
            Ok(CommandOutcome::Cancelled) => TestOutcome::Cancelled,
        };
        let mut failure = (outcome == TestOutcome::InfraFailed)
            .then(|| runner_failure.map(|message| FailureReason::new("runner.test", message)))
            .flatten();
        let grouped_va = request.step == TestStep::Vanessa
            && request
                .id
                .strip_prefix("v8.test.va.")
                .is_some_and(|ordinal| {
                    !ordinal.is_empty() && ordinal.bytes().all(|b| b.is_ascii_digit())
                });
        let va_namespace =
            grouped_va.then(|| format!("{}--attempt-{}--", request.id, request.attempt));
        let va_relative_root = if grouped_va {
            format!("{}/attempt-{}", request.id, request.attempt)
        } else {
            format!("attempt-{}", request.attempt)
        };
        let public_result_root = match request.step {
            TestStep::Yaxunit => format!("results/tests/yaxunit/attempt-{}", request.attempt),
            TestStep::Vanessa => format!("results/tests/va/{va_relative_root}"),
        };
        let mut diagnostic_artifacts = Vec::new();
        let artifacts = match request.step {
            TestStep::Yaxunit => publish_junit(store, &public_result_root, &junit),
            TestStep::Vanessa => publish_va_diagnostics(
                store,
                &attempt_root,
                &format!("results/diagnostics/va/{va_relative_root}"),
                &self.redactions,
            )
            .and_then(|saved| {
                diagnostic_artifacts = saved;
                if confirmed_empty_selection {
                    verify_empty_allure(&attempt_root)?;
                    store
                        .with(|store| store.mark_va_empty_selection(&diagnostic_step))
                        .map_err(|_| "failed to save confirmed empty VA selection")?;
                    Ok(Vec::new())
                } else {
                    publish_allure(
                        store,
                        &attempt_root,
                        &public_result_root,
                        va_namespace.as_deref(),
                    )
                }
            }),
        };
        let artifacts = match artifacts {
            Ok(artifacts) => {
                if confirmed_va_failure {
                    outcome = TestOutcome::TestFailed;
                    failure = None;
                }
                diagnostic_artifacts.extend(artifacts);
                diagnostic_artifacts
            }
            Err(message) => {
                if failure.is_none() && outcome != TestOutcome::Cancelled
                    && (outcome == TestOutcome::Succeeded || !retained_yaxunit)
                {
                    outcome = TestOutcome::InfraFailed;
                    failure = Some(FailureReason::new("test.artifact", message));
                } else if outcome != TestOutcome::Cancelled {
                    let _ = store.with(|store| store.record_attempt_warning(
                        &diagnostic_step, "test.artifact", message,
                    ));
                }
                diagnostic_artifacts
            }
        };
        if let Some(log) = &self.log {
            for artifact in &artifacts {
                if !artifact
                    .relative_path
                    .starts_with("results/diagnostics/va/")
                {
                    continue;
                }
                let imported = async {
                    let bytes = read_nofollow(&store.root().join(&artifact.relative_path))
                        .map_err(|error| error.to_string())?;
                    if std::str::from_utf8(&bytes).is_err() || bytes.contains(&0) {
                        return Ok(());
                    }
                    log.stage
                        .message("ЛОГ-ФАЙЛ", format!("VA: {}", artifact.relative_path))
                        .await
                        .map_err(|error| error.to_string())?;
                    log.stage
                        .log_file_content(&bytes)
                        .await
                        .map_err(|error| error.to_string())
                }
                .await;
                if let Err(message) = imported {
                    failure.get_or_insert_with(|| FailureReason::new(
                        "test.diagnostic-log",
                        self.redactions.redact(&message),
                    ));
                    if outcome != TestOutcome::Cancelled {
                        outcome = TestOutcome::InfraFailed;
                    }
                    break;
                }
            }
        }
        let _ = fs::remove_dir_all(&junit_stage);
        if let Some(parent) = junit_stage.parent() {
            let _ = fs::remove_dir(parent);
        }
        if !resources_quiescent {
            outcome = TestOutcome::InfraFailed;
            failure = Some(FailureReason::new(
                "test.cleanup-uncertain",
                "test process/container cleanup was not confirmed",
            ));
        }
        TestResult {
            outcome,
            failure,
            attempt_root,
            artifacts,
            materialized: Some(materialized),
            summary,
        }
    }
}

impl TestResult {
    fn infra(attempt_root: PathBuf, code: impl Into<String>, message: impl Into<String>) -> Self {
        Self {
            outcome: TestOutcome::InfraFailed,
            failure: Some(FailureReason::new(code, message)),
            attempt_root,
            artifacts: Vec::new(),
            materialized: None,
            summary: None,
        }
    }

    fn cancelled(attempt_root: PathBuf) -> Self {
        Self {
            outcome: TestOutcome::Cancelled,
            failure: None,
            attempt_root,
            artifacts: Vec::new(),
            materialized: None,
            summary: None,
        }
    }
}

fn attempt_root(store: &RunStoreAccess<'_>, id: &str, attempt: u32) -> Option<PathBuf> {
    if attempt == 0
        || id.is_empty()
        || matches!(id, "." | "..")
        || !id.chars().all(|character| {
            character.is_ascii_alphanumeric() || matches!(character, '-' | '_' | '.')
        })
    {
        return None;
    }
    Some(
        store
            .root()
            .join("steps")
            .join(id)
            .join(format!("attempt-{attempt}")),
    )
}

pub(crate) fn assignment(
    infobase: &PreparedInfobase,
    dbms: Option<AssignedDbms>,
) -> Result<AssignedInfobase, &'static str> {
    match infobase {
        PreparedInfobase::File(file) => Ok(AssignedInfobase::File {
            database: file.database().to_path_buf(),
        }),
        PreparedInfobase::Server(server) => Ok(AssignedInfobase::Server {
            connection: server.reference().to_owned(),
            database_name: server.database_name().to_owned(),
            dbms: dbms.ok_or("server test requires DBMS assignment")?,
        }),
    }
}

fn publish_junit(
    store: &mut RunStoreAccess<'_>,
    destination_root: &str,
    source: &Path,
) -> Result<Vec<ArtifactMetadata>, &'static str> {
    if !source.exists() {
        return Err("required junit artifact is missing");
    }
    let bytes = read_nofollow(source).map_err(|_| "junit artifact is not a safe regular file")?;
    let stage = store
        .root()
        .join("staging/test-junit-publish")
        .join(Uuid::new_v4().to_string())
        .join("junit.xml");
    fs::create_dir_all(stage.parent().expect("JUnit publication stage parent"))
        .map_err(|_| "failed to stage junit artifact")?;
    fs::write(&stage, bytes).map_err(|_| "failed to stage junit artifact")?;
    let result =
        publish_copy(store, &stage, destination_root, "junit.xml").map(|artifact| vec![artifact]);
    if let Some(uuid_dir) = stage.parent() {
        let _ = fs::remove_dir_all(uuid_dir);
        if let Some(parent) = uuid_dir.parent() {
            let _ = fs::remove_dir(parent);
        }
    }
    result
}

fn read_nofollow(path: &Path) -> std::io::Result<Vec<u8>> {
    read_nofollow_bounded(path, u64::MAX - 1)
}

pub(crate) fn read_nofollow_bounded(path: &Path, limit: u64) -> std::io::Result<Vec<u8>> {
    let parent = path
        .parent()
        .ok_or_else(|| std::io::Error::other("missing parent"))?;
    let name = path
        .file_name()
        .ok_or_else(|| std::io::Error::other("missing name"))?;
    let mut current = parent;
    loop {
        let metadata = fs::symlink_metadata(current)?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(std::io::Error::other("reparse parent"));
        }
        let Some(next) = current.parent() else { break };
        if next == current {
            break;
        }
        current = next;
    }
    let scratch = parent
        .parent()
        .ok_or_else(|| std::io::Error::other("missing scratch root"))?;
    let scratch_metadata = fs::symlink_metadata(scratch)?;
    if !scratch_metadata.is_dir()
        || scratch_metadata.file_type().is_symlink()
        || windows_reparse(&scratch_metadata)
    {
        return Err(std::io::Error::other("unsafe scratch root"));
    }
    let scratch_dir = cap_std::fs::Dir::open_ambient_dir(scratch, ambient_authority())?;
    let parent_name = parent
        .file_name()
        .ok_or_else(|| std::io::Error::other("missing staged directory"))?;
    let dir = scratch_dir.open_dir_nofollow(parent_name)?;
    let mut options = CapOpenOptions::new();
    options.read(true).follow(FollowSymlinks::No);
    let file = dir.open_with(name, &options)?.into_std();
    let metadata = file.metadata()?;
    if !metadata.is_file() {
        return Err(std::io::Error::other("not regular"));
    }
    let mut bytes = Vec::new();
    file.take(limit + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > limit {
        return Err(std::io::Error::other("file exceeds size limit"));
    }
    Ok(bytes)
}

fn verify_empty_allure(attempt_root: &Path) -> Result<(), &'static str> {
    let mut path = attempt_root.to_path_buf();
    for component in ["private", "build", "out", "allure", "bdd"] {
        path.push(component);
        match fs::symlink_metadata(&path) {
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(()),
            Ok(metadata) if metadata.is_dir() && regular_directory_nofollow(&metadata) => {}
            _ => return Err("empty VA selection has unsafe allure directory"),
        }
    }
    let mut entries =
        fs::read_dir(&path).map_err(|_| "failed to inspect empty allure directory")?;
    if entries.next().is_some() {
        return Err("empty VA selection contradicts existing allure artifacts");
    }
    Ok(())
}

fn regular_directory_nofollow(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        metadata.file_attributes() & 0x400 == 0
    }
    #[cfg(not(windows))]
    {
        !metadata.file_type().is_symlink()
    }
}

fn publish_allure(
    store: &mut RunStoreAccess<'_>,
    attempt_root: &Path,
    destination_root: &str,
    namespace: Option<&str>,
) -> Result<Vec<ArtifactMetadata>, &'static str> {
    let private = attempt_root.join("private");
    let source = private.join("build/out/allure/bdd");
    let source = source
        .canonicalize()
        .map_err(|_| "allure artifact root is missing")?;
    let attempt = attempt_root
        .canonicalize()
        .map_err(|_| "test attempt root is missing")?;
    let expected = attempt.join("private/build/out/allure/bdd");
    if source != expected {
        return Err("allure artifact root is unsafe or outside test attempt");
    }
    let mut entries = fs::read_dir(&source)
        .map_err(|_| "failed to read allure artifact root")?
        .collect::<Result<Vec<_>, _>>()
        .map_err(|_| "failed to enumerate allure artifacts")?;
    entries.sort_by_key(|entry| entry.file_name());
    if entries.is_empty() {
        return Err("allure artifact root contains no files");
    }
    let entries = entries
        .into_iter()
        .map(|entry| {
            let path = entry.path();
            if !regular_nofollow(&path) {
                return Err("allure artifact is not a safe regular file");
            }
            let name = entry
                .file_name()
                .into_string()
                .map_err(|_| "allure artifact name is not UTF-8")?;
            Ok((path, name))
        })
        .collect::<Result<Vec<_>, _>>()?;
    let mut artifacts = Vec::new();
    let names = entries
        .iter()
        .map(|(_, name)| {
            (
                name.clone(),
                format!("{}{name}", namespace.unwrap_or_default()),
            )
        })
        .collect::<std::collections::BTreeMap<_, _>>();
    for (path, name) in entries {
        let destination_name = &names[&name];
        if name.ends_with("-result.json") || name.ends_with("-container.json") {
            let bytes = read_nofollow(&path).map_err(|_| "failed to read allure JSON")?;
            let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&bytes);
            let mut json: serde_json::Value =
                serde_json::from_slice(bytes).map_err(|_| "allure JSON is invalid")?;
            rewrite_allure_sources(&mut json, &names);
            let staged = store
                .root()
                .join("staging/allure-namespaces")
                .join(Uuid::new_v4().to_string())
                .join(destination_name);
            fs::create_dir_all(staged.parent().expect("namespace stage parent"))
                .map_err(|_| "failed to stage allure JSON")?;
            fs::write(
                &staged,
                serde_json::to_vec(&json).map_err(|_| "failed to encode allure JSON")?,
            )
            .map_err(|_| "failed to stage allure JSON")?;
            artifacts.push(publish_copy(
                store,
                &staged,
                destination_root,
                destination_name,
            )?);
        } else {
            artifacts.push(publish_copy(
                store,
                &path,
                destination_root,
                destination_name,
            )?);
        }
    }
    fs::remove_dir_all(private).map_err(|_| "failed to clean private Vanessa output")?;
    Ok(artifacts)
}

fn rewrite_allure_sources(
    value: &mut serde_json::Value,
    names: &std::collections::BTreeMap<String, String>,
) {
    match value {
        serde_json::Value::Object(fields) => {
            if let Some(source) = fields.get_mut("source")
                && let Some(replacement) = source.as_str().and_then(|name| names.get(name))
            {
                *source = serde_json::Value::String(replacement.clone());
            }
            for child in fields.values_mut() {
                rewrite_allure_sources(child, names);
            }
        }
        serde_json::Value::Array(values) => {
            for child in values {
                rewrite_allure_sources(child, names);
            }
        }
        _ => {}
    }
}

fn publish_va_diagnostics(
    store: &mut RunStoreAccess<'_>,
    attempt_root: &Path,
    diagnostic_root: &str,
    redactions: &RedactionSet,
) -> Result<Vec<ArtifactMetadata>, &'static str> {
    let private = attempt_root.join("private");
    let mut artifacts = Vec::new();
    let mut diagnostics = Vec::new();
    for name in ["errors", "testclient"] {
        let directory = private.join("build/out").join(name);
        match fs::symlink_metadata(&directory) {
            Ok(_) => collect_diagnostics(
                &directory,
                &format!("{diagnostic_root}/{name}"),
                &mut diagnostics,
            )?,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(_) => return Err("failed to read Vanessa diagnostic root"),
        }
    }
    for (path, destination, name) in diagnostics {
        let bytes =
            read_nofollow(&path).map_err(|_| "Vanessa diagnostic is not a safe regular file")?;
        let text = if bytes.starts_with(&[0xff, 0xfe]) || bytes.starts_with(&[0xfe, 0xff]) {
            let little_endian = bytes[0] == 0xff;
            let units = bytes[2..]
                .as_chunks::<2>()
                .0
                .iter()
                .map(|pair| {
                    if little_endian {
                        u16::from_le_bytes([pair[0], pair[1]])
                    } else {
                        u16::from_be_bytes([pair[0], pair[1]])
                    }
                })
                .collect::<Vec<_>>();
            if (bytes.len() - 2) % 2 == 0 {
                String::from_utf16(&units).ok()
            } else {
                None
            }
        } else {
            std::str::from_utf8(&bytes)
                .ok()
                .filter(|text| !text.contains('\0'))
                .map(str::to_owned)
        };
        let staged = store
            .root()
            .join("staging/va-diagnostics")
            .join(Uuid::new_v4().to_string())
            .join(&name);
        fs::create_dir_all(staged.parent().expect("diagnostic stage parent"))
            .map_err(|_| "failed to stage Vanessa diagnostic")?;
        let safe_bytes = text
            .map(|text| redactions.redact(&text).into_bytes())
            .unwrap_or(bytes);
        fs::write(&staged, safe_bytes).map_err(|_| "failed to stage Vanessa diagnostic")?;
        let destination = ArtifactDestination::new(Path::new(&destination).join(&name))
            .map_err(|_| "Vanessa diagnostic destination is unsafe")?;
        artifacts.push(
            store
                .with(|store| store.publish_artifact(&staged, &destination))
                .map_err(|_| "failed to publish Vanessa diagnostic")?,
        );
    }
    Ok(artifacts)
}

fn collect_diagnostics(
    directory: &Path,
    destination: &str,
    files: &mut Vec<(PathBuf, String, String)>,
) -> Result<(), &'static str> {
    let metadata = fs::symlink_metadata(directory)
        .map_err(|_| "failed to read Vanessa diagnostic directory")?;
    if !metadata.is_dir() || metadata.file_type().is_symlink() || windows_reparse(&metadata) {
        return Err("Vanessa diagnostic directory is unsafe");
    }
    let mut entries = fs::read_dir(directory)
        .map_err(|_| "failed to read Vanessa diagnostic directory")?
        .collect::<Result<Vec<_>, _>>()
        .map_err(|_| "failed to enumerate Vanessa diagnostics")?;
    entries.sort_by_key(|entry| entry.file_name());
    for entry in entries {
        let path = entry.path();
        let metadata =
            fs::symlink_metadata(&path).map_err(|_| "failed to read Vanessa diagnostic")?;
        let name = entry
            .file_name()
            .into_string()
            .map_err(|_| "Vanessa diagnostic name is not UTF-8")?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err("Vanessa diagnostic is unsafe");
        }
        if metadata.is_dir() {
            collect_diagnostics(&path, &format!("{destination}/{name}"), files)?;
        } else if metadata.is_file() {
            files.push((path, destination.to_owned(), name));
        } else {
            return Err("Vanessa diagnostic is not a safe regular file");
        }
    }
    Ok(())
}

fn allure_has_confirmed_failure(attempt_root: &Path) -> bool {
    let source = attempt_root.join("private/build/out/allure/bdd");
    let Ok(entries) = fs::read_dir(source) else {
        return false;
    };
    entries.filter_map(Result::ok).any(|entry| {
        let path = entry.path();
        entry
            .file_name()
            .to_string_lossy()
            .ends_with("-result.json")
            && regular_nofollow(&path)
            && fs::read(path)
                .ok()
                .and_then(|contents| {
                    let bytes = contents.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&contents);
                    serde_json::from_slice::<serde_json::Value>(bytes).ok()
                })
                .and_then(|result| result.get("status")?.as_str().map(str::to_owned))
                .is_some_and(|status| status == "failed")
    })
}

fn regular_nofollow(path: &Path) -> bool {
    fs::symlink_metadata(path)
        .map(|metadata| {
            metadata.is_file() && !metadata.file_type().is_symlink() && !windows_reparse(&metadata)
        })
        .unwrap_or(false)
}

#[cfg(windows)]
fn windows_reparse(metadata: &fs::Metadata) -> bool {
    metadata.file_attributes() & 0x400 != 0
}

#[cfg(not(windows))]
fn windows_reparse(_: &fs::Metadata) -> bool {
    false
}

#[cfg(all(test, windows))]
mod tests {
    use super::{regular_nofollow, windows_reparse};
    use std::fs;
    use std::process::Command;

    #[test]
    fn windows_reparse_attribute_is_rejected() {
        let temp = tempfile::tempdir().expect("temp");
        let target = temp.path().join("target");
        let junction = temp.path().join("junction");
        fs::create_dir(&target).expect("target");
        let status = Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&junction)
            .arg(&target)
            .status()
            .expect("create junction");
        assert!(status.success());

        let metadata = fs::symlink_metadata(&junction).expect("junction metadata");
        assert!(windows_reparse(&metadata));
        assert!(!regular_nofollow(&junction));
    }
}

fn publish_copy(
    store: &mut RunStoreAccess<'_>,
    source: &Path,
    destination_root: &str,
    name: &str,
) -> Result<ArtifactMetadata, &'static str> {
    if name.is_empty() || Path::new(name).components().count() != 1 {
        return Err("artifact name is unsafe");
    }
    let staged_dir = store
        .root()
        .join("staging/test-results")
        .join(Uuid::new_v4().to_string());
    fs::create_dir_all(&staged_dir).map_err(|_| "failed to create artifact staging")?;
    let staged = staged_dir.join(name);
    fs::copy(source, &staged).map_err(|_| "failed to stage test artifact")?;
    let destination = ArtifactDestination::new(Path::new(destination_root).join(name))
        .map_err(|_| "artifact destination is unsafe")?;
    store
        .with(|store| store.publish_artifact(&staged, &destination))
        .map_err(|_| "failed to publish test artifact")
}
