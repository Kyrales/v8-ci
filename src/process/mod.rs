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
    if !canonical.is_file() || !native_executable(&canonical) {
        Err(ProcessError::InvalidExecutable)
    } else {
        Ok(canonical)
    }
}

#[cfg(unix)]
fn native_executable(path: &Path) -> bool {
    use std::os::unix::fs::PermissionsExt;
    path.metadata()
        .is_ok_and(|metadata| metadata.permissions().mode() & 0o111 != 0)
}

#[cfg(windows)]
fn native_executable(path: &Path) -> bool {
    path.extension()
        .and_then(|value| value.to_str())
        .is_some_and(|value| value.eq_ignore_ascii_case("exe") || value.eq_ignore_ascii_case("com"))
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
        [".EXE", ".COM"]
            .into_iter()
            .map(|extension| directory.join(format!("{}{}", executable.display(), extension)))
            .collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;

    static PATH_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn path_resolution_skips_non_native_early_candidate() {
        let _guard = PATH_LOCK.lock().unwrap();
        let temp = tempfile::tempdir().unwrap();
        let early = temp.path().join("early");
        let valid = temp.path().join("valid");
        std::fs::create_dir_all(&early).unwrap();
        std::fs::create_dir_all(&valid).unwrap();
        let name = "v8-ci-path-probe";
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::write(early.join(name), b"bad").unwrap();
            std::fs::write(valid.join(name), b"good").unwrap();
            std::fs::set_permissions(valid.join(name), std::fs::Permissions::from_mode(0o755))
                .unwrap();
        }
        #[cfg(windows)]
        {
            std::fs::write(early.join(format!("{name}.BAT")), b"bad").unwrap();
            std::fs::write(valid.join(format!("{name}.EXE")), b"good").unwrap();
        }
        let original = std::env::var_os("PATH");
        std::env::set_var("PATH", std::env::join_paths([&early, &valid]).unwrap());
        let resolved = resolve_executable(Path::new(name)).unwrap();
        if let Some(original) = original {
            std::env::set_var("PATH", original);
        } else {
            std::env::remove_var("PATH");
        }
        assert!(resolved.starts_with(valid.canonicalize().unwrap()));
        #[cfg(windows)]
        assert_eq!(resolved.extension().unwrap().to_string_lossy(), "EXE");
    }
}
