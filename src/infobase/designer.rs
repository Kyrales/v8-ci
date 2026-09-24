use crate::config::{RedactionSet, SeedLocator};
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessLogContext, ProcessSensitivity, ProcessStatus};
use camino::Utf8PathBuf;
use std::collections::BTreeMap;
use std::ffi::{OsStr, OsString};
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

#[derive(Clone, Debug)]
pub struct DesignerRestoreCommand {
    executable: PathBuf,
    args: Vec<OsString>,
    timeout: Duration,
}

impl DesignerRestoreCommand {
    pub fn new(
        executable: impl AsRef<OsStr>,
        dump: Utf8PathBuf,
        database_directory: Utf8PathBuf,
        timeout: Duration,
    ) -> Self {
        Self {
            executable: PathBuf::from(executable.as_ref()),
            args: [
                "DESIGNER".to_owned(),
                "/F".to_owned(),
                database_directory.to_string(),
                "/RestoreIB".to_owned(),
                dump.to_string(),
                "/DisableStartupMessages".to_owned(),
                "/DisableStartupDialogs".to_owned(),
            ]
            .into_iter()
            .map(OsString::from)
            .collect(),
            timeout,
        }
    }

    pub fn args(&self) -> &[OsString] {
        &self.args
    }

    pub const fn is_sensitive(&self) -> bool {
        true
    }

    fn into_executor_command(
        self,
        cwd: PathBuf,
        redactions: RedactionSet,
        log: Option<ProcessLogContext>,
    ) -> ExecutorCommand {
        ExecutorCommand {
            executable: self.executable,
            args: self.args,
            cwd,
            env: BTreeMap::new(),
            timeout: self.timeout,
            sensitivity: ProcessSensitivity::sensitive(redactions),
            id: ExecutionId::new("prepare-designer-restore", 0),
            log,
        }
    }
}

pub struct DesignerAdapter<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    executable: PathBuf,
    cwd: PathBuf,
    timeout: Duration,
    redactions: RedactionSet,
    log: Option<ProcessLogContext>,
}

impl<'executor, 'context> DesignerAdapter<'executor, 'context> {
    pub fn new(
        executor: &'executor ExecutorContext<'context>,
        executable: PathBuf,
        cwd: PathBuf,
        timeout: Duration,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            executor,
            executable,
            cwd,
            timeout,
            redactions,
            log: None,
        }
    }

    pub fn with_log(mut self, log: Option<ProcessLogContext>) -> Self {
        self.log = log;
        self
    }

    pub async fn restore(
        &self,
        dump: &SeedLocator,
        database_directory: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), DesignerError> {
        let dump = self.executor.map_locator(dump)?;
        let database_directory = self.executor.map_path(database_directory)?;
        let command =
            DesignerRestoreCommand::new(&self.executable, dump, database_directory, self.timeout)
                .into_executor_command(self.cwd.clone(), self.redactions.clone(), self.log.clone());
        let output = self.executor.run(command, cancellation).await?;
        if output.status == ProcessStatus::Exited(0) {
            Ok(())
        } else {
            Err(DesignerError::Failed {
                status: output.status,
            })
        }
    }

    pub async fn initialize_empty(
        &self,
        database: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), DesignerError> {
        let database_directory = database.parent().unwrap_or(database);
        let database_directory = self.executor.map_path(database_directory)?;
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: self.executable.clone(),
                    args: [
                        OsString::from("CREATEINFOBASE"),
                        OsString::from(format!("File={database_directory}")),
                        OsString::from("/DisableStartupMessages"),
                        OsString::from("/DisableStartupDialogs"),
                    ]
                    .into(),
                    cwd: self.cwd.clone(),
                    env: BTreeMap::new(),
                    timeout: self.timeout,
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("initialize-empty-infobase", 0),
                    log: self.log.clone(),
                },
                cancellation,
            )
            .await?;
        if output.status == ProcessStatus::Exited(0) {
            Ok(())
        } else {
            Err(DesignerError::Failed {
                status: output.status,
            })
        }
    }
}

#[derive(Debug, Error)]
pub enum DesignerError {
    #[error(transparent)]
    Executor(#[from] ExecutorError),
    #[error("Designer restore failed with {status:?}")]
    Failed { status: ProcessStatus },
}
