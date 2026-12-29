use async_trait::async_trait;
use camino::{Utf8Path, Utf8PathBuf};
use semver::Version;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::collections::{BTreeMap, BTreeSet};
use std::fmt::{self, Debug, Display, Formatter};
use std::path::PathBuf;
use std::time::Duration;
use tokio_util::sync::CancellationToken;
use url::Url;

pub trait EnvSource: Send + Sync {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError>;
    fn clone_box(&self) -> Box<dyn EnvSource>;
    #[doc(hidden)]
    fn allure_branch_context(&self) -> Option<(String, Option<String>)> {
        None
    }
}

#[derive(Clone, Debug, thiserror::Error)]
#[error("{message}")]
pub struct EnvError {
    message: String,
}

impl EnvError {
    pub fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}

impl Clone for Box<dyn EnvSource> {
    fn clone(&self) -> Self {
        self.clone_box()
    }
}

#[derive(Clone, Default)]
pub(crate) struct EmptyEnv;

impl EnvSource for EmptyEnv {
    fn get(&self, _name: &str) -> Result<Option<String>, EnvError> {
        Ok(None)
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

#[derive(Clone)]
#[allow(clippy::large_enum_variant)] // Parsed once; retain the public V1/V2 constructor shapes.
pub enum RawConfig {
    V1(RawConfigV1),
    V2(RawConfigV2),
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawConfigV1 {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sonar: Option<super::RawSonarConfig>,
    #[serde(default, skip_serializing_if = "SyntaxConfig::is_default")]
    pub syntax: SyntaxConfig,
    #[serde(default, skip_serializing_if = "SchedulingConfig::is_default")]
    pub scheduling: SchedulingConfig,
    pub version: u8,
    #[serde(default)]
    pub project: Option<String>,
    #[serde(default)]
    pub default_profile: Option<String>,
    #[serde(default)]
    pub default_pipeline: Option<String>,
    #[serde(default)]
    pub executor: Option<RawExecutorConfig>,
    #[serde(default)]
    pub infobase: Option<RawInfobaseConfig>,
    #[serde(default)]
    pub profiles: BTreeMap<String, RawProfileConfig>,
    #[serde(default)]
    pub prepare: RawPrepareConfig,
    pub pipelines: BTreeMap<String, Vec<RawStepSpec>>,
    #[serde(default)]
    pub allure: Option<RawAllureConfig>,
    #[serde(default)]
    pub gitflic: Option<RawGitFlicConfig>,
    #[serde(default)]
    pub telegram: Option<RawTelegramConfig>,
    #[serde(skip, default)]
    pub(crate) source_dir: PathBuf,
    #[serde(skip, default = "empty_env")]
    pub(crate) env: Box<dyn EnvSource>,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawConfigV2 {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sonar: Option<super::RawSonarConfig>,
    #[serde(default, skip_serializing_if = "SyntaxConfig::is_default")]
    pub syntax: SyntaxConfig,
    #[serde(default, skip_serializing_if = "SchedulingConfig::is_default")]
    pub scheduling: SchedulingConfig,
    pub version: u8,
    #[serde(default)]
    pub project: Option<String>,
    #[serde(default)]
    pub default_profile: Option<String>,
    #[serde(default)]
    pub default_pipeline: Option<String>,
    #[serde(default)]
    pub executor: Option<RawExecutorConfig>,
    #[serde(default)]
    pub infobase: Option<RawInfobaseConfig>,
    #[serde(default)]
    pub profiles: BTreeMap<String, RawProfileConfig>,
    #[serde(default)]
    pub prepare: RawPrepareConfig,
    pub pipelines: BTreeMap<String, super::PipelineDefinition>,
    #[serde(default)]
    pub report: RawReportConfig,
    #[serde(default)]
    pub release: RawReleaseConfig,
    #[serde(default)]
    pub notify: RawNotifyConfig,
    #[serde(default)]
    pub cleanup: RawCleanupConfig,
    #[serde(skip, default)]
    pub(crate) source_dir: PathBuf,
    #[serde(skip, default = "empty_env")]
    pub(crate) env: Box<dyn EnvSource>,
}

#[derive(Deserialize)]
struct RawVersion {
    version: u8,
}

impl<'de> Deserialize<'de> for RawConfig {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        use serde::de::Error as _;

        let value = serde_json::Value::deserialize(deserializer)?;
        let version = serde_json::from_value::<RawVersion>(value.clone())
            .map_err(D::Error::custom)?
            .version;
        match version {
            1 => {
                let config: RawConfigV1 = serde_json::from_value(value).map_err(D::Error::custom)?;
                for steps in config.pipelines.values() {
                    super::pipeline_definition::validate_legacy_steps(steps).map_err(D::Error::custom)?;
                }
                Ok(Self::V1(config))
            }
            2 => serde_json::from_value(value)
                .map(Self::V2)
                .map_err(D::Error::custom),
            _ => Err(D::Error::custom(format!(
                "unsupported configuration version {version}"
            ))),
        }
    }
}

impl Serialize for RawConfig {
    fn serialize<S>(&self, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        match self {
            Self::V1(config) => config.serialize(serializer),
            Self::V2(config) => config.serialize(serializer),
        }
    }
}

pub(crate) struct NormalizedRawConfig {
    pub sonar: Option<super::RawSonarConfig>,
    pub syntax: SyntaxConfig,
    pub scheduling: SchedulingConfig,
    pub version: u8,
    pub project: Option<String>,
    pub default_profile: Option<String>,
    pub default_pipeline: Option<String>,
    pub executor: Option<RawExecutorConfig>,
    pub infobase: Option<RawInfobaseConfig>,
    pub profiles: BTreeMap<String, RawProfileConfig>,
    pub prepare: RawPrepareConfig,
    pub pipelines: BTreeMap<String, super::PipelineDefinition>,
    pub allure: Option<RawAllureConfig>,
    pub gitflic: Option<RawGitFlicConfig>,
    pub gitlab: Option<RawGitLabConfig>,
    pub telegram: Option<RawTelegramConfig>,
    pub notification: RawNotificationSettings,
    pub cleanup: RawCleanupConfig,
    pub source_dir: PathBuf,
    pub env: Box<dyn EnvSource>,
}

impl RawConfig {
    pub fn default_pipeline(&self) -> Option<&str> {
        match self {
            Self::V1(config) => config.default_pipeline.as_deref(),
            Self::V2(config) => config.default_pipeline.as_deref(),
        }
    }

    pub(crate) fn set_runtime(&mut self, source_dir: PathBuf, env: Box<dyn EnvSource>) {
        match self {
            Self::V1(config) => {
                config.source_dir = source_dir;
                config.env = env;
            }
            Self::V2(config) => {
                config.source_dir = source_dir;
                config.env = env;
            }
        }
    }

    pub(crate) fn into_normalized(self) -> NormalizedRawConfig {
        match self {
            Self::V1(config) => NormalizedRawConfig {
                sonar: config.sonar,
                syntax: config.syntax,
                scheduling: config.scheduling,
                version: config.version,
                project: config.project,
                default_profile: config.default_profile,
                default_pipeline: config.default_pipeline,
                executor: config.executor,
                infobase: config.infobase,
                profiles: config.profiles,
                prepare: config.prepare,
                pipelines: config.pipelines.into_iter().map(|(name, steps)| (name, steps.into())).collect(),
                allure: config.allure,
                gitflic: config.gitflic,
                gitlab: None,
                telegram: config.telegram,
                notification: RawNotificationSettings::default(),
                cleanup: RawCleanupConfig::default(),
                source_dir: config.source_dir,
                env: config.env,
            },
            Self::V2(config) => NormalizedRawConfig {
                sonar: config.sonar,
                syntax: config.syntax,
                scheduling: config.scheduling,
                version: config.version,
                project: config.project,
                default_profile: config.default_profile,
                default_pipeline: config.default_pipeline,
                executor: config.executor,
                infobase: config.infobase,
                profiles: config.profiles,
                prepare: config.prepare,
                pipelines: config.pipelines,
                allure: config.report.publish.allure,
                gitflic: config.release.publish.gitflic,
                gitlab: config.release.publish.gitlab,
                telegram: config.notify.send.telegram,
                notification: RawNotificationSettings {
                    title: config.notify.send.title,
                    locale: config.notify.send.locale,
                    timezone: config.notify.send.timezone,
                },
                cleanup: config.cleanup,
                source_dir: config.source_dir,
                env: config.env,
            },
        }
    }
}

fn empty_env() -> Box<dyn EnvSource> {
    Box::new(EmptyEnv)
}

impl Debug for RawConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawConfig")
            .field(
                "version",
                &match self {
                    Self::V1(config) => config.version,
                    Self::V2(config) => config.version,
                },
            )
            .field("contains_sensitive_values", &"[REDACTED]")
            .finish_non_exhaustive()
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase", deny_unknown_fields)]
pub enum RawExecutorConfig {
    Local {
        #[serde(default)]
        env: Vec<String>,
    },
    Docker {
        image: String,
        #[serde(default)]
        env: Vec<String>,
        #[serde(default)]
        extra_hosts: BTreeMap<String, String>,
        #[serde(default)]
        mounts: Vec<RawMountRequest>,
    },
}

impl RawConfig {
    pub fn override_execution_image(&mut self, reference: Option<&str>) -> Result<(), String> {
        let Some(reference) = reference else {
            return Ok(());
        };
        if reference.is_empty()
            || reference.len() > 1024
            || !reference.starts_with(|c: char| c.is_ascii_alphanumeric())
            || !reference
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || "._/:-@".contains(c))
        {
            return Err("invalid execution image reference".into());
        }
        fn replace(executor: &mut Option<RawExecutorConfig>, reference: &str) {
            if let Some(RawExecutorConfig::Docker { image, .. }) = executor {
                *image = reference.to_owned();
            }
        }
        let (executor, profiles) = match self {
            RawConfig::V1(value) => (&mut value.executor, &mut value.profiles),
            RawConfig::V2(value) => (&mut value.executor, &mut value.profiles),
        };
        replace(executor, reference);
        for profile in profiles.values_mut() {
            replace(&mut profile.executor, reference);
        }
        Ok(())
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawMountRequest {
    pub source: String,
    pub target: Utf8PathBuf,
    #[serde(default = "default_true")]
    pub read_only: bool,
}

fn default_true() -> bool {
    true
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "lowercase", deny_unknown_fields)]
// Configuration is built once; keeping the documented enum shape is clearer than boxing one case.
#[allow(clippy::large_enum_variant)]
pub enum RawInfobaseConfig {
    File {
        #[serde(default)]
        seed: Option<String>,
        #[serde(default)]
        user: Option<String>,
        #[serde(default)]
        password: Option<String>,
    },
    Server {
        seed: String,
        server: String,
        #[serde(default)]
        cluster_host: Option<String>,
        #[serde(default = "default_ras_port")]
        ras_port: u16,
        user: String,
        #[serde(default)]
        password: Option<String>,
        dbms: RawDbmsConfig,
        #[serde(default)]
        cluster_auth: Option<RawCredentials>,
        #[serde(default)]
        databases: DatabaseAssignments,
        locks: RawLockConfig,
    },
}

impl Debug for RawInfobaseConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Self::File { seed, user, .. } => formatter
                .debug_struct("File")
                .field("seed", seed)
                .field("user", user)
                .field("password", &"[REDACTED]")
                .finish(),
            Self::Server {
                seed,
                server,
                cluster_host,
                ras_port,
                user,
                dbms,
                cluster_auth,
                databases,
                locks,
                ..
            } => formatter
                .debug_struct("Server")
                .field("seed", seed)
                .field("server", server)
                .field("cluster_host", cluster_host)
                .field("ras_port", ras_port)
                .field("user", user)
                .field("password", &"[REDACTED]")
                .field("dbms", dbms)
                .field("cluster_auth", cluster_auth)
                .field("databases", databases)
                .field("locks", locks)
                .finish(),
        }
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawDbmsConfig {
    pub kind: DbmsKind,
    pub server: String,
    pub user: String,
    pub password: String,
}

impl Debug for RawDbmsConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawDbmsConfig")
            .field("kind", &self.kind)
            .field("server", &self.server)
            .field("user", &self.user)
            .field("password", &"[REDACTED]")
            .finish()
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawCredentials {
    pub user: String,
    pub password: String,
}

impl Debug for RawCredentials {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawCredentials")
            .field("user", &self.user)
            .field("password", &"[REDACTED]")
            .finish()
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
#[serde(default)]
pub struct DatabaseAssignments {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub syntax: Option<String>,
    pub prepare: String,
    pub yaxunit: String,
    pub va: String,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum DbmsKind {
    Postgresql,
    Mssql,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawProfileConfig {
    #[serde(default)]
    pub executor: Option<RawExecutorConfig>,
    #[serde(default)]
    pub infobase: Option<RawInfobaseConfig>,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawPrepareConfig {
    #[serde(default)]
    pub migration: RawMigrationConfig,
    #[serde(default)]
    pub after: Vec<RawExecSpec>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawMigrationConfig {
    #[serde(default)]
    pub close_epf: Option<String>,
    #[serde(default = "default_migration_timeout")]
    pub timeout: String,
    #[serde(default)]
    pub use_hw_licenses: bool,
}

impl Default for RawMigrationConfig {
    fn default() -> Self {
        Self {
            close_epf: None,
            timeout: default_migration_timeout(),
            use_hw_licenses: false,
        }
    }
}

fn default_migration_timeout() -> String {
    "20m".to_owned()
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawExecSpec {
    pub command: String,
    #[serde(default)]
    pub args: Vec<String>,
    #[serde(default)]
    pub cwd: Option<String>,
    #[serde(default)]
    pub env: Vec<String>,
    #[serde(default)]
    pub timeout: Option<String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(untagged)]
pub enum RawStepSpec {
    Short(String),
    Extended(Box<RawExtendedStep>),
}

#[derive(Clone, Debug, Default)]
pub enum Presence<T> {
    #[default]
    Missing,
    Null,
    Value(T),
}

impl<T> Presence<T> {
    pub fn is_missing(&self) -> bool {
        matches!(self, Self::Missing)
    }

    pub fn is_present(&self) -> bool {
        !self.is_missing()
    }

    pub fn value(&self) -> Option<&T> {
        match self {
            Self::Value(value) => Some(value),
            Self::Missing | Self::Null => None,
        }
    }
}

impl<'de, T: Deserialize<'de>> Deserialize<'de> for Presence<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        Ok(Option::<T>::deserialize(deserializer)?.map_or(Self::Null, Self::Value))
    }
}

impl<T: Serialize> Serialize for Presence<T> {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        match self {
            Self::Missing | Self::Null => serializer.serialize_none(),
            Self::Value(value) => value.serialize(serializer),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawExtendedStep {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub block: Option<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub database: Presence<String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub databases_by_profile: BTreeMap<String, Option<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub legacy_va_index: Option<usize>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub needs: Presence<Vec<String>>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub phase: Presence<super::GatewayPhase>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub name: Presence<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub success_of: Presence<Vec<String>>,
    #[serde(rename = "then", default, skip_serializing_if = "Presence::is_missing")]
    pub then_ids: Presence<Vec<String>>,
    #[serde(rename = "else", default, skip_serializing_if = "Presence::is_missing")]
    pub else_ids: Presence<Vec<String>>,
    pub step: String,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub extensions: Presence<Vec<String>>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub tag: Presence<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub untag: Presence<String>,
    #[serde(default)]
    pub timeout: Option<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub retry: Presence<u8>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub command: Presence<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub args: Presence<Vec<String>>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub cwd: Presence<String>,
    #[serde(default, skip_serializing_if = "Presence::is_missing")]
    pub env: Presence<Vec<String>>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawLockConfig {
    #[serde(default)]
    pub mode: LockMode,
    pub root: String,
    #[serde(default = "default_lock_timeout")]
    pub timeout: String,
}

fn default_lock_timeout() -> String {
    "30s".to_owned()
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum LockMode {
    #[default]
    Shared,
    Local,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawAllureConfig {
    pub service_url: String,
    pub project_id: String,
    pub request_timeout: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub auth: Option<RawAllureAuth>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub locks: Option<RawLockConfig>,
    #[serde(default)]
    pub publish_mode: PublishMode,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawAllureAuth {
    pub enabled: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub username: Option<String>,
    #[serde(
        default,
        deserialize_with = "allure_reference",
        skip_serializing_if = "Option::is_none"
    )]
    pub password: Option<String>,
}

// Reject literals before a disabled or unused integration reaches a CI snapshot.
fn allure_reference<'de, D: Deserializer<'de>>(d: D) -> Result<Option<String>, D::Error> {
    let Some(value) = Option::<String>::deserialize(d)? else {
        return Ok(None);
    };
    if !matches!(super::SecretRef::from_interpolation(&value), Some(Ok(_))) {
        return Err(serde::de::Error::custom(
            "Allure password requires an environment reference",
        ));
    }
    Ok(Some(value))
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawGitFlicConfig {
    pub api_url: String,
    pub project: String,
    pub token: String,
    #[serde(default)]
    pub registry_token: Option<String>,
    pub connect_timeout: String,
    pub request_timeout: String,
    #[serde(default)]
    pub publish_mode: PublishMode,
    #[serde(default = "default_snapshot_retention")]
    pub snapshot_retention: usize,
}

fn default_snapshot_retention() -> usize {
    5
}

impl Debug for RawGitFlicConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawGitFlicConfig")
            .field("api_url", &self.api_url)
            .field("project", &self.project)
            .field("token", &"[REDACTED]")
            .field("registry_token", &"[REDACTED]")
            .field("connect_timeout", &self.connect_timeout)
            .field("request_timeout", &self.request_timeout)
            .field("publish_mode", &self.publish_mode)
            .field("snapshot_retention", &self.snapshot_retention)
            .finish()
    }
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawTelegramConfig {
    pub api_url: String,
    pub chat_id: String,
    pub token: String,
    pub request_timeout: String,
    #[serde(default)]
    pub publish_mode: PublishMode,
}

impl Debug for RawTelegramConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawTelegramConfig")
            .field("api_url", &self.api_url)
            .field("chat_id", &self.chat_id)
            .field("token", &"[REDACTED]")
            .field("request_timeout", &self.request_timeout)
            .field("publish_mode", &self.publish_mode)
            .finish()
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawReportConfig {
    #[serde(default)]
    pub publish: RawReportPublishConfig,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawReportPublishConfig {
    #[serde(default)]
    pub allure: Option<RawAllureConfig>,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawReleaseConfig {
    #[serde(default)]
    pub publish: RawReleasePublishConfig,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawReleasePublishConfig {
    #[serde(default)]
    pub gitflic: Option<RawGitFlicConfig>,
    #[serde(default)]
    pub gitlab: Option<RawGitLabConfig>,
}

#[derive(Clone, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawGitLabConfig {
    pub api_url: String,
    pub project: String,
    pub token: String,
    #[serde(default)]
    pub registry_token: Option<String>,
    pub connect_timeout: String,
    pub request_timeout: String,
    #[serde(default)]
    pub publish_mode: PublishMode,
    #[serde(default = "default_snapshot_retention")]
    pub snapshot_retention: usize,
    #[serde(
        default,
        skip_serializing_if = "RawGitLabConfig::tls_verification_enabled"
    )]
    pub insecure_skip_tls_verify: bool,
}

impl RawGitLabConfig {
    fn tls_verification_enabled(insecure_skip_tls_verify: &bool) -> bool {
        !*insecure_skip_tls_verify
    }
}

impl Debug for RawGitLabConfig {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RawGitLabConfig")
            .field("api_url", &self.api_url)
            .field("project", &self.project)
            .field("token", &"[REDACTED]")
            .field("registry_token", &"[REDACTED]")
            .field("connect_timeout", &self.connect_timeout)
            .field("request_timeout", &self.request_timeout)
            .field("publish_mode", &self.publish_mode)
            .field("snapshot_retention", &self.snapshot_retention)
            .field("insecure_skip_tls_verify", &self.insecure_skip_tls_verify)
            .finish()
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawNotifyConfig {
    #[serde(default)]
    pub send: RawNotifySendConfig,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawNotifySendConfig {
    #[serde(default = "default_notification_title")]
    pub title: String,
    #[serde(default = "default_notification_locale")]
    pub locale: String,
    #[serde(default = "default_notification_timezone")]
    pub timezone: String,
    #[serde(default)]
    pub telegram: Option<RawTelegramConfig>,
}

impl Default for RawNotifySendConfig {
    fn default() -> Self {
        Self {
            title: default_notification_title(),
            locale: default_notification_locale(),
            timezone: default_notification_timezone(),
            telegram: None,
        }
    }
}

fn default_notification_title() -> String {
    "v8-ci".to_owned()
}

fn default_notification_locale() -> String {
    "ru-RU".to_owned()
}

fn default_notification_timezone() -> String {
    "Europe/Moscow".to_owned()
}

#[derive(Clone, Debug)]
pub struct RawNotificationSettings {
    pub title: String,
    pub locale: String,
    pub timezone: String,
}

impl Default for RawNotificationSettings {
    fn default() -> Self {
        Self {
            title: default_notification_title(),
            locale: default_notification_locale(),
            timezone: default_notification_timezone(),
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RawCleanupConfig {
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default = "default_cleanup_timeout")]
    pub timeout: String,
}

impl Default for RawCleanupConfig {
    fn default() -> Self {
        Self {
            enabled: true,
            timeout: default_cleanup_timeout(),
        }
    }
}

fn default_cleanup_timeout() -> String {
    "10m".to_owned()
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum PublishMode {
    #[default]
    Disabled,
    DryRun,
    Live,
}

#[derive(Clone, Debug)]
pub struct HostPolicy {
    pub sonar_mounts: Vec<super::SonarMountGrant>,
    pub allowed_env: BTreeSet<String>,
    pub mount_roots: Vec<PathBuf>,
    pub approved_shared_lock_roots: BTreeSet<PathBuf>,
    pub allure_recovery: Option<AllureRecoverySource>,
    pub continuation: ContinuationPolicy,
}

#[derive(Clone, Debug)]
pub struct AllureRecoverySource {
    pub service_url: url::Url,
    pub projects_root: PathBuf,
    pub lock_root: PathBuf,
}

impl HostPolicy {
    pub fn deny_all() -> Self {
        Self {
            sonar_mounts: Vec::new(),
            allowed_env: BTreeSet::new(),
            mount_roots: Vec::new(),
            approved_shared_lock_roots: BTreeSet::new(),
            allure_recovery: None,
            continuation: ContinuationPolicy::disabled(),
        }
    }

    pub fn continuation(&self) -> &ContinuationPolicy {
        &self.continuation
    }
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ContinuationPolicy {
    pub managed_state_roots: BTreeMap<String, PathBuf>,
    pub ci_export_roots: Vec<PathBuf>,
    pub durable_lock_root: PathBuf,
    pub runner_instance_id: String,
    pub process_lease: Duration,
    pub max_handoff_bytes: u64,
    pub max_handoff_files: u32,
    pub max_handoff_file_bytes: u64,
    pub trusted_tool_roots: Vec<PathBuf>,
}

impl ContinuationPolicy {
    pub const PROTOCOL_MAX_HANDOFF_BYTES: u64 = 64 * 1024 * 1024;
    pub const PROTOCOL_MAX_HANDOFF_FILE_BYTES: u64 = 16 * 1024 * 1024;
    pub const PROTOCOL_MAX_HANDOFF_FILES: u32 = 2_048;
    pub fn disabled() -> Self {
        Self {
            managed_state_roots: BTreeMap::new(),
            ci_export_roots: Vec::new(),
            durable_lock_root: PathBuf::new(),
            runner_instance_id: String::new(),
            process_lease: Duration::ZERO,
            max_handoff_bytes: 0,
            max_handoff_files: 0,
            max_handoff_file_bytes: 0,
            trusted_tool_roots: Vec::new(),
        }
    }

    pub fn is_enabled(&self) -> bool {
        self != &Self::disabled()
    }

    pub fn validate(&self) -> Result<(), ContinuationPolicyError> {
        if !self.is_enabled() {
            return Ok(());
        }
        let valid_id = !self.runner_instance_id.is_empty()
            && self.runner_instance_id.len() <= 256
            && !self.runner_instance_id.chars().any(char::is_control);
        let roots_are_absolute = self
            .managed_state_roots
            .iter()
            .all(|(id, root)| !id.is_empty() && id.len() <= 128 && root.is_absolute())
            && self.ci_export_roots.iter().all(|root| root.is_absolute())
            && self
                .trusted_tool_roots
                .iter()
                .all(|root| root.is_absolute())
            && self.durable_lock_root.is_absolute();
        if self.managed_state_roots.is_empty()
            || self.ci_export_roots.is_empty()
            || self.trusted_tool_roots.is_empty()
            || !valid_id
            || !roots_are_absolute
            || self.process_lease.is_zero()
            || self.max_handoff_bytes == 0
            || self.max_handoff_files == 0
            || self.max_handoff_file_bytes == 0
            || self.max_handoff_file_bytes > self.max_handoff_bytes
            || self.max_handoff_bytes > Self::PROTOCOL_MAX_HANDOFF_BYTES
            || self.max_handoff_file_bytes > Self::PROTOCOL_MAX_HANDOFF_FILE_BYTES
            || self.max_handoff_files > Self::PROTOCOL_MAX_HANDOFF_FILES
        {
            return Err(ContinuationPolicyError::Invalid);
        }
        Ok(())
    }
}

impl Default for ContinuationPolicy {
    fn default() -> Self {
        Self::disabled()
    }
}

#[derive(Clone, Debug, thiserror::Error, Eq, PartialEq)]
pub enum ContinuationPolicyError {
    #[error("invalid continuation host policy")]
    Invalid,
}

#[derive(Clone, Debug, Default)]
pub struct Selection {
    pub profile: Option<String>,
    pub pipeline: Option<String>,
}

impl Selection {
    pub fn profile(name: impl Into<String>) -> Self {
        Self {
            profile: Some(name.into()),
            pipeline: None,
        }
    }
}

#[derive(Clone, Eq, Ord, PartialEq, PartialOrd)]
pub struct SecretString(String);

impl SecretString {
    pub fn new(value: impl Into<String>) -> Self {
        Self(value.into())
    }

    pub fn expose_secret(&self) -> &str {
        &self.0
    }
}

impl Debug for SecretString {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter.write_str("SecretString([REDACTED])")
    }
}

impl Display for SecretString {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter.write_str("[REDACTED]")
    }
}

#[derive(Clone, Default)]
pub struct RedactionSet(BTreeSet<SecretString>);

impl RedactionSet {
    /// Binds recovery to the original secret values without persisting them.
    pub(crate) fn recovery_fingerprint(&self, nonce: &str) -> String {
        use sha2::{Digest, Sha256};
        let mut digest = Sha256::new();
        digest.update(b"v8-ci.prepare.redactions.v1\0");
        digest.update(nonce.as_bytes());
        for value in &self.0 {
            let bytes = value.expose_secret().as_bytes();
            digest.update((bytes.len() as u64).to_le_bytes());
            digest.update(bytes);
        }
        format!("{:x}", digest.finalize())
    }

    pub fn from_secrets(values: impl IntoIterator<Item = SecretString>) -> Self {
        let mut redactions = Self::default();
        for value in values {
            redactions.insert(value);
        }
        redactions
    }

    pub(crate) fn insert(&mut self, value: SecretString) {
        if !value.expose_secret().is_empty() {
            self.0.insert(value);
        }
    }

    pub fn redact(&self, text: &str) -> String {
        let mut secrets = self.0.iter().collect::<Vec<_>>();
        secrets.sort_by_key(|secret| std::cmp::Reverse(secret.expose_secret().len()));
        secrets
            .into_iter()
            .fold(text.to_owned(), |redacted, secret| {
                redacted.replace(secret.expose_secret(), "[REDACTED]")
            })
    }

    pub(crate) fn longest_secret_bytes(&self) -> usize {
        self.0
            .iter()
            .map(|secret| secret.expose_secret().len())
            .max()
            .unwrap_or(0)
    }

    pub(crate) fn safe_stream_split(&self, bytes: &[u8], proposed: usize) -> usize {
        self.0.iter().fold(proposed, |split, secret| {
            let secret = secret.expose_secret().as_bytes();
            bytes
                .windows(secret.len())
                .enumerate()
                .filter(|(start, window)| {
                    *window == secret && *start < split && start + secret.len() > split
                })
                .map(|(start, _)| start)
                .min()
                .unwrap_or(split)
        })
    }

    pub(crate) fn merged(&self, other: &Self) -> Self {
        let mut merged = self.clone();
        merged.0.extend(other.0.iter().cloned());
        merged
    }

    pub(crate) fn contains_secret_bytes(&self, bytes: &[u8]) -> bool {
        self.0.iter().any(|secret| {
            let value = secret.expose_secret().as_bytes();
            !value.is_empty() && bytes.windows(value.len()).any(|window| window == value)
        })
    }

    pub(crate) fn redact_output(&self, text: &str, truncated: bool) -> String {
        let withheld = if truncated {
            self.0
                .iter()
                .filter_map(|secret| {
                    let secret = secret.expose_secret();
                    (1..secret.len().min(text.len() + 1)).rev().find(|length| {
                        text.is_char_boundary(text.len() - *length)
                            && secret.starts_with(&text[text.len() - *length..])
                    })
                })
                .max()
                .unwrap_or(0)
        } else {
            0
        };
        let mut redacted = self.redact(&text[..text.len() - withheld]);
        if withheld > 0 {
            redacted.push_str("[REDACTED]");
        }
        redacted
    }
}

impl Debug for RedactionSet {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("RedactionSet")
            .field("secret_count", &self.0.len())
            .finish()
    }
}

#[derive(Clone, Debug)]
pub struct ResolvedConfig {
    pub(crate) runtime_requires_runner: bool,
    pub(crate) assignments_from_plan: bool,
    pub sonar: Option<super::SonarConfig>,
    pub execution_scope: Option<ExecutionScope>,
    pub syntax: SyntaxConfig,
    pub scheduling: SchedulingConfig,
    pub version: u8,
    pub project: PathBuf,
    pub selected_profile: Option<String>,
    pub default_pipeline: Option<String>,
    pub executor: ExecutorConfig,
    pub infobase: InfobaseConfig,
    pub prepare: PrepareConfig,
    pub pipelines: BTreeMap<String, PipelineConfig>,
    pub(crate) expanded_pipelines: BTreeMap<String, super::PipelineDefinition>,
    pub allure: Option<AllureConfig>,
    pub gitflic: Option<GitFlicConfig>,
    pub gitlab: Option<GitLabConfig>,
    pub telegram: Option<TelegramConfig>,
    pub providers: ResolvedProviders,
    pub notification: NotificationSettings,
    pub cleanup: CleanupConfig,
    pub redactions: RedactionSet,
    pub policy: HostPolicy,
}

#[derive(Clone, Debug)]
pub struct ExecutionScope {
    pub selection: crate::domain::StageSelection,
    pub catalog: crate::domain::SelectionCatalog,
    pub positions: BTreeSet<usize>,
    pub kinds: BTreeSet<StepKind>,
    pub pipeline: String,
}

#[derive(Clone, Debug, Default)]
pub struct ResolvedProviders {
    pub report_publish: Option<AllureConfig>,
    pub release_publish: ReleasePublishProviders,
    pub notify_send: NotifySendProviders,
}

#[derive(Clone, Debug, Default)]
pub struct ReleasePublishProviders {
    pub gitflic: Option<GitFlicConfig>,
    pub gitlab: Option<GitLabConfig>,
}

#[derive(Clone, Debug, Default)]
pub struct NotifySendProviders {
    pub telegram: Option<TelegramConfig>,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct NotificationSettings {
    pub title: String,
    pub locale: String,
    pub timezone: String,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct CleanupConfig {
    pub enabled: bool,
    pub timeout: Duration,
}

impl ResolvedConfig {
    pub(crate) fn for_plan<'a>(&'a self, plan: &crate::domain::Plan) -> std::borrow::Cow<'a, Self> {
        if matches!(self.infobase, InfobaseConfig::Server(_))
            && let Some(assignments) = super::databases_for_plan(plan)
        {
            let mut config = self.clone();
            let InfobaseConfig::Server(server) = &mut config.infobase else {
                unreachable!("server profile checked above");
            };
            server.databases = assignments;
            config.assignments_from_plan = true;
            return std::borrow::Cow::Owned(config);
        }
        std::borrow::Cow::Borrowed(self)
    }

    pub fn requires_runner(&self) -> bool {
        self.execution_scope
            .as_ref()
            .map_or(self.runtime_requires_runner, |scope| {
                scope.kinds.iter().any(|kind| {
                    matches!(
                        kind,
                        StepKind::Prepare
                            | StepKind::Syntax
                            | StepKind::Yaxunit
                            | StepKind::Va
                            | StepKind::MakeCf
                            | StepKind::MakeCfe
                    )
                })
            })
    }
    pub fn pipeline(&self, name: &str) -> Option<&PipelineConfig> {
        self.pipelines.get(name)
    }
}

#[derive(Clone, Debug)]
pub enum ExecutorConfig {
    Local(LocalExecutorConfig),
    Docker(DockerExecutorConfig),
}

#[derive(Clone, Debug)]
pub struct LocalExecutorConfig {
    pub env: BTreeMap<String, SecretString>,
}

#[derive(Clone, Debug)]
pub struct DockerExecutorConfig {
    pub image: String,
    pub env: BTreeMap<String, SecretString>,
    pub extra_hosts: BTreeMap<String, String>,
    pub mounts: Vec<MountRequest>,
}

#[derive(Clone, Debug)]
pub struct MountRequest {
    pub source: PathBuf,
    pub target: Utf8PathBuf,
    pub read_only: bool,
}

#[derive(Clone, Debug)]
// Configuration is built once; keeping the documented enum shape is clearer than boxing one case.
#[allow(clippy::large_enum_variant)]
pub enum InfobaseConfig {
    File(FileInfobaseConfig),
    Server(ServerInfobaseConfig),
}

#[derive(Clone, Debug)]
pub struct FileInfobaseConfig {
    pub seed: InfobaseSource,
    pub user: Option<String>,
    pub password: Option<SecretString>,
}

#[derive(Clone, Debug)]
pub struct ServerInfobaseConfig {
    pub seed: InfobaseSource,
    pub server: String,
    pub cluster_host: Option<String>,
    pub ras_port: u16,
    pub user: String,
    pub password: Option<SecretString>,
    pub dbms: DbmsConfig,
    pub cluster_auth: Option<Credentials>,
    pub databases: DatabaseAssignments,
    pub locks: LockConfig,
}

fn default_ras_port() -> u16 {
    1545
}

#[derive(Clone, Debug)]
pub struct DbmsConfig {
    pub kind: DbmsKind,
    pub server: String,
    pub user: String,
    pub password: SecretString,
}

#[derive(Clone, Debug)]
pub struct Credentials {
    pub user: String,
    pub password: SecretString,
}

#[derive(Clone, Debug)]
pub enum SeedLocator {
    Host(PathBuf),
    Image(Utf8PathBuf),
}

impl SeedLocator {
    pub fn scope(&self) -> SeedScope {
        match self {
            Self::Host(_) => SeedScope::Host,
            Self::Image(_) => SeedScope::Image,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SeedScope {
    Host,
    Image,
}

#[derive(Clone, Debug)]
pub enum InfobaseSource {
    Empty,
    File1Cd(SeedLocator),
    DumpDt(SeedLocator),
}

#[derive(Clone, Debug)]
pub struct LockConfig {
    pub mode: LockMode,
    pub root: PathBuf,
    pub timeout: Duration,
}

#[derive(Clone, Debug)]
pub struct PrepareConfig {
    pub migration: MigrationConfig,
    pub after: Vec<ExecSpec>,
}

#[derive(Clone, Debug)]
pub struct MigrationConfig {
    pub close_epf: Option<SeedLocator>,
    pub timeout: Duration,
    pub use_hw_licenses: bool,
}

#[derive(Clone, Debug)]
pub struct PipelineConfig<E = ExecSpec> {
    pub execution_mode: PipelineExecutionMode,
    pub steps: Vec<StepSpec<E>>,
}

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum PipelineExecutionMode {
    #[default]
    Legacy,
    Graph,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SyntaxConfig {
    #[serde(skip)]
    pub(crate) frozen_platform: Option<serde_json::Value>,
    #[serde(skip)]
    pub(crate) frozen_exceptions: Option<Vec<u8>>,
    #[serde(default)]
    pub exception_file: Option<PathBuf>,
    #[serde(default = "default_syntax_modes")]
    pub modes: Vec<String>,
}

fn default_syntax_modes() -> Vec<String> {
    [
        "thin-client",
        "server",
        "unreference-procedures",
        "handlers-existence",
        "empty-handlers",
        "extended-modules-check",
    ]
    .map(str::to_owned)
    .to_vec()
}

impl Default for SyntaxConfig {
    fn default() -> Self {
        Self {
            frozen_platform: None,
            frozen_exceptions: None,
            exception_file: None,
            modes: default_syntax_modes(),
        }
    }
}

impl SyntaxConfig {
    fn is_default(&self) -> bool {
        self.exception_file.is_none() && self.modes == default_syntax_modes()
    }
    pub fn exception_bytes(&self) -> Option<&[u8]> {
        self.frozen_exceptions.as_deref()
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SchedulingConfig {
    #[serde(default = "default_max_parallel")]
    pub max_parallel: usize,
}
fn default_max_parallel() -> usize {
    4
}
impl Default for SchedulingConfig {
    fn default() -> Self {
        Self {
            max_parallel: default_max_parallel(),
        }
    }
}

impl SchedulingConfig {
    fn is_default(&self) -> bool {
        self.max_parallel == default_max_parallel()
    }
}

#[derive(Clone, Debug)]
pub enum StepSpec<E = ExecSpec> {
    BuiltIn {
        needs: Option<Vec<crate::domain::StepId>>,
        step: StepKind,
        va_selection: Option<VaStepSelection>,
        extensions: Option<Vec<String>>,
        timeout: Option<Duration>,
        retry: u8,
    },
    Exec(E),
    Gateway(super::GatewaySpec),
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct VaStepSelection {
    pub tag: Vec<String>,
    pub untag: Vec<String>,
}

impl DatabaseAssignments {
    /// Ordered consumer names; individual entries are checked before execution.
    pub fn va_names(&self) -> Vec<&str> {
        self.va.split(',').map(str::trim).collect()
    }

    pub fn validate_names(&self) -> Result<(), ConfigError> {
        let mut names = BTreeSet::new();
        for name in [self.prepare.trim(), self.yaxunit.trim()]
            .into_iter()
            .chain(self.va_names())
        {
            if name.is_empty() || !names.insert(name.to_lowercase()) {
                return Err(ConfigError::InvalidDatabaseAssignments);
            }
        }
        Ok(())
    }
}

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize, Deserialize)]
pub enum StepKind {
    #[serde(rename = "sonar.scan")]
    SonarScan,
    #[serde(rename = "v8.syntax")]
    Syntax,
    #[serde(rename = "v8.prepare")]
    Prepare,
    #[serde(rename = "v8.test.yaxunit")]
    Yaxunit,
    #[serde(rename = "v8.test.va")]
    Va,
    #[serde(rename = "report.publish")]
    ReportPublish,
    #[serde(rename = "v8.make.cf")]
    MakeCf,
    #[serde(rename = "v8.make.cfe")]
    MakeCfe,
    #[serde(rename = "release.publish")]
    ReleasePublish,
    #[serde(rename = "notify.send")]
    NotifySend,
    #[serde(rename = "v8.cleanup")]
    Cleanup,
}

impl StepKind {
    pub(crate) fn is_release_builder(self) -> bool {
        matches!(self, Self::MakeCf | Self::MakeCfe)
    }

    pub fn is_test(self) -> bool {
        matches!(self, Self::Syntax | Self::Yaxunit | Self::Va)
    }

    pub const fn identity(self) -> &'static str {
        match self {
            Self::SonarScan => "sonar.scan",
            Self::Syntax => "v8.syntax",
            Self::Prepare => "v8.prepare",
            Self::Yaxunit => "v8.test.yaxunit",
            Self::Va => "v8.test.va",
            Self::ReportPublish => "report.publish",
            Self::MakeCf => "v8.make.cf",
            Self::MakeCfe => "v8.make.cfe",
            Self::ReleasePublish => "release.publish",
            Self::NotifySend => "notify.send",
            Self::Cleanup => "v8.cleanup",
        }
    }

    pub fn from_identity(value: &str) -> Option<Self> {
        [
            Self::SonarScan,
            Self::Syntax,
            Self::Prepare,
            Self::Yaxunit,
            Self::Va,
            Self::ReportPublish,
            Self::MakeCf,
            Self::MakeCfe,
            Self::ReleasePublish,
            Self::NotifySend,
            Self::Cleanup,
        ]
        .into_iter()
        .find(|kind| kind.identity() == value)
    }
}

#[derive(Clone, Debug)]
pub struct ExecSpec {
    pub command: PathBuf,
    pub args: Vec<String>,
    pub cwd: PathBuf,
    pub env: BTreeMap<String, SecretString>,
    pub timeout: Option<Duration>,
}

#[derive(Clone, Debug)]
pub struct AllureConfig {
    pub auth: Option<AllureAuth>,
    pub branch_context: Option<(String, Option<String>)>,
    pub service_url: Url,
    pub project_id: String,
    pub request_timeout: Duration,
    pub locks: LockConfig,
    pub publish_mode: PublishMode,
}

#[derive(Clone, Debug)]
pub struct AllureAuth {
    pub username: SecretString,
    pub password: SecretString,
}

#[derive(Clone, Debug)]
pub struct GitFlicConfig {
    pub api_url: Url,
    pub project: String,
    pub token: SecretString,
    pub registry_token: SecretString,
    pub connect_timeout: Duration,
    pub request_timeout: Duration,
    pub publish_mode: PublishMode,
    pub snapshot_retention: usize,
    pub insecure_skip_tls_verify: bool,
}

pub type GitLabConfig = GitFlicConfig;

#[derive(Clone, Debug)]
pub struct TelegramConfig {
    pub api_url: Url,
    pub chat_id: String,
    pub token: SecretString,
    pub request_timeout: Duration,
    pub publish_mode: PublishMode,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct RuntimeVersion {
    pub name: String,
    pub version: Version,
}

#[async_trait]
pub trait RuntimeProbe: Send + Sync {
    async fn runner_version(
        &self,
        executor: &ExecutorConfig,
        cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError>;

    async fn server_ref_exists(
        &self,
        config: &ServerInfobaseConfig,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError>;

    async fn image_path_exists(
        &self,
        executor: &DockerExecutorConfig,
        path: &Utf8Path,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError>;
}

#[derive(Debug, thiserror::Error)]
pub enum ConfigError {
    #[error("invalid syntax configuration: {reason}")]
    InvalidSyntaxConfig { reason: String },
    #[error("scheduling.max_parallel must be greater than zero")]
    InvalidScheduling,
    #[error("all v8.test.va steps must form one contiguous block")]
    SplitVaBlock,
    #[error("invalid VA tag list in {field}: {value}")]
    InvalidVaTags { field: &'static str, value: String },
    #[error("server database names must be nonempty and unique across prepare, yaxunit and VA")]
    InvalidDatabaseAssignments,
    #[error("stage {stage}: {reason}")]
    StepDatabaseAssignment { stage: String, reason: &'static str },
    #[error("stage {stage}: database is already assigned to stage {first}")]
    DuplicateStageDatabase { stage: String, first: String },
    #[error("pipeline {pipeline} has {groups} VA groups but databases.va has {databases} names")]
    VaDatabaseCount {
        pipeline: String,
        groups: usize,
        databases: usize,
    },
    #[error("cannot read configuration {path}: {message}")]
    Io { path: PathBuf, message: String },
    #[error("invalid YAML configuration: {message}")]
    Yaml { message: String },
    #[error("unsupported configuration version {version}")]
    UnsupportedVersion { version: u8 },
    #[error("environment variable {name} is not administratively allowed")]
    EnvNotAllowed { name: String },
    #[error("required environment variable {name} is missing")]
    MissingEnv { name: String },
    #[error("cannot access environment variable {name}: {message}")]
    EnvAccess { name: String, message: String },
    #[error("{field} interpolation must use the complete form ${{NAME}}")]
    InvalidInterpolation { field: String },
    #[error("profile {name} does not exist")]
    UnknownProfile { name: String },
    #[error("default pipeline {name} does not exist")]
    UnknownDefaultPipeline { name: String },
    #[error("configuration requires an infobase")]
    MissingInfobase,
    #[error("mount source {path} is outside allowed roots")]
    MountDenied { path: PathBuf },
    #[error("configured {category} {path} cannot be resolved: {message}")]
    PolicyPathUnavailable {
        category: String,
        path: PathBuf,
        message: String,
    },
    #[error("requested {category} {path} cannot be resolved: {message}")]
    HostPathUnavailable {
        category: String,
        path: PathBuf,
        message: String,
    },
    #[error("image path must be an absolute POSIX path: {path}")]
    InvalidImagePath { path: String },
    #[error("invalid Docker host mapping {host}={address}")]
    InvalidHostMapping { host: String, address: String },
    #[error("image-scoped locator requires the Docker executor")]
    ImageLocatorWithLocalExecutor,
    #[error("server infobase requires a seed")]
    ServerSeedRequired,
    #[error("server infobase seed must be a .dt dump")]
    ServerSeedMustBeDump,
    #[error("retry is allowed only for test step {step}")]
    InvalidRetry { step: String },
    #[error("step {step} has invalid fields: {fields:?}")]
    InvalidStepFields { step: String, fields: Vec<String> },
    #[error("shared lock root {root} is not administratively approved")]
    UnapprovedSharedLockRoot { root: PathBuf },
    #[error("Docker mount targets overlap: {first} and {second}")]
    OverlappingDockerTarget {
        first: Utf8PathBuf,
        second: Utf8PathBuf,
    },
    #[error("unknown pipeline step {step}")]
    UnknownStep { step: String },
    #[error("invalid graph input for {step}: {required}")]
    InvalidGraphInput { step: String, required: String },
    #[error("invalid duration {value}")]
    InvalidDuration { value: String },
    #[error("invalid URL in {field}")]
    InvalidUrl { field: String },
    #[error("invalid {integration} endpoint: {reason}")]
    InvalidIntegrationEndpoint { integration: String, reason: String },
    #[error("host seed {path} cannot be resolved: {message}")]
    InvalidHostSeed { path: PathBuf, message: String },
    #[error("runtime validation was cancelled")]
    Cancelled,
    #[error("runtime probe failed: {message}")]
    RuntimeProbe { message: String },
    #[error("runtime probe cleanup is uncertain: {message}")]
    CleanupUncertain { message: String },
    #[error("unsupported v8-runner version {actual}; supported versions: {expected}")]
    UnsupportedRunnerVersion {
        expected: &'static str,
        actual: Version,
    },
    #[error("runtime path is missing: {path}")]
    RuntimePathMissing { path: String },
    #[error("registered server database Ref is missing: {reference}")]
    ServerRefMissing { reference: String },
}
