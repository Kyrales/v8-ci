use super::{ConfigError, EnvSource, HostPolicy, RedactionSet, SecretRef, SecretString};
use serde::{Deserialize, Serialize};
use std::{
    path::{Component, Path, PathBuf},
    time::Duration,
};
use url::Url;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawSonarConfig {
    // Only the CLI can authorize this; never accepted from YAML or a snapshot.
    #[serde(skip)]
    pub(crate) managed_image: Option<String>,
    #[serde(default = "default_properties")]
    pub properties_file: String,
    pub server_url: String,
    #[serde(default = "default_token_env")]
    pub token_env: String,
    pub scanner: RawSonarScannerConfig,
}

fn default_properties() -> String {
    "sonar-project.properties".into()
}
fn default_token_env() -> String {
    "SONAR_TOKEN".into()
}
fn default_timeout() -> String {
    "10m".into()
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawSonarScannerConfig {
    pub image: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub context: Option<String>,
    #[serde(default)]
    pub transport: SonarTransport,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub host_project_root: Option<String>,
    #[serde(default = "default_timeout")]
    pub timeout: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cache_volume: Option<String>,
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum SonarTransport {
    #[default]
    Auto,
    Mount,
    Copy,
}

#[derive(Clone, Debug, Serialize, Deserialize, Eq, PartialEq)]
#[serde(deny_unknown_fields)]
pub struct SonarMountGrant {
    pub endpoint: String,
    pub root: String,
}

#[derive(Clone, Debug)]
pub struct SonarConfig {
    pub properties_file: PathBuf,
    pub server_url: Url,
    pub token_env: String,
    pub token: SecretString,
    pub scanner: SonarScannerConfig,
}

#[derive(Clone, Debug)]
pub struct SonarScannerConfig {
    pub image: String,
    pub context: Option<String>,
    pub transport: SonarTransport,
    pub host_project_root: Option<String>,
    pub timeout: Duration,
    pub cache_volume: Option<String>,
}

impl RawSonarConfig {
    pub(crate) fn resolve(
        &self,
        root: &Path,
        env: &dyn EnvSource,
        policy: &HostPolicy,
        redactions: &mut RedactionSet,
    ) -> Result<SonarConfig, ConfigError> {
        SecretRef::new(&self.token_env).map_err(|_| invalid("invalid token_env name"))?;
        if !policy.allowed_env.contains(&self.token_env) {
            return Err(ConfigError::EnvNotAllowed {
                name: self.token_env.clone(),
            });
        }
        let token = env
            .get(&self.token_env)
            .map_err(|error| ConfigError::EnvAccess {
                name: self.token_env.clone(),
                message: error.to_string(),
            })?
            .filter(|value| !value.trim().is_empty())
            .ok_or_else(|| ConfigError::MissingEnv {
                name: self.token_env.clone(),
            })?;
        let token = SecretString::new(token);
        redactions.insert(token.clone());
        let server =
            super::validate::interpolate_field(&self.server_url, "sonar.server_url", env, policy)?;
        let server_url = Url::parse(&server).map_err(|_| invalid("invalid server_url"))?;
        if !matches!(server_url.scheme(), "http" | "https")
            || server_url.host_str().is_none()
            || !server_url.username().is_empty()
            || server_url.password().is_some()
            || server_url.query().is_some()
            || server_url.fragment().is_some()
        {
            return Err(invalid(
                "server_url must be an HTTP(S) URL without credentials, query or fragment",
            ));
        }
        let image = super::validate::interpolate_field(
            &self.scanner.image,
            "sonar.scanner.image",
            env,
            policy,
        )?;
        let (name, digest) = image
            .split_once('@')
            .map_or((image.as_str(), None), |(name, digest)| (name, Some(digest)));
        if !name.starts_with(|c: char| c.is_ascii_alphanumeric() || c == '[')
            || !name
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b"._/:-[]".contains(&b))
            || digest.is_some_and(|digest| {
                !digest.strip_prefix("sha256:").is_some_and(|hex| {
                    hex.len() == 64 && hex.bytes().all(|b| b.is_ascii_hexdigit())
                })
            })
        {
            return Err(invalid("scanner.image must be a Docker image name, tag, or full sha256 reference"));
        }
        let properties = Path::new(&self.properties_file);
        if properties.is_absolute()
            || properties
                .components()
                .any(|part| !matches!(part, Component::Normal(_) | Component::CurDir))
        {
            return Err(invalid("properties_file must be inside the project root"));
        }
        let project_root = root
            .canonicalize()
            .map_err(|_| invalid("project root is unavailable"))?;
        let properties_file = root.join(properties);
        if !properties_file
            .canonicalize()
            .map_err(|_| invalid("properties_file is unavailable"))?
            .starts_with(&project_root)
        {
            return Err(invalid("properties_file escapes project root"));
        }
        let host_project_root = self.scanner.host_project_root.clone();
        if let Some(path) = &host_project_root
            && (self.scanner.transport == SonarTransport::Copy || !valid_daemon_path(path))
        {
            return Err(invalid(
                "host_project_root requires mount/auto and an absolute POSIX path",
            ));
        }
        if self.scanner.cache_volume.as_ref().is_some_and(|name| {
            !name.starts_with("v8-ci-sonar-cache-")
                || !name
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"_.-".contains(&b))
        }) {
            return Err(invalid(
                "cache_volume must use the v8-ci-sonar-cache- namespace",
            ));
        }
        let timeout = super::parse_duration(&self.scanner.timeout)?;
        if timeout.is_zero() {
            return Err(invalid("scanner timeout must be positive"));
        }
        Ok(SonarConfig {
            properties_file,
            server_url,
            token_env: self.token_env.clone(),
            token,
            scanner: SonarScannerConfig {
                image: self.managed_image.clone().unwrap_or(image),
                context: self.scanner.context.clone(),
                transport: self.scanner.transport,
                host_project_root,
                timeout,
                cache_volume: self.scanner.cache_volume.clone(),
            },
        })
    }
}

