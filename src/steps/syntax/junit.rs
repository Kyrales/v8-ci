use super::{FilteredSyntaxReport, SyntaxVerdict};
use crate::runner::{SyntaxIssue, SyntaxSeverity};
use std::collections::{BTreeMap, BTreeSet};
use std::fmt::Write;

fn xml(text: &str) -> String {
    let mut result = String::new();
    for ch in text.chars() {
        match ch {
            '&' => result.push_str("&amp;"),
            '<' => result.push_str("&lt;"),
            '>' => result.push_str("&gt;"),
            '"' => result.push_str("&quot;"),
            '\'' => result.push_str("&apos;"),
            '\r' => result.push_str("&#13;"),
            '\t'
            | '\n'
            | '\u{20}'..='\u{d7ff}'
            | '\u{e000}'..='\u{fffd}'
            | '\u{10000}'..='\u{10ffff}' => result.push(ch),
            _ => result.push('\u{fffd}'),
        }
    }
    result
}

fn heading(issue: &SyntaxIssue) -> String {
    // Designer module diagnostics already have a readable source location.
    // Keep it in the title so identical messages on different lines stay distinct.
    let prefix = format!("{{{}(", issue.object);
    if let Some(header) = issue.full_text.lines().next()
        && header.starts_with(&prefix)
    {
        header.to_owned()
    } else {
        format!("{}: {}", issue.object, issue.message)
    }
}

pub fn render_junit(
    report: Option<&FilteredSyntaxReport>,
    verdict: SyntaxVerdict,
    failure: Option<&str>,
) -> Vec<u8> {
    let errors = report.map_or(0, FilteredSyntaxReport::errors);
    // A contradictory caller cannot turn remaining diagnostics or a missing result green.
    let infra = verdict == SyntaxVerdict::ToolFailed || report.is_none();
    let tests = if infra {
        1
    } else {
        report.map_or(1, |r| r.original.max(1))
    };
    let skipped = if infra {
        0
    } else {
        report.map_or(0, |r| r.excluded)
    };
    let mut out = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuite name=\"Синтаксическая проверка\" tests=\"{tests}\" failures=\"{}\" errors=\"{}\" skipped=\"{skipped}\">\n",
        if infra { 0 } else { errors },
        usize::from(infra)
    );
    if infra {
        let _ = writeln!(
            out,
            "<testcase classname=\"syntax\" name=\"Выполнение проверки\"><error message=\"Технический сбой\">{}</error></testcase>",
            xml(failure.unwrap_or("No completed syntax result"))
        );
    } else if let Some(report) = report {
        if report.original == 0 {
            out.push_str("<testcase classname=\"syntax\" name=\"Проверка выполнена\"/>\n");
        } else {
            let mut duplicates = BTreeMap::new();
            let mut issues = report
                .kept
                .iter()
                .map(|issue| (issue, false))
                .chain(report.excluded_issues.iter().map(|issue| (issue, true)))
                .collect::<Vec<_>>();
            // Excluding a diagnostic must not reorder matching headings.
            issues.sort_by(|(a, _), (b, _)| {
                (&a.object, &a.message, &a.full_text).cmp(&(&b.object, &b.message, &b.full_text))
            });
            let headings = issues
                .iter()
                .map(|(issue, _)| heading(issue))
                .collect::<BTreeSet<_>>();
            for (issue, excluded) in issues {
                let key = heading(issue);
                let occurrence = duplicates.entry(key.clone()).or_insert(0);
                *occurrence += 1;
                while *occurrence > 1 && headings.contains(&format!("{key}-{occurrence}")) {
                    *occurrence += 1;
                }
                let name = if *occurrence == 1 {
                    key
                } else {
                    format!("{key}-{occurrence}")
                };
                let _ = write!(
                    out,
                    "<testcase classname=\"{}\" name=\"{}\">",
                    xml(&issue.object),
                    xml(&name),
                );
                if excluded {
                    let _ = write!(
                        out,
                        "<skipped message=\"Исключено файлом исключений\">{}</skipped>",
                        xml(&issue.full_text)
                    );
                } else if issue.severity == SyntaxSeverity::Error {
                    let _ = write!(
                        out,
                        "<failure message=\"{}\">{}</failure>",
                        xml(&issue.message),
                        xml(&issue.full_text)
                    );
                }
                let _ = writeln!(
                    out,
                    "<system-out>{}</system-out></testcase>",
                    xml(&issue.full_text)
                );
            }
        }
        let _ = writeln!(
            out,
            "<system-out>original={}; excluded={}; errors={}; warnings={}",
            report.original,
            report.excluded,
            errors,
            report.warnings()
        );
        for issue in &report.kept {
            let _ = writeln!(out, "{}", xml(&issue.full_text));
        }
        for issue in &report.excluded_issues {
            let _ = writeln!(
                out,
                "Исключено файлом исключений: {}",
                xml(&issue.full_text)
            );
        }
        out.push_str("</system-out>\n");
    }
    out.push_str("</testsuite>\n");
    out.into_bytes()
}
