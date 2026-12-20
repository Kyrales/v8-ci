use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;
use thiserror::Error;

use super::{EnvSource, RawConfig, RawConfigV2, RawInfobaseConfig, Selection};

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize, Deserialize)]
#[serde(transparent)]
pub struct SecretRef(String);

impl SecretRef {
    pub fn new(name: impl Into<String>) -> Result<Self, SnapshotError> {
        let name = name.into();
        let mut bytes = name.bytes();
        if !bytes
            .next()
            .is_some_and(|byte| byte.is_ascii_alphabetic() || byte == b'_')
            || !bytes.all(|byte| byte.is_ascii_alphanumeric() || byte == b'_')
        {
            return Err(SnapshotError::InvalidSecretRef);
        }
        Ok(Self(name))
    }

    pub fn env_name(&self) -> &str {
        &self.0
    }

    pub(super) fn from_interpolation(value: &str) -> Option<Result<Self, SnapshotError>> {
        value
            .strip_prefix("${")
            .and_then(|value| value.strip_suffix('}'))
            .filter(|name| !name.contains(['$', '{', '}']))
            .map(|name| Self::new(name.to_owned()))
    }
}

impl RawConfig {
    /// Minimal original cleanup access, independent of future project YAML.
    /// Only reference-based credentials are accepted; no resolved secret is saved.
    pub fn cleanup_snapshot(
        &self,
        selection: &Selection,
    ) -> Result<CanonicalConfigSnapshot, SnapshotError> {
        self.cleanup_config(selection)?
            .canonical_snapshot(&Selection::default())
    }

    /// Transient access configuration; unlike a snapshot, may contain literal
    /// credentials and must never be persisted.
    pub(crate) fn cleanup_config(&self, selection: &Selection) -> Result<RawConfig, SnapshotError> {
        let raw = self.clone().into_normalized();
        let profile_name = selection.profile.as_ref().or(raw.default_profile.as_ref());
        let profile = profile_name.and_then(|name| raw.profiles.get(name));
        let infobase = profile
            .and_then(|profile| profile.infobase.as_ref())
            .or(raw.infobase.as_ref());
        let executor = profile
            .and_then(|profile| profile.executor.as_ref())
            .or(raw.executor.as_ref());
        let pipeline = selection.pipeline.as_ref().or(raw.default_pipeline.as_ref());
        let expanded = pipeline
            .and_then(|name| raw.pipelines.get(name))
            .is_some_and(|definition| definition.expanded)
            || infobase.is_some_and(|base| matches!(base, RawInfobaseConfig::Server { databases, .. } if databases.prepare.is_empty()));
        let cleanup = if expanded {
            serde_json::json!({"steps": [{"id": "cleanup", "step": "v8.cleanup"}]})
        } else {
            serde_json::json!(["v8.cleanup"])
        };
        let value = serde_json::json!({
            "version": 2, "default_pipeline": "cleanup", "project": raw.project,
            "executor": executor, "infobase": infobase, "pipelines": {"cleanup": cleanup}
        });
        let mut minimal: RawConfig =
            serde_json::from_value(value).map_err(|_| SnapshotError::InvalidSnapshot)?;
        minimal.set_runtime(raw.source_dir, raw.env);
        Ok(minimal)
    }

    pub fn canonical_snapshot(
        &self,
        selection: &Selection,
    ) -> Result<CanonicalConfigSnapshot, SnapshotError> {
        let config = match self {
            Self::V2(config) => config,
            Self::V1(_) => return Err(SnapshotError::UnsupportedSchema),
        };
        let selected_pipeline = selection
            .pipeline
            .clone()
            .or_else(|| config.default_pipeline.clone())
            .ok_or(SnapshotError::MissingPipeline)?;
        if !config.pipelines.contains_key(&selected_pipeline) {
            return Err(SnapshotError::MissingPipeline);
        }
        validate_secret_references(config)?;
        let selected_profile = selection
            .profile
            .clone()
            .or_else(|| config.default_profile.clone());
        let mut canonical =
            serde_json::to_value(config).map_err(|_| SnapshotError::InvalidSnapshot)?;
        let mut refs = BTreeSet::new();
        if let Some(sonar) = &config.sonar {
            refs.insert(SecretRef::new(&sonar.token_env)?);
        }
        replace_secret_interpolations(&mut canonical, &mut refs)?;
        let project_path = config
            .source_dir
            .join(config.project.as_deref().unwrap_or("v8project.yaml"));

        let mut syntax = config.syntax.clone();
        super::validate::validate_syntax_settings(&mut syntax, &config.source_dir)
            .map_err(|_| SnapshotError::InvalidSnapshot)?;
        let syntax_exceptions = syntax
            .exception_bytes()
            .map(|bytes| FrozenSyntaxExceptions {
                content: String::from_utf8(bytes.to_vec()).expect("validated UTF-8"),
                sha256: format!("{:x}", Sha256::digest(bytes)),
            });
        let mut snapshot = CanonicalConfigSnapshot::new(
            2,
            config.source_dir.clone(),
            selected_profile,
            selected_pipeline,
            canonical,
            refs,
            [(
                "project".to_owned(),
                ResourceProvenance::ProjectBound {
                    canonical_path: project_path.clone(),
                },
            )],
        )?;
        snapshot.syntax_exceptions = syntax_exceptions;
        if config.pipelines[&snapshot.selected_pipeline].steps
            .iter()
            .any(|step| match step {
                super::RawStepSpec::Short(name) => name == "v8.syntax",
                super::RawStepSpec::Extended(step) => step.step == "v8.syntax",
            })
            && project_path.is_file()
        {
            snapshot.syntax_platform = Some(
                crate::runner::syntax_platform_snapshot(&project_path)
                    .map_err(|_| SnapshotError::InvalidSnapshot)?,
            );
        }
        Ok(snapshot)
    }
}

