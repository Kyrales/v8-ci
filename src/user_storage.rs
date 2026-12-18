use std::io;
use std::path::{Path, PathBuf};

fn beneath_profile(profile: &Path, relative: &str) -> PathBuf {
    profile.join(".v8-ci").join(relative)
}

pub(crate) fn path(relative: &str) -> io::Result<PathBuf> {
    let profile = std::env::var_os(if cfg!(windows) { "USERPROFILE" } else { "HOME" })
        .filter(|value| !value.is_empty())
        .ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::NotFound,
                "user home directory is unavailable",
            )
        })?;
    if !Path::new(&profile).is_absolute() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "user home directory must be absolute",
        ));
    }
    Ok(beneath_profile(Path::new(&profile), relative))
}

pub(crate) fn directory(relative: &str) -> io::Result<PathBuf> {
    let path = path(relative)?;
    std::fs::create_dir_all(&path)?;
    Ok(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn settings_and_transient_data_share_the_user_root() {
        let profile = tempfile::tempdir().unwrap();
        assert_eq!(
            beneath_profile(profile.path(), "cache/temporary"),
            profile.path().join(".v8-ci/cache/temporary")
        );
        assert_eq!(
            beneath_profile(profile.path(), "service/workspaces/validation"),
            profile.path().join(".v8-ci/service/workspaces/validation")
        );
    }
}
