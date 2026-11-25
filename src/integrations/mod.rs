use crate::config::PublishMode;
use async_trait::async_trait;
use reqwest::{Method, StatusCode};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
use std::time::Duration;
use thiserror::Error;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

pub mod allure;
pub mod gitflic;
pub mod gitlab;
pub mod telegram;

#[derive(Clone, Debug)]
pub struct ReportRequest {
    pub results_root: PathBuf,
    pub results: Vec<PathBuf>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct PublicationEvidence {
    pub file_name: String,
    #[serde(skip)]
    pub bytes: Vec<u8>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum EmailableReport {
    Available {
        #[serde(skip)]
        bytes: Vec<u8>,
        #[serde(skip_serializing_if = "Option::is_none")]
        artifact: Option<String>,
    },
    Unavailable {
        reason: EmailableUnavailableReason,
    },
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum EmailableUnavailableReason {
    HttpStatus,
    ContentType,
    Empty,
    Oversized,
    Cancelled,
    Deadline,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "outcome", rename_all = "kebab-case")]
pub enum ReportPublication {
    Disabled,
    DryRun {
        evidence: PublicationEvidence,
    },
    Published {
        project_id: String,
        report_url: String,
        files: Vec<String>,
        emailable: EmailableReport,
    },
}

#[async_trait]
pub trait ReportPublisher: Send + Sync {
    async fn publish(
        &self,
        request: ReportRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReportPublication, IntegrationError>;
}

#[derive(Clone, Debug)]
pub struct ReleaseFile {
    pub metadata: crate::run_store::ArtifactMetadata,
    pub bytes: Vec<u8>,
    pub display_name: Option<String>,
}

#[derive(Clone, Debug)]
pub struct ReleaseRequest {
    pub files: Vec<ReleaseFile>,
    pub context: crate::ci_context::CiContext,
    pub title: String,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "outcome", rename_all = "kebab-case")]
pub enum ReleasePublication {
    Disabled,
    DryRun {
        evidence: PublicationEvidence,
    },
    Published {
        release_id: String,
        uploaded: bool,
        retention: ReleaseRetention,
    },
    Ambiguous {
        operation: String,
    },
}

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
pub struct ReleaseRetention {
    #[serde(default)]
    pub deleted_package_versions: usize,
    pub deleted_release_objects: usize,
    pub deleted_attachments: usize,
    pub retained_git_tags: Vec<String>,
    #[serde(default)]
    pub deleted_git_tags: Vec<String>,
}

#[async_trait]
pub trait ReleasePublisher: Send + Sync {
    async fn publish(
        &self,
        request: ReleaseRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleasePublication, IntegrationError>;
}

#[derive(Clone, Debug)]
pub struct NotificationRequest {
    pub summary: String,
    pub state: Option<NotificationState>,
    pub report_html: Option<PathBuf>,
    pub diagnostics_archive: Option<PathBuf>,
    pub diagnostics_archives: Vec<PathBuf>,
}

#[derive(Clone, Debug)]
pub struct NotificationState {
    pub title: String,
    pub locale: String,
    pub timezone: String,
    pub context: Option<crate::ci_context::CiContext>,
    pub started_unix_ms: u128,
    pub duration_ms: u128,
    pub steps: Vec<NotificationStep>,
    pub cf: Option<crate::steps::make_cf::CfArtifact>,
}

#[derive(Clone, Debug)]
pub struct NotificationStep {
    pub id: String,
    pub state: crate::domain::StepState,
    pub duration_ms: u128,
    pub statistics: Option<crate::run_store::TestStatistics>,
    pub va_group: Option<crate::domain::VaGroup>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "outcome", rename_all = "kebab-case")]
pub enum NotificationOutcome {
    Disabled,
    DryRun { evidence: PublicationEvidence },
    Sent,
    Rejected { description: String },
    Oversized,
    Cancelled,
    Deadline,
}

#[async_trait]
pub trait Notifier: Send + Sync {
    async fn notify(
        &self,
        request: NotificationRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<NotificationOutcome, IntegrationError>;
}

#[derive(Clone)]
pub(crate) struct BoundedHttpClient {
    pub(crate) origin: Url,
    client: reqwest::Client,
    max_body: usize,
}

impl BoundedHttpClient {
    pub(crate) fn new(origin: Url, connect_timeout: Duration) -> Result<Self, IntegrationError> {
        validate_origin(&origin)?;
        Self::build(origin, connect_timeout, reqwest::Client::builder())
    }

    pub(crate) fn new_for_gitlab(
        origin: Url,
        connect_timeout: Duration,
        insecure_skip_tls_verify: bool,
    ) -> Result<Self, IntegrationError> {
        validate_origin(&origin)?;
        let mut builder =
            reqwest::Client::builder().danger_accept_invalid_certs(insecure_skip_tls_verify);
        if !insecure_skip_tls_verify {
            let native = rustls_native_certs::load_native_certs();
            if !native.errors.is_empty() {
                return Err(IntegrationError::GitLabSystemCa);
            }
            let mut validated = rustls::RootCertStore::empty();
            for cert in native.certs {
                // With rustls, reqwest parses DER during build. Filter invalid
                // entries here so one bad entry doesn't discard the whole store.
                if validated.add(cert.as_ref().into()).is_ok() {
                    let cert = reqwest::Certificate::from_der(cert.as_ref())
                        .map_err(|_| IntegrationError::GitLabSystemCa)?;
                    builder = builder.add_root_certificate(cert);
                }
            }
            if validated.is_empty() {
                return Err(IntegrationError::GitLabSystemCa);
            }
        }
        Self::build(origin, connect_timeout, builder)
    }

    #[doc(hidden)]
    pub fn for_local_test(
        origin: Url,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Self::new(origin, connect_timeout)
    }

    fn build(
        origin: Url,
        connect_timeout: Duration,
        builder: reqwest::ClientBuilder,
    ) -> Result<Self, IntegrationError> {
        let client = builder
            .connect_timeout(connect_timeout)
            .redirect(reqwest::redirect::Policy::none())
            .build()
            .map_err(|_| IntegrationError::Http)?;
        Ok(Self {
            origin,
            client,
            max_body: 8 * 1024 * 1024,
        })
    }

    pub(crate) async fn request(
        &self,
        method: Method,
        path: &str,
        body: Option<Vec<u8>>,
        gitflic_token: Option<&str>,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        if cancellation.is_cancelled() {
            return Err(IntegrationError::Cancelled);
        }
        if Instant::now() >= deadline {
            return Err(IntegrationError::Deadline);
        }
        if body
            .as_ref()
            .is_some_and(|value| value.len() > self.max_body)
        {
            return Err(IntegrationError::BodyTooLarge);
        }
        let mut builder = self.request_builder(method, path)?;
        if let Some(body) = body {
            builder = builder.body(body);
        }
        if let Some(token) = gitflic_token {
            builder = builder.header(reqwest::header::AUTHORIZATION, format!("token {token}"));
        }
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) async fn request_multipart(
        &self,
        method: Method,
        path: &str,
        form: reqwest::multipart::Form,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        let builder = self.request_builder(method, path)?.multipart(form);
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) async fn request_json(
        &self,
        method: Method,
        path: &str,
        body: Vec<u8>,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        if body.len() > self.max_body {
            return Err(IntegrationError::BodyTooLarge);
        }
        let builder = self
            .request_builder(method, path)?
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body);
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) async fn request_json_authenticated(
        &self,
        method: Method,
        path: &str,
        body: Vec<u8>,
        gitflic_token: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        if body.len() > self.max_body {
            return Err(IntegrationError::BodyTooLarge);
        }
        let builder = self
            .request_builder(method, path)?
            .header(
                reqwest::header::AUTHORIZATION,
                format!("token {gitflic_token}"),
            )
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body);
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) async fn request_raw_authenticated(
        &self,
        method: Method,
        path: &str,
        body: Vec<u8>,
        gitflic_token: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        let builder = self
            .request_builder(method, path)?
            .header(
                reqwest::header::AUTHORIZATION,
                format!("token {gitflic_token}"),
            )
            .header(reqwest::header::CONTENT_TYPE, "application/octet-stream")
            .body(body);
        self.send(builder, cancellation, deadline).await
    }

    #[allow(clippy::too_many_arguments)] // HTTP request fields remain explicit at this boundary.
    pub(crate) async fn request_raw_with_header(
        &self,
        method: Method,
        path: &str,
        body: Vec<u8>,
        header: reqwest::header::HeaderName,
        value: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        let builder = self
            .request_builder(method, path)?
            .header(header, value)
            .header(reqwest::header::CONTENT_TYPE, "application/octet-stream")
            .body(body);
        self.send(builder, cancellation, deadline).await
    }

    #[allow(clippy::too_many_arguments)] // HTTP request fields remain explicit at this boundary.
    pub(crate) async fn request_json_with_header(
        &self,
        method: Method,
        path: &str,
        body: Vec<u8>,
        header: reqwest::header::HeaderName,
        value: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        if body.len() > self.max_body {
            return Err(IntegrationError::BodyTooLarge);
        }
        let builder = self
            .request_builder(method, path)?
            .header(header, value)
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body);
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) async fn request_with_header(
        &self,
        method: Method,
        path: &str,
        header: reqwest::header::HeaderName,
        value: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        let builder = self.request_builder(method, path)?.header(header, value);
        self.send(builder, cancellation, deadline).await
    }

