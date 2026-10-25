//! The existing runner `syntax` alias emits a `check` envelope.
use super::envelope::{Envelope, ProviderReceipt};
use super::{CommandOutcome, RunnerCommand, UnsupportedContract};
use crate::process::ProcessStatus;
use serde::Deserialize;
use std::path::PathBuf;

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, serde::Serialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum SyntaxSeverity {
    Error,
    Warning,
    Info,
}

#[derive(Clone, Debug, serde::Serialize)]
pub struct SyntaxIssue {
    pub object: String,
    pub message: String,
    pub full_text: String,
    pub severity: SyntaxSeverity,
}

#[derive(Clone, Debug)]
pub struct SyntaxReport {
    pub issues: Vec<SyntaxIssue>,
    pub completed: bool,
    pub platform_log_path: Option<PathBuf>,
}

pub struct SyntaxInvocation {
    pub outcome: CommandOutcome,
    pub report: Option<SyntaxReport>,
    pub resources_quiescent: bool,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct CheckData {
    provider: Option<ProviderReceipt>,
    provider_dispatched: Option<bool>,
    status: CheckStatus,
    exit_code: i32,
    check_name: String,
    issues: Vec<WireIssue>,
    summary: Summary,
    duration_ms: u64,
    platform_log_path: Option<PathBuf>,
    stderr: Option<String>,
    log_read_warning: Option<String>,
    message: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum CheckStatus {
    Clean,
    IssuesFound,
    ToolFailed,
    Planned,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct WireIssue {
    kind: String,
    path: Option<String>,
    object: Option<String>,
    line: Option<u32>,
    column: Option<u32>,
    message: String,
    severity: SyntaxSeverity,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Summary {
    errors: usize,
    warnings: usize,
    info: usize,
}

fn invalid(message: impl Into<String>) -> UnsupportedContract {
    UnsupportedContract::Envelope {
        command: "check",
        message: message.into(),
    }
}

fn parse(bytes: &[u8]) -> Result<(Envelope<CheckData>, SyntaxReport), UnsupportedContract> {
    let envelope: Envelope<CheckData> =
        serde_json::from_slice(bytes).map_err(|e| invalid(e.to_string()))?;
    if envelope.command != "check" {
        return Err(invalid("unexpected command name"));
    }
    let data = &envelope.data;
    let _evidence = (
        &data.provider,
        data.duration_ms,
        &data.stderr,
        &data.message,
    );
    if data.check_name != "designer-config" {
        return Err(invalid("expected Designer CheckConfig"));
    }
    let completed = matches!(data.status, CheckStatus::Clean | CheckStatus::IssuesFound)
        && data.provider_dispatched != Some(false)
        && data.log_read_warning.is_none();
    let mut issues = Vec::new();
    for issue in &data.issues {
        let object = match issue.kind.as_str() {
            "module" if issue.object.is_none() => issue.path.as_ref(),
            "object" if issue.path.is_none() => issue.object.as_ref(),
            _ => return Err(invalid("unsupported syntax issue kind")),
        }
        .filter(|v| !v.is_empty())
        .ok_or_else(|| invalid("missing issue object"))?;
        if issue.message.is_empty() {
            return Err(invalid("empty syntax message"));
        }
        let location = match (issue.line, issue.column) {
            (Some(line), Some(column)) => format!("({line},{column})"),
            (Some(line), None) => format!("({line})"),
            _ => String::new(),
        };
        issues.push(SyntaxIssue {
            object: object.clone(),
            message: issue.message.clone(),
            full_text: if issue.kind == "module" {
                format!("{{{object}{location}}}: {}", issue.message)
            } else {
                format!("{object} {}", issue.message)
            },
            severity: issue.severity,
        });
    }
    for (severity, expected) in [
        (SyntaxSeverity::Error, data.summary.errors),
        (SyntaxSeverity::Warning, data.summary.warnings),
        (SyntaxSeverity::Info, data.summary.info),
    ] {
        if issues.iter().filter(|i| i.severity == severity).count() != expected {
            return Err(invalid("syntax summary disagrees with issues"));
        }
    }
    if matches!(data.status, CheckStatus::Clean)
        && (data.exit_code != 0 || data.summary.errors != 0)
        || matches!(data.status, CheckStatus::IssuesFound) && data.issues.is_empty()
    {
        return Err(invalid("syntax verdict contradicts diagnostics"));
    }
    let report = SyntaxReport {
        issues,
        completed,
        platform_log_path: data.platform_log_path.clone(),
    };
    Ok((envelope, report))
}

pub fn parse_syntax_report(bytes: &[u8]) -> Result<SyntaxReport, UnsupportedContract> {
    parse(bytes).map(|(_, report)| report)
}

/// Reconcile structured diagnostics with the complete Designer platform log.
/// The caller must read a complete, bounded platform log from the private attempt.
pub fn enrich_syntax_report(
    report: &mut SyntaxReport,
    log: &str,
) -> Result<(), UnsupportedContract> {
    if !report.completed {
        return Err(invalid("syntax execution was not completed"));
    }
    let normalize = |text: &str| {
        text.trim_start_matches('\u{feff}')
            .split_whitespace()
            .collect::<Vec<_>>()
            .join(" ")
    };
    let lines = log
        .trim_start_matches('\u{feff}')
        .lines()
        .collect::<Vec<_>>();
    let mut enriched = Vec::with_capacity(report.issues.len());
    let mut consumed = vec![false; lines.len()];
    let mut offset = 0;
    for issue in &report.issues {
        let expected = normalize(&issue.full_text);
        let start = lines
            .iter()
            .enumerate()
            .skip(offset)
            .find_map(|(index, line)| (normalize(line) == expected).then_some(index))
            .ok_or_else(|| invalid("platform log does not contain a structured diagnostic"))?;
        let mut end = start + 1;
        while end < lines.len()
            && lines[end].starts_with(char::is_whitespace)
            && !lines[end].trim().is_empty()
        {
            end += 1;
        }
        if issue.full_text.starts_with('{')
            && !lines[start + 1..end]
                .iter()
                .any(|line| line.contains("<<?>>"))
        {
            return Err(invalid(
                "module diagnostic continuation is missing from platform log",
            ));
        }
        let mut complete = issue.clone();
        complete.full_text = lines[start..end].join("\n");
        consumed[start..end].fill(true);
        enriched.push((start, complete));
        offset = end;
    }
    let mut index = 0;
    while index < lines.len() {
        let line = lines[index].trim().trim_start_matches('\u{feff}');
        // Designer can prepend this startup notice to /Out. It is not a
        // CheckConfig diagnostic; the complete notice stays in platform.log.
        const LICENSE_NOTICE: [&str; 3] = [
            "Запуск системы выполнен без использования аппаратной лицензии (ключа защиты).",
            "При этом поиск аппаратной лицензии выполнялся более 3 секунд. Использование аппаратной лицензии (ключа защиты) отключено.",
            "Использование аппаратной лицензии может быть в дальнейшем включено в диалоге запуска: Настройка - Использовать аппаратную лицензию (ключ защиты).",
        ];
        if lines[index..]
            .iter()
            .take(LICENSE_NOTICE.len())
            .map(|line| line.trim().trim_start_matches('\u{feff}'))
            .eq(LICENSE_NOTICE)
        {
            index += LICENSE_NOTICE.len();
            continue;
        }
        if consumed[index]
            || line.is_empty()
            || matches!(
                line.trim_end_matches(['!', '.']),
                "Ошибок не обнаружено" | "Синтаксических ошибок не обнаружено"
            )
        {
            index += 1;
            continue;
        }
        // Runner 0.11.2 recognizes only some Designer message markers. Keep
        // every other object diagnostic rather than silently reporting green.
        let (first, tail) = line
            .split_once(char::is_whitespace)
            .ok_or_else(|| invalid("unrecognized syntax platform log line"))?;
        let (object, message) = if first.contains('.') {
            (first.to_owned(), tail.trim())
        } else if let Some((second, message)) = tail.trim().split_once(char::is_whitespace)
            && second.contains('.')
        {
            (format!("{first} {second}"), message.trim())
        } else {
            return Err(invalid("unrecognized syntax platform log line"));
        };
        if message.is_empty() {
            return Err(invalid("empty syntax platform diagnostic"));
        }
        if ![
            "Не обнаружено ссылок на ",
            "Отсутствует обработчик:",
            "Пустой обработчик:",
            "Возможно ошибоч",
        ]
        .iter()
        .any(|marker| message.starts_with(marker))
        {
            return Err(invalid("unrecognized syntax platform diagnostic"));
        }
        let mut end = index + 1;
        while end < lines.len()
            && !consumed[end]
            && lines[end].starts_with(char::is_whitespace)
            && !lines[end].trim().is_empty()
        {
            end += 1;
        }
        enriched.push((
            index,
            SyntaxIssue {
                object,
                message: message.to_owned(),
                full_text: lines[index..end]
                    .join("\n")
                    .trim_start_matches('\u{feff}')
                    .to_owned(),
                severity: SyntaxSeverity::Error,
            },
        ));
        index = end;
    }
    enriched.sort_by_key(|(index, _)| *index);
    report.issues = enriched.into_iter().map(|(_, issue)| issue).collect();
    Ok(())
}

pub(crate) fn classify_syntax(
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<CommandOutcome, UnsupportedContract> {
    let (envelope, report) = parse(bytes)?;
    super::validate_common(&envelope, RunnerCommand::Syntax, status)?;
    if !report.completed {
        return Ok(CommandOutcome::InfraFailed);
    }
    if envelope.ok != (envelope.data.exit_code == 0) {
        return Err(invalid("exit code disagrees with verdict"));
    }
    Ok(
        if report
            .issues
            .iter()
            .any(|i| i.severity == SyntaxSeverity::Error)
        {
            CommandOutcome::TestFailed
        } else if envelope.ok {
            CommandOutcome::Succeeded
        } else {
            return Err(invalid("failed check has no error diagnostics"));
        },
    )
}
