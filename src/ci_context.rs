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
    pub fn from_gitflic(
        mut get: impl FnMut(&str) -> Option<String>,
    ) -> Result<Self, CiContextError> {
        let required = |get: &mut dyn FnMut(&str) -> Option<String>, name: &'static str| {
            get(name)
                .filter(|value| !value.is_empty())
                .ok_or(CiContextError::MissingVariable(name))
        };
        let origin = required(&mut get, "CI_SERVER_URL")?;
        let namespace = required(&mut get, "CI_PROJECT_NAMESPACE")?;
        let project = required(&mut get, "CI_PROJECT_NAME")?;
        let ref_name = required(&mut get, "CI_COMMIT_REF_NAME")?;
        let tag = get("CI_COMMIT_TAG").filter(|value| !value.is_empty());
        if tag.as_deref().is_some_and(|tag| tag != ref_name) {
            return Err(CiContextError::InvalidRefKind);
        }
        let context = Self {
            provider: CiProvider::Gitflic,
            project: ProjectIdentity::new(&origin, &namespace, &project)?,
            pipeline_id: required(&mut get, "CI_PIPELINE_ID")?,
            pipeline_number: get("CI_PIPELINE_IID").filter(|value| !value.is_empty()),
            // GitFlic jobs are separate invocations of one managed pipeline.
            // CI_JOB_NAME changes at every handoff and is not pipeline identity.
            logical_job_name: None,
            commit_sha: required(&mut get, "CI_COMMIT_SHA")?,
            ref_name,
            ref_kind: if tag.is_some() {
                RefKind::Tag
            } else {
                RefKind::Branch
            },
            source: get("CI_PIPELINE_SOURCE").filter(|value| !value.is_empty()),
            actor: get("GITFLIC_USER_LOGIN").filter(|value| !value.is_empty()),
            pipeline_url: None,
        };
        context.validate()?;
        Ok(context)
    }

    pub fn from_gitlab(
        mut get: impl FnMut(&str) -> Option<String>,
    ) -> Result<Self, CiContextError> {
        let required = |get: &mut dyn FnMut(&str) -> Option<String>, name: &'static str| {
            get(name)
                .filter(|value| !value.is_empty())
                .ok_or(CiContextError::MissingVariable(name))
        };
        let origin = required(&mut get, "CI_SERVER_URL")?;
        let namespace = required(&mut get, "CI_PROJECT_NAMESPACE")?;
        let project = required(&mut get, "CI_PROJECT_NAME")?;
        let ref_name = required(&mut get, "CI_COMMIT_REF_NAME")?;
        let tag = get("CI_COMMIT_TAG").filter(|value| !value.is_empty());
        if tag.as_deref().is_some_and(|tag| tag != ref_name) {
            return Err(CiContextError::InvalidRefKind);
        }
        let project_identity = ProjectIdentity::new(&origin, &namespace, &project)?;
        if let Some(project_url) = get("CI_PROJECT_URL").filter(|value| !value.is_empty()) {
            let declared =
                Url::parse(&project_url).map_err(|_| CiContextError::InvalidProjectIdentity)?;
            if declared.origin().ascii_serialization()
                != Url::parse(&origin)
                    .map_err(|_| CiContextError::InvalidProjectIdentity)?
                    .origin()
                    .ascii_serialization()
                || declared.path().trim_matches('/')
                    != project_identity
                        .as_str()
                        .split_once("//")
                        .and_then(|(_, value)| value.split_once('/'))
                        .map(|(_, path)| path)
                        .unwrap_or_default()
            {
                return Err(CiContextError::InvalidProjectIdentity);
            }
        }
        let pipeline_url = get("CI_PIPELINE_URL")
            .filter(|value| !value.is_empty())
            .map(|value| Url::parse(&value).map_err(|_| CiContextError::InvalidPipelineUrl))
            .transpose()?;
        let context = Self {
            provider: CiProvider::Gitlab,
            project: project_identity,
            pipeline_id: required(&mut get, "CI_PIPELINE_ID")?,
            pipeline_number: get("CI_PIPELINE_IID").filter(|value| !value.is_empty()),
            // GitLab jobs are separate invocations of one managed pipeline.
            // CI_JOB_NAME changes at every handoff and is not pipeline identity.
            logical_job_name: None,
            commit_sha: required(&mut get, "CI_COMMIT_SHA")?,
            ref_name,
            ref_kind: if tag.is_some() {
                RefKind::Tag
            } else {
                RefKind::Branch
            },
            source: get("CI_PIPELINE_SOURCE").filter(|value| !value.is_empty()),
            actor: get("GITLAB_USER_LOGIN").filter(|value| !value.is_empty()),
            pipeline_url,
        };
        context.validate()?;
        Ok(context)
    }

    pub fn ref_slug(&self) -> String {
        Self::slug_for_ref(&self.ref_name)
    }

    pub(crate) fn slug_for_ref(name: &str) -> String {
        let mut slug = String::new();
        let mut separator = false;
        for character in name.chars() {
            if character.is_ascii_alphanumeric() {
                if separator && !slug.is_empty() {
                    slug.push('-');
                }
                separator = false;
                slug.push(character.to_ascii_lowercase());
            } else {
                separator = true;
            }
            if slug.len() >= 128 {
                break;
            }
        }
        if slug.is_empty() {
            use sha2::{Digest, Sha256};
            format!(
                "ref-{}",
                &format!("{:x}", Sha256::digest(name.as_bytes()))[..12]
            )
        } else {
            slug.truncate(128);
            slug
        }
    }

    pub fn pipeline_mismatch_field(&self, other: &Self) -> Option<&'static str> {
        if self.provider != other.provider {
            Some("provider")
        } else if self.project != other.project {
            Some("project")
        } else if self.pipeline_id != other.pipeline_id {
            Some("pipeline_id")
        } else if self.pipeline_number != other.pipeline_number {
            Some("pipeline_number")
        } else if self.commit_sha != other.commit_sha {
            Some("commit_sha")
        } else if self.ref_name != other.ref_name {
            Some("ref_name")
        } else if self.ref_kind != other.ref_kind {
            Some("ref_kind")
        } else if self.source != other.source {
            Some("source")
        } else if self.actor != other.actor {
            Some("actor")
        } else if self.pipeline_url != other.pipeline_url {
            Some("pipeline_url")
        } else {
            None
        }
    }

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
    #[error("required CI variable {0} is missing")]
    MissingVariable(&'static str),
    #[error("GitFlic tag does not match the commit ref")]
    InvalidRefKind,
    #[error("invalid stable project identity")]
    InvalidProjectIdentity,
    #[error("invalid CI context text field")]
    InvalidText,
    #[error("invalid commit SHA")]
    InvalidCommitSha,
    #[error("invalid pipeline URL")]
    InvalidPipelineUrl,
}