    pub(crate) fn public_url(&self, path: &str) -> Result<Url, IntegrationError> {
        let url = self
            .origin
            .join(path)
            .map_err(|_| IntegrationError::OriginDrift)?;
        if origin_tuple(&url) != origin_tuple(&self.origin)
            || url.fragment().is_some()
            || !url.username().is_empty()
            || url.password().is_some()
        {
            return Err(IntegrationError::OriginDrift);
        }
        Ok(url)
    }

    pub(crate) async fn request_bounded_with_content_type(
        &self,
        method: Method,
        path: &str,
        max_body: usize,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Option<String>, Vec<u8>), IntegrationError> {
        if cancellation.is_cancelled() {
            return Err(IntegrationError::Cancelled);
        }
        if Instant::now() >= deadline {
            return Err(IntegrationError::Deadline);
        }
        let builder = self.request_builder(method, path)?;
        let mut response = await_http(builder.send(), &cancellation, deadline)
            .await?
            .map_err(|_| IntegrationError::Http)?;
        if response.status().is_redirection() {
            return Err(IntegrationError::OriginDrift);
        }
        if response
            .content_length()
            .is_some_and(|size| size > max_body as u64)
        {
            return Err(IntegrationError::BodyTooLarge);
        }
        let status = response.status();
        let content_type = response
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .map(str::to_owned);
        let mut body = Vec::new();
        loop {
            let chunk = await_http(response.chunk(), &cancellation, deadline)
                .await?
                .map_err(|_| IntegrationError::Http)?;
            let Some(chunk) = chunk else {
                break;
            };
            if body.len().saturating_add(chunk.len()) > max_body {
                return Err(IntegrationError::BodyTooLarge);
            }
            body.extend_from_slice(&chunk);
        }
        Ok((status, content_type, body))
    }

