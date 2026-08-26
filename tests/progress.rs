use chrono::{DateTime, Utc};
use v8_ci::config::{RedactionSet, SecretString};
use v8_ci::progress::{ProgressLevel, format_line, moscow_time};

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
fn converts_utc_to_moscow_time() {
    let timestamp = DateTime::parse_from_rfc3339("2026-08-26T14:20:16.470+00:00")
        .unwrap()
        .with_timezone(&Utc);
    assert_eq!(
        moscow_time(timestamp).to_rfc3339(),
        "2026-08-26T17:20:16.470+03:00"
    );
}

#[test]
fn progress_redacts_secrets() {
    let redactions = RedactionSet::from_secrets([SecretString::new("token-123")]);
    let message = redactions.redact("failure token-123");
    assert_eq!(message, "failure [REDACTED]");
}
