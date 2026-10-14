use crate::config::RedactionSet;
use chrono::{DateTime, FixedOffset, SecondsFormat, Utc};
use std::io::{self, Write};
use std::sync::{Arc, Mutex};

pub fn format_duration(duration: std::time::Duration) -> String {
    let seconds = duration.as_secs();
    format!(
        "{:02}:{:02}:{:02}",
        seconds / 3600,
        (seconds / 60) % 60,
        seconds % 60
    )
}

pub fn moscow_time(timestamp: DateTime<Utc>) -> DateTime<FixedOffset> {
    timestamp.with_timezone(&FixedOffset::east_opt(3 * 60 * 60).expect("valid Moscow offset"))
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ProgressLevel {
    Info,
    Error,
}

impl ProgressLevel {
    const fn as_str(self) -> &'static str {
        match self {
            Self::Info => "INFO",
            Self::Error => "ERROR",
        }
    }
}

pub fn format_line(
    timestamp: DateTime<chrono::FixedOffset>,
    level: ProgressLevel,
    message: &str,
) -> String {
    format!(
        "[{}] [v8-ci] [{}] {}\n",
        timestamp.to_rfc3339_opts(SecondsFormat::Millis, false),
        level.as_str(),
        message
    )
}

#[derive(Clone)]
pub struct ProgressReporter {
    redactions: RedactionSet,
    writer: Arc<Mutex<Box<dyn Write + Send>>>,
}

impl ProgressReporter {
    #[cfg(test)]
    pub(crate) fn with_writer(writer: impl Write + Send + 'static) -> Self {
        Self {
            redactions: RedactionSet::default(),
            writer: Arc::new(Mutex::new(Box::new(writer))),
        }
    }

    pub fn stderr(redactions: RedactionSet) -> Self {
        Self {
            redactions,
            writer: Arc::new(Mutex::new(Box::new(io::stderr()))),
        }
    }

    pub fn emit(&self, level: ProgressLevel, message: impl AsRef<str>) {
        let message = self.redactions.redact(message.as_ref());
        let timestamp = moscow_time(Utc::now());
        let line = format_line(timestamp, level, &message);
        if let Ok(mut writer) = self.writer.lock() {
            let _ = writer.write_all(line.as_bytes());
            let _ = writer.flush();
        }
    }
}