    fn request_builder(
        &self,
        method: Method,
        path: &str,
    ) -> Result<reqwest::RequestBuilder, IntegrationError> {
        let url = self.public_url(path)?;
        Ok(self.client.request(method, url))
    }

    async fn send(
        &self,
        builder: reqwest::RequestBuilder,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(StatusCode, Vec<u8>), IntegrationError> {
        if cancellation.is_cancelled() {
            return Err(IntegrationError::Cancelled);
        }
        if Instant::now() >= deadline {
            return Err(IntegrationError::Deadline);
        }
        let response = await_http(builder.send(), &cancellation, deadline)
            .await?
            .map_err(|_| IntegrationError::Http)?;
        if response.status().is_redirection() {
            return Err(IntegrationError::OriginDrift);
        }
        if response
            .content_length()
            .is_some_and(|size| size > self.max_body as u64)
        {
            return Err(IntegrationError::BodyTooLarge);
        }
        let status = response.status();
        let bytes = await_http(response.bytes(), &cancellation, deadline)
            .await?
            .map_err(|_| IntegrationError::Http)?;
        if bytes.len() > self.max_body {
            return Err(IntegrationError::BodyTooLarge);
        }
        Ok((status, bytes.to_vec()))
    }
}

async fn await_http<F, T>(
    future: F,
    cancellation: &CancellationToken,
    deadline: Instant,
) -> Result<T, IntegrationError>
where
    F: std::future::Future<Output = T>,
{
    tokio::select! {
        _ = cancellation.cancelled() => Err(IntegrationError::Cancelled),
        _ = tokio::time::sleep_until(deadline) => Err(IntegrationError::Deadline),
        value = future => Ok(value),
    }
}

fn validate_origin(url: &Url) -> Result<(), IntegrationError> {
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
        || url.cannot_be_a_base()
    {
        return Err(IntegrationError::UntrustedOrigin);
    }
    Ok(())
}

fn origin_tuple(url: &Url) -> (&str, Option<&str>, Option<u16>) {
    (url.scheme(), url.host_str(), url.port_or_known_default())
}

pub(crate) fn reject_reparse_chain(
    root: &std::path::Path,
    path: &std::path::Path,
) -> Result<(), IntegrationError> {
    let relative = path
        .strip_prefix(root)
        .map_err(|_| IntegrationError::UnsafeResult(path.to_path_buf()))?;
    let mut current = root.to_path_buf();
    reject_reparse(&current)?;
    for component in relative.components() {
        current.push(component);
        reject_reparse(&current)?;
    }
    Ok(())
}

fn reject_reparse(path: &std::path::Path) -> Result<(), IntegrationError> {
    let metadata = std::fs::symlink_metadata(path)
        .map_err(|_| IntegrationError::UnsafeResult(path.to_path_buf()))?;
    if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
        return Err(IntegrationError::UnsafeResult(path.to_path_buf()));
    }
    Ok(())
}

