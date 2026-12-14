use super::{ConfigError, EnvSource, RawConfig};
use std::fs;
use std::path::Path;

pub fn load_config(path: &Path, env: &dyn EnvSource) -> Result<RawConfig, ConfigError> {
    let text = fs::read_to_string(path).map_err(|error| ConfigError::Io {
        path: path.to_path_buf(),
        message: error.to_string(),
    })?;
    load_config_text(path, &text, env)
}

pub(crate) fn load_config_text(path: &Path, text: &str, env: &dyn EnvSource) -> Result<RawConfig, ConfigError> {
    let mut raw: RawConfig = serde_yaml::from_str(text).map_err(|error| ConfigError::Yaml {
        message: error.to_string(),
    })?;
    raw.set_runtime(config_source_dir(path)?, env.clone_box());
    Ok(raw)
}

fn config_source_dir(path: &Path) -> Result<std::path::PathBuf, ConfigError> {
    let parent = path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    if parent.is_absolute() {
        return Ok(parent.to_path_buf());
    }
    std::path::absolute(parent).map_err(|error| ConfigError::Io {
        path: parent.to_path_buf(),
        message: error.to_string(),
    })
}

#[cfg(test)]
mod tests {
    use super::config_source_dir;
    use std::path::Path;

    #[test]
    fn bare_relative_config_uses_current_directory() {
        assert_eq!(
            config_source_dir(Path::new("v8ci.yaml")).expect("source directory"),
            std::env::current_dir().expect("current directory")
        );
    }

    #[cfg(windows)]
    #[test]
    fn drive_relative_config_directory_becomes_absolute() {
        use std::path::{Component, PathBuf};

        let current = std::env::current_dir().expect("current directory");
        let drive = match current.components().next() {
            Some(Component::Prefix(prefix)) => prefix.as_os_str().to_string_lossy(),
            _ => panic!("Windows current directory has no drive prefix"),
        };
        let config = PathBuf::from(format!(r"{drive}relative\v8ci.yaml"));
        let source = config_source_dir(&config).expect("source directory");

        assert!(source.is_absolute(), "{} is not absolute", source.display());
        assert_eq!(source.file_name(), Some(std::ffi::OsStr::new("relative")));
    }
}