fn validate_secret_references(config: &RawConfigV2) -> Result<(), SnapshotError> {
    fn exact_reference(value: &str) -> Result<(), SnapshotError> {
        match SecretRef::from_interpolation(value) {
            Some(Ok(_)) => Ok(()),
            _ => Err(SnapshotError::LiteralSecret),
        }
    }

    fn infobase(value: &RawInfobaseConfig) -> Result<(), SnapshotError> {
        match value {
            RawInfobaseConfig::File { password, .. } => {
                if let Some(password) = password {
                    exact_reference(password)?;
                }
            }
            RawInfobaseConfig::Server {
                password,
                dbms,
                cluster_auth,
                ..
            } => {
                if let Some(password) = password {
                    exact_reference(password)?;
                }
                exact_reference(&dbms.password)?;
                if let Some(credentials) = cluster_auth {
                    exact_reference(&credentials.password)?;
                }
            }
        }
        Ok(())
    }

    if let Some(value) = &config.infobase {
        infobase(value)?;
    }
    for profile in config.profiles.values() {
        if let Some(value) = &profile.infobase {
            infobase(value)?;
        }
    }
    if let Some(provider) = &config.release.publish.gitflic {
        exact_reference(&provider.token)?;
        if let Some(token) = &provider.registry_token {
            exact_reference(token)?;
        }
    }
    if let Some(provider) = &config.release.publish.gitlab {
        exact_reference(&provider.token)?;
        if let Some(token) = &provider.registry_token {
            exact_reference(token)?;
        }
    }
    if let Some(provider) = &config.notify.send.telegram {
        exact_reference(&provider.token)?;
    }
    Ok(())
}

