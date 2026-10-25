use crate::runner::{SyntaxIssue, SyntaxSeverity};

#[derive(Clone, Debug)]
pub struct SyntaxExceptionSet {
    fragments: Vec<String>,
}

#[derive(Clone, Debug, serde::Serialize)]
pub struct FilteredSyntaxReport {
    pub kept: Vec<SyntaxIssue>,
    pub excluded: usize,
    pub excluded_issues: Vec<SyntaxIssue>,
    pub original: usize,
}

pub(crate) fn normalize(text: &str) -> String {
    text.trim_start_matches('\u{feff}')
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
}

impl SyntaxExceptionSet {
    pub fn parse(text: &str) -> Self {
        Self {
            fragments: text
                .trim_start_matches('\u{feff}')
                .lines()
                .map(normalize)
                .filter(|line| !line.is_empty())
                .collect(),
        }
    }

    pub fn filter(&self, issues: &[SyntaxIssue]) -> FilteredSyntaxReport {
        let (excluded_issues, kept): (Vec<_>, Vec<_>) = issues.iter().cloned().partition(|issue| {
            let text = normalize(&issue.full_text);
            self.fragments
                .iter()
                .any(|fragment| text.contains(fragment))
        });
        FilteredSyntaxReport {
            excluded: issues.len() - kept.len(),
            original: issues.len(),
            kept,
            excluded_issues,
        }
    }
}

impl FilteredSyntaxReport {
    pub fn remarks_text(&self) -> String {
        let mut seen = std::collections::BTreeSet::new();
        let mut text = String::new();
        for issue in &self.kept {
            let line = normalize(&issue.full_text);
            if !line.is_empty() && seen.insert(line.clone()) {
                text.push_str(&line);
                text.push('\n');
            }
        }
        text
    }

    pub fn errors(&self) -> usize {
        self.kept
            .iter()
            .filter(|issue| issue.severity == SyntaxSeverity::Error)
            .count()
    }
    pub fn warnings(&self) -> usize {
        self.kept
            .iter()
            .filter(|issue| issue.severity == SyntaxSeverity::Warning)
            .count()
    }
}
