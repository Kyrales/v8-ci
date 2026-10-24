use super::{FilteredSyntaxReport, SyntaxVerdict};
use crate::runner::SyntaxSeverity;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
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

pub fn render_junit(
    report: Option<&FilteredSyntaxReport>,
    verdict: SyntaxVerdict,
    failure: Option<&str>,
) -> Vec<u8> {
    let errors = report.map_or(0, FilteredSyntaxReport::errors);
    // A contradictory caller cannot turn remaining diagnostics or a missing result green.
    let infra = verdict == SyntaxVerdict::ToolFailed || report.is_none();
    let tests = if infra { 1 } else { errors.max(1) };
    let mut out = format!(
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuite name=\"Синтаксическая проверка\" tests=\"{tests}\" failures=\"{}\" errors=\"{}\">\n",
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
        if errors == 0 {
            out.push_str("<testcase classname=\"syntax\" name=\"Проверка выполнена\"/>\n");
        } else {
            let mut duplicates = BTreeMap::new();
            for issue in report
                .kept
                .iter()
                .filter(|issue| issue.severity == SyntaxSeverity::Error)
            {
                let hash = format!("{:x}", Sha256::digest(issue.full_text.as_bytes()));
                let key = format!("{}:{}", issue.object, &hash[..16]);
                let occurrence = duplicates.entry(key.clone()).or_insert(0);
                *occurrence += 1;
                let name = if *occurrence == 1 {
                    key
                } else {
                    format!("{key}-{occurrence}")
                };
                let _ = writeln!(
                    out,
                    "<testcase classname=\"{}\" name=\"{}\"><failure message=\"{}\">{}</failure></testcase>",
                    xml(&issue.object),
                    xml(&name),
                    xml(&issue.message),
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
        out.push_str("</system-out>\n");
    }
    out.push_str("</testsuite>\n");
    out.into_bytes()
}
