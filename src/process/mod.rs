mod port;
mod system;

use std::path::{Path, PathBuf};

pub use port::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessSensitivity,
    ProcessStatus, ProcessStream,
};
pub use system::SystemProcessPort;

pub fn resolve_executable(executable: &Path) -> Result<PathBuf, ProcessError> {
    if executable.is_absolute() {
        return canonical_executable(executable);
    }
    if executable.components().count() != 1 {
        return Err(ProcessError::InvalidExecutable);
    }
    let path = std::env::var_os("PATH").ok_or(ProcessError::InvalidExecutable)?;
    for directory in std::env::split_paths(&path) {
        for candidate in executable_candidates(&directory, executable) {
            if let Ok(resolved) = canonical_executable(&candidate) {
                return Ok(resolved);
            }
        }
    }
    Err(ProcessError::InvalidExecutable)
}

fn canonical_executable(executable: &Path) -> Result<PathBuf, ProcessError> {
    let canonical = executable
        .canonicalize()
        .map_err(|_| ProcessError::InvalidExecutable)?;
    if canonical.is_file() {
        Ok(canonical)
    } else {
        Err(ProcessError::InvalidExecutable)
    }
}

fn executable_candidates(directory: &Path, executable: &Path) -> Vec<PathBuf> {
    let direct = directory.join(executable);
    #[cfg(not(windows))]
    {
        vec![direct]
    }
    #[cfg(windows)]
    {
        if executable.extension().is_some() {
            return vec![direct];
        }
        let extensions =
            std::env::var_os("PATHEXT").unwrap_or_else(|| ".COM;.EXE;.BAT;.CMD".into());
        extensions
            .to_string_lossy()
            .split(';')
            .filter(|extension| !extension.is_empty())
            .map(|extension| directory.join(format!("{}{}", executable.display(), extension)))
            .collect()
    }
}
