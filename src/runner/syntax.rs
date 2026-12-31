//! The existing runner `syntax` alias emits a `check` envelope.
use super::envelope::{Envelope, ProviderReceipt};
use super::{CommandOutcome, RunnerCommand, UnsupportedContract};
use crate::process::ProcessStatus;
use serde::Deserialize;
use std::collections::{HashMap, HashSet, VecDeque};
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
    #[serde(skip_serializing_if = "Option::is_none")]
    pub context: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub display_group: Option<String>,
}

#[derive(Clone, Debug)]
pub struct SyntaxReport {
    pub issues: Vec<SyntaxIssue>,
    pub completed: bool,
    pub platform_log_path: Option<PathBuf>,
    occurrences: Option<Vec<Vec<WireOccurrence>>>,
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
    occurrences: Option<Vec<WireOccurrence>>,
}

#[derive(Clone, Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct WireOccurrence {
    context: Option<String>,
    count: usize,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Summary {
    errors: usize,
    warnings: usize,
    info: usize,
    raw_messages: Option<usize>,
    unique_issues: Option<usize>,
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
    let grouped = match (data.summary.raw_messages, data.summary.unique_issues) {
        (Some(_), Some(_)) => true,
        (None, None) => false,
        _ => return Err(invalid("incomplete grouped syntax summary")),
    };
    let mut raw = 0usize;
    let mut counts = [0usize; 3];
    let mut occurrences_by_issue = grouped.then(Vec::new);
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
        let full_text = if issue.kind == "module" {
            format!("{{{object}{location}}}: {}", issue.message)
        } else {
            format!("{object} {}", issue.message)
        };
        let finding = SyntaxIssue {
            object: object.clone(),
            message: issue.message.clone(),
            display_group: (grouped && (issue.kind == "object" || issue.line.is_some()))
                .then(|| full_text.clone()),
            full_text,
            severity: issue.severity,
            context: None,
        };
        let weight = match (&issue.occurrences, &mut occurrences_by_issue) {
            (None, None) => 1,
            (Some(occurrences), Some(groups)) if !occurrences.is_empty() || !completed => {
                let count = occurrences
                    .iter()
                    .try_fold(0usize, |total, occurrence| {
                        if occurrence.count == 0 {
                            return None;
                        }
                        total.checked_add(occurrence.count)
                    })
                    .ok_or_else(|| invalid("invalid syntax occurrence count"))?;
                raw = raw
                    .checked_add(count)
                    .ok_or_else(|| invalid("invalid syntax occurrence count"))?;
                groups.push(occurrences.clone());
                count.max(1)
            }
            _ => return Err(invalid("syntax diagnostics disagree with summary format")),
        };
        let index = match issue.severity {
            SyntaxSeverity::Error => 0,
            SyntaxSeverity::Warning => 1,
            SyntaxSeverity::Info => 2,
        };
        counts[index] = counts[index]
            .checked_add(weight)
            .ok_or_else(|| invalid("invalid syntax summary count"))?;
        issues.push(finding);
    }
    if let Some(groups) = &occurrences_by_issue {
        let unique = groups.iter().filter(|group| !group.is_empty()).count();
        if data.summary.raw_messages != Some(raw) || data.summary.unique_issues != Some(unique) {
            return Err(invalid("grouped syntax summary disagrees with issues"));
        }
    }
    if counts
        != [
            data.summary.errors,
            data.summary.warnings,
            data.summary.info,
        ]
    {
        return Err(invalid("syntax summary disagrees with issues"));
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
        occurrences: occurrences_by_issue,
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
    reconcile_log(report, log, None)
}

pub(crate) fn enrich_redacted_syntax_report(
    report: &mut SyntaxReport,
    log: &str,
    redactions: &crate::config::RedactionSet,
) -> Result<(), UnsupportedContract> {
    enrich_syntax_report(report, log).or_else(|original| {
        if report.occurrences.is_none() {
            return Err(original);
        }
        reconcile_log(report, log, Some(redactions)).map_err(|_| original)
    })
}

