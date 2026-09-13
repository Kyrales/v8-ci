use super::{
    BoundedHttpClient, IntegrationError, NotificationOutcome, NotificationRequest,
    NotificationState, Notifier, PublicationEvidence,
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
        let rendered = request
            .state
            .as_ref()
            .map(render_notification)
            .unwrap_or(request.summary);
        let summary = self.redactions.redact(&rendered);
        let caption = truncate_caption(&summary, 1024);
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

pub fn truncate_caption(value: &str, maximum: usize) -> String {
    if value.chars().count() <= maximum {
        return value.to_owned();
    }
    let tail_at = value
        .rfind("\nВложение:")
        .or_else(|| value.rfind("\nРезультат:"));
    let Some(tail_at) = tail_at else {
        return truncate_chars(value, maximum);
    };
    let tail = &value[tail_at..];
    let tail_chars = tail.chars().count();
    if tail_chars.saturating_add(2) >= maximum {
        return tail
            .chars()
            .rev()
            .take(maximum)
            .collect::<Vec<_>>()
            .into_iter()
            .rev()
            .collect();
    }
    let prefix = value
        .chars()
        .take(maximum - tail_chars - 1)
        .collect::<String>();
    format!("{prefix}…{tail}")
}

pub fn render_notification(state: &NotificationState) -> String {
    let has_infra = state.steps.iter().any(|step| {
        matches!(
            step.state,
            crate::domain::StepState::InfraFailed | crate::domain::StepState::Cancelled { .. }
        )
    });
    let has_tests = state
        .steps
        .iter()
        .any(|step| matches!(step.state, crate::domain::StepState::TestFailed));
    let (icon, result) = if has_infra {
        ("❌", "конвейер завершён с инфраструктурной ошибкой")
    } else if has_tests {
        ("⚠️", "тестовая часть конвейера содержит ошибки")
    } else {
        ("✅", "тестовая часть конвейера успешна")
    };
    let context = state.context.as_ref();
    let number = context
        .and_then(|value| value.pipeline_number.as_deref())
        .or_else(|| context.map(|value| value.pipeline_id.as_str()))
        .unwrap_or("неизвестно");
    let started = chrono::DateTime::<chrono::Utc>::from_timestamp_millis(
        i64::try_from(state.started_unix_ms).unwrap_or_default(),
    );
    let time = started
        .map(|value| format_time(value, &state.timezone, &state.locale))
        .unwrap_or_else(|| "неизвестно".into());
    let actor = context
        .and_then(|value| value.actor.as_deref())
        .unwrap_or("неизвестно");
    let reference = context
        .map(|value| value.ref_name.as_str())
        .unwrap_or("неизвестно");
    let ref_label = context.map_or("Ветка", |value| match value.ref_kind {
        crate::ci_context::RefKind::Branch => "Ветка",
        crate::ci_context::RefKind::Tag => "Тег",
    });
    let commit = context
        .map(|value| value.commit_sha.chars().take(12).collect::<String>())
        .unwrap_or_else(|| "неизвестно".into());
    let source = context
        .and_then(|value| value.source.as_deref())
        .unwrap_or("неизвестно");
    let mut text = format!(
        "{icon} {} #{number}\n{time}\n\nИнициатор: {actor}\n{ref_label}: {reference}\nКоммит: {commit}\nИсточник: {source}\n\nЭтапы:\n",
        state.title
    );
    for step in &state.steps {
        let label = step_label(&step.id);
        let status = notification_step_status(step);
        text.push_str(&format!("  {label} — {status}"));
        if step.duration_ms > 0 {
            text.push_str(&format!(
                ", {}",
                format_duration_ru(Duration::from_millis(
                    step.duration_ms.min(u64::MAX as u128) as u64
                ))
            ));
        }
        text.push('\n');
    }
    if let Some(cf) = &state.cf {
        let name = Path::new(&cf.metadata.relative_path)
            .file_name()
            .and_then(|name| name.to_str())
            .unwrap_or("unknown.cf");
        text.push_str(&format!(
            "\nCF: {name}\nРазмер: {}\nSHA-256: {}\n",
            format_mib_ru(cf.metadata.size),
            cf.metadata.sha256,
        ));
    }
    text.push_str(&format!(
        "\nОбщее время: {}\nРезультат: {result}\n",
        format_duration_ru(Duration::from_millis(
            state.duration_ms.min(u64::MAX as u128) as u64
        ))
    ));
    text
}

fn notification_step_status(step: &crate::integrations::NotificationStep) -> String {
    if step.id == "report.publish" && matches!(step.state, crate::domain::StepState::Succeeded) {
        return "опубликован".into();
    }
    if let Some(summary) = step.statistics
        && matches!(
            step.state,
            crate::domain::StepState::Succeeded | crate::domain::StepState::TestFailed
        )
    {
        let label = if matches!(step.state, crate::domain::StepState::Succeeded) {
            "успешно"
        } else {
            "ошибки"
        };
        let mut value = format!("{label}: {} из {}", summary.passed, summary.total);
        let errors = summary.failed.saturating_add(summary.errors);
        if errors > 0 {
            value.push_str(&format!(", ошибок {errors}"));
        }
        if summary.skipped > 0 {
            value.push_str(&format!(", пропущено {}", summary.skipped));
        }
        return value;
    }
    match step.state {
        crate::domain::StepState::Succeeded => "успешно",
        crate::domain::StepState::TestFailed => "ошибки",
        crate::domain::StepState::InfraFailed => "инфраструктурная ошибка",
        crate::domain::StepState::Cancelled { .. } => "отменён",
        crate::domain::StepState::Skipped { .. } => "пропущен",
        _ => "не завершён",
    }
    .into()
}

fn step_label(id: &str) -> &str {
    match id {
        "v8.prepare" => "Подготовка базы",
        "v8.test.yaxunit" => "YAxUnit",
        "v8.test.va" => "Vanessa Automation",
        "report.publish" => "Allure report",
        "v8.make.cf" => "Формирование CF",
        "release.publish" => "GitFlic release",
        "notify.send" => "Telegram",
        "v8.cleanup" => "Очистка",
        _ => id,
    }
}

pub fn format_duration_ru(duration: Duration) -> String {
    let seconds = duration.as_secs();
    let hours = seconds / 3600;
    let minutes = seconds % 3600 / 60;
    let seconds = seconds % 60;
    let mut parts = Vec::new();
    if hours > 0 {
        parts.push(format!("{hours} ч"));
    }
    if minutes > 0 {
        parts.push(format!("{minutes} мин"));
    }
    if seconds > 0 || parts.is_empty() {
        parts.push(format!("{seconds} сек"));
    }
    parts.join(" ")
}

pub fn format_mib_ru(bytes: u64) -> String {
    format!("{:.1} МБ", bytes as f64 / 1_048_576_f64).replace('.', ",")
}

pub fn format_time(time: chrono::DateTime<chrono::Utc>, timezone: &str, locale: &str) -> String {
    if locale != "ru-RU" {
        return "неизвестно".into();
    }
    let seconds = match timezone {
        "Europe/Moscow" => 3 * 3600,
        "UTC" | "Etc/UTC" => 0,
        _ => return "неизвестно".into(),
    };
    let offset = chrono::FixedOffset::east_opt(seconds).expect("valid fixed offset");
    time.with_timezone(&offset)
        .format("%d.%m.%y в %H:%M")
        .to_string()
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
