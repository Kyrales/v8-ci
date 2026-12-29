use super::{OmittedImage, STAGING, open_confined, read_text};
use crate::config::RedactionSet;
use crate::run_store::RunStore;
use serde::Deserialize;
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};

#[derive(Default, Deserialize)]
#[serde(default)]
struct Failure {
    #[serde(rename = "ИмяСценария")]
    scenario: String,
    #[serde(rename = "ИмяШага")]
    step: String,
    #[serde(rename = "НомерСтрокиВФиче")]
    line: u64,
    #[serde(rename = "ДатаОкончания")]
    time: String,
    #[serde(rename = "ТекстОшибки")]
    message: String,
    #[serde(rename = "ОписаниеОшибкиПодробно")]
    trace: String,
    #[serde(rename = "МассивСкриншотов")]
    screenshots: Vec<Screenshot>,
}

#[derive(Default, Deserialize)]
#[serde(default)]
struct Screenshot {
    #[serde(rename = "ИмяФайла")]
    path: String,
}

struct Location {
    feature: String,
    scenario: String,
    line: u64,
    step: String,
}

fn locations(log: &str) -> (Vec<String>, Vec<Location>) {
    let mut features = Vec::new();
    let mut errors = Vec::new();
    let mut scenario = "";
    let mut feature = "";
    let mut line = 0;
    let mut failed_step = "";
    for text in log.lines().map(str::trim) {
        if let Some((step, _)) = text
            .strip_prefix("Шаг (")
            .and_then(|text| text.rsplit_once(") не выполнен."))
        {
            failed_step = step;
        }
        if let Some(path) = text.strip_prefix("Фича: ") {
            let path = path.replace('\\', "/");
            if !features.contains(&path) {
                features.push(path);
            }
        }
        if let Some(value) = text.strip_prefix("ИмяСценария: ") {
            scenario = value;
            feature = "";
            line = 0;
        }
        if let Some(value) = text.strip_prefix("ПолныйПутьКФиче: ") {
            feature = value;
        }
        if let Some(value) = text.strip_prefix("НомерСтрокиФичи: ") {
            line = value.parse().unwrap_or(0);
        }
        if !scenario.is_empty() && !feature.is_empty() && line > 0 {
            errors.push(Location {
                feature: feature.replace('\\', "/"),
                scenario: scenario.into(),
                line,
                step: failed_step.into(),
            });
            scenario = "";
            failed_step = "";
        }
    }
    (features, errors)
}

pub(crate) struct StreamReport {
    pub(crate) directory: String,
    pub(crate) images: BTreeMap<String, Result<PathBuf, OmittedImage>>,
    errors: Vec<ReportError>,
    unassigned: Vec<String>,
}

struct ReportError {
    attempt: u32,
    feature: String,
    failure: Failure,
    images: Vec<String>,
    missing: usize,
}

