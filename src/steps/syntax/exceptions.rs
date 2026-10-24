use crate::runner::{SyntaxIssue, SyntaxSeverity};

#[derive(Clone, Debug)]
pub struct SyntaxExceptionSet {
    fragments: Vec<String>,
}

#[derive(Clone, Debug, serde::Serialize)]
pub struct FilteredSyntaxReport {
    pub kept: Vec<SyntaxIssue>,
    pub excluded: usize,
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
        let kept = issues
            .iter()
            .filter(|issue| {
                let text = normalize(&issue.full_text);
                !self
                    .fragments
                    .iter()
                    .any(|fragment| text.contains(fragment))
            })
            .cloned()
            .collect::<Vec<_>>();
        FilteredSyntaxReport {
            excluded: issues.len() - kept.len(),
            original: issues.len(),
            kept,
        }
    }
}

impl FilteredSyntaxReport {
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
