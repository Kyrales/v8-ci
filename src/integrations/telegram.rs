use super::{
    BoundedHttpClient, IntegrationError, NotificationOutcome, NotificationRequest, Notifier,
};
use crate::config::{PublishMode, RedactionSet};
use async_trait::async_trait;
use reqwest::Method;
use serde::{Deserialize, Serialize};
use std::fs;
use std::path::Path;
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
                fs::create_dir_all(&request.evidence_root)?;
                let evidence = request.evidence_root.join("telegram-dry-run.json");
                fs::write(
                    &evidence,
                    serde_json::to_vec_pretty(&DryRunEvidence {
                        action: "telegram-notify",
                        chat_id: &self.chat_id,
                        summary: &summary,
                        archive_bytes: archive.as_ref().map_or(0, Vec::len),
                    })?,
                )?;
                return Ok(NotificationOutcome::DryRun { evidence });
            }
            PublishMode::Live => {}
        }
        let body = serde_json::to_vec(&TelegramRequest {
            chat_id: &self.chat_id,
            text: &summary,
            diagnostics: archive.as_deref(),
        })?;
        let path = format!("bot{}/sendDocument", encode(&self.token));
        let response = self
            .client
            .request(
                Method::POST,
                &path,
                Some(body),
                None,
                cancellation,
                deadline,
            )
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

fn encode(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

#[derive(Serialize)]
struct TelegramRequest<'a> {
    chat_id: &'a str,
    text: &'a str,
    diagnostics: Option<&'a [u8]>,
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
