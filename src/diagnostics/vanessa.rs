use super::{
    DiagnosticsError, build_diagnostics_archives, open_nofollow_read, split_transport_copy,
};
use crate::va_diagnostics::StreamReport;
use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::io::{self, Write};
use std::path::{Path, PathBuf};

const END_RECORD: u64 = 22;
const HEADER_BYTES: u64 = 76;

struct Entry {
    name: String,
    source: Source,
    bytes: u64,
}

enum Source {
    File(PathBuf),
    Text(String),
}

impl Entry {
    fn file(name: String, path: &Path) -> io::Result<Self> {
        let bytes = open_nofollow_read(path)?.metadata()?.len();
        Ok(Self {
            name,
            source: Source::File(path.into()),
            bytes,
        })
    }

    fn text(name: String, data: String) -> Self {
        Self {
            name,
            bytes: data.len() as u64,
            source: Source::Text(data),
        }
    }

    fn size(&self) -> u64 {
        self.bytes
            .saturating_add(HEADER_BYTES + 2 * self.name.len() as u64)
    }
}

pub(crate) fn build_va_archives(
    destination: &Path,
    logs: &[PathBuf],
    reports: &[StreamReport],
    maximum: u64,
) -> Result<Vec<PathBuf>, DiagnosticsError> {
    if reports.is_empty() {
        return build_diagnostics_archives(destination, logs, maximum);
    }
    fs::create_dir_all(destination)?;
    let mut omitted = BTreeSet::new();
    for _ in 0..2 {
        let scratch = tempfile::tempdir_in(destination)?;
        let entries = mixed_entries(scratch.path(), logs, reports, maximum, &omitted)?;
        match write_parts(scratch.path(), &entries, maximum) {
            Ok(parts) => return publish_parts(destination, &parts),
            Err((_, Some(image))) => {
                omitted.insert(image);
            }
            Err(_) => break,
        }
    }
    let scratch = tempfile::tempdir_in(destination)?;
    let parts = build_diagnostics_archives(scratch.path(), logs, maximum)?;
    publish_parts(destination, &parts)
}

fn mixed_entries(
    scratch: &Path,
    logs: &[PathBuf],
    reports: &[StreamReport],
    maximum: u64,
    omitted: &BTreeSet<String>,
) -> Result<Vec<Entry>, DiagnosticsError> {
    let mut entries = Vec::new();
    for log in logs {
        let entry = log_entry(log)?;
        if entry.size() <= maximum.saturating_sub(END_RECORD) {
            entries.push(entry);
        } else {
            for part in split_transport_copy(scratch, log, maximum)? {
                entries.push(log_entry(&part)?);
            }
        }
    }
    for report in reports {
        let prefix = format!("screenshots/{}", report.directory);
        let mut skipped = BTreeMap::new();
        let mut images = Vec::new();
        for (name, path) in &report.images {
            let path = match path {
                Ok(path) => path,
                Err(reason) => {
                    skipped.insert(name.clone(), reason.reason());
                    continue;
                }
            };
            let name_in_zip = format!("{prefix}/{name}");
            match Entry::file(name_in_zip.clone(), path) {
                Ok(entry) if safe_archive_path(&entry.name) && !omitted.contains(&name_in_zip) => {
                    if entry.size() <= maximum.saturating_sub(END_RECORD) {
                        images.push(entry);
                    } else {
                        skipped.insert(name.clone(), "превышает лимит ZIP");
                    }
                }
                _ => {
                    skipped.insert(name.clone(), "файл недоступен при упаковке");
                }
            }
        }
        let name = format!("{prefix}/errors.md");
        let markdown = Entry::text(name.clone(), report.markdown(&skipped));
        if markdown.size() <= maximum.saturating_sub(END_RECORD) {
            entries.push(markdown);
        } else {
            entries.push(Entry::text(name, "Отчёт превышает лимит ZIP.\n".into()));
        }
        entries.extend(images);
    }
    Ok(entries)
}

fn log_entry(path: &Path) -> Result<Entry, DiagnosticsError> {
    let name = path
        .file_name()
        .and_then(|name| name.to_str())
        .filter(|name| safe_archive_path(name))
        .ok_or_else(|| DiagnosticsError::UnsafeSource(path.into()))?;
    Ok(Entry::file(name.into(), path)?)
}

