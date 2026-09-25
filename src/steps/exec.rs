use crate::config::{ExecSpec, RedactionSet};
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessSensitivity, ProcessStatus};
use crate::runner::CommandOutcome;
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use thiserror::Error;
use tokio_util::sync::CancellationToken;

pub struct ExecStep<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    project_root: PathBuf,
    redactions: RedactionSet,
    log: Option<crate::process::ProcessLogContext>,
}

impl<'executor, 'context> ExecStep<'executor, 'context> {
    pub fn new(
        executor: &'executor ExecutorContext<'context>,
        project_root: PathBuf,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            executor,
            project_root,
            redactions,
            log: None,
        }
    }

    pub fn with_log(mut self, log: crate::process::ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    pub fn confined_executable(
        project_root: &Path,
        executable: &Path,
    ) -> Result<PathBuf, ExecError> {
        confined_regular_file(project_root, executable)
    }

    pub async fn execute(
        &self,
        spec: &ExecSpec,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, ExecError> {
        if cancellation.is_cancelled() {
            return Ok(CommandOutcome::Cancelled);
        }
        let executable = confined_regular_file(&self.project_root, &spec.command)?;
        let cwd = confined_directory(&self.project_root, &spec.cwd)?;
        let executable = PathBuf::from(self.executor.map_path(&executable)?.as_str());
        let env = spec
            .env
            .iter()
            .map(|(name, value)| (OsString::from(name), OsString::from(value.expose_secret())))
            .collect::<BTreeMap<_, _>>();
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable,
                    args: spec.args.iter().map(OsString::from).collect(),
                    cwd,
                    env,
                    timeout: spec.timeout.unwrap_or(std::time::Duration::from_secs(300)),
                    sensitivity: ProcessSensitivity::normal(self.redactions.clone()),
                    id: ExecutionId::new("exec", 0),
                    log: self.log.clone().map(|mut log| {
                        log.process_id = "exec".to_owned();
                        log.command = format!("{} {}", spec.command.display(), spec.args.join(" "));
                        log
                    }),
                },
                cancellation,
            )
            .await;
        match output {
            Ok(output) if output.status == ProcessStatus::Exited(0) => {
                Ok(CommandOutcome::Succeeded)
            }
            Ok(output) => Err(ExecError::ExitStatus(format!("{:?}", output.status))),
            Err(ExecutorError::Process(crate::process::ProcessError::Cancelled)) => {
                Ok(CommandOutcome::Cancelled)
            }
            Err(error) => Err(error.into()),
        }
    }
}

fn confined_regular_file(root: &Path, path: &Path) -> Result<PathBuf, ExecError> {
    reject_reparse_chain(root, path)?;
    let path = path
        .canonicalize()
        .map_err(|_| ExecError::DeniedPath(path.to_path_buf()))?;
    let root = root
        .canonicalize()
        .map_err(|_| ExecError::DeniedPath(root.to_path_buf()))?;
    if !path.starts_with(root) || !fs::metadata(&path).is_ok_and(|metadata| metadata.is_file()) {
        return Err(ExecError::DeniedPath(path));
    }
    Ok(path)
}

fn confined_directory(root: &Path, path: &Path) -> Result<PathBuf, ExecError> {
    reject_reparse_chain(root, path)?;
    let path = path
        .canonicalize()
        .map_err(|_| ExecError::DeniedPath(path.to_path_buf()))?;
    let root = root
        .canonicalize()
        .map_err(|_| ExecError::DeniedPath(root.to_path_buf()))?;
    if !path.starts_with(root) || !path.is_dir() {
        return Err(ExecError::DeniedPath(path));
    }
    Ok(path)
}

fn reject_reparse_chain(root: &Path, path: &Path) -> Result<(), ExecError> {
    let relative = path
        .strip_prefix(root)
        .map_err(|_| ExecError::DeniedPath(path.to_path_buf()))?;
    let mut current = root.to_path_buf();
    let root_metadata =
        fs::symlink_metadata(&current).map_err(|_| ExecError::DeniedPath(current.clone()))?;
    if root_metadata.file_type().is_symlink() || windows_reparse(&root_metadata) {
        return Err(ExecError::DeniedPath(current));
    }
    for component in relative.components() {
        current.push(component);
        let metadata =
            fs::symlink_metadata(&current).map_err(|_| ExecError::DeniedPath(current.clone()))?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(ExecError::DeniedPath(current));
        }
    }
    Ok(())
}

#[cfg(windows)]
fn windows_reparse(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    metadata.file_attributes() & 0x400 != 0
}

#[cfg(not(windows))]
fn windows_reparse(_: &fs::Metadata) -> bool {
    false
}

#[derive(Debug, Error)]
pub enum ExecError {
    #[error("exec path is outside the canonical project or is a reparse point: {0}")]
    DeniedPath(PathBuf),
    #[error("exec command exited unsuccessfully: {0}")]
    ExitStatus(String),
    #[error(transparent)]
    Executor(#[from] ExecutorError),
}
