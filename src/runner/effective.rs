use crate::config::{SecretString, VaStepSelection};
use crate::executor::ExecutorContext;
use camino::Utf8PathBuf;
use serde_yaml::{Mapping, Value};
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use thiserror::Error;

const OPTIONAL_VA_OUTPUT_DIRECTORIES: &[(&[&str], &str)] = &[
    (&["ИмяКаталогаЛогОшибок"], "errors"),
    (&["КаталогВыгрузкиСкриншотов"], "screenshots"),
    (&["КаталогДляЗаписиВидеоВыполненияТестов"], "video"),
    (
        &[
            "КлиентТестирования",
            "КаталогФайловВыводаСлужебныхСообщений",
        ],
        "testclient",
    ),
    (
        &["ОтчетCucumber", "КаталогВыгрузкиCucumberJson"],
        "cucumber",
    ),
    (
        &[
            "ОтчетOtusJenkinsExampleEDT",
            "КаталогВыгрузкиOtusJenkinsExampleEDT",
        ],
        "example-project",
    ),
    (
        &["ИнструкцияHTML", "КаталогВыгрузкиИнструкцийHTML"],
        "instructions/html",
    ),
    (
        &["ИнструкцияMarkdown", "КаталогВыгрузкиИнструкцийMarkdown"],
        "instructions/markdown",
    ),
    (
        &["ЗаписьВидео", "КаталогВыгрузкиИнструкцийВидео"],
        "instructions/video",
    ),
];

/// Check project-owned inputs using the same normalized layers and path walker
/// as effective config generation, without writing an effective config.
pub(crate) fn validate_project_inputs(
    primary: &Path,
    project_root: &Path,
) -> Result<(), EffectiveConfigError> {
    let primary_dir = primary
        .parent()
        .ok_or(EffectiveConfigError::MissingParent)?;
    let mut config: Value =
        serde_yaml::from_slice(&fs::read(primary).map_err(|error| io(primary, error))?)
            .map_err(EffectiveConfigError::Yaml)?;
    normalize_layer(&mut config)?;
    let overlay = primary_dir.join("v8project.local.yaml");
    if overlay.is_file() {
        let mut local: Value =
            serde_yaml::from_slice(&fs::read(&overlay).map_err(|error| io(&overlay, error))?)
                .map_err(EffectiveConfigError::Yaml)?;
        normalize_layer(&mut local)?;
        merge(&mut config, local);
    }
    let root = project_root
        .canonicalize()
        .map_err(|error| io(project_root, error))?;
    let mut mapper = |path: &Path| {
        let path = path.canonicalize().ok()?;
        if !path.starts_with(&root) {
            return None;
        }
        Utf8PathBuf::from_path_buf(path).ok()
    };
    for keys in [
        &["source-set", "*", "path"][..],
        &["tools", "client_mcp", "extension", "source", "path"],
        &["tests", "va", "params_path"],
        &["tests", "va", "profiles", "*", "feature_path"],
        &["tests", "va", "profiles", "*", "features_to_run", "*"],
    ] {
        map_paths(&mut config, keys, primary_dir, &mut mapper)?;
    }
    Ok(())
}

