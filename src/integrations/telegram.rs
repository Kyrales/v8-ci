use super::{
    BoundedHttpClient, IntegrationError, NotificationOutcome, NotificationRequest, Notifier,
    PublicationEvidence,
};
use crate::config::{PublishMode, RedactionSet};
use async_trait::async_trait;
use reqwest::Method;
use serde::{Deserialize, Serialize};
use std::fs;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

pub struct TelegramNotifier {
    client: BoundedHttpClient,
    chat_id: String,
    token: String,
    redactions: RedactionSet,
    max_archive_bytes: usize,
}

impl TelegramNotifier {
    pub fn new(
        endpoint: Url,
        chat_id: String,
        token: String,
        redactions: RedactionSet,
        connect_timeout: Duration,
        max_archive_bytes: usize,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::new(endpoint, connect_timeout)?,
            chat_id,
            token,
            redactions,
            max_archive_bytes,
        })
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        chat_id: String,
        token: String,
        redactions: RedactionSet,
        connect_timeout: Duration,
        max_archive_bytes: usize,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::for_local_test(endpoint, connect_timeout)?,
            chat_id,
            token,
            redactions,
            max_archive_bytes,
        })
    }
}

#[async_trait]
impl Notifier for TelegramNotifier {
    async fn notify(
        &self,
        request: NotificationRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<NotificationOutcome, IntegrationError> {
        if mode == PublishMode::Disabled {
            return Ok(NotificationOutcome::Disabled);
        }
        let summary = self.redactions.redact(&request.summary);
        let caption = truncate_chars(&summary, 1024);
        let html = match request.report_html.as_deref() {
            Some(path) => Some(bounded_diagnostics_archive(path, self.max_archive_bytes)?),
            None => None,
        };
        let archive = match request.diagnostics_archive.as_deref() {
            Some(path) => match bounded_diagnostics_archive(path, self.max_archive_bytes) {
                Ok(bytes) => Some(bytes),
                Err(IntegrationError::BodyTooLarge) => return Ok(NotificationOutcome::Oversized),
                Err(error) => return Err(error),
            },
            None => None,
        };
        match mode {
            PublishMode::Disabled => unreachable!("handled before local evidence inspection"),
            PublishMode::DryRun => {
                let bytes = serde_json::to_vec_pretty(&DryRunEvidence {
                    action: "telegram-notify",
                    chat_id: &self.chat_id,
                    summary: &summary,
                    archive_bytes: archive.as_ref().map_or(0, Vec::len),
                })?;
                return Ok(NotificationOutcome::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "telegram-dry-run.json".to_owned(),
                        bytes,
                    },
                });
            }
            PublishMode::Live => {}
        }
        let (path, form) = match (html, archive) {
            (Some(html), Some(archive)) => {
                let media = serde_json::json!([
                    {"type":"document","media":"attach://html","caption": caption},
                    {"type":"document","media":"attach://zip"}
                ]);
                let form = reqwest::multipart::Form::new()
                    .text("chat_id", self.chat_id.clone())
                    .text("media", media.to_string())
                    .part(
                        "html",
                        reqwest::multipart::Part::bytes(html).file_name("report.html"),
                    )
                    .part(
                        "zip",
                        reqwest::multipart::Part::bytes(archive).file_name("diagnostics.zip"),
                    );
                ("sendMediaGroup", form)
            }
            (Some(html), None) => {
                let form = reqwest::multipart::Form::new()
                    .text("chat_id", self.chat_id.clone())
                    .text("caption", caption.clone())
                    .part(
                        "document",
                        reqwest::multipart::Part::bytes(html).file_name("report.html"),
                    );
                ("sendDocument", form)
            }
            (None, Some(archive)) => {
                let form = reqwest::multipart::Form::new()
                    .text("chat_id", self.chat_id.clone())
                    .text("caption", caption)
                    .part(
                        "document",
                        reqwest::multipart::Part::bytes(archive).file_name("diagnostics.zip"),
                    );
                ("sendDocument", form)
            }
            (None, None) => {
                let form = reqwest::multipart::Form::new()
                    .text("chat_id", self.chat_id.clone())
                    .text("text", summary);
                ("sendMessage", form)
            }
        };
        let path = format!("bot{}/{}", encode(&self.token), path);
        let response = self
            .client
            .request_multipart(Method::POST, &path, form, cancellation, deadline)
            .await;
        let (status, body) = match response {
            Err(IntegrationError::Cancelled) => return Ok(NotificationOutcome::Cancelled),
            Err(IntegrationError::Deadline) => return Ok(NotificationOutcome::Deadline),
            other => other?,
        };
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let response: TelegramResponse = serde_json::from_slice(&body)?;
        if response.ok {
            Ok(NotificationOutcome::Sent)
        } else {
            Ok(NotificationOutcome::Rejected {
                description: self.redactions.redact(
                    response
                        .description
                        .as_deref()
                        .unwrap_or("telegram rejected request"),
                ),
            })
        }
    }
}

pub fn bounded_diagnostics_archive(
    path: &Path,
    maximum: usize,
) -> Result<Vec<u8>, IntegrationError> {
    let metadata = fs::symlink_metadata(path)
        .map_err(|_| IntegrationError::UnsafeResult(path.to_path_buf()))?;
    if !metadata.is_file() || metadata.file_type().is_symlink() {
        return Err(IntegrationError::UnsafeResult(path.to_path_buf()));
    }
    if metadata.len() > maximum as u64 {
        return Err(IntegrationError::BodyTooLarge);
    }
    let bytes = fs::read(path)?;
    if bytes.len() > maximum {
        return Err(IntegrationError::BodyTooLarge);
    }
    Ok(bytes)
}

pub fn build_diagnostics_archive(
    destination: &Path,
    sources: &[PathBuf],
    maximum: usize,
) -> Result<(), IntegrationError> {
    let file = fs::File::create(destination)?;
    let mut archive = zip::ZipWriter::new(file);
    for source in sources {
        let metadata = fs::symlink_metadata(source)
            .map_err(|_| IntegrationError::UnsafeResult(source.clone()))?;
        if !metadata.is_file() || metadata.file_type().is_symlink() {
            return Err(IntegrationError::UnsafeResult(source.clone()));
        }
        let name = source
            .file_name()
            .and_then(|value| value.to_str())
            .ok_or_else(|| IntegrationError::UnsafeResult(source.clone()))?;
        archive.start_file(name, zip::write::SimpleFileOptions::default())?;
        let mut source_file = fs::File::open(source)?;
        let mut bounded = Read::by_ref(&mut source_file).take(maximum.saturating_add(1) as u64);
        let copied = std::io::copy(&mut bounded, &mut archive)?;
        if copied > maximum as u64 {
            return Err(IntegrationError::BodyTooLarge);
        }
    }
    archive.finish()?;
    if fs::metadata(destination)?.len() > maximum as u64 {
        return Err(IntegrationError::BodyTooLarge);
    }
    Ok(())
}

fn encode(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

fn truncate_chars(value: &str, maximum: usize) -> String {
    value.chars().take(maximum).collect()
}

#[derive(Deserialize)]
struct TelegramResponse {
    ok: bool,
    description: Option<String>,
}
#[derive(Serialize)]
struct DryRunEvidence<'a> {
    action: &'static str,
    chat_id: &'a str,
    summary: &'a str,
    archive_bytes: usize,
}
