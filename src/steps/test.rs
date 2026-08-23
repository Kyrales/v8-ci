use crate::config::RedactionSet;
use crate::executor::ExecutorContext;
use crate::infobase::{InfobaseError, InfobaseProvider, PreparedInfobase};
use crate::run_store::{ArtifactDestination, ArtifactMetadata, RunStore};
use crate::runner::{
    AssignedCredentials, AssignedInfobase, CommandOutcome, EffectiveConfigBuilder, RunnerClient,
};
use crate::scheduler::StepExecutionOutcome;
use std::ffi::OsString;
use std::fs;
use std::path::{Component, Path, PathBuf};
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
                "--no-build".into(),
                "yaxunit".into(),
                "--junit-output".into(),
                junit.as_os_str().to_owned(),
                "all".into(),
            ],
            Self::Vanessa => vec!["test".into(), "--no-build".into(), "va".into()],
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
    pub allure_directory: Option<PathBuf>,
    pub credentials: Option<AssignedCredentials>,
}

#[derive(Debug)]
pub struct TestResult {
    pub outcome: TestOutcome,
    pub attempt_root: PathBuf,
    pub artifacts: Vec<ArtifactMetadata>,
    pub materialized: Option<PreparedInfobase>,
}

pub struct TestStepExecutor<'provider, 'executor, 'context> {
    provider: &'provider dyn InfobaseProvider,
    executor: &'executor ExecutorContext<'context>,
    redactions: RedactionSet,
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
        }
    }

    pub async fn execute(
        &self,
        store: &mut RunStore,
        request: TestRequest<'_>,
        cancellation: CancellationToken,
    ) -> TestResult {
        let attempt_root = match attempt_root(store, request.id, request.attempt) {
            Some(root) => root,
            None => return TestResult::infra(store.root().to_path_buf()),
        };
        if cancellation.is_cancelled() {
            return TestResult::cancelled(attempt_root);
        }
        if fs::create_dir_all(&attempt_root).is_err() {
            return TestResult::infra(attempt_root);
        }
        let identity = format!("{}/attempt-{}", request.id, request.attempt);
        let materialized = match self
            .provider
            .materialize_for_test(store, request.prepared, &identity, cancellation.clone())
            .await
        {
            Ok(value) => value,
            Err(InfobaseError::Cancelled) => return TestResult::cancelled(attempt_root),
            Err(_) => return TestResult::infra(attempt_root),
        };
        if cancellation.is_cancelled() {
            return TestResult {
                outcome: TestOutcome::Cancelled,
                attempt_root,
                artifacts: Vec::new(),
                materialized: Some(materialized),
            };
        }
        let assigned = assignment(&materialized);
        let mut builder =
            EffectiveConfigBuilder::for_step(request.primary_config, &attempt_root, assigned);
        if let Some(credentials) = request.credentials {
            builder = builder.with_credentials(credentials);
        }
        let config = match builder.build(self.executor) {
            Ok(config) => config,
            Err(_) => {
                return TestResult {
                    outcome: TestOutcome::InfraFailed,
                    attempt_root,
                    artifacts: Vec::new(),
                    materialized: Some(materialized),
                }
            }
        };
        let diagnostic_step = format!("{}/attempt-{}", request.id, request.attempt);
        let junit = attempt_root.join("junit.xml");
        let runner_outcome = {
            let mut runner = RunnerClient::new(self.executor, store, self.redactions.clone());
            match request.step {
                TestStep::Yaxunit => match self.executor.map_path(&attempt_root) {
                    Ok(mapped_root) => {
                        let mapped = mapped_root.join("junit.xml");
                        runner
                            .test_yaxunit(
                                &diagnostic_step,
                                config,
                                mapped.as_std_path(),
                                cancellation,
                            )
                            .await
                    }
                    Err(error) => Err(error.into()),
                },
                TestStep::Vanessa => runner.test_va(&diagnostic_step, config, cancellation).await,
            }
        };
        let mut outcome = match runner_outcome {
            Ok(CommandOutcome::Succeeded) => TestOutcome::Succeeded,
            Ok(CommandOutcome::TestFailed) => TestOutcome::TestFailed,
            Ok(CommandOutcome::InfraFailed) | Err(_) => TestOutcome::InfraFailed,
            Ok(CommandOutcome::Cancelled) => TestOutcome::Cancelled,
        };
        let artifacts = match request.step {
            TestStep::Yaxunit => publish_junit(store, &diagnostic_step, &junit),
            TestStep::Vanessa => request.allure_directory.as_deref().map_or_else(
                || Ok(Vec::new()),
                |directory| publish_allure(store, &attempt_root, &diagnostic_step, directory),
            ),
        };
        let artifacts = match artifacts {
            Ok(artifacts) => artifacts,
            Err(()) => {
                if outcome != TestOutcome::Cancelled {
                    outcome = TestOutcome::InfraFailed;
                }
                Vec::new()
            }
        };
        TestResult {
            outcome,
            attempt_root,
            artifacts,
            materialized: Some(materialized),
        }
    }
}