/// Runner outputs are not snapshot inputs. Explicit input paths inside workPath
/// (including dirty/untracked sources) still take precedence over that exclusion.
pub(crate) fn snapshot_paths(
    primary: &Path,
) -> Result<(PathBuf, Vec<PathBuf>), EffectiveConfigError> {
    let directory = primary
        .parent()
        .ok_or(EffectiveConfigError::MissingParent)?;
    let mut config: Value = serde_yaml::from_slice(&fs::read(primary).map_err(|e| io(primary, e))?)
        .map_err(EffectiveConfigError::Yaml)?;
    normalize_layer(&mut config)?;
    let local = directory.join("v8project.local.yaml");
    if local.is_file() {
        let mut layer: Value =
            serde_yaml::from_slice(&fs::read(&local).map_err(|e| io(&local, e))?)
                .map_err(EffectiveConfigError::Yaml)?;
        normalize_layer(&mut layer)?;
        merge(&mut config, layer);
    }
    let work = directory.join(
        config
            .get("workPath")
            .and_then(Value::as_str)
            .unwrap_or("build"),
    );
    let mut inputs = vec![primary.to_path_buf(), local];
    let mut mapper = |path: &Path| {
        inputs.push(path.to_path_buf());
        Utf8PathBuf::from_path_buf(path.to_path_buf()).ok()
    };
    for keys in [
        &["source-set", "*", "path"][..],
        &["tools", "platform", "path"],
        &["tools", "va", "epf_path"],
        &["tools", "edt_cli", "path"],
        &["tools", "client_mcp", "extension", "source", "path"],
        &["tools", "client_mcp", "extension", "artifact", "path"],
        &["tests", "va", "params_path"],
        &["tests", "va", "profiles", "*", "feature_path"],
        &["tests", "va", "profiles", "*", "features_to_run", "*"],
    ] {
        map_paths(&mut config, keys, directory, &mut mapper)?;
    }
    Ok((work, inputs))
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct AssignedDbms {
    pub kind: String,
    pub server: String,
    pub user: String,
    pub password: SecretString,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum AssignedInfobase {
    File {
        database: PathBuf,
    },
    Server {
        connection: String,
        database_name: String,
        dbms: AssignedDbms,
    },
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct AssignedCredentials {
    pub user: String,
    pub password: Option<String>,
}

#[derive(Clone, Debug)]
pub struct FrozenProjectLayers {
    pub primary: PathBuf,
    pub primary_yaml: Vec<u8>,
    pub local_yaml: Option<Vec<u8>>,
}

/// Main configuration layout, independent of tool-extension build requirements.
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ProjectSourceLayout {
    pub format: crate::infobase::bsp::SourceFormat,
    pub configuration_path: PathBuf,
    pub(crate) configuration_set: Option<String>,
    extensions: Vec<Option<String>>,
}

impl ProjectSourceLayout {
    pub fn from_layers(
        primary: &Path,
        primary_yaml: &[u8],
        local_yaml: Option<&[u8]>,
    ) -> Result<Self, EffectiveConfigError> {
        let invalid = |path: &str| EffectiveConfigError::InvalidShape {
            path: path.to_owned(),
        };
        let mut config: Value = serde_yaml::from_slice(primary_yaml)?;
        normalize_layer(&mut config)?;
        if let Some(bytes) = local_yaml {
            let mut local = serde_yaml::from_slice(bytes)?;
            normalize_layer(&mut local)?;
            merge(&mut config, local);
        }
        let format = match config.get("format") {
            None => crate::infobase::bsp::SourceFormat::Designer,
            Some(Value::String(value)) if value == "DESIGNER" => {
                crate::infobase::bsp::SourceFormat::Designer
            }
            Some(Value::String(value)) if value == "EDT" => crate::infobase::bsp::SourceFormat::Edt,
            _ => return Err(invalid("format (DESIGNER or EDT)")),
        };
        let sources = config
            .get("source-set")
            .and_then(Value::as_sequence)
            .ok_or_else(|| invalid("source-set"))?;
        let configurations: Vec<_> = sources
            .iter()
            .filter(|source| source.get("type").and_then(Value::as_str) == Some("CONFIGURATION"))
            .collect();
        let [configuration] = configurations.as_slice() else {
            return Err(invalid("source-set (exactly one CONFIGURATION required)"));
        };
        let path = configuration
            .get("path")
            .and_then(Value::as_str)
            .filter(|path| !path.trim().is_empty() && !path.contains("${"))
            .ok_or_else(|| invalid("source-set.CONFIGURATION.path"))?;
        let joined = primary
            .parent()
            .ok_or(EffectiveConfigError::MissingParent)?
            .join(path);
        let mut configuration_path = PathBuf::new();
        for component in joined.components() {
            match component {
                std::path::Component::CurDir => {}
                std::path::Component::ParentDir => {
                    if matches!(
                        configuration_path.components().next_back(),
                        Some(std::path::Component::Normal(_))
                    ) {
                        configuration_path.pop();
                    } else if !configuration_path.has_root() {
                        configuration_path.push("..");
                    }
                }
                component => configuration_path.push(component.as_os_str()),
            }
        }
        Ok(Self {
            format,
            configuration_path,
            configuration_set: configuration.get("name").and_then(Value::as_str).map(str::to_owned),
            extensions: sources
                .iter()
                .filter(|source| source.get("type").and_then(Value::as_str) == Some("EXTENSION"))
                .map(|source| {
                    source
                        .get("name")
                        .and_then(Value::as_str)
                        .map(str::to_owned)
                })
                .collect(),
        })
    }

    pub fn select_extensions(
        &self,
        names: Option<&[String]>,
    ) -> Result<Vec<String>, EffectiveConfigError> {
        let mut available = std::collections::BTreeSet::new();
        let mut platform_names = std::collections::BTreeSet::new();
        for name in &self.extensions {
            let name = name
                .as_deref()
                .filter(|name| {
                    let mut chars = name.chars();
                    chars
                        .next()
                        .is_some_and(|ch| ch == '_' || ch.is_alphabetic())
                        && chars.all(|ch| ch == '_' || ch.is_alphanumeric())
                })
                .ok_or_else(|| {
                    EffectiveConfigError::ExtensionSelection(
                        "expected an extension name in source-set".into(),
                    )
                })?;
            if !platform_names.insert(name.to_lowercase()) {
                return Err(EffectiveConfigError::ExtensionSelection(format!(
                    "ambiguous extension name '{name}' in source-set"
                )));
            }
            available.insert(name);
        }
        let filtered = match names {
            Some(names) => {
                let mut selected = std::collections::BTreeSet::new();
                for name in names {
                    if !available.contains(name.as_str()) {
                        return Err(EffectiveConfigError::ExtensionSelection(format!(
                            "unknown extension '{name}'"
                        )));
                    }
                    if !selected.insert(name.as_str()) {
                        return Err(EffectiveConfigError::ExtensionSelection(format!(
                            "duplicate extension '{name}'"
                        )));
                    }
                }
                selected
            }
            None => available,
        };
        if filtered.is_empty() {
            return Err(EffectiveConfigError::ExtensionSelection(
                "no extensions selected from source-set".into(),
            ));
        }
        Ok(filtered.into_iter().map(str::to_owned).collect())
    }

    pub fn read(primary: &Path) -> Result<Self, EffectiveConfigError> {
        let bytes = fs::read(primary).map_err(|error| io(primary, error))?;
        let local = primary.with_file_name("v8project.local.yaml");
        let local_bytes = match fs::read(&local) {
            Ok(bytes) => Some(bytes),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
            Err(error) => return Err(io(&local, error)),
        };
        Self::from_layers(primary, &bytes, local_bytes.as_deref())
    }

    pub fn for_executor(
        primary: &Path,
        executor: &ExecutorContext<'_>,
    ) -> Result<Self, EffectiveConfigError> {
        if let ExecutorContext::Docker(docker) = executor
            && let Some(layers) = docker
                .prepare_workspace
                .as_ref()
                .and_then(|workspace| workspace.frozen_layers.as_ref())
        {
            return Self::from_layers(
                &layers.primary,
                &layers.primary_yaml,
                layers.local_yaml.as_deref(),
            );
        }
        Self::read(primary)
    }
}

pub(crate) fn prepared_release_project(primary: &Path) -> Result<Value, EffectiveConfigError> {
    let bytes = fs::read(primary).map_err(|error| io(primary, error))?;
    let mut project: Value = serde_yaml::from_slice(&bytes)?;
    normalize_layer(&mut project)?;
    let overlay = primary.with_file_name("v8project.local.yaml");
    match fs::read(&overlay) {
        Ok(bytes) => {
            let mut local = serde_yaml::from_slice(&bytes)?;
            normalize_layer(&mut local)?;
            merge(&mut project, local);
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        Err(error) => return Err(io(&overlay, error)),
    }

    // Export from a prepared database needs no source files or project credentials.
    let mut release = serde_yaml::from_str("format: DESIGNER")?;
    let configuration = project["source-set"]
        .as_sequence()
        .and_then(|sources| {
            sources
                .iter()
                .find(|source| source["type"].as_str() == Some("CONFIGURATION"))
        });
    if let Some(name) = configuration.and_then(|source| source["name"].as_str()) {
        set(
            &mut release,
            &["source-set"],
            serde_yaml::to_value([serde_json::json!({
                "name": name, "type": "CONFIGURATION", "path": "release-source"
            })])?,
        )?;
    }
    if let Some(format) = project["format"].as_str() {
        set(&mut release, &["format"], Value::String(format.into()))?;
    }
    if let Some(provider) = project["providers"]["download"].as_str() {
        set(
            &mut release,
            &["providers", "download"],
            Value::String(provider.into()),
        )?;
    }
    let platform = &project["tools"]["platform"];
    if let Some(version) = platform["version"].as_str() {
        set(
            &mut release,
            &["tools", "platform", "version"],
            Value::String(version.into()),
        )?;
    }
    if let Some(strict) = platform["strict"].as_bool() {
        set(&mut release, &["tools", "platform", "strict"], Value::Bool(strict))?;
    }
    if let Some(path) = platform["path"].as_str() {
        let parent = primary.parent().ok_or(EffectiveConfigError::MissingParent)?;
        set(
            &mut release,
            &["tools", "platform", "path"],
            serde_yaml::to_value(parent.join(path))?,
        )?;
    }
    Ok(release)
}

#[cfg(test)]
#[test]
fn prepared_release_config_keeps_export_settings_only() {
    let temp = tempfile::tempdir().unwrap();
    let project = temp.path().join("v8project.yaml");
    fs::write(
        &project,
        "format: DESIGNER\nsource-set: [{name: Config, type: CONFIGURATION, path: sources}]\nproviders: {push: ibcmd, download: designer}\n",
    )
    .unwrap();
    fs::write(
        temp.path().join("v8project.local.yaml"),
        "providers: {download: ibcmd}\ntools: {platform: {path: tools/bin, version: '8.5', strict: true}}\ninfobases: {origin: {password: test-secret}}\n",
    )
    .unwrap();
    let release = prepared_release_project(&project).unwrap();
    assert_eq!(release["source-set"][0]["name"].as_str(), Some("Config"));
    assert_eq!(release["providers"]["download"].as_str(), Some("ibcmd"));
    assert_eq!(release["tools"]["platform"]["strict"].as_bool(), Some(true));
    assert_eq!(
        release["tools"]["platform"]["path"],
        serde_yaml::to_value(temp.path().join("tools/bin")).unwrap()
    );
    assert!(release.get("infobases").is_none());
    assert!(release["providers"].get("push").is_none());
}

#[cfg(test)]
#[test]
fn selects_effective_cfe_extension_names() {
    let primary = b"format: EDT\nsource-set: [{name: Main, type: CONFIGURATION, path: main}, {name: Old, type: EXTENSION, path: old}]\n";
    let local = "source-set: [{name: Main, type: CONFIGURATION, path: main}, {name: Колонтитулы, type: EXTENSION, path: headers}, {name: YAXUNIT, type: EXTENSION, path: yaxunit}]\n";
    let layout = ProjectSourceLayout::from_layers(
        Path::new("project/v8project.yaml"),
        primary,
        Some(local.as_bytes()),
    )
    .unwrap();
    assert_eq!(
        layout.select_extensions(None).unwrap(),
        ["YAXUNIT", "Колонтитулы"]
    );
    assert_eq!(
        layout
            .select_extensions(Some(&["Колонтитулы".to_owned()]))
            .unwrap(),
        ["Колонтитулы"]
    );
    assert!(layout.select_extensions(Some(&["Old".to_owned()])).is_err());
    let duplicate = local.replace("YAXUNIT", "Колонтитулы");
    let layout = ProjectSourceLayout::from_layers(
        Path::new("project/v8project.yaml"),
        primary,
        Some(duplicate.as_bytes()),
    )
    .unwrap();
    assert!(layout.select_extensions(None).is_err());
}

/// Only platform discovery is needed to check an already prepared database.
/// Never snapshot test paths, sources, or connection credentials for this purpose.
pub(crate) fn syntax_platform_snapshot(
    primary: &Path,
) -> Result<serde_json::Value, EffectiveConfigError> {
    let mut config: Value = serde_yaml::from_slice(&fs::read(primary).map_err(|e| io(primary, e))?)
        .map_err(EffectiveConfigError::Yaml)?;
    normalize_layer(&mut config)?;
    let local = primary.with_file_name("v8project.local.yaml");
    if local.is_file() {
        let mut layer: Value =
            serde_yaml::from_slice(&fs::read(&local).map_err(|e| io(&local, e))?)
                .map_err(EffectiveConfigError::Yaml)?;
        normalize_layer(&mut layer)?;
        merge(&mut config, layer);
    }
    let mut minimal = Value::Mapping(Mapping::new());
    if let Some(platform) = config.get("tools").and_then(|tools| tools.get("platform")) {
        set(&mut minimal, &["tools", "platform"], platform.clone())?;
    }
    serde_yaml::from_value(minimal).map_err(EffectiveConfigError::Yaml)
}

pub struct EffectiveConfigBuilder {
    frozen_layers: Option<std::sync::Arc<FrozenProjectLayers>>,
    primary: PathBuf,
    step_root: PathBuf,
    assigned: AssignedInfobase,
    credentials: Option<AssignedCredentials>,
    clear_credentials: bool,
    prepare_va_params: bool,
    disable_server_va_licenses: bool,
    va_selection: Option<VaStepSelection>,
    syntax: bool,
    writable_sources: Option<PathBuf>,
    retained_junit: bool,
    temporary_release: bool,
    modern: bool,
    local_windows_edt_roots: Option<Vec<PathBuf>>,
}

impl EffectiveConfigBuilder {
    pub fn for_step(
        primary: impl Into<PathBuf>,
        step_root: impl Into<PathBuf>,
        assigned: AssignedInfobase,
    ) -> Self {
        Self {
            frozen_layers: None,
            primary: primary.into(),
            step_root: step_root.into(),
            assigned,
            credentials: None,
            clear_credentials: false,
            prepare_va_params: false,
            disable_server_va_licenses: false,
            va_selection: None,
            syntax: false,
            writable_sources: None,
            retained_junit: false,
            temporary_release: false,
            modern: false,
            local_windows_edt_roots: None,
        }
    }

    pub(crate) fn with_retained_junit(mut self) -> Self {
        self.retained_junit = true;
        self
    }

    pub(crate) fn for_temporary_release(mut self) -> Self {
        self.temporary_release = true;
        self.without_credentials()
    }

    pub fn with_frozen_layers(mut self, layers: std::sync::Arc<FrozenProjectLayers>) -> Self {
        self.primary = layers.primary.clone();
        self.frozen_layers = Some(layers);
        self
    }

    pub fn with_credentials(mut self, credentials: AssignedCredentials) -> Self {
        self.credentials = Some(credentials);
        self.clear_credentials = false;
        self
    }

    pub fn without_credentials(mut self) -> Self {
        self.credentials = None;
        self.clear_credentials = true;
        self
    }

    /// Check the assigned prepared infobase with Configurator, independent of
    /// the project's EDT build and test tool configuration.
    pub fn for_syntax(mut self) -> Self {
        self.syntax = true;
        self
    }

    pub fn with_server_va_licenses_disabled(mut self) -> Self {
        self.prepare_va_params = true;
        self.disable_server_va_licenses = true;
        self
    }

    pub fn with_va_params(mut self) -> Self {
        self.prepare_va_params = true;
        self
    }

    pub fn with_va_selection(mut self, mut selection: VaStepSelection) -> Self {
        selection.untag.retain(|tag| !selection.tag.contains(tag));
        self.prepare_va_params = true;
        self.va_selection = Some(selection);
        self
    }

    pub fn build_with_mapper(
        self,
        mut mapper: impl FnMut(&Path) -> Option<Utf8PathBuf>,
    ) -> Result<EffectiveConfigGuard, EffectiveConfigError> {
        let primary_dir = self
            .primary
            .parent()
            .ok_or(EffectiveConfigError::MissingParent)?;
        let primary_bytes = if let Some(layers) = &self.frozen_layers {
            layers.primary_yaml.clone()
        } else {
            fs::read(&self.primary).map_err(|error| io(&self.primary, error))?
        };
        let mut project_layer: Value =
            serde_yaml::from_slice(&primary_bytes).map_err(EffectiveConfigError::Yaml)?;
        normalize_layer(&mut project_layer)?;
        let overlay = primary_dir.join("v8project.local.yaml");
        let overlay_bytes = if let Some(layers) = &self.frozen_layers {
            layers.local_yaml.clone()
        } else if overlay.is_file() {
            Some(fs::read(&overlay).map_err(|error| io(&overlay, error))?)
        } else {
            None
        };
        let mut local_layer: Value = match overlay_bytes {
            Some(bytes) => serde_yaml::from_slice(&bytes).map_err(EffectiveConfigError::Yaml)?,
            None => Value::Mapping(Mapping::new()),
        };
        normalize_layer(&mut local_layer)?;
        let mut config = project_layer;
        merge(&mut config, local_layer.clone());

        if self.syntax {
            let platform = config
                .get("tools")
                .and_then(|tools| tools.get("platform"))
                .cloned();
            let infobases = config.get("infobases").cloned();
            config =
                serde_yaml::from_str("format: DESIGNER\n").map_err(EffectiveConfigError::Yaml)?;
            // The runner requires one source declaration even for /CheckConfig.
            // This private placeholder is never loaded or converted.
            set(&mut config, &["source-set"], serde_yaml::to_value([serde_json::json!({
                "name": "main", "type": "CONFIGURATION", "path": self.step_root.join("syntax-source")
            })]).map_err(EffectiveConfigError::Yaml)?)?;
            if let Some(platform) = platform {
                set(&mut config, &["tools", "platform"], platform)?;
            }
            if let Some(infobases) = infobases {
                set(&mut config, &["infobases"], infobases)?;
            }
            // Discard the original overlay shape too: it must not restore EDT
            // providers or test paths when the private pair is serialized.
            local_layer = Value::Mapping(Mapping::new());
        }

        let private = self.step_root.join("private");
        if self.temporary_release {
            let release = config.as_mapping_mut().unwrap();
            release.remove("infobases");
            release.remove("tests");
            if let Some(tools) = release.get_mut("tools").and_then(Value::as_mapping_mut) {
                tools.remove("va");
            }
            for operation in ["infobase.create", "push", "download"] {
                set(&mut config, &["providers", operation], Value::String("ibcmd".into()))?;
            }
        }
        if self.modern || self.temporary_release {
            if let Some(push) = config.get_mut("push").and_then(Value::as_mapping_mut) {
                push.remove("partialLoadThreshold");
            }
            let state = private.join("runner-state");
            let mapped = mapper(&state)
                .ok_or(EffectiveConfigError::Unmappable { path: state })?;
            set(&mut config, &["localPath"], Value::String(mapped.into_string()))?;
        }
        if (self.modern || self.temporary_release)
            && config.get("format").and_then(Value::as_str) == Some("EDT")
            && config.get("tools").and_then(|tools| tools.get("edt_cli"))
                .and_then(|edt| edt.get("interactive-mode")).is_none()
        {
            set(&mut config, &["tools", "edt_cli", "interactive-mode"], Value::Bool(true))?;
        }
        let mut source_copies = Vec::new();
        let source_root = self
            .writable_sources
            .as_ref()
            .map(|_| private.join(format!("designer-sources-{}", uuid::Uuid::new_v4())));
        if let Some(run_root) = &self.writable_sources {
            stage_source_paths(
                &mut config,
                primary_dir,
                source_root.as_ref().unwrap(),
                run_root,
                &mut mapper,
                &mut source_copies,
            )?;
        }
        let va_params = self
            .prepare_va_params
            .then(|| {
                let workspace_root =
                    mapper(primary_dir).ok_or_else(|| EffectiveConfigError::Unmappable {
                        path: primary_dir.to_path_buf(),
                    })?;
                let allure_directory = private.join("build/out/allure/bdd");
                let mapped_allure_directory =
                    mapper(&allure_directory).ok_or(EffectiveConfigError::Unmappable {
                        path: allure_directory,
                    })?;
                let mapped_output_directories = OPTIONAL_VA_OUTPUT_DIRECTORIES
                    .iter()
                    .map(|(path, relative)| {
                        let directory = private.join("build/out").join(relative);
                        mapper(&directory)
                            .ok_or(EffectiveConfigError::Unmappable { path: directory })
                            .map(|mapped| (*path, mapped))
                    })
                    .collect::<Result<Vec<_>, _>>()?;
                prepare_va_params(
                    &mut config,
                    primary_dir,
                    &private,
                    self.disable_server_va_licenses,
                    self.va_selection.as_ref(),
                    &workspace_root,
                    &mapped_allure_directory,
                    &mapped_output_directories,
                )
            })
            .transpose()?;

        if let Some(mapping) = config.as_mapping_mut() {
            mapping.remove("basePath");
        }

        for path in [
            &["source-set", "*", "path"][..],
            &["tools", "platform", "path"],
            &["tools", "va", "epf_path"],
            &["tools", "client_mcp", "extension", "source", "path"],
            &["tools", "client_mcp", "extension", "artifact", "path"],
            &["tests", "va", "params_path"],
            &["tests", "va", "profiles", "*", "feature_path"],
            &["tests", "va", "profiles", "*", "features_to_run", "*"],
        ] {
            map_paths(&mut config, path, primary_dir, &mut mapper)?;
        }
        let needs_edt = config.get("format").and_then(Value::as_str) == Some("EDT")
            || config.get("tools").and_then(|tools| tools.get("client_mcp"))
                .and_then(|mcp| mcp.get("extension")).and_then(|extension| extension.get("source"))
                .and_then(|source| source.get("format")).and_then(Value::as_str) == Some("EDT");
        if let Some(roots) = self.local_windows_edt_roots.as_ref().filter(|_| needs_edt) {
            if let Some(value) = config.get_mut("tools").and_then(|tools| tools.get_mut("edt_cli"))
                .and_then(|edt| edt.get_mut("path"))
                && let Some(path) = value.as_str().map(Path::new)
                && (path.is_absolute() || path.components().count() > 1)
            {
                // EDT is an installed tool on a local executor, not a project file to mount.
                let path = primary_dir.join(path);
                let resolved = path.canonicalize().map_err(|error| EffectiveConfigError::EdtPath {
                    path: path.clone(),
                    reason: error.to_string(),
                })?;
                if mapper(&path).is_none() {
                    let candidates = if resolved.is_dir() {
                        vec![resolved.join("bin/1cedtcli.exe"), resolved.join("1cedtcli.exe")]
                    } else {
                        vec![resolved]
                    };
                    let launcher = candidates.into_iter().filter_map(|path| path.canonicalize().ok())
                        .find(|path| path.is_file() && path.file_name().and_then(|name| name.to_str())
                            .is_some_and(|name| name.eq_ignore_ascii_case("1cedtcli.exe"))
                            && roots.iter().any(|root| path.starts_with(root)))
                        .ok_or_else(|| EffectiveConfigError::EdtPath {
                            path: path.clone(),
                            reason: "1cedtcli.exe is not in a Windows EDT installation directory or on the host PATH".into(),
                        })?;
                    *value = serde_yaml::to_value(launcher)?;
                } else {
                    *value = serde_yaml::to_value(path)?;
                }
            }
        } else {
            map_optional_path(
                &mut config,
                &["tools", "edt_cli", "path"],
                primary_dir,
                &mut mapper,
            )?;
        }

        let report_work = self.retained_junit.then(|| {
            private.join(format!("runner-test-{}", uuid::Uuid::new_v4()))
        });
        let release_work = (self.modern || self.temporary_release).then(|| private.join("runner-work"));
        let work = report_work.as_ref().or(release_work.as_ref()).unwrap_or(&self.step_root);
        fs::create_dir_all(work).map_err(|error| io(work, error))?;
        let mapped_work =
            mapper(work).ok_or_else(|| EffectiveConfigError::Unmappable {
                path: work.clone(),
            })?;
        set(
            &mut config,
            &["workPath"],
            Value::String(mapped_work.into_string()),
        )?;
        match self.assigned {
            AssignedInfobase::Server {
                connection,
                database_name,
                dbms,
            } => {
                set(
                    &mut config,
                    &["infobases", "origin", "dbms"],
                    Value::Mapping(Mapping::new()),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "connection"],
                    Value::String(connection),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "dbms", "kind"],
                    Value::String(dbms.kind),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "dbms", "server"],
                    Value::String(dbms.server),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "dbms", "name"],
                    Value::String(database_name),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "dbms", "user"],
                    Value::String(dbms.user),
                )?;
                set(
                    &mut config,
                    &["infobases", "origin", "dbms", "password"],
                    Value::String(dbms.password.expose_secret().to_owned()),
                )?;
            }
            AssignedInfobase::File { database } => {
                if let Some(origin) = config
                    .get_mut("infobases")
                    .and_then(|bases| bases.get_mut("origin"))
                    .and_then(Value::as_mapping_mut)
                {
                    origin.remove("dbms");
                }
                let absolute = if database.is_absolute() {
                    database
                } else {
                    primary_dir.join(database)
                };
                let directory =
                    absolute
                        .parent()
                        .ok_or_else(|| EffectiveConfigError::InvalidFileDatabase {
                            path: absolute.clone(),
                        })?;
                let mapped = mapper(directory).ok_or_else(|| EffectiveConfigError::Unmappable {
                    path: directory.to_path_buf(),
                })?;
                set(
                    &mut config,
                    &["infobases", "origin", "connection"],
                    Value::String(format!("File={mapped}")),
                )?;
            }
        }
        if self.clear_credentials {
            if let Some(infobase) = config
                .as_mapping_mut()
                .and_then(|mapping| mapping.get_mut("infobases"))
                .and_then(Value::as_mapping_mut)
                .and_then(|mapping| mapping.get_mut("origin"))
                .and_then(Value::as_mapping_mut)
            {
                infobase.remove("user");
                infobase.remove("password");
            }
        } else if let Some(credentials) = self.credentials {
            set(
                &mut config,
                &["infobases", "origin", "user"],
                Value::String(credentials.user),
            )?;
            if let Some(password) = credentials.password {
                set(
                    &mut config,
                    &["infobases", "origin", "password"],
                    Value::String(password),
                )?;
            } else if let Some(infobase) = config
                .as_mapping_mut()
                .and_then(|mapping| mapping.get_mut("infobases"))
                .and_then(Value::as_mapping_mut)
                .and_then(|mapping| mapping.get_mut("origin"))
                .and_then(Value::as_mapping_mut)
            {
                infobase.remove("password");
            }
        }

        let origin = config
            .get("infobases")
            .and_then(|bases| bases.get("origin"))
            .cloned()
            .ok_or_else(|| EffectiveConfigError::InvalidShape {
                path: "infobases.origin".to_owned(),
            })?;
        let mut local_shape = local_layer;
        local_shape.as_mapping_mut().unwrap().retain(|key, _| {
            key.as_str().is_some_and(|key| {
                matches!(
                    key,
                    "infobases" | "mcp" | "providers" | "tests" | "tools" | "workPath"
                )
            })
        });
        let mut local_output = take_local_fields(&mut config, &local_shape);
        config.as_mapping_mut().unwrap().remove("infobases");
        local_output.as_mapping_mut().unwrap().remove("infobases");
        set(&mut local_output, &["infobases", "origin"], origin)?;

        fs::create_dir_all(&private).map_err(|error| io(&private, error))?;
        let path = private.join("effective.yaml");
        let effective = serde_yaml::to_string(&config).map_err(EffectiveConfigError::Yaml)?;
        let local_path = private.join("v8project.local.yaml");
        let local_effective =
            serde_yaml::to_string(&local_output).map_err(EffectiveConfigError::Yaml)?;
        let mut files = Vec::new();
        let mut va_outputs = (false, false);
        if let Some((params_path, params)) = va_params {
            let value: serde_json::Value = serde_json::from_str(&params)?;
            let enabled = |key| value.get(key).and_then(serde_json::Value::as_str)
                .is_some_and(|path| !path.trim().is_empty());
            va_outputs = (
                enabled("КаталогВыгрузкиСкриншотов"),
                enabled("ИмяКаталогаЛогОшибок"),
            );
            write_private(&params_path, &params)?;
            files.push(params_path);
        }
        if let Err(error) = write_private(&path, &effective) {
            for file in &files {
                let _ = fs::remove_file(file);
            }
            let _ = fs::remove_dir(&private);
            return Err(error);
        }
        files.push(path.clone());
        if let Err(error) = write_private(&local_path, &local_effective) {
            for file in &files {
                let _ = fs::remove_file(file);
            }
            let _ = fs::remove_dir(&private);
            return Err(error);
        }
        files.push(local_path);
        Ok(EffectiveConfigGuard {
            va_outputs,
            path,
            files,
            source_root,
            source_copies,
            report_work,
            temporary_release: self.temporary_release,
        })
    }

    /// Configurator updates ConfigDumpInfo.xml during a load. Docker inputs stay
    /// read-only; only run-owned copies may receive that metadata.
    pub async fn build_for_loading(
        mut self,
        executor: &ExecutorContext<'_>,
        cancellation: tokio_util::sync::CancellationToken,
    ) -> Result<EffectiveConfigGuard, EffectiveConfigError> {
        let cwd = self.step_root.clone();
        if cancellation.is_cancelled() {
            return Err(EffectiveConfigError::Cancelled);
        }
        if matches!(executor, ExecutorContext::Docker(_)) {
            self.writable_sources = Some(executor.run_root().to_path_buf());
        }
        let guard = self.build(executor)?;
        for (index, copy) in guard.source_copies.iter().enumerate() {
            let output = executor
                .run(
                    crate::executor::ExecutorCommand {
                        executable: "sh".into(),
                        args: vec![
                            "-c".into(),
                            r#"set -eu
src=$1; dest=$2; exclude=$3
mkdir -p -- "$(dirname -- "$dest")"
archive="$dest.tar"
trap 'rm -f -- "$archive"' EXIT
if [ -n "$exclude" ]; then set -- --exclude="./$exclude"; else set --; fi
tar -C "$src" "$@" -cf "$archive" .
mkdir -- "$dest"
tar -C "$dest" -xf "$archive"
chmod -R u+rwX -- "$dest"
"#
                            .into(),
                            "designer-source-copy".into(),
                            copy.source.as_str().into(),
                            copy.destination.as_str().into(),
                            copy.exclude.as_str().into(),
                        ],
                        cwd: cwd.clone(),
                        env: Default::default(),
                        timeout: std::time::Duration::from_secs(600),
                        sensitivity: crate::process::ProcessSensitivity::normal(Default::default()),
                        id: crate::executor::ExecutionId::new(
                            format!("designer-source-copy-{index}"),
                            1,
                        ),
                        log: None,
                    },
                    cancellation.clone(),
                )
                .await
                .map_err(|error| {
                    if cancellation.is_cancelled() {
                        EffectiveConfigError::Cancelled
                    } else {
                        EffectiveConfigError::Io {
                            message: error.to_string(),
                        }
                    }
                })?;
            if cancellation.is_cancelled() {
                return Err(EffectiveConfigError::Cancelled);
            }
            if !matches!(output.status, crate::process::ProcessStatus::Exited(0)) {
                return Err(EffectiveConfigError::Io {
                    message: format!("Designer source copy failed: {:?}", output.status),
                });
            }
        }
        Ok(guard)
    }

    pub fn build(
        self,
        executor: &ExecutorContext<'_>,
    ) -> Result<EffectiveConfigGuard, EffectiveConfigError> {
        let mut builder = match executor {
            ExecutorContext::Docker(docker) => match docker
                .prepare_workspace
                .as_ref()
                .and_then(|workspace| workspace.frozen_layers.clone())
            {
                Some(layers) => self.with_frozen_layers(layers),
                None => self,
            },
            ExecutorContext::Local(_) => self,
        };
        builder.modern = executor.uses_modern_runner();
        if cfg!(windows) && matches!(executor, ExecutorContext::Local(_)) {
            builder.local_windows_edt_roots = Some(windows_edt_roots());
        }
        builder.build_with_mapper(|path| executor.map_path(path).ok())
    }
}