fn replace_secret_interpolations(
    value: &mut serde_json::Value,
    refs: &mut BTreeSet<SecretRef>,
) -> Result<(), SnapshotError> {
    match value {
        serde_json::Value::String(text) => {
            if let Some(secret_ref) = SecretRef::from_interpolation(text) {
                let secret_ref = secret_ref?;
                *value = serde_json::json!({ "secret_ref": secret_ref.env_name() });
                refs.insert(secret_ref);
            }
        }
        serde_json::Value::Array(values) => {
            for value in values {
                replace_secret_interpolations(value, refs)?;
            }
        }
        serde_json::Value::Object(values) => {
            for value in values.values_mut() {
                replace_secret_interpolations(value, refs)?;
            }
        }
        serde_json::Value::Null | serde_json::Value::Bool(_) | serde_json::Value::Number(_) => {}
    }
    Ok(())
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "provenance", rename_all = "kebab-case")]
pub enum ResourceProvenance {
    Managed { resource_id: String },
    ProviderRemote,
    ProjectBound { canonical_path: PathBuf },
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct FrozenSyntaxExceptions {
    pub content: String,
    pub sha256: String,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct CanonicalConfigSnapshot {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub syntax_platform: Option<serde_json::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub syntax_exceptions: Option<FrozenSyntaxExceptions>,
    pub schema_version: u8,
    pub project_root: PathBuf,
    pub selected_profile: Option<String>,
    pub selected_pipeline: String,
    pub canonical: serde_json::Value,
    pub secret_refs: BTreeSet<SecretRef>,
    pub resources: BTreeMap<String, ResourceProvenance>,
    /// Original execution identity; covered by the snapshot fingerprint.
    /// Absence retains byte-for-byte serialization of legacy snapshots.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub docker_identity: Option<crate::executor::DockerIdentity>,
}

impl CanonicalConfigSnapshot {
    pub fn new(
        schema_version: u8,
        project_root: PathBuf,
        selected_profile: Option<String>,
        selected_pipeline: String,
        canonical: serde_json::Value,
        secret_refs: impl IntoIterator<Item = SecretRef>,
        resources: impl IntoIterator<Item = (String, ResourceProvenance)>,
    ) -> Result<Self, SnapshotError> {
        let resources = resources.into_iter().collect::<BTreeMap<_, _>>();
        let valid_resources = resources.iter().all(|(name, provenance)| {
            valid_resource_id(name)
                && match provenance {
                    ResourceProvenance::Managed { resource_id } => valid_resource_id(resource_id),
                    ResourceProvenance::ProviderRemote => true,
                    ResourceProvenance::ProjectBound { canonical_path } => {
                        canonical_path.is_absolute() && canonical_path.starts_with(&project_root)
                    }
                }
        });
        if schema_version == 0
            || selected_pipeline.is_empty()
            || !project_root.is_absolute()
            || !valid_resources
        {
            return Err(SnapshotError::InvalidSnapshot);
        }
        Ok(Self {
            syntax_platform: None,
            syntax_exceptions: None,
            schema_version,
            project_root,
            selected_profile,
            selected_pipeline,
            canonical,
            secret_refs: secret_refs.into_iter().collect(),
            resources,
            docker_identity: None,
        })
    }

    pub fn fingerprint(&self) -> String {
        let encoded = serde_json::to_vec(self).expect("canonical snapshot is serializable");
        format!("{:x}", Sha256::digest(encoded))
    }

    pub fn rehydrate(&self, env: Box<dyn EnvSource>) -> Result<RawConfig, SnapshotError> {
        if self.schema_version != 2 {
            return Err(SnapshotError::UnsupportedSchema);
        }
        let mut canonical = self.canonical.clone();
        restore_secret_interpolations(&mut canonical)?;
        let mut raw: RawConfig =
            serde_json::from_value(canonical).map_err(|_| SnapshotError::InvalidSnapshot)?;
        raw.set_runtime(self.project_root.clone(), env);
        if let Some(platform) = &self.syntax_platform {
            match &mut raw {
                RawConfig::V1(config) => config.syntax.frozen_platform = Some(platform.clone()),
                RawConfig::V2(config) => config.syntax.frozen_platform = Some(platform.clone()),
            }
        }
        if let Some(frozen) = &self.syntax_exceptions {
            if frozen.content.len() > 4 * 1024 * 1024
                || format!("{:x}", Sha256::digest(frozen.content.as_bytes())) != frozen.sha256
            {
                return Err(SnapshotError::InvalidSnapshot);
            }
            match &mut raw {
                RawConfig::V1(config) => {
                    config.syntax.frozen_exceptions = Some(frozen.content.as_bytes().to_vec())
                }
                RawConfig::V2(config) => {
                    config.syntax.frozen_exceptions = Some(frozen.content.as_bytes().to_vec())
                }
            }
        }
        Ok(raw)
    }
}

fn restore_secret_interpolations(value: &mut serde_json::Value) -> Result<(), SnapshotError> {
    match value {
        serde_json::Value::Array(values) => {
            for value in values {
                restore_secret_interpolations(value)?;
            }
        }
        serde_json::Value::Object(values) => {
            if values.len() == 1 && values.contains_key("secret_ref") {
                let name = values
                    .get("secret_ref")
                    .and_then(serde_json::Value::as_str)
                    .ok_or(SnapshotError::InvalidSecretRef)?;
                let reference = SecretRef::new(name.to_owned())?;
                *value = serde_json::Value::String(format!("${{{}}}", reference.env_name()));
            } else {
                for value in values.values_mut() {
                    restore_secret_interpolations(value)?;
                }
            }
        }
        serde_json::Value::Null
        | serde_json::Value::Bool(_)
        | serde_json::Value::Number(_)
        | serde_json::Value::String(_) => {}
    }
    Ok(())
}

fn valid_resource_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 256
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

#[derive(Clone, Debug, Error, Eq, PartialEq)]
pub enum SnapshotError {
    #[error("invalid environment secret reference")]
    InvalidSecretRef,
    #[error("invalid canonical configuration snapshot")]
    InvalidSnapshot,
    #[error("canonical continuation snapshots require schema version 2")]
    UnsupportedSchema,
    #[error("canonical continuation snapshot requires an existing selected pipeline")]
    MissingPipeline,
    #[error("schema version 2 secrets must use an exact environment reference")]
    LiteralSecret,
}