impl StreamReport {
    pub(crate) fn markdown(&self, omitted: &BTreeMap<String, &'static str>) -> String {
        use std::fmt::Write as _;
        let mut output = format!(
            "# Ошибки Vanessa Automation\n\n**Поток:** {}\n\n**Количество ошибок:** {}\n\n**Количество скриншотов:** {}\n\n## Содержание\n\n| № | Фича-файл | Строка | Сценарий | Скриншоты |\n|---|---|---:|---|---:|\n",
            inline(&self.directory),
            self.errors.len(),
            self.images.len().saturating_sub(omitted.len()),
        );
        let available = |name: &&String| !omitted.contains_key(*name);
        for (index, error) in self.errors.iter().enumerate() {
            let number = index + 1;
            let _ = writeln!(
                output,
                "| {number} | {} | {} | [{}](#ошибка-{number}) | {} |",
                inline(basename(&error.feature)),
                display_line(error.failure.line),
                inline(&error.failure.scenario),
                error.images.iter().filter(available).count()
            );
        }
        for (index, error) in self.errors.iter().enumerate() {
            let failure = &error.failure;
            let _ = write!(
                output,
                "\n## Ошибка {}\n\n- Фича-файл — {}\n- Сценарий — {}\n- Строка — {}\n- Попытка — {}\n",
                index + 1,
                inline(&error.feature),
                inline(&failure.scenario),
                display_line(failure.line),
                error.attempt
            );
            if !failure.time.is_empty() {
                let _ = writeln!(output, "- Время — {}", inline(&failure.time));
            }
            block(&mut output, "Упавший шаг", "gherkin", &failure.step);
            block(&mut output, "Описание ошибки", "text", &failure.message);
            if !failure.trace.is_empty() {
                output.push_str("\n<details>\n<summary>Стек ошибки 1С</summary>\n");
                block(&mut output, "", "text", &failure.trace);
                output.push_str("\n</details>\n");
            }
            output.push_str("\n### Скриншоты\n\n");
            for (index, name) in error.images.iter().enumerate() {
                if let Some(reason) = omitted.get(name) {
                    let _ = writeln!(output, "- Скриншот {} — {reason}.", index + 1);
                } else {
                    let _ = writeln!(output, "- [Скриншот {}]({name})", index + 1);
                }
            }
            if error.missing > 0 {
                let _ = writeln!(output, "- Отсутствующих файлов — {}.", error.missing);
            }
            output.push_str("\n[↑ К содержанию](#содержание)\n");
        }
        if !self.unassigned.is_empty() {
            output.push_str("\n## Снимки без привязки\n\n");
            for name in &self.unassigned {
                if let Some(reason) = omitted.get(name) {
                    let _ = writeln!(output, "- {} — {reason}.", inline(name));
                } else {
                    let _ = writeln!(output, "- [{}]({name})", inline(name));
                }
            }
        }
        output
    }
}

fn display_line(line: u64) -> String {
    if line == 0 {
        "—".into()
    } else {
        line.to_string()
    }
}

fn inline(text: &str) -> String {
    if text.is_empty() {
        return "—".into();
    }
    let mut escaped = String::new();
    for ch in text.chars() {
        if ch.is_control() {
            escaped.push(' ');
        } else {
            if ch.is_ascii_punctuation() {
                escaped.push('\\');
            }
            escaped.push(ch);
        }
    }
    escaped
}

fn block(output: &mut String, title: &str, language: &str, text: &str) {
    if text.is_empty() {
        return;
    }
    use std::fmt::Write as _;
    if !title.is_empty() {
        let _ = write!(output, "\n### {title}\n");
    }
    let count = text
        .split(|ch| ch != '\x60')
        .map(str::len)
        .max()
        .unwrap_or(0);
    let fence = "\x60".repeat((count + 1).max(3));
    let _ = write!(output, "\n{fence}{language}\n{text}\n{fence}\n");
}

fn basename(path: &str) -> &str {
    path.rsplit(['/', '\\']).next().unwrap_or_default()
}

fn words(text: &str, limit: usize) -> String {
    text.split(|ch: char| !ch.is_alphanumeric())
        .filter(|word| !word.is_empty())
        .flat_map(|word| {
            let mut chars = word.chars();
            chars
                .next()
                .into_iter()
                .flat_map(char::to_uppercase)
                .chain(chars)
        })
        .take(limit)
        .collect()
}

fn relative_feature(path: &str) -> String {
    if let Some((_, tail)) = path.rsplit_once("/features/") {
        format!("features/{tail}")
    } else if let Some(path) = path.strip_prefix("/workspace/") {
        path.into()
    } else {
        path.into()
    }
}

fn files(root: &Path) -> Vec<String> {
    let Ok(metadata) = std::fs::symlink_metadata(root) else {
        return Vec::new();
    };
    if !metadata.is_dir() || crate::runner::external_windows_reparse(&metadata) {
        return Vec::new();
    }
    let mut names: Vec<_> = std::fs::read_dir(root)
        .into_iter()
        .flatten()
        .flatten()
        .filter_map(|entry| entry.file_name().into_string().ok())
        .collect();
    names.sort();
    names
}