impl TestResult {
    fn infra(attempt_root: PathBuf) -> Self {
        Self {
            outcome: TestOutcome::InfraFailed,
            attempt_root,
            artifacts: Vec::new(),
            materialized: None,
        }
    }

    fn cancelled(attempt_root: PathBuf) -> Self {
        Self {
            outcome: TestOutcome::Cancelled,
            attempt_root,
            artifacts: Vec::new(),
            materialized: None,
        }
    }
}

fn attempt_root(store: &RunStore, id: &str, attempt: u32) -> Option<PathBuf> {
    if attempt == 0
        || id.is_empty()
        || !id
            .chars()
            .all(|character| character.is_ascii_alphanumeric() || matches!(character, '-' | '_'))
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

fn assignment(infobase: &PreparedInfobase) -> AssignedInfobase {
    match infobase {
        PreparedInfobase::File(file) => AssignedInfobase::File {
            database: file.database().to_path_buf(),
        },
        PreparedInfobase::Server(server) => AssignedInfobase::Server {
            connection: server.reference().to_owned(),
            database_name: server.database_name().to_owned(),
        },
    }
}

fn publish_junit(
    store: &mut RunStore,
    destination_root: &str,
    source: &Path,
) -> Result<Vec<ArtifactMetadata>, ()> {
    if !source.exists() {
        return Err(());
    }
    if !regular_nofollow(source) {
        return Err(());
    }
    publish_copy(store, source, destination_root, "junit.xml").map(|artifact| vec![artifact])
}

fn publish_allure(
    store: &mut RunStore,
    attempt_root: &Path,
    destination_root: &str,
    source: &Path,
) -> Result<Vec<ArtifactMetadata>, ()> {
    let source = source.canonicalize().map_err(|_| ())?;
    let attempt = attempt_root.canonicalize().map_err(|_| ())?;
    if !source.starts_with(&attempt)
        || source
            .strip_prefix(&attempt)
            .map_err(|_| ())?
            .components()
            .any(|component| component == Component::Normal("private".as_ref()))
    {
        return Err(());
    }
    let mut entries = fs::read_dir(&source)
        .map_err(|_| ())?
        .collect::<Result<Vec<_>, _>>()
        .map_err(|_| ())?;
    entries.sort_by_key(|entry| entry.file_name());
    let mut artifacts = Vec::new();
    for entry in entries {
        let path = entry.path();
        if !regular_nofollow(&path) {
            return Err(());
        }
        let name = entry.file_name();
        let name = name.to_str().ok_or(())?;
        artifacts.push(publish_copy(store, &path, destination_root, name)?);
    }
    Ok(artifacts)
}

fn regular_nofollow(path: &Path) -> bool {
    fs::symlink_metadata(path)
        .map(|metadata| metadata.is_file() && !metadata.file_type().is_symlink())
        .unwrap_or(false)
}

fn publish_copy(
    store: &mut RunStore,
    source: &Path,
    destination_root: &str,
    name: &str,
) -> Result<ArtifactMetadata, ()> {
    if name.is_empty() || Path::new(name).components().count() != 1 {
        return Err(());
    }
    let staged_dir = store
        .root()
        .join("staging/test-results")
        .join(Uuid::new_v4().to_string());
    fs::create_dir_all(&staged_dir).map_err(|_| ())?;
    let staged = staged_dir.join(name);
    fs::copy(source, &staged).map_err(|_| ())?;
    let destination = ArtifactDestination::new(
        Path::new("steps")
            .join(destination_root)
            .join("artifacts")
            .join(name),
    )
    .map_err(|_| ())?;
    store
        .publish_artifact(&staged, &destination)
        .map_err(|_| ())
}
