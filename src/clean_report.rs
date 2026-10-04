use crate::run_store::{CleanActionOutcome, CleanReport};
use serde::{Deserialize, Serialize};
use std::{io::Write, path::PathBuf};

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct CleanRoot {
    pub root_id: String,
    pub path: PathBuf,
    pub kind: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct CleanDiagnostic {
    pub path: PathBuf,
    pub operation: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct CleanAction {
    pub run_id: String,
    pub root_id: String,
    pub path: PathBuf,
    pub outcome: String,
    pub size_bytes: Option<u64>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct CleanCounters {
    pub examined: usize,
    pub deleted: usize,
    pub skipped: usize,
    pub failed: usize,
    pub candidate_size_bytes: Option<u64>,
    pub deleted_size_bytes: Option<u64>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct CleanJsonReport {
    pub protocol: u8,
    pub command: String,
    pub dry_run: bool,
    pub older_than_seconds: f64,
    pub complete: bool,
    pub roots: Vec<CleanRoot>,
    pub actions: Vec<CleanAction>,
    pub counters: CleanCounters,
    pub diagnostics: Vec<CleanDiagnostic>,
}

impl CleanJsonReport {
    pub fn from_report(
        report: &CleanReport,
        dry_run: bool,
        older_than_seconds: f64,
        roots: Vec<CleanRoot>,
    ) -> Self {
        Self {
            protocol: 1,
            command: "clean".into(),
            dry_run,
            older_than_seconds,
            complete: report.failed == 0,
            roots,
            actions: report
                .actions
                .iter()
                .map(|action| CleanAction {
                    run_id: action.run_id.clone(),
                    root_id: action.root_id.clone(),
                    path: action.path.clone(),
                    outcome: match action.outcome {
                        CleanActionOutcome::Removed => "removed",
                        CleanActionOutcome::WouldRemove => "would-remove",
                    }
                    .into(),
                    size_bytes: Some(action.candidate_logical_bytes),
                })
                .collect(),
            counters: CleanCounters {
                examined: report.examined,
                deleted: report.removed,
                skipped: report.skipped,
                failed: report.failed,
                candidate_size_bytes: (report.failed == 0)
                    .then_some(report.candidate_logical_bytes),
                deleted_size_bytes: (report.failed == 0).then_some(report.removed_logical_bytes),
            },
            diagnostics: report.diagnostics.clone(),
        }
    }
}

pub fn write_clean_report(report: &CleanJsonReport, mut writer: impl Write) -> std::io::Result<()> {
    serde_json::to_writer(&mut writer, report).map_err(std::io::Error::other)?;
    writer.write_all(b"\n")?;
    writer.flush()
}