#[cfg(windows)]
fn windows_reparse(metadata: &std::fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    metadata.file_attributes() & 0x400 != 0
}

#[cfg(not(windows))]
fn windows_reparse(_: &std::fs::Metadata) -> bool {
    false
}

#[derive(Debug, Error)]
pub enum IntegrationError {
    #[error("publication was cancelled")]
    Cancelled,
    #[error("publication deadline elapsed")]
    Deadline,
    #[error("endpoint must be an HTTP or HTTPS base URL without credentials or fragment")]
    UntrustedOrigin,
    #[error("request escaped the configured endpoint origin")]
    OriginDrift,
    #[error("HTTP body exceeds the configured bound")]
    BodyTooLarge,
    #[error("unsafe result file: {0}")]
    UnsafeResult(PathBuf),
    #[error("duplicate result filename: {0}")]
    DuplicateResult(String),
    #[error("invalid release artifact: {0}")]
    InvalidArtifact(PathBuf),
    #[error("remote service returned {0}")]
    Remote(StatusCode),
    #[error("remote service returned an invalid response: {0}")]
    InvalidResponse(&'static str),
    #[error("publication I/O failed: {0}")]
    Io(#[from] std::io::Error),
    #[error("HTTP request failed (details redacted)")]
    Http,
    #[error("Failed to load system CA certificates for GitLab publication")]
    GitLabSystemCa,
    #[error("publication serialization failed: {0}")]
    Json(#[from] serde_json::Error),
    #[error("diagnostics archive failed: {0}")]
    Zip(#[from] zip::result::ZipError),
    #[error("publication lock failed: {0}")]
    Lock(#[from] crate::infobase::lock::LockError),
    #[error("publication lock worker failed")]
    LockWorker,
}
