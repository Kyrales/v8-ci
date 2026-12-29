#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn va_diagnostics_redacts_decoded_json_without_changing_numbers() {
        let secret = "local\\secret";
        let redactions = RedactionSet::from_secrets([crate::config::SecretString::new(secret)]);
        let mut data = serde_json::json!({
            "ТекстОшибки": format!("Ошибка {secret}"),
            "НомерСтрокиВФиче": 212,
            "UnrelatedField": "not staged",
        });
        redact_json(&mut data, &redactions);
        assert!(!data["ТекстОшибки"].as_str().unwrap().contains(secret));
        assert_eq!(data["НомерСтрокиВФиче"], 212);
        assert!(data.get("UnrelatedField").is_none());
    }

    #[test]
    fn va_diagnostics_survive_private_cleanup_by_attempt() {
        let run = tempfile::tempdir().unwrap();
        let root = run.path().join("steps/v8.test.va.2/attempt-1/private");
        let pictures = root.join("build/out/screenshots");
        std::fs::create_dir_all(&pictures).unwrap();
        std::fs::write(pictures.join("same.png"), b"\x89PNG\r\n\x1a\nimage").unwrap();
        stage_attempt(
            run.path(),
            &root,
            "v8.test.va.2",
            1,
            (true, false),
            true,
            &Default::default(),
        )
        .unwrap();
        stage_attempt(
            run.path(),
            &root,
            "v8.test.va.2",
            2,
            (true, false),
            false,
            &Default::default(),
        )
        .unwrap();
        std::fs::remove_dir_all(&root).unwrap();
        assert!(
            run.path()
                .join("staging/va-telegram/v8.test.va.2/attempt-1/screenshots/same.png")
                .is_file()
        );
        assert!(
            !run.path()
                .join(STAGING)
                .join("v8.test.va.2/attempt-2")
                .exists()
        );
    }
}
use crate::config::RedactionSet;
use std::fs;
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};

mod report;
pub(crate) use report::{StreamReport, reports};

pub(crate) const STAGING: &str = "staging/va-telegram";
pub(crate) const ZIP_LIMIT: u64 = 45 * 1024 * 1024;
const ATTEMPT_IMAGE_LIMIT: u64 = 10 * ZIP_LIMIT;

#[derive(Clone, Copy, Debug, serde::Deserialize, serde::Serialize)]
pub(crate) enum OmittedImage {
    ArchiveLimit,
    AttemptLimit,
}

impl OmittedImage {
    pub(crate) fn reason(self) -> &'static str {
        match self {
            Self::ArchiveLimit => "превышает лимит ZIP",
            Self::AttemptLimit => "превышен общий лимит снимков попытки",
        }
    }
}

pub(crate) fn clear(run: &Path) {
    let _ = fs::remove_dir_all(run.join(STAGING));
}

pub(crate) fn stage_attempt(
    run: &Path,
    private: &Path,
    stage: &str,
    attempt: u32,
    outputs: (bool, bool),
    include_unlinked: bool,
    redactions: &RedactionSet,
) -> io::Result<()> {
    if !outputs.0 && !outputs.1 {
        return Ok(());
    }
    if stage.is_empty()
        || matches!(stage, "." | "..")
        || !stage
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
    {
        return Err(io::Error::other("invalid Vanessa stage identifier"));
    }
    let staging = run.join(STAGING);
    fs::create_dir_all(&staging)?;
    let pending = tempfile::tempdir_in(&staging)?;
    let mut present = false;
    let mut referenced = std::collections::BTreeSet::new();
    let mut omitted = std::collections::BTreeMap::new();
    let mut image_budget = ATTEMPT_IMAGE_LIMIT;
    for (enabled, kind, extension) in [
        (outputs.1, "errors", "json"),
        (outputs.0, "screenshots", "png"),
    ] {
        if !enabled {
            continue;
        }
        let relative = Path::new("build/out").join(kind);
        if crate::runner::validate_external_log_chain(private, &relative).is_err() {
            continue;
        }
        let destination = pending.path().join(kind);
        fs::create_dir(&destination)?;
        let mut entries: Vec<_> = fs::read_dir(private.join(&relative))?.flatten().collect();
        entries.sort_by_key(|entry| entry.file_name());
        for entry in entries {
            let name = entry.file_name();
            if kind == "screenshots"
                && !include_unlinked
                && !name.to_str().is_some_and(|name| referenced.contains(name))
            {
                continue;
            }
            if !Path::new(&name)
                .extension()
                .and_then(|value| value.to_str())
                .is_some_and(|value| value.eq_ignore_ascii_case(extension))
            {
                continue;
            }
            let Ok(mut input) = open_confined(private, &relative.join(&name)) else {
                continue;
            };
            let target = destination.join(&name);
            if kind == "screenshots" {
                let mut header = [0; 8];
                if input.read_exact(&mut header).is_err() || &header != b"\x89PNG\r\n\x1a\n" {
                    continue;
                }
                let result = (|| -> io::Result<_> {
                    let length = input.metadata()?.len();
                    let limit = image_budget.min(ZIP_LIMIT);
                    if length > limit {
                        return Ok(Some(if length > ZIP_LIMIT {
                            OmittedImage::ArchiveLimit
                        } else {
                            OmittedImage::AttemptLimit
                        }));
                    }
                    let mut output = fs::File::create(&target)?;
                    output.write_all(&header)?;
                    let payload = length
                        .checked_sub(8)
                        .ok_or_else(|| io::Error::other("Vanessa screenshot was truncated"))?;
                    let copied =
                        io::copy(&mut Read::by_ref(&mut input).take(payload), &mut output)?;
                    if copied + 8 != length || input.read(&mut [0])? != 0 {
                        return Err(io::Error::other("Vanessa screenshot length changed"));
                    }
                    output.sync_all()?;
                    image_budget -= length;
                    Ok(None)
                })();
                match result {
                    Ok(Some(reason)) => {
                        omitted.insert(name.to_string_lossy().into_owned(), reason);
                    }
                    Ok(None) => {}
                    Err(_) => {
                        let _ = fs::remove_file(target);
                        continue;
                    }
                }
            } else {
                let Ok(text) = read_text(input) else { continue };
                let Ok(mut value) = serde_json::from_str::<serde_json::Value>(&text) else {
                    continue;
                };
                if let Some(shots) = value
                    .get("МассивСкриншотов")
                    .and_then(serde_json::Value::as_array)
                {
                    referenced.extend(shots.iter().filter_map(|shot| {
                        let path = shot.get("ИмяФайла")?.as_str()?;
                        Some(path.rsplit(['/', '\\']).next()?.to_owned())
                    }));
                }
                redact_json(&mut value, redactions);
                fs::write(target, serde_json::to_vec(&value)?)?;
            }
            present = true;
        }
    }
    if present {
        if !omitted.is_empty() {
            fs::write(
                pending.path().join("omitted.json"),
                serde_json::to_vec(&omitted)?,
            )?;
        }
        if let Some(log) = runner_log(private) {
            fs::write(pending.path().join("runner.log"), redactions.redact(&log))?;
        }
        let group = staging.join(stage);
        fs::create_dir_all(&group)?;
        fs::rename(pending.path(), group.join(format!("attempt-{attempt}")))?;
    }
    Ok(())
}