fn safe_archive_path(name: &str) -> bool {
    name.split('/').all(|segment| {
        !matches!(segment, "" | "." | "..")
            && !segment.contains(['\\', ':', '\0'])
            && !segment.ends_with(['.', ' '])
    })
}

fn write_parts(
    scratch: &Path,
    entries: &[Entry],
    maximum: u64,
) -> Result<Vec<PathBuf>, (DiagnosticsError, Option<String>)> {
    let mut groups = Vec::new();
    let mut remaining = entries;
    let mut names = BTreeSet::new();
    for entry in entries {
        if !safe_archive_path(&entry.name) || !names.insert(entry.name.to_lowercase()) {
            return Err((
                DiagnosticsError::UnsafeSource(PathBuf::from(&entry.name)),
                None,
            ));
        }
    }
    while !remaining.is_empty() {
        let mut size = END_RECORD;
        let count = remaining
            .iter()
            .take(65_534)
            .take_while(|entry| {
                size = size.saturating_add(entry.size());
                size <= maximum
            })
            .count();
        if count == 0 {
            return Err((DiagnosticsError::LimitTooSmall, None));
        }
        let (group, rest) = remaining.split_at(count);
        groups.push(group);
        remaining = rest;
    }
    let mut parts = Vec::new();
    for (index, group) in groups.iter().enumerate() {
        let name = if groups.len() == 1 {
            "diagnostics.zip".into()
        } else {
            format!("diagnostics.part-{:02}.zip", index + 1)
        };
        let path = scratch.join(name);
        let output = fs::File::create(&path).map_err(|error| (error.into(), None))?;
        let mut zip = zip::ZipWriter::new(output);
        for entry in *group {
            zip.start_file(
                &entry.name,
                zip::write::SimpleFileOptions::default()
                    .compression_method(zip::CompressionMethod::Stored),
            )
            .map_err(|error| (error.into(), None))?;
            let result = match &entry.source {
                Source::Text(data) => zip.write_all(data.as_bytes()),
                Source::File(path) => open_nofollow_read(path).and_then(|mut source| {
                    let written = io::copy(
                        &mut std::io::Read::take(&mut source, entry.bytes + 1),
                        &mut zip,
                    )?;
                    if written != entry.bytes {
                        return Err(io::Error::other("diagnostic length changed"));
                    }
                    Ok(())
                }),
            };
            result.map_err(|error| {
                (
                    error.into(),
                    (entry.name.starts_with("screenshots/")
                        && matches!(entry.source, Source::File(_)))
                    .then(|| entry.name.clone()),
                )
            })?;
        }
        let file = zip.finish().map_err(|error| (error.into(), None))?;
        file.sync_all().map_err(|error| (error.into(), None))?;
        if file.metadata().map_err(|error| (error.into(), None))?.len() > maximum {
            return Err((DiagnosticsError::LimitTooSmall, None));
        }
        parts.push(path);
    }
    Ok(parts)
}

fn publish_parts(destination: &Path, parts: &[PathBuf]) -> Result<Vec<PathBuf>, DiagnosticsError> {
    let mut published = Vec::new();
    for path in parts {
        let target = destination.join(path.file_name().expect("ZIP filename"));
        if let Err(error) = fs::rename(path, &target) {
            for part in published {
                let _ = fs::remove_file(part);
            }
            return Err(error.into());
        }
        published.push(target);
    }
    Ok(published)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Read;

    #[test]
    fn vanessa_archive_preserves_binary_images_and_nested_names() {
        let root = tempfile::tempdir().unwrap();
        let image = root.path().join("input.png");
        let data = vec![255; 400];
        fs::write(&image, &data).unwrap();
        let entries = ["va-1", "va-2"]
            .map(|group| Entry::file(format!("screenshots/{group}/same.png"), &image).unwrap());
        let parts = write_parts(root.path(), &entries, 600).unwrap();
        assert_eq!(parts.len(), 2);
        for (part, entry) in parts.iter().zip(entries) {
            let mut archive = zip::ZipArchive::new(fs::File::open(part).unwrap()).unwrap();
            let mut bytes = Vec::new();
            archive
                .by_name(&entry.name)
                .unwrap()
                .read_to_end(&mut bytes)
                .unwrap();
            assert_eq!(bytes, data);
        }
    }
}
