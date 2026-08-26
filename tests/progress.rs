use chrono::DateTime;
use v8_ci::config::{RedactionSet, SecretString};
use v8_ci::progress::{format_line, ProgressLevel};

#[test]
fn formats_local_timestamp_with_millis_and_offset() {
    let timestamp = DateTime::parse_from_rfc3339("2026-08-26T15:42:18.317+03:00").unwrap();
    let line = format_line(timestamp, ProgressLevel::Info, "Step started: v8.prepare");
    assert_eq!(
        line,
        "[2026-08-26T15:42:18.317+03:00] [v8-ci] [INFO] Step started: v8.prepare\n"
    );
}

#[test]
fn progress_redacts_secrets() {
    let redactions = RedactionSet::from_secrets([SecretString::new("token-123")]);
    let message = redactions.redact("failure token-123");
    assert_eq!(message, "failure [REDACTED]");
}
