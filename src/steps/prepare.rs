use crate::config::{ExecSpec, InfobaseSource};
use crate::infobase::bsp::{BspMode, SourceSet, detect_bsp};
use crate::infobase::{InfobaseError, InfobaseProvider, PreparedInfobase, StagedInfobase};
use crate::run_store::{RunStore, RunStoreAccess};
use crate::runner::CommandOutcome;
use async_trait::async_trait;
use camino::Utf8PathBuf;
use std::ffi::OsString;
use std::fs;
use std::path::PathBuf;
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

pub struct PrepareRequest {
    pub source: InfobaseSource,
    pub source_set: SourceSet,
    pub bsp_mode: Option<BspMode>,
    pub effective_config: Utf8PathBuf,
    pub close_epf: Option<Utf8PathBuf>,
    pub executor_step_root: Utf8PathBuf,
    pub host_step_root: PathBuf,
    pub migration_timeout: Duration,
    pub use_hw_licenses: bool,
    pub after: Vec<ExecSpec>,
}

#[async_trait]
pub trait PrepareOperations: Send + Sync {
    async fn build(
        &self,
        store: &mut RunStore,
        staged: &StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError>;

    async fn build_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        staged: &StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError> {
        self.build(
            store
                .borrowed_store()
                .ok_or(crate::infobase::InfobaseError::WrongProvider)?,
            staged,
            cancellation,
        )
        .await
    }

    async fn migrate(
        &self,
        store: &mut RunStoreAccess<'_>,
        argv: &[OsString],
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError>;

    async fn run_after(
        &self,
        spec: &ExecSpec,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, PrepareError>;
}

pub struct PrepareStep<'provider, 'operations> {
    provider: &'provider dyn InfobaseProvider,
    operations: &'operations dyn PrepareOperations,
}

impl<'provider, 'operations> PrepareStep<'provider, 'operations> {
    pub fn new(
        provider: &'provider dyn InfobaseProvider,
        operations: &'operations dyn PrepareOperations,
    ) -> Self {
        Self {
            provider,
            operations,
        }
    }

    pub async fn execute(
        &self,
        store: &mut RunStore,
        request: &PrepareRequest,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, PrepareError> {
        self.execute_shared(&mut RunStoreAccess::new(store), request, cancellation)
            .await
    }

    pub async fn execute_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        request: &PrepareRequest,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, PrepareError> {
        ensure_active(&cancellation)?;
        let bsp = match request.bsp_mode {
            Some(mode) => mode,
            None => detect_bsp(&request.source_set)?,
        };
        let staged = self
            .provider
            .stage_shared(store, &request.source, cancellation.clone())
            .await?;
        require_success(
            "build",
            self.operations
                .build_shared(store, &staged, cancellation.clone())
                .await?,
        )?;
        ensure_active(&cancellation)?;
        if request.close_epf.is_some() {
            let argv = migration_argv(request)?;
            require_success(
                "migration external_epf_wait",
                self.operations
                    .migrate(store, &argv, cancellation.clone())
                    .await?,
            )?;
            if bsp == BspMode::Bsp {
                let marker = request.host_step_root.join("result.exit");
                let contents =
                    fs::read(&marker).map_err(|source| PrepareError::MigrationMarker {
                        path: marker.clone(),
                        message: source.to_string(),
                    })?;
                let contents = contents.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(&contents);
                if contents != b"0" {
                    return Err(PrepareError::MigrationMarker {
                        path: marker,
                        message: "expected exact marker content 0".to_owned(),
                    });
                }
            }
        }
        for spec in &request.after {
            ensure_active(&cancellation)?;
            require_success(
                "prepare.after",
                self.operations
                    .run_after(spec, cancellation.clone())
                    .await?,
            )?;
        }
        ensure_active(&cancellation)?;
        self.provider
            .publish_prepared_shared(store, staged, cancellation)
            .await
            .map_err(PrepareError::from)
    }
}

pub fn migration_argv(request: &PrepareRequest) -> Result<Vec<OsString>, PrepareError> {
    let millis = u64::try_from(request.migration_timeout.as_millis())
        .map_err(|_| PrepareError::InvalidMigrationTimeout)?;
    if millis == 0 {
        return Err(PrepareError::InvalidMigrationTimeout);
    }
    let step = request.executor_step_root.as_str().trim_end_matches('/');
    let mut argv = [
        "v8-runner".to_owned(),
        "--config".to_owned(),
        request.effective_config.to_string(),
        "--json-message".to_owned(),
        "--no-color".to_owned(),
        "launch".to_owned(),
        "thin".to_owned(),
        "--wait-for-exit".to_owned(),
        "--wait-timeout-ms".to_owned(),
        millis.to_string(),
        "--c".to_owned(),
        format!("ЗапуститьОбновлениеИнформационнойБазы;ЗавершитьРаботуСистемы;exitCodePath={step}/result.exit"),
        "--execute".to_owned(),
        request
            .close_epf
            .as_ref()
            .ok_or(PrepareError::MissingMigrationExecutable)?
            .to_string(),
        "--output".to_owned(),
        format!("{step}/platform.out.log"),
        "--stderr-output".to_owned(),
        format!("{step}/platform.stderr.log"),
    ]
    .into_iter()
    .map(OsString::from)
    .collect::<Vec<_>>();
    if request.use_hw_licenses {
        argv.extend([
            OsString::from("--raw-key"),
            OsString::from("/UseHwLicenses-"),
        ]);
    }
    Ok(argv)
}

fn ensure_active(cancellation: &CancellationToken) -> Result<(), PrepareError> {
    if cancellation.is_cancelled() {
        Err(PrepareError::Cancelled)
    } else {
        Ok(())
    }
}

fn require_success(operation: &'static str, outcome: CommandOutcome) -> Result<(), PrepareError> {
    match outcome {
        CommandOutcome::Succeeded => Ok(()),
        CommandOutcome::TestFailed | CommandOutcome::InfraFailed => {
            Err(PrepareError::OperationFailed { operation, outcome })
        }
        CommandOutcome::Cancelled => Err(PrepareError::Cancelled),
    }
}

#[derive(Debug, Error)]
pub enum PrepareError {
    #[error("expected exactly one CONFIGURATION source set, found {count}")]
    AmbiguousConfigurationSource { count: usize },
    #[error(transparent)]
    Infobase(#[from] InfobaseError),
    #[error("{operation} failed with {outcome:?}")]
    OperationFailed {
        operation: &'static str,
        outcome: CommandOutcome,
    },
    #[error("{operation} failed: {message}")]
    Configuration {
        operation: &'static str,
        message: String,
    },
    #[error("invalid migration wait timeout")]
    InvalidMigrationTimeout,
    #[error("migration executable is not configured")]
    MissingMigrationExecutable,
    #[error("invalid BSP migration marker {path}: {message}")]
    MigrationMarker { path: PathBuf, message: String },
    #[error("operation was cancelled")]
    Cancelled,
}

#[cfg(test)]
mod tests {
    use super::PrepareError;

    #[test]
    fn configuration_error_preserves_the_underlying_cause() {
        let error = PrepareError::Configuration {
            operation: "effective config",
            message: "effective config path cannot be mapped: /missing".to_owned(),
        };

        assert_eq!(
            error.to_string(),
            "effective config failed: effective config path cannot be mapped: /missing"
        );
    }
}