pub fn valid_daemon_path(path: &str) -> bool {
    path.starts_with('/')
        && !path.contains(['\\', '\0', '\n', '\r'])
        && path.split('/').all(|part| part != ".." && part != ".")
}

pub fn sonar_mount_permitted(grants: &[SonarMountGrant], endpoint: &str, path: &str) -> bool {
    valid_daemon_path(path)
        && grants.iter().any(|grant| {
            grant.endpoint == endpoint
                && valid_daemon_path(&grant.root)
                && (path == grant.root
                    || path
                        .strip_prefix(grant.root.trim_end_matches('/'))
                        .is_some_and(|tail| tail.starts_with('/')))
        })
}

fn invalid(message: &str) -> ConfigError {
    ConfigError::InvalidIntegrationEndpoint {
        integration: "sonar.scan".into(),
        reason: message.into(),
    }
}

#[cfg(test)]
mod managed_scanner_tests {
    use super::*;
    #[derive(Clone)]
    struct Env;
    impl EnvSource for Env {
        fn get(&self, _: &str) -> Result<Option<String>, super::super::EnvError> {
            Ok(Some("test-token".into()))
        }
        fn clone_box(&self) -> Box<dyn EnvSource> {
            Box::new(self.clone())
        }
    }
    #[test]
    fn managed_scanner_freezes_id_without_authorizing_yaml_or_snapshots() {
        let root = tempfile::tempdir().unwrap();
        std::fs::write(
            root.path().join("sonar-project.properties"),
            "sonar.projectKey=test\n",
        )
        .unwrap();
        let mut raw: RawSonarConfig = serde_json::from_value(serde_json::json!({"server_url":"http://sonar:9000","scanner":{"image":"sonarsource/sonar-scanner-cli:latest"}})).unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.allowed_env.insert("SONAR_TOKEN".into());
        assert_eq!(
            raw.resolve(root.path(), &Env, &policy, &mut RedactionSet::default())
                .unwrap().scanner.image,
            "sonarsource/sonar-scanner-cli:latest",
        );
        let id = format!("sha256:{}", "a".repeat(64));
        raw.managed_image = Some(id.clone());
        let resolved = raw
            .resolve(root.path(), &Env, &policy, &mut RedactionSet::default())
            .unwrap();
        assert_eq!(resolved.scanner.image, id);
        let snapshot = serde_json::to_value(&raw).unwrap();
        assert!(snapshot.get("managed_image").is_none());
        let reloaded: RawSonarConfig = serde_json::from_value(snapshot).unwrap();
        assert!(reloaded.managed_image.is_none());
        assert!(serde_json::from_value::<RawSonarConfig>(serde_json::json!({"managed_image":id,"server_url":"http://sonar","scanner":{"image":"sonarsource/sonar-scanner-cli:latest"}})).is_err());
    }
}