fn add_attempt(report: &mut StreamReport, root: &Path, attempt: u32, redactions: &RedactionSet) {
    let log = open_confined(root, Path::new("runner.log"))
        .and_then(read_text)
        .unwrap_or_default();
    let (features, locations) = locations(&log);
    let mut pictures: BTreeMap<_, _> = files(&root.join("screenshots"))
        .into_iter()
        .filter(|name| open_confined(root, &Path::new("screenshots").join(name)).is_ok())
        .map(|name| (name.clone(), Ok(root.join("screenshots").join(name))))
        .collect();
    if let Ok(data) = open_confined(root, Path::new("omitted.json")).and_then(read_text)
        && let Ok(omitted) = serde_json::from_str::<BTreeMap<String, OmittedImage>>(&data)
    {
        pictures.extend(
            omitted
                .into_iter()
                .map(|(name, reason)| (name, Err(reason))),
        );
    }
    let mut errors: Vec<_> = files(&root.join("errors"))
        .into_iter()
        .filter_map(|name| {
            let data = open_confined(root, &Path::new("errors").join(name))
                .and_then(read_text)
                .ok()?;
            let failure: Failure = serde_json::from_str(&data).ok()?;
            let candidates: Vec<_> = locations
                .iter()
                .filter(|item| item.scenario == failure.scenario && item.line == failure.line)
                .collect();
            let matching_step: Vec<_> = candidates
                .iter()
                .copied()
                .filter(|item| !item.step.is_empty() && item.step == failure.step)
                .collect();
            let candidates = if matching_step.is_empty() {
                candidates
            } else {
                matching_step
            };
            let feature = candidates
                .first()
                .filter(|first| {
                    candidates
                        .iter()
                        .all(|other| other.feature == first.feature)
                })
                .map(|item| item.feature.clone())
                .unwrap_or_default();
            Some((feature, failure))
        })
        .collect();
    errors.sort_by_key(|(feature, error)| {
        (
            features
                .iter()
                .position(|path| path == feature)
                .unwrap_or(usize::MAX),
            feature.clone(),
            if error.line == 0 {
                u64::MAX
            } else {
                error.line
            },
            error.time.clone(),
        )
    });
    let mut names: BTreeSet<_> = report
        .images
        .keys()
        .map(|name| name.to_lowercase())
        .collect();
    let mut linked = BTreeMap::new();
    for (feature, failure) in errors {
        let stem = basename(&feature)
            .rsplit_once('.')
            .map_or(basename(&feature), |(stem, _)| stem);
        let stem = words(&redactions.redact(stem), 20);
        let scenario = words(&redactions.redact(&failure.scenario), 24);
        let mut images = Vec::new();
        let mut seen = BTreeSet::new();
        let mut missing = 0;
        for (index, shot) in failure.screenshots.iter().enumerate() {
            let original = basename(&shot.path);
            if !seen.insert(original) {
                continue;
            }
            if let Some(name) = linked.get(original) {
                images.push(String::clone(name));
            } else if let Some(path) = pictures.remove(original) {
                let preferred = if stem.is_empty() || failure.line == 0 || scenario.is_empty() {
                    safe_original(original, redactions)
                } else {
                    format!("{stem}_{}_{scenario}_{:02}.png", failure.line, index + 1)
                };
                let name = unique_name(preferred, attempt, &mut names);
                report.images.insert(name.clone(), path);
                linked.insert(original.to_owned(), name.clone());
                images.push(name);
            } else {
                missing += 1;
            }
        }
        report.errors.push(ReportError {
            attempt,
            feature: relative_feature(&feature),
            failure,
            images,
            missing,
        });
    }
    for (original, path) in pictures {
        let name = unique_name(safe_original(&original, redactions), attempt, &mut names);
        report.images.insert(name.clone(), path);
        report.unassigned.push(name);
    }
}

fn safe_original(original: &str, redactions: &RedactionSet) -> String {
    let visible = redactions.redact(original);
    let windows_base = visible
        .split('.')
        .next()
        .unwrap_or_default()
        .to_ascii_uppercase();
    if matches!(windows_base.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || windows_base.len() == 4
            && (windows_base.starts_with("COM") || windows_base.starts_with("LPT"))
            && windows_base.as_bytes()[3].is_ascii_digit()
    {
        return format!("Снимок{windows_base}.png");
    }
    if visible.len() <= 160
        && visible
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"-_.".contains(&b))
    {
        visible
    } else {
        format!(
            "{}.png",
            words(
                visible
                    .rsplit_once('.')
                    .map_or(visible.as_str(), |(stem, _)| stem),
                24
            )
        )
    }
}

