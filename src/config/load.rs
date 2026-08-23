use super::{ConfigError, EnvSource, RawConfig};
use std::fs;
use std::path::Path;

pub fn load_config(path: &Path, env: &dyn EnvSource) -> Result<RawConfig, ConfigError> {
    let text = fs::read_to_string(path).map_err(|error| ConfigError::Io {
        path: path.to_path_buf(),
        message: error.to_string(),
    })?;
    let mut raw: RawConfig = serde_yaml::from_str(&text).map_err(|error| ConfigError::Yaml {
        message: error.to_string(),
    })?;
    raw.source_dir = path
        .parent()
        .unwrap_or_else(|| Path::new("."))
        .to_path_buf();
    raw.env = env.clone_box();
    Ok(raw)
}