fn reconcile_log(
    report: &mut SyntaxReport,
    log: &str,
    redactions: Option<&crate::config::RedactionSet>,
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
    let expected_header = |text: &str| {
        let header = normalize(text);
        if redactions.is_some() {
            header.replace("***", "[REDACTED]")
        } else {
            header
        }
    };
    let log_header = |text: &str| {
        let header = normalize(text);
        match redactions {
            Some(set) => set.redact(&header),
            None => header,
        }
    };
    let mut entries: HashMap<_, VecDeque<_>> = HashMap::new();
    let known_headers: HashSet<_> = if report.occurrences.is_some() {
        report
            .issues
            .iter()
            .map(|issue| expected_header(&issue.full_text))
            .collect()
    } else {
        HashSet::new()
    };
    let mut index = 0;
    while report.occurrences.is_some() && index < lines.len() {
        let start = index;
        index += 1;
        let module = lines[start].trim_start().starts_with('{') && lines[start].contains("}:");
        let context = if module
            && let Some(line) = lines.get(index).map(|line| line.trim())
            && is_module_context(line)
            && !known_headers.contains(&log_header(line))
        {
            index += 1;
            log_context(line)
        } else {
            None
        };
        while index < lines.len()
            && lines[index].starts_with(char::is_whitespace)
            && !lines[index].trim().is_empty()
            && !lines[index].trim_start().starts_with('{')
            && !known_headers.contains(&log_header(lines[index]))
        {
            index += 1;
        }
        let header = log_header(lines[start]);
        let context_key = context.map(|text| match redactions {
            Some(set) => set.redact(text),
            None => text.to_owned(),
        });
        entries
            .entry((header, context_key))
            .or_default()
            .push_back((start, index, context));
    }
    let mut offset = 0;
    for (issue_index, issue) in report.issues.iter().enumerate() {
        let expected = expected_header(&issue.full_text);
        let grouped = report
            .occurrences
            .as_ref()
            .map(|groups| groups[issue_index].as_slice());
        let mut append = |start, end, context: Option<&str>| {
            if grouped.is_none()
                && issue.full_text.starts_with('{')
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
            complete.context = context.map(str::to_owned);
            consumed[start..end].fill(true);
            enriched.push((start, complete));
            Ok(())
        };
        if let Some(group) = grouped {
            for occurrence in group {
                let context_key = occurrence.context.as_ref().map(|text| {
                    if redactions.is_some() {
                        text.replace("***", "[REDACTED]")
                    } else {
                        text.clone()
                    }
                });
                let candidates = entries
                    .get_mut(&(expected.clone(), context_key))
                    .ok_or_else(|| {
                        invalid("platform log does not contain the expected diagnostic context")
                    })?;
                for _ in 0..occurrence.count {
                    let (start, end, context) = candidates.pop_front().ok_or_else(|| {
                        invalid("platform log does not contain the expected diagnostic context")
                    })?;
                    append(start, end, context)?;
                }
            }
        } else {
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
            append(start, end, None)?;
            offset = end;
        }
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
            || report.occurrences.is_some()
                && line
                    .trim_end_matches('.')
                    .eq_ignore_ascii_case("No errors found")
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
                context: None,
                display_group: None,
            },
        ));
        index = end;
    }
    enriched.sort_by_key(|(index, _)| *index);
    report.issues = enriched.into_iter().map(|(_, issue)| issue).collect();
    report.occurrences = None;
    Ok(())
}

fn is_module_context(line: &str) -> bool {
    (!line.starts_with('{') && line.contains("<<?>>"))
        || line
            .strip_prefix('{')
            .and_then(|line| line.split_once('}'))
            .is_some_and(|(line_number, tail)| {
                !line_number.is_empty()
                    && line_number.bytes().all(|byte| byte.is_ascii_digit())
                    && tail.trim_start().starts_with(':')
            })
}

fn log_context(line: &str) -> Option<&str> {
    let body = line.trim_end().strip_suffix(')')?;
    ["(Проверка:", "(Check:"]
        .into_iter()
        .filter_map(|marker| body.rsplit_once(marker).map(|(_, tail)| tail.trim()))
        .min_by_key(|tail| tail.len())
        .filter(|context| !context.is_empty())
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