fn open_confined(root: &Path, relative: &Path) -> io::Result<fs::File> {
    let metadata = fs::symlink_metadata(root)?;
    if !metadata.is_dir() || crate::runner::external_windows_reparse(&metadata) {
        return Err(io::Error::other("unsafe Vanessa output root"));
    }
    crate::runner::validate_external_log_chain(root, relative)?;
    if !fs::symlink_metadata(root.join(relative))?.is_file() {
        return Err(io::Error::other("Vanessa output is not a regular file"));
    }
    let mut directory = cap_std::fs::Dir::open_ambient_dir(root, cap_std::ambient_authority())?;
    let mut components = relative.iter().peekable();
    while let Some(component) = components.next() {
        if components.peek().is_none() {
            return crate::runner::open_external_log_nofollow(&directory, Path::new(component));
        }
        directory = cap_fs_ext::DirExt::open_dir_nofollow(&directory, component)?;
    }
    Err(io::Error::other("empty Vanessa output path"))
}

fn redact_json(value: &mut serde_json::Value, redactions: &RedactionSet) {
    match value {
        serde_json::Value::Object(fields) => {
            fields.retain(|name, _| {
                matches!(
                    name.as_str(),
                    "ИмяСценария"
                        | "ИмяШага"
                        | "НомерСтрокиВФиче"
                        | "ДатаОкончания"
                        | "ТекстОшибки"
                        | "ОписаниеОшибкиПодробно"
                        | "МассивСкриншотов"
                        | "ИмяФайла"
                )
            });
            for value in fields.values_mut() {
                redact_json(value, redactions);
            }
        }
        serde_json::Value::Array(items) => {
            for item in items {
                redact_json(item, redactions);
            }
        }
        serde_json::Value::String(text) => *text = redactions.redact(text),
        _ => {}
    }
}

fn read_text(file: fs::File) -> io::Result<String> {
    const LIMIT: u64 = 32 * 1024 * 1024;
    let mut bytes = Vec::new();
    file.take(LIMIT + 1).read_to_end(&mut bytes)?;
    if bytes.len() as u64 > LIMIT {
        return Err(io::Error::other("Vanessa diagnostic exceeds text limit"));
    }
    if bytes.starts_with(&[0xff, 0xfe]) || bytes.starts_with(&[0xfe, 0xff]) {
        if bytes.len() % 2 != 0 {
            return Err(io::Error::other("invalid UTF-16 diagnostic length"));
        }
        let little = bytes[0] == 0xff;
        let units: Vec<_> = bytes[2..]
            .chunks_exact(2)
            .map(|p| {
                if little {
                    u16::from_le_bytes([p[0], p[1]])
                } else {
                    u16::from_be_bytes([p[0], p[1]])
                }
            })
            .collect();
        return String::from_utf16(&units).map_err(io::Error::other);
    }
    let bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes);
    String::from_utf8(bytes.to_vec()).map_err(io::Error::other)
}

fn runner_log(private: &Path) -> Option<String> {
    if let Ok(log) = open_confined(private, Path::new("runner.log")).and_then(read_text) {
        return Some(log);
    }
    let base = Path::new("runner-work/temp");
    crate::runner::validate_external_log_chain(private, base).ok()?;
    let mut paths = Vec::<PathBuf>::new();
    for profile in fs::read_dir(private.join(base)).ok()?.flatten() {
        let runs = base.join(profile.file_name()).join("runs");
        if crate::runner::validate_external_log_chain(private, &runs).is_err() {
            continue;
        }
        let Ok(entries) = fs::read_dir(private.join(&runs)) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = runs.join(entry.file_name()).join("runner.log");
            if crate::runner::validate_external_log_chain(private, &path).is_ok() {
                paths.push(path);
            }
        }
    }
    paths.sort();
    let logs: Vec<_> = paths
        .iter()
        .filter_map(|path| open_confined(private, path).and_then(read_text).ok())
        .collect();
    (!logs.is_empty()).then(|| logs.join("\n"))
}
