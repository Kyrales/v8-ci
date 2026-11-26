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
use tokio_util::io::ReaderStream;
use tokio_util::sync::CancellationToken;
use url::Url;

#[derive(Clone)]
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

    async fn send_form(
        &self,
        method: &str,
        form: reqwest::multipart::Form,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<NotificationOutcome, IntegrationError> {
        let path = format!("bot{}/{}", encode(&self.token), method);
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
            // A 5xx response can be emitted after Telegram accepted the upload;
            // keep it ambiguous so durable delivery recovery does not resend it
            // as a definitely rejected batch.
            if status.is_server_error() {
                return Err(IntegrationError::Remote(status));
            }
            let description = serde_json::from_slice::<TelegramResponse>(&body)
                .ok()
                .and_then(|response| response.description)
                .unwrap_or_else(|| format!("Telegram rejected request with HTTP {status}"));
            return Ok(NotificationOutcome::Rejected {
                description: self.redactions.redact(&description),
            });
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
        let html = match request.report_html {
            Some(path) => {
                validate_bounded_file(&path, self.max_archive_bytes)?;
                Some(path)
            }
            None => None,
        };
        let archive_paths = request
            .diagnostics_archive
            .iter()
            .chain(request.diagnostics_archives.iter())
            .collect::<Vec<_>>();
        let mut archives = Vec::with_capacity(archive_paths.len());
        for path in archive_paths {
            match validate_bounded_file(path, self.max_archive_bytes) {
                Ok(()) => archives.push((
                    path.file_name()
                        .and_then(|value| value.to_str())
                        .unwrap_or("diagnostics.zip")
                        .to_owned(),
                    path.clone(),
                )),
                Err(IntegrationError::BodyTooLarge) => return Ok(NotificationOutcome::Oversized),
                Err(error) => return Err(error),
            }
        }
        match mode {
            PublishMode::Disabled => unreachable!("handled before local evidence inspection"),
            PublishMode::DryRun => {
                let bytes = serde_json::to_vec_pretty(&DryRunEvidence {
                    action: "telegram-notify",
                    chat_id: &self.chat_id,
                    summary: &summary,
                    archive_bytes: archives
                        .iter()
                        .filter_map(|(_, path)| fs::metadata(path).ok())
                        .map(|metadata| metadata.len() as usize)
                        .sum(),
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
        let mut attachments = Vec::new();
        if let Some(html) = html {
            attachments.push(("report.html".to_owned(), html));
        }
        attachments.extend(archives);
        if attachments.is_empty() {
            let form = reqwest::multipart::Form::new()
                .text("chat_id", self.chat_id.clone())
                .text("text", summary);
            return self
                .send_form("sendMessage", form, cancellation, deadline)
                .await;
        }

        let mut first_batch = true;
        while !attachments.is_empty() {
            let take = attachments.len().min(10);
            let batch = attachments.drain(..take).collect::<Vec<_>>();
            let (method, form) = if batch.len() == 1 {
                let (name, path) = batch.into_iter().next().unwrap();
                let mut form = reqwest::multipart::Form::new()
                    .text("chat_id", self.chat_id.clone())
                    .part(
                        "document",
                        streaming_file_part(&path, self.max_archive_bytes)
                            .await?
                            .file_name(name),
                    );
                if first_batch {
                    form = form.text("caption", caption.clone());
                }
                ("sendDocument", form)
            } else {
                let mut media = Vec::new();
                let mut form =
                    reqwest::multipart::Form::new().text("chat_id", self.chat_id.clone());
                let mut archive_index = 0;
                for (index, (name, path)) in batch.into_iter().enumerate() {
                    let part = if name == "report.html" {
                        "html".to_owned()
                    } else {
                        let part = if archive_index == 0 {
                            "zip".to_owned()
                        } else {
                            format!("zip{archive_index}")
                        };
                        archive_index += 1;
                        part
                    };
                    let mut item =
                        serde_json::json!({"type":"document","media":format!("attach://{part}")});
                    if first_batch && index == 0 {
                        item["caption"] = serde_json::Value::String(caption.clone());
                    }
                    media.push(item);
                    form = form.part(
                        part,
                        streaming_file_part(&path, self.max_archive_bytes)
                            .await?
                            .file_name(name),
                    );
                }
                (
                    "sendMediaGroup",
                    form.text("media", serde_json::Value::Array(media).to_string()),
                )
            };
            let outcome = self
                .send_form(method, form, cancellation.clone(), deadline)
                .await?;
            if outcome != NotificationOutcome::Sent {
                return Ok(outcome);
            }
            first_batch = false;
        }
        Ok(NotificationOutcome::Sent)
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

fn validate_bounded_file(path: &Path, maximum: usize) -> Result<(), IntegrationError> {
    let metadata = fs::symlink_metadata(path)
        .map_err(|_| IntegrationError::UnsafeResult(path.to_path_buf()))?;
    if !metadata.is_file() || metadata.file_type().is_symlink() {
        return Err(IntegrationError::UnsafeResult(path.to_path_buf()));
    }
    if metadata.len() > maximum as u64 {
        return Err(IntegrationError::BodyTooLarge);
    }
    Ok(())
}

async fn streaming_file_part(
    path: &Path,
    maximum: usize,
) -> Result<reqwest::multipart::Part, IntegrationError> {
    validate_bounded_file(path, maximum)?;
    let file = open_nofollow_read(path)?;
    let length = file.metadata()?.len();
    let file = tokio::fs::File::from_std(file);
    let body = reqwest::Body::wrap_stream(ReaderStream::new(file));
    Ok(reqwest::multipart::Part::stream_with_length(body, length))
}

fn open_nofollow_read(path: &Path) -> std::io::Result<fs::File> {
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path)?;
    if !file.metadata()?.is_file() || file_has_multiple_links(&file)? {
        return Err(std::io::Error::other(
            "notification attachment is not a regular file",
        ));
    }
    Ok(file)
}

#[cfg(unix)]
fn file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() > 1)
}

#[cfg(windows)]
fn file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::mem::zeroed;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut information: BY_HANDLE_FILE_INFORMATION = unsafe { zeroed() };
    let success =
        unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut information) };
    if success == 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(information.nNumberOfLinks > 1)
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
    let grouped_va = state
        .steps
        .iter()
        .filter(|step| step.va_group.is_some() && step.id.starts_with("v8.test.va."))
        .collect::<Vec<_>>();
    let grouped_va_ids = grouped_va
        .iter()
        .map(|step| step.id.as_str())
        .collect::<std::collections::BTreeSet<_>>();
    let has_va_barrier = state
        .steps
        .iter()
        .any(|step| step.id == "v8.test.va.barrier");
    let mut va_rendered = false;
    for step in &state.steps {
        if !grouped_va_ids.is_empty() && grouped_va_ids.contains(step.id.as_str()) {
            if va_rendered {
                continue;
            }
            va_rendered = true;
            let va_steps = grouped_va
                .iter()
                .copied()
                .chain(
                    state
                        .steps
                        .iter()
                        .filter(|step| step.id == "v8.test.va.barrier"),
                )
                .collect::<Vec<_>>();
            let aggregate = aggregate_va_step(&va_steps);
            text.push_str(&format!(
                "  Vanessa Automation — {}\n",
                va_status(&aggregate)
            ));
            for group in &grouped_va {
                if grouped_va.len() == 1 {
                    break;
                }
                let details =
                    va_group_details(group.va_group.as_ref().expect("grouped VA metadata"));
                text.push_str(&format!(
                    "\t- Группа {} {} — {}\n",
                    group.va_group.as_ref().expect("grouped VA metadata").index + 1,
                    details,
                    va_status(group)
                ));
            }
            continue;
        }
        if step.id == "v8.test.va.barrier" {
            text.push_str(&format!(
                "\t- Сборка результатов VA — {}, {}\n",
                notification_step_status(step),
                format_duration_ru(Duration::from_millis(
                    step.duration_ms.min(u64::MAX as u128) as u64
                ))
            ));
            continue;
        }
        if step.id == "v8.test.va" {
            text.push_str(&format!("  Vanessa Automation — {}\n", va_status(step)));
            if !has_va_barrier {
                let status = if matches!(
                    step.state,
                    crate::domain::StepState::Succeeded | crate::domain::StepState::TestFailed
                ) {
                    "успешно".to_owned()
                } else {
                    notification_step_status(step)
                };
                text.push_str(&format!("\t- Сборка результатов VA — {status}, 0 сек\n"));
            }
            continue;
        }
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

fn aggregate_va_step(
    steps: &[&crate::integrations::NotificationStep],
) -> crate::integrations::NotificationStep {
    let statistics = steps
        .iter()
        .filter_map(|step| step.statistics)
        .reduce(|left, right| crate::run_store::TestStatistics {
            total: left.total.saturating_add(right.total),
            passed: left.passed.saturating_add(right.passed),
            failed: left.failed.saturating_add(right.failed),
            skipped: left.skipped.saturating_add(right.skipped),
            errors: left.errors.saturating_add(right.errors),
        });
    let state = if steps
        .iter()
        .any(|step| matches!(step.state, crate::domain::StepState::InfraFailed))
    {
        crate::domain::StepState::InfraFailed
    } else if let Some(step) = steps.iter().find(|step| {
        matches!(
            step.state,
            crate::domain::StepState::Cancelled { .. } | crate::domain::StepState::Skipped { .. }
        )
    }) {
        step.state.clone()
    } else if steps
        .iter()
        .any(|step| matches!(step.state, crate::domain::StepState::TestFailed))
    {
        crate::domain::StepState::TestFailed
    } else if steps
        .iter()
        .all(|step| matches!(step.state, crate::domain::StepState::Succeeded))
    {
        crate::domain::StepState::Succeeded
    } else {
        crate::domain::StepState::InfraFailed
    };
    crate::integrations::NotificationStep {
        id: "v8.test.va".into(),
        state,
        duration_ms: steps
            .iter()
            .filter(|step| step.va_group.is_some())
            .map(|step| step.duration_ms)
            .max()
            .unwrap_or(0),
        statistics,
        va_group: None,
    }
}

fn va_status(step: &crate::integrations::NotificationStep) -> String {
    let duration = Duration::from_millis(step.duration_ms.min(u64::MAX as u128) as u64);
    let mut duration_text = format_duration_ru(duration);
    if duration.as_secs() >= 60 && duration.as_secs().is_multiple_of(60) {
        duration_text.push_str(" 0 сек");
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
        let errors = summary.failed.saturating_add(summary.errors);
        let mut value = format!(
            "{label}: {} из {}, ошибок {errors}",
            summary.passed, summary.total
        );
        if summary.skipped > 0 {
            value.push_str(&format!(", пропущено {}", summary.skipped));
        }
        value.push_str(&format!(", {duration_text}"));
        return value;
    }
    format!("{}, {duration_text}", notification_step_status(step))
}

fn va_group_details(group: &crate::domain::VaGroup) -> String {
    match group.selection.as_ref() {
        Some(selection) if !selection.tag.is_empty() => {
            let mut details = format!("теги: {}", selection.tag.join(", "));
            if !selection.untag.is_empty() {
                details.push_str(&format!(", исключая теги: {}", selection.untag.join(", ")));
            }
            details
        }
        Some(selection) if !selection.untag.is_empty() => {
            format!("исключая теги: {}", selection.untag.join(", "))
        }
        _ => "теги: все".into(),
    }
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
        let mut value = if step.id == "v8.syntax" {
            label.to_owned()
        } else {
            format!("{label}: {} из {}", summary.passed, summary.total)
        };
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
        "v8.syntax" => "Синтаксическая проверка",
        "v8.test.yaxunit" => "YAxUnit",
        "v8.test.va" => "Vanessa Automation",
        "v8.test.va.barrier" => "Сборка результатов VA",
        "report.publish" => "Allure report",
        "v8.make.cf" => "Формирование CF",
        "v8.make.cfe" => "Формирование CFE",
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
