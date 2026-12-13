use crate::config::RedactionSet;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessError, ProcessLogContext, ProcessSensitivity, ProcessStatus};
use serde_json::Value;
use std::{
    ffi::OsString,
    io::Read,
    path::{Path, PathBuf},
    time::Duration,
};
use tokio_util::sync::CancellationToken;

pub(crate) fn maintenance_code(root: &Path) -> Result<crate::config::SecretString, String> {
    static INITIALIZE_OWNER_CODE: std::sync::Mutex<()> = std::sync::Mutex::new(());
    // The RunStore lease excludes another owner process. Parallel groups share it.
    let _guard = INITIALIZE_OWNER_CODE
        .lock()
        .map_err(|error| error.to_string())?;
    std::fs::create_dir_all(root).map_err(|error| error.to_string())?;
    let file = root.join("owner-code");
    let directory = cap_std::fs::Dir::open_ambient_dir(root, cap_std::ambient_authority())
        .map_err(|error| error.to_string())?;
    let mut options = cap_std::fs::OpenOptions::new();
    use cap_fs_ext::{FollowSymlinks, OpenOptionsFollowExt};
    options.read(true).follow(FollowSymlinks::No);
    let read = || -> Result<String, std::io::Error> {
        use std::io::Read;
        let opened = directory.open_with("owner-code", &options)?;
        let mut value = String::new();
        if !opened.metadata()?.is_file() {
            return Err(std::io::Error::other(
                "maintenance owner code is not a regular file",
            ));
        }
        opened.take(33).read_to_string(&mut value)?;
        Ok(value)
    };
    let code = match read() {
        Ok(code) => code,
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            let new_code = uuid::Uuid::new_v4().simple().to_string();
            super::effective::write_private(&file, &new_code).map_err(|error| error.to_string())?;
            new_code
        }
        Err(error) => return Err(error.to_string()),
    };
    if code.len() != 32 || !code.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("invalid persisted maintenance owner code".into());
    }
    Ok(crate::config::SecretString::new(code))
}

pub(crate) struct ManagedConfig {
    directory: PathBuf,
}

impl ManagedConfig {
    pub(crate) fn create(
        root: &Path,
        project: serde_yaml::Value,
        infobase: serde_yaml::Value,
    ) -> Result<Self, String> {
        std::fs::create_dir_all(root).map_err(|error| error.to_string())?;
        let directory = root.join(uuid::Uuid::new_v4().simple().to_string());
        std::fs::create_dir(&directory).map_err(|error| error.to_string())?;
        let config = Self { directory };
        let overlay = serde_yaml::to_value(serde_json::json!({"infobases":{"origin":infobase}}))
            .map_err(|error| error.to_string())?;
        for (name, value) in [
            ("effective.yaml", project),
            ("v8project.local.yaml", overlay),
        ] {
            let yaml = serde_yaml::to_string(&value).map_err(|error| error.to_string())?;
            super::effective::write_private(&config.directory.join(name), &yaml)
                .map_err(|error| error.to_string())?;
        }
        Ok(config)
    }

    pub(crate) async fn invoke(
        &self,
        executor: &ExecutorContext<'_>,
        operation: &'static str,
        args: Vec<OsString>,
        redactions: RedactionSet,
        log: Option<ProcessLogContext>,
        maintenance_code: Option<crate::config::SecretString>,
        cancellation: CancellationToken,
    ) -> Result<super::envelope::ModernEnvelope<Value>, ManagedError> {
        let critical_restore = operation == "infobase.restore" && maintenance_code.is_some();
        if cancellation.is_cancelled() {
            return Err(ExecutorError::Process(ProcessError::Cancelled).into());
        }
        // The runner owns the non-interruptible write and its maintenance marker.
        // An outer timeout or process-tree kill would bypass that contract.
        let timeout = if critical_restore {
            Duration::MAX
        } else {
            Duration::from_secs(600)
        };
        let config = executor.map_path(&self.directory.join("effective.yaml"))?;
        let mut command_args = vec![
            "--config".into(),
            config.as_str().into(),
            "--no-color".into(),
            "--json-message".into(),
        ];
        command_args.extend(args);
        let command = ExecutorCommand {
            executable: executor
                .identity()
                .executable
                .clone()
                .unwrap_or_else(|| PathBuf::from("v8-runner")),
            args: command_args,
            cwd: self.directory.clone(),
            env: Default::default(),
            timeout,
            sensitivity: ProcessSensitivity::sensitive(redactions.clone()),
            id: ExecutionId::recorded(operation, 0),
            log: log.clone(),
        };
        let output = match maintenance_code {
            Some(code) => {
                executor
                    .run_runner_maintenance(command, code, cancellation)
                    .await
            }
            None => executor.run(command, cancellation).await,
        };
        if let Some(log) = log {
            let filename = match operation {
                "infobase.restore" => Some("infobase-restore.log"),
                "infobase.dump" => Some("infobase-dump.log"),
                "download" => Some("configuration-export.log"),
                _ => None,
            };
            if let Some(filename) = filename {
                let relative = Path::new("work/logs/platform").join(filename);
                if super::validate_external_log_chain(&self.directory, &relative).is_ok()
                    && let Ok(directory) = cap_std::fs::Dir::open_ambient_dir(&self.directory, cap_std::ambient_authority())
                    && let Ok(file) = super::open_external_log_nofollow(&directory, &relative)
                {
                    let mut bytes = Vec::new();
                    if file.take(64 * 1024).read_to_end(&mut bytes).is_ok() && !bytes.is_empty() {
                        let detail = redactions.redact(&String::from_utf8_lossy(&bytes));
                        let _ = log.stage.message("ЛОГ-ФАЙЛ", format!("{operation} · {filename}\n{detail}")).await;
                    }
                }
            }
        }
        let output = output?;
        let reply: super::envelope::ModernEnvelope<Value> =
            serde_json::from_str(&output.stdout.text).map_err(|error| ManagedError::Receipt {
                operation,
                message: error.to_string(),
            })?;
        if output.stdout.truncated
            || reply.command != operation
            || reply.ok != (output.status == ProcessStatus::Exited(0))
            || reply.ok == reply.error.is_some()
        {
            return Err(ManagedError::Receipt {
                operation,
                message: "command, status, or response size disagrees".into(),
            });
        }
        if let Some(error) = &reply.error {
            return Err(ManagedError::Rejected {
                operation,
                message: redactions.redact(&error.message),
                code: error.code.clone(),
                state: reply.data["target_state"].as_str().map(str::to_owned),
                exit_code: match output.status {
                    ProcessStatus::Exited(code) => Some(code),
                    _ => None,
                },
            });
        }
        Ok(reply)
    }
}

impl Drop for ManagedConfig {
    fn drop(&mut self) {
        for name in ["effective.yaml", "v8project.local.yaml"] {
            let _ = std::fs::remove_file(self.directory.join(name));
        }
        let _ = std::fs::remove_dir(&self.directory);
    }
}

#[derive(Debug, thiserror::Error)]
pub(crate) enum ManagedError {
    #[error(transparent)]
    Executor(#[from] ExecutorError),
    #[error("v8-runner {operation}: {message}")]
    Receipt {
        operation: &'static str,
        message: String,
    },
    #[error("v8-runner {operation} ({code}): {message}")]
    Rejected {
        operation: &'static str,
        message: String,
        code: String,
        state: Option<String>,
        exit_code: Option<i32>,
    },
}
