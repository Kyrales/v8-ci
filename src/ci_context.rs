use serde::{Deserialize, Serialize};
use thiserror::Error;
use url::Url;

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum CiProvider {
    Gitflic,
    Gitlab,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum RefKind {
    Branch,
    Tag,
}

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize, Deserialize)]
#[serde(transparent)]
pub struct ProjectIdentity(String);

impl ProjectIdentity {
    pub fn new(origin: &str, namespace: &str, project: &str) -> Result<Self, CiContextError> {
        let origin = Url::parse(origin).map_err(|_| CiContextError::InvalidProjectIdentity)?;
        if !matches!(origin.scheme(), "http" | "https")
            || !origin.username().is_empty()
            || origin.password().is_some()
            || origin.query().is_some()
            || origin.fragment().is_some()
            || origin.host_str().is_none()
        {
            return Err(CiContextError::InvalidProjectIdentity);
        }
        let namespace = normalize_path(namespace, true)?;
        let project = normalize_path(project, false)?;
        let value = format!(
            "{}/{namespace}/{project}",
            origin.origin().ascii_serialization()
        );
        if value.len() > 1_024 {
            return Err(CiContextError::InvalidProjectIdentity);
        }
        Ok(Self(value))
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }

    fn validate(&self) -> Result<(), CiContextError> {
        let url = Url::parse(&self.0).map_err(|_| CiContextError::InvalidProjectIdentity)?;
        let segments = url
            .path_segments()
            .ok_or(CiContextError::InvalidProjectIdentity)?
            .collect::<Vec<_>>();
        if segments.len() < 2 {
            return Err(CiContextError::InvalidProjectIdentity);
        }
        let project = segments.last().copied().unwrap_or_default();
        let namespace = segments[..segments.len() - 1].join("/");
        let rebuilt = Self::new(&url.origin().ascii_serialization(), &namespace, project)?;
        if &rebuilt != self {
            return Err(CiContextError::InvalidProjectIdentity);
        }
        Ok(())
    }
}

fn normalize_path(value: &str, allow_slash: bool) -> Result<String, CiContextError> {
    let value = value.trim_matches('/');
    if value.is_empty() || value.len() > 512 || (!allow_slash && value.contains('/')) {
        return Err(CiContextError::InvalidProjectIdentity);
    }
    if value.split('/').any(|segment| {
        segment.is_empty()
            || matches!(segment, "." | "..")
            || segment.len() > 255
            || !segment
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
    }) {
        return Err(CiContextError::InvalidProjectIdentity);
    }
    Ok(value.to_ascii_lowercase())
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CiContext {
    pub provider: CiProvider,
    pub project: ProjectIdentity,
    pub pipeline_id: String,
    pub pipeline_number: Option<String>,
    pub logical_job_name: Option<String>,
    pub commit_sha: String,
    pub ref_name: String,
    pub ref_kind: RefKind,
    pub source: Option<String>,
    pub actor: Option<String>,
    pub pipeline_url: Option<Url>,
}

impl CiContext {
    pub fn validate(&self) -> Result<(), CiContextError> {
        self.project.validate()?;
        validate_text(&self.pipeline_id, 256)?;
        validate_text(&self.ref_name, 1_024)?;
        for value in [
            self.pipeline_number.as_deref(),
            self.logical_job_name.as_deref(),
            self.source.as_deref(),
            self.actor.as_deref(),
        ]
        .into_iter()
        .flatten()
        {
            validate_text(value, 1_024)?;
        }
        if !(7..=64).contains(&self.commit_sha.len())
            || !self.commit_sha.bytes().all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(CiContextError::InvalidCommitSha);
        }
        if let Some(url) = &self.pipeline_url
            && (!matches!(url.scheme(), "http" | "https")
                || !url.username().is_empty()
                || url.password().is_some()
                || url.fragment().is_some())
        {
            return Err(CiContextError::InvalidPipelineUrl);
        }
        Ok(())
    }
}

fn validate_text(value: &str, max: usize) -> Result<(), CiContextError> {
    if value.is_empty()
        || value.len() > max
        || value.chars().any(|character| character.is_control())
    {
        return Err(CiContextError::InvalidText);
    }
    Ok(())
}

#[derive(Clone, Debug, Error, Eq, PartialEq)]
pub enum CiContextError {
    #[error("invalid stable project identity")]
    InvalidProjectIdentity,
    #[error("invalid CI context text field")]
    InvalidText,
    #[error("invalid commit SHA")]
    InvalidCommitSha,
    #[error("invalid pipeline URL")]
    InvalidPipelineUrl,
}