fn windows_edt_roots() -> Vec<PathBuf> {
    let installed = [
        ("ProgramFiles", r"1C\1CE"),
        ("ProgramFiles(x86)", r"1C\1CE"),
        ("LOCALAPPDATA", r"1C\1cedtstart\installations"),
    ]
    .into_iter()
    .filter_map(|(variable, directory)| {
        PathBuf::from(std::env::var_os(variable)?).join(directory).canonicalize().ok()
    });
    let on_path = crate::process::resolve_executable(Path::new("1cedtcli.exe")).ok();
    installed.chain(on_path).collect()
}

pub struct EffectiveConfigGuard {
    pub(crate) va_outputs: (bool, bool),
    path: PathBuf,
    files: Vec<PathBuf>,
    source_root: Option<PathBuf>,
    source_copies: Vec<SourceCopy>,
    pub(crate) report_work: Option<PathBuf>,
    pub(crate) temporary_release: bool,
}

struct SourceCopy {
    source: Utf8PathBuf,
    destination: Utf8PathBuf,
    exclude: String,
}

#[cfg(test)]
mod writable_source_tests {
    use super::*;

    #[test]
    fn local_windows_edt_keeps_explicit_path_outside_project() {
        let temporary = tempfile::tempdir().unwrap();
        let root = temporary.path();
        let project = root.join("project");
        let tools = root.join("EDT 2026.2");
        fs::create_dir(&project).unwrap();
        fs::create_dir(&tools).unwrap();
        let launcher = tools.join("1cedtcli.exe");
        fs::write(&launcher, b"fixture").unwrap();
        let primary = project.join("v8project.yaml");
        fs::write(&primary, "format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n").unwrap();
        let stage = project.join("step");
        let build = |value: &str, windows_local: bool| {
            fs::write(
                project.join("v8project.local.yaml"),
                format!("tools: {{edt_cli: {{path: '{value}'}}}}\n"),
            ).unwrap();
            let mut builder = EffectiveConfigBuilder::for_step(&primary, &stage, AssignedInfobase::File {
                database: stage.join("db/1Cv8.1CD"),
            });
            builder.local_windows_edt_roots = windows_local.then(|| vec![tools.canonicalize().unwrap()]);
            builder.build_with_mapper(|path| {
                crate::executor::canonical(path).ok().filter(|resolved| resolved.starts_with(project.canonicalize().unwrap()))
                    .and_then(|_| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
            })
        };
        let edt_cli = |guard: &EffectiveConfigGuard| {
            let mut effective: Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
            let overlay = serde_yaml::from_slice(
                &fs::read(guard.path().with_file_name("v8project.local.yaml")).unwrap(),
            ).unwrap();
            merge(&mut effective, overlay);
            effective["tools"]["edt_cli"]["path"].clone()
        };
        let guard = build("../EDT 2026.2/1cedtcli.exe", true).unwrap();
        assert_eq!(Path::new(edt_cli(&guard).as_str().unwrap()).canonicalize().unwrap(), launcher.canonicalize().unwrap());
        drop(guard);
        assert!(build("../EDT 2026.2/missing.exe", true).err().unwrap().to_string().contains("missing.exe"));
        let guard = build("2026.2", true).unwrap();
        assert_eq!(edt_cli(&guard).as_str(), Some("2026.2"));
        drop(guard);
        let guard = build(launcher.to_str().unwrap(), false).unwrap();
        assert!(edt_cli(&guard).is_null());
        drop(guard);
        let untrusted = root.join("other");
        fs::create_dir(&untrusted).unwrap();
        fs::write(untrusted.join("1cedtcli.exe"), b"fixture").unwrap();
        assert!(build("../other/1cedtcli.exe", true).is_err());
        fs::write(&primary, "format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\n").unwrap();
        let guard = build("../EDT 2026.2/missing.exe", true).unwrap();
        assert!(edt_cli(&guard).is_null());
    }

    #[test]
    fn temporary_release_overrides_both_project_layers_without_retaining_credentials() {
        let project = tempfile::tempdir().unwrap();
        let root = project.path();
        let primary = root.join("v8project.yaml");
        let local = root.join("v8project.local.yaml");
        let primary_yaml = "format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src}]\nbuilder: designer\nbuild: {partialLoadThreshold: 20}\ntests: {va: {params_path: missing.json}}\n";
        let local_yaml = "providers: {infobase.create: designer, download: designer}\ninfobases: {origin: {connection: 'Srvr=old;Ref=demo', user: admin, password: old-value}}\ntools: {va: {epf_path: missing.epf}}\n";
        fs::write(&primary, primary_yaml).unwrap();
        fs::write(&local, local_yaml).unwrap();
        let stage = root.join("steps/make-cf/attempt-1");
        let guard = EffectiveConfigBuilder::for_step(
            &primary,
            &stage,
            AssignedInfobase::File {
                database: stage.join("infobase/1Cv8.1CD"),
            },
        )
        .for_temporary_release()
        .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
        .unwrap();
        let mut effective: Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
        let private_overlay: Value = serde_yaml::from_slice(
            &fs::read(guard.path().with_file_name("v8project.local.yaml")).unwrap(),
        ).unwrap();
        merge(&mut effective, private_overlay);
        for operation in ["infobase.create", "push", "download"] {
            assert_eq!(effective["providers"][operation].as_str(), Some("ibcmd"));
        }
        assert!(effective["push"].get("partialLoadThreshold").is_none());
        assert!(effective.get("tests").is_none());
        assert!(effective["tools"].get("va").is_none());
        let origin = &effective["infobases"]["origin"];
        assert_eq!(
            origin["connection"].as_str().unwrap(),
            format!("File={}", stage.join("infobase").display())
        );
        assert!(origin.get("password").is_none());
        assert!(origin.get("user").is_none());
        assert_eq!(fs::read_to_string(primary).unwrap(), primary_yaml);
        assert_eq!(fs::read_to_string(local).unwrap(), local_yaml);
    }

    #[test]
    fn parent_relative_source_excludes_run_and_cannot_alias_it() {
        let root = tempfile::tempdir().unwrap();
        let primary = root.path().join("config");
        let run = root.path().join("build/run");
        fs::create_dir_all(&primary).unwrap();
        fs::create_dir_all(&run).unwrap();
        let mut config: Value = serde_yaml::from_str("source-set: [{path: ..}]\n").unwrap();
        let mut copies = Vec::new();
        stage_source_paths(
            &mut config,
            &primary,
            &run.join("private/sources"),
            &run,
            &mut |path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok(),
            &mut copies,
        )
        .unwrap();
        assert_eq!(copies[0].exclude, "build/run");
        let mut config: Value =
            serde_yaml::from_str("source-set: [{path: ../build/run}]\n").unwrap();
        assert!(
            stage_source_paths(
                &mut config,
                &primary,
                &run.join("private/sources"),
                &run,
                &mut |path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok(),
                &mut Vec::new()
            )
            .is_err()
        );
    }

    #[test]
    fn xml_sources_have_distinct_run_owned_paths_and_exclude_the_whole_run() {
        let root = tempfile::tempdir().unwrap();
        let run = root.path().join("build/run");
        let destination = run.join("steps/prepare/private/sources");
        let mut config: Value = serde_yaml::from_str("format: DESIGNER\nsource-set: [{type: CONFIGURATION, path: .}, {type: EXTENSION, path: src/cfe}]\n").unwrap();
        let mut copies = Vec::new();
        stage_source_paths(
            &mut config,
            root.path(),
            &destination,
            &run,
            &mut |path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok(),
            &mut copies,
        )
        .unwrap();
        assert_eq!(copies.len(), 2);
        assert_eq!(copies[0].exclude, "build/run");
        assert_eq!(copies[1].exclude, "");
        assert_ne!(copies[0].destination, copies[1].destination);
        assert!(Path::new(config["source-set"][0]["path"].as_str().unwrap()).starts_with(&run));
    }

    #[test]
    fn merged_xml_tool_source_is_staged_independently_of_edt_main() {
        let root = tempfile::tempdir().unwrap();
        let run = root.path().join("run");
        let mut config: Value = serde_yaml::from_str("format: EDT\nsource-set: [{type: CONFIGURATION, path: edt}]\ntools: {client_mcp: {extension: {source: {path: old, format: DESIGNER}}}}\n").unwrap();
        let overlay: Value =
            serde_yaml::from_str("tools: {client_mcp: {extension: {source: {path: new}}}}\n")
                .unwrap();
        merge(&mut config, overlay);
        let mut copies = Vec::new();
        stage_source_paths(
            &mut config,
            root.path(),
            &run.join("private/sources"),
            &run,
            &mut |path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok(),
            &mut copies,
        )
        .unwrap();
        assert_eq!(copies.len(), 1);
        assert_eq!(
            copies[0].source.as_std_path(),
            crate::executor::canonical(&root.path().join("new")).unwrap()
        );
        assert_eq!(config["source-set"][0]["path"].as_str(), Some("edt"));
        assert!(
            config["tools"]["client_mcp"]["extension"]["source"]["path"]
                .as_str()
                .unwrap()
                .contains("private")
        );
    }
}

fn stage_source_paths(
    config: &mut Value,
    primary_dir: &Path,
    destination_root: &Path,
    run_root: &Path,
    mapper: &mut impl FnMut(&Path) -> Option<Utf8PathBuf>,
    copies: &mut Vec<SourceCopy>,
) -> Result<(), EffectiveConfigError> {
    let main_format = config
        .get("format")
        .and_then(Value::as_str)
        .unwrap_or("DESIGNER")
        .to_owned();
    let mut stage = |path: &mut Value| -> Result<(), EffectiveConfigError> {
        let raw = path
            .as_str()
            .ok_or_else(|| EffectiveConfigError::InvalidShape {
                path: "source.path".into(),
            })?;
        let source = crate::executor::canonical(&primary_dir.join(raw)).map_err(|error| {
            EffectiveConfigError::Io {
                message: error.to_string(),
            }
        })?;
        let run_root =
            crate::executor::canonical(run_root).map_err(|error| EffectiveConfigError::Io {
                message: error.to_string(),
            })?;
        let destination = destination_root.join(copies.len().to_string());
        let mapped_source = mapper(&source).ok_or_else(|| EffectiveConfigError::Unmappable {
            path: source.clone(),
        })?;
        let mapped_destination =
            mapper(&destination).ok_or_else(|| EffectiveConfigError::Unmappable {
                path: destination.clone(),
            })?;
        let exclude = run_root
            .strip_prefix(&source)
            .ok()
            .map(|path| path.to_string_lossy().replace('\\', "/"))
            .unwrap_or_default();
        // A source equal to the run root cannot be snapshotted without including
        // this operation's own outputs.
        if source == run_root {
            return Err(EffectiveConfigError::InvalidShape {
                path: "source.path must differ from run root".into(),
            });
        }
        copies.push(SourceCopy {
            source: mapped_source,
            destination: mapped_destination,
            exclude,
        });
        *path = Value::String(destination.to_string_lossy().into_owned());
        Ok(())
    };
    if main_format == "DESIGNER" {
        if let Some(sources) = config
            .get_mut("source-set")
            .and_then(Value::as_sequence_mut)
        {
            for source in sources {
                if let Some(path) = source.get_mut("path") {
                    stage(path)?;
                }
            }
        }
    }
    if let Some(tool) = config
        .get_mut("tools")
        .and_then(|tools| tools.get_mut("client_mcp"))
        .and_then(|tool| tool.get_mut("extension"))
        .and_then(|extension| extension.get_mut("source"))
    {
        if tool
            .get("format")
            .and_then(Value::as_str)
            .unwrap_or(&main_format)
            == "DESIGNER"
        {
            if let Some(path) = tool.get_mut("path") {
                stage(path)?;
            }
        }
    }
    Ok(())
}

impl EffectiveConfigGuard {
    pub fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for EffectiveConfigGuard {
    fn drop(&mut self) {
        if let Some(root) = &self.source_root {
            let _ = fs::remove_dir_all(root);
        }
        if let Some(work) = &self.report_work {
            let _ = fs::remove_dir_all(work);
        }
        for file in &self.files {
            let _ = fs::remove_file(file);
        }
        if let Some(parent) = self.path.parent() {
            let _ = fs::remove_dir(parent);
        }
    }
}

#[derive(Debug, Error)]
pub enum EffectiveConfigError {
    #[error("v8.make.cfe: {0}")]
    ExtensionSelection(String),
    #[error("source staging was cancelled")]
    Cancelled,
    #[error("primary config has no parent directory")]
    MissingParent,
    #[error("effective config path cannot be mapped: {path}")]
    Unmappable { path: PathBuf },
    #[error("tools.edt_cli.path is not accessible: {path}: {reason}")]
    EdtPath { path: PathBuf, reason: String },
    #[error("file infobase path has no parent directory: {path}")]
    InvalidFileDatabase { path: PathBuf },
    #[error("effective config must contain a mapping at {path}")]
    InvalidShape { path: String },
    #[error("effective config YAML is invalid: {0}")]
    Yaml(#[from] serde_yaml::Error),
    #[error("Vanessa params JSON is invalid: {0}")]
    Json(#[from] serde_json::Error),
    #[error("tests.va.params_path is required for Vanessa Automation")]
    MissingVanessaParams,
    #[error("Vanessa params root, ОтчетAllure, and КлиентТестирования values must be objects")]
    InvalidVanessaParams,
    #[error("effective config I/O failed: {message}")]
    Io { message: String },
}

fn apply_va_step_filters(
    config: &mut Value,
    selection: Option<&VaStepSelection>,
    template_ignored: &[String],
) -> Result<(), EffectiveConfigError> {
    let va = config.get("tests").and_then(|tests| tests.get("va"));
    let active = va
        .and_then(|va| va.get("profile"))
        .and_then(Value::as_str)
        .unwrap_or("default")
        .to_owned();
    let mut profiles = va
        .and_then(|va| va.get("profiles"))
        .and_then(Value::as_mapping)
        .cloned()
        .unwrap_or_default();
    if profiles.is_empty() {
        profiles.insert(Value::String(active), Value::Mapping(Mapping::new()));
    }
    for profile in profiles.values_mut() {
        if let Some(selection) = selection {
            set(
                profile,
                &["filter_tags"],
                serde_yaml::to_value(&selection.tag).map_err(EffectiveConfigError::Yaml)?,
            )?;
        }
        let mut ignored = match selection {
            Some(selection) => selection.untag.clone(),
            None => profile
                .get("ignore_tags")
                .filter(|value| !value.is_null())
                .map(|value| serde_yaml::from_value::<Vec<String>>(value.clone()))
                .transpose()?
                .unwrap_or_default(),
        };
        // v8-runner replaces VAParams exclusions with the profile list.
        if selection.is_none() && ignored.is_empty() {
            ignored = template_ignored.to_vec();
        }
        add_ci_ignore_tag(&mut ignored);
        set(
            profile,
            &["ignore_tags"],
            serde_yaml::to_value(&ignored).map_err(EffectiveConfigError::Yaml)?,
        )?;
    }
    set(
        config,
        &["tests", "va", "profiles"],
        Value::Mapping(profiles),
    )
}

fn add_ci_ignore_tag(tags: &mut Vec<String>) {
    const CI_IGNORE_TAG: &str = "IgnoreOnCIMainBuild";
    if !tags.iter().any(|tag| {
        tag.trim_start_matches('@')
            .eq_ignore_ascii_case(CI_IGNORE_TAG)
    }) {
        tags.push(CI_IGNORE_TAG.to_owned());
    }
}

#[allow(clippy::too_many_arguments)] // Existing VA parameter and output mapping contract.
fn prepare_va_params(
    config: &mut Value,
    primary_dir: &Path,
    private: &Path,
    disable_server_va_licenses: bool,
    selection: Option<&VaStepSelection>,
    workspace_root: &camino::Utf8Path,
    allure_directory: &camino::Utf8Path,
    output_directories: &[(&[&str], Utf8PathBuf)],
) -> Result<(PathBuf, String), EffectiveConfigError> {
    let raw = config
        .as_mapping()
        .and_then(|mapping| mapping.get("tests"))
        .and_then(Value::as_mapping)
        .and_then(|mapping| mapping.get("va"))
        .and_then(Value::as_mapping)
        .and_then(|mapping| mapping.get("params_path"))
        .and_then(Value::as_str)
        .ok_or(EffectiveConfigError::MissingVanessaParams)?;
    let source = Path::new(raw);
    let source = if source.is_absolute() {
        source.to_path_buf()
    } else {
        primary_dir.join(source)
    };
    let mut params: serde_json::Value =
        serde_json::from_slice(&fs::read(&source).map_err(|error| io(&source, error))?)?;
    let root = params
        .as_object_mut()
        .ok_or(EffectiveConfigError::InvalidVanessaParams)?;
    let template_ignored = root
        .get("СписокТеговИсключение")
        .filter(|value| !value.is_null())
        .map(|value| serde_json::from_value::<Vec<String>>(value.clone()))
        .transpose()?
        .unwrap_or_default();
    apply_va_step_filters(config, selection, &template_ignored)?;
    if let Some(selection) = selection {
        root.insert(
            "СписокТеговОтбор".into(),
            serde_json::to_value(&selection.tag)?,
        );
        root.insert(
            "СписокТеговИсключение".into(),
            serde_json::to_value(&selection.untag)?,
        );
    }
    let mut ignored = root
        .get("СписокТеговИсключение")
        .filter(|value| !value.is_null())
        .map(|value| serde_json::from_value::<Vec<String>>(value.clone()))
        .transpose()?
        .unwrap_or_default();
    add_ci_ignore_tag(&mut ignored);
    root.insert(
        "СписокТеговИсключение".into(),
        serde_json::to_value(&ignored)?,
    );
    if root
        .get("WorkspaceRoot")
        .is_none_or(serde_json::Value::is_null)
    {
        root.insert(
            "WorkspaceRoot".to_owned(),
            serde_json::Value::String(workspace_root.to_string()),
        );
    }
    root.insert(
        "ДелатьОтчетВФорматеАллюр".to_owned(),
        serde_json::Value::Bool(true),
    );
    let report = root
        .entry("ОтчетAllure")
        .or_insert_with(|| serde_json::Value::Object(serde_json::Map::new()))
        .as_object_mut()
        .ok_or(EffectiveConfigError::InvalidVanessaParams)?;
    for key in ["КаталогВыгрузкиAllure", "КаталогВыгрузкиAllureБазовый"]
    {
        report.insert(
            key.to_owned(),
            serde_json::Value::String(allure_directory.to_string()),
        );
    }
    for (path, directory) in output_directories {
        rewrite_non_empty_output_directory(root, path, directory.as_str());
    }
    if disable_server_va_licenses {
        let client = root
            .entry("КлиентТестирования")
            .or_insert_with(|| serde_json::Value::Object(serde_json::Map::new()))
            .as_object_mut()
            .ok_or(EffectiveConfigError::InvalidVanessaParams)?;
        client.insert(
            "ДополнительныеПараметрыЗапускаКлиентаТестирования".to_owned(),
            serde_json::Value::String("/UseHwLicenses-".to_owned()),
        );
    }
    let path = private.join("va-params.json");
    set(
        config,
        &["tests", "va", "params_path"],
        Value::String(path.to_string_lossy().into_owned()),
    )?;
    Ok((path, serde_json::to_string_pretty(&params)?))
}

fn rewrite_non_empty_output_directory(
    root: &mut serde_json::Map<String, serde_json::Value>,
    path: &[&str],
    directory: &str,
) {
    let mut object = root;
    for key in &path[..path.len() - 1] {
        let Some(next) = object
            .get_mut(*key)
            .and_then(serde_json::Value::as_object_mut)
        else {
            return;
        };
        object = next;
    }
    let Some(value) = object.get_mut(path[path.len() - 1]) else {
        return;
    };
    if value.as_str().is_some_and(|value| !value.is_empty()) {
        *value = serde_json::Value::String(directory.to_owned());
    }
}

fn io(path: &Path, error: std::io::Error) -> EffectiveConfigError {
    EffectiveConfigError::Io {
        message: format!("{}: {error}", path.display()),
    }
}

fn normalize_layer(layer: &mut Value) -> Result<(), EffectiveConfigError> {
    let mapping = layer
        .as_mapping_mut()
        .ok_or_else(|| EffectiveConfigError::InvalidShape {
            path: "root".to_owned(),
        })?;
    if mapping.contains_key("infobase") && mapping.contains_key("infobases") {
        return Err(EffectiveConfigError::InvalidShape {
            path: "infobase / infobases".to_owned(),
        });
    }
    if let Some(infobase) = mapping.remove("infobase") {
        let mut bases = Mapping::new();
        bases.insert(Value::String("origin".to_owned()), infobase);
        mapping.insert(Value::String("infobases".to_owned()), Value::Mapping(bases));
    }
    rename_key(mapping, "build", "push", "build / push")?;
    mapping.remove("execution_timeout");
    let builder = mapping.remove("builder");
    if let Some(builder) = builder {
        if mapping
            .get("providers")
            .and_then(Value::as_mapping)
            .is_some_and(|providers| {
                providers.contains_key("push") || providers.contains_key("build")
            })
        {
            return Err(EffectiveConfigError::InvalidShape {
                path: "builder / providers.push".to_owned(),
            });
        }
        let provider = builder
            .as_str()
            .ok_or_else(|| EffectiveConfigError::InvalidShape {
                path: "builder".to_owned(),
            })?
            .to_ascii_lowercase();
        if !matches!(provider.as_str(), "designer" | "ibcmd") {
            return Err(EffectiveConfigError::InvalidShape {
                path: "builder".to_owned(),
            });
        }
        set(layer, &["providers", "push"], Value::String(provider))?;
    }
    if let Some(providers) = layer.get_mut("providers") {
        let providers =
            providers
                .as_mapping_mut()
                .ok_or_else(|| EffectiveConfigError::InvalidShape {
                    path: "providers".to_owned(),
                })?;
        rename_key(
            providers,
            "build",
            "push",
            "providers.build / providers.push",
        )?;
        for (old, new) in [
            ("init", "infobase.create"),
            ("load", "upload"),
            ("dump", "pull"),
        ] {
            rename_key(providers, old, new, "providers")?;
        }
    }
    Ok(())
}

fn rename_key(
    mapping: &mut Mapping,
    old: &str,
    new: &str,
    path: &str,
) -> Result<(), EffectiveConfigError> {
    if mapping.contains_key(old) && mapping.contains_key(new) {
        return Err(EffectiveConfigError::InvalidShape {
            path: path.to_owned(),
        });
    }
    if let Some(value) = mapping.remove(old) {
        mapping.insert(Value::String(new.to_owned()), value);
    }
    Ok(())
}

fn take_local_fields(effective: &mut Value, local_shape: &Value) -> Value {
    match (effective, local_shape) {
        (Value::Mapping(effective), Value::Mapping(local_shape)) => {
            let mut result = Mapping::new();
            for (key, shape) in local_shape {
                if let Some(value) = effective.get_mut(key) {
                    if value.is_mapping() && shape.is_mapping() {
                        result.insert(key.clone(), take_local_fields(value, shape));
                    } else if let Some(value) = effective.remove(key) {
                        result.insert(key.clone(), value);
                    }
                }
            }
            Value::Mapping(result)
        }
        (effective, _) => std::mem::replace(effective, Value::Null),
    }
}

fn merge(base: &mut Value, overlay: Value) {
    match (base, overlay) {
        (Value::Mapping(base), Value::Mapping(overlay)) => {
            for (key, value) in overlay {
                match base.get_mut(&key) {
                    Some(existing) => merge(existing, value),
                    None => {
                        base.insert(key, value);
                    }
                }
            }
        }
        (base, overlay) => *base = overlay,
    }
}

fn set(root: &mut Value, keys: &[&str], value: Value) -> Result<(), EffectiveConfigError> {
    let mut current = root;
    for key in &keys[..keys.len() - 1] {
        let mapping =
            current
                .as_mapping_mut()
                .ok_or_else(|| EffectiveConfigError::InvalidShape {
                    path: keys.join("."),
                })?;
        current = mapping
            .entry(Value::String((*key).to_owned()))
            .or_insert_with(|| Value::Mapping(Mapping::new()));
    }
    let mapping = current
        .as_mapping_mut()
        .ok_or_else(|| EffectiveConfigError::InvalidShape {
            path: keys.join("."),
        })?;
    mapping.insert(Value::String(keys[keys.len() - 1].to_owned()), value);
    Ok(())
}

fn map_paths(
    value: &mut Value,
    keys: &[&str],
    primary_dir: &Path,
    mapper: &mut impl FnMut(&Path) -> Option<Utf8PathBuf>,
) -> Result<(), EffectiveConfigError> {
    if keys.is_empty() {
        let Some(raw) = value.as_str() else {
            return Ok(());
        };
        let raw = Path::new(raw);
        let absolute = if raw.is_absolute() {
            raw.to_path_buf()
        } else {
            primary_dir.join(raw)
        };
        let mapped = mapper(&absolute).ok_or_else(|| EffectiveConfigError::Unmappable {
            path: absolute.clone(),
        })?;
        *value = Value::String(mapped.into_string());
        return Ok(());
    }
    if keys[0] == "*" {
        match value {
            Value::Sequence(values) => {
                for value in values {
                    map_paths(value, &keys[1..], primary_dir, mapper)?;
                }
            }
            Value::Mapping(values) => {
                for value in values.values_mut() {
                    map_paths(value, &keys[1..], primary_dir, mapper)?;
                }
            }
            _ => {}
        }
    } else if let Some(next) = value.as_mapping_mut().and_then(|map| map.get_mut(keys[0])) {
        map_paths(next, &keys[1..], primary_dir, mapper)?;
    }
    Ok(())
}

fn map_optional_path(
    value: &mut Value,
    keys: &[&str],
    primary_dir: &Path,
    mapper: &mut impl FnMut(&Path) -> Option<Utf8PathBuf>,
) -> Result<bool, EffectiveConfigError> {
    if keys.is_empty() {
        let Some(raw) = value.as_str() else {
            return Ok(false);
        };
        let raw = Path::new(raw);
        let absolute = if raw.is_absolute() {
            raw.to_path_buf()
        } else {
            primary_dir.join(raw)
        };
        let Some(mapped) = mapper(&absolute) else {
            return Ok(true);
        };
        *value = Value::String(mapped.into_string());
        return Ok(false);
    }

    let Some(mapping) = value.as_mapping_mut() else {
        return Ok(false);
    };
    let key = Value::String(keys[0].to_owned());
    let remove = mapping
        .get_mut(&key)
        .map(|next| map_optional_path(next, &keys[1..], primary_dir, mapper))
        .transpose()?
        .unwrap_or(false);
    if remove {
        mapping.remove(&key);
    }
    Ok(mapping.is_empty())
}

pub(super) fn write_private(path: &Path, contents: &str) -> Result<(), EffectiveConfigError> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut file = options.open(path).map_err(|error| io(path, error))?;
    file.write_all(contents.as_bytes())
        .map_err(|error| io(path, error))?;
    file.sync_all().map_err(|error| io(path, error))?;
    drop(file);
    #[cfg(windows)]
    secure_windows_acl(path)?;
    Ok(())
}

#[cfg(windows)]
pub(crate) fn secure_windows_acl(path: &Path) -> Result<(), EffectiveConfigError> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{
        CloseHandle, ERROR_INSUFFICIENT_BUFFER, ERROR_SUCCESS, HANDLE,
    };
    use windows_sys::Win32::Security::Authorization::{SE_FILE_OBJECT, SetNamedSecurityInfoW};
    use windows_sys::Win32::Security::{
        ACCESS_ALLOWED_ACE, ACL, ACL_REVISION, AddAccessAllowedAceEx, CONTAINER_INHERIT_ACE,
        DACL_SECURITY_INFORMATION, GetLengthSid, GetTokenInformation, InitializeAcl,
        OBJECT_INHERIT_ACE, PROTECTED_DACL_SECURITY_INFORMATION, TOKEN_QUERY, TOKEN_USER,
        TokenUser,
    };
    use windows_sys::Win32::Storage::FileSystem::FILE_ALL_ACCESS;
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
        return Err(io(path, std::io::Error::last_os_error()));
    }
    let result = (|| {
        let mut needed = 0;
        unsafe { GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed) };
        if std::io::Error::last_os_error().raw_os_error() != Some(ERROR_INSUFFICIENT_BUFFER as i32)
        {
            return Err(io(path, std::io::Error::last_os_error()));
        }
        let mut token_data = vec![0_u8; needed as usize];
        if unsafe {
            GetTokenInformation(
                token,
                TokenUser,
                token_data.as_mut_ptr().cast(),
                needed,
                &mut needed,
            )
        } == 0
        {
            return Err(io(path, std::io::Error::last_os_error()));
        }
        let sid = unsafe { (*(token_data.as_ptr().cast::<TOKEN_USER>())).User.Sid };
        let acl_size = std::mem::size_of::<ACL>() + std::mem::size_of::<ACCESS_ALLOWED_ACE>()
            - std::mem::size_of::<u32>()
            + unsafe { GetLengthSid(sid) as usize };
        let mut acl_data = vec![0_u8; acl_size];
        let acl = acl_data.as_mut_ptr().cast::<ACL>();
        if unsafe { InitializeAcl(acl, acl_size as u32, ACL_REVISION) } == 0
            || unsafe {
                AddAccessAllowedAceEx(
                    acl,
                    ACL_REVISION,
                    if path.is_dir() {
                        CONTAINER_INHERIT_ACE | OBJECT_INHERIT_ACE
                    } else {
                        0
                    },
                    FILE_ALL_ACCESS,
                    sid,
                )
            } == 0
        {
            return Err(io(path, std::io::Error::last_os_error()));
        }
        let mut wide = path.as_os_str().encode_wide().collect::<Vec<_>>();
        wide.push(0);
        let status = unsafe {
            SetNamedSecurityInfoW(
                wide.as_mut_ptr(),
                SE_FILE_OBJECT,
                DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                acl,
                std::ptr::null_mut(),
            )
        };
        if status != ERROR_SUCCESS {
            return Err(io(path, std::io::Error::from_raw_os_error(status as i32)));
        }
        Ok(())
    })();
    unsafe { CloseHandle(token) };
    result
}