fn unique_name(preferred: String, attempt: u32, names: &mut BTreeSet<String>) -> String {
    if names.insert(preferred.to_lowercase()) {
        return preferred;
    }
    let stem = preferred
        .rsplit_once('.')
        .map_or(preferred.as_str(), |(stem, _)| stem);
    for counter in 1.. {
        let name = format!("{stem}_Попытка{attempt}_{counter}.png");
        if names.insert(name.to_lowercase()) {
            return name;
        }
    }
    unreachable!()
}

pub(crate) fn reports(store: &RunStore, redactions: &RedactionSet) -> Vec<StreamReport> {
    let staging = store.root().join(STAGING);
    let mut result = Vec::new();
    let states = store.state_snapshot();
    let stages: Vec<_> = files(&staging)
        .into_iter()
        .filter(|id| {
            states
                .get(&crate::domain::StepId::new(id))
                .is_some_and(|state| state.is_terminal())
        })
        .collect();
    let mut used = BTreeSet::new();
    for stage in stages {
        let mut directory = stage
            .rsplit_once('.')
            .and_then(|(_, n)| n.parse::<u32>().ok())
            .map_or_else(|| "va-1".to_owned(), |n| format!("va-{n}"));
        if !used.insert(directory.clone()) {
            directory = format!("{directory}-{stage}");
        }
        let mut report = StreamReport {
            directory,
            images: BTreeMap::new(),
            errors: Vec::new(),
            unassigned: Vec::new(),
        };
        let group = staging.join(&stage);
        let mut attempts: Vec<_> = files(&group)
            .into_iter()
            .filter_map(|name| {
                let attempt = name.strip_prefix("attempt-")?.parse::<u32>().ok()?;
                Some((attempt, group.join(name)))
            })
            .collect();
        attempts.sort();
        for (attempt, root) in attempts {
            add_attempt(&mut report, &root, attempt, redactions);
        }
        if !report.images.is_empty() {
            result.push(report);
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn va_diagnostics_orders_features_then_lines_and_preserves_a_pair() {
        let temporary = tempfile::tempdir().unwrap();
        let root = temporary.path();
        std::fs::create_dir(root.join("errors")).unwrap();
        std::fs::create_dir(root.join("screenshots")).unwrap();
        let mut log = String::from(
            "Фича: /workspace/features/A.feature\nФича: /workspace/features/B.feature\n",
        );
        for (index, (file, line)) in [("A", 184), ("B", 42), ("A", 125), ("B", 68)]
            .into_iter()
            .enumerate()
        {
            let scenario = format!("Ошибка {index}");
            log.push_str(&format!("ИмяСценария: {scenario}\nНомерСтрокиФичи: {line}\nПолныйПутьКФиче: /workspace/features/{file}.feature\n"));
            let mut screenshots = Vec::new();
            for shot in 0..2 {
                let name = format!("{index}-{shot}.png");
                std::fs::write(root.join("screenshots").join(&name), b"image").unwrap();
                screenshots.push(serde_json::json!({"ИмяФайла": format!("C:\\private\\{name}")}));
            }
            let json = serde_json::json!({
                "ИмяСценария": scenario, "НомерСтрокиВФиче": line,
                "МассивСкриншотов": screenshots, "ОписаниеОшибкиПодробно": "trace",
            });
            std::fs::write(root.join(format!("errors/{index}.json")), json.to_string()).unwrap();
        }
        std::fs::write(root.join("runner.log"), log).unwrap();
        let mut report = StreamReport {
            directory: "va-1".into(),
            images: BTreeMap::new(),
            errors: Vec::new(),
            unassigned: Vec::new(),
        };
        add_attempt(&mut report, root, 1, &RedactionSet::default());
        assert_eq!(
            report
                .errors
                .iter()
                .map(|error| error.failure.line)
                .collect::<Vec<_>>(),
            [125, 184, 42, 68]
        );
        let markdown = report.markdown(&BTreeMap::new());
        assert!(markdown.contains("](A_125_Ошибка2_01.png)"));
        assert!(markdown.contains("](A_125_Ошибка2_02.png)"));
        assert!(markdown.contains("<summary>Стек ошибки 1С</summary>"));
    }
}
