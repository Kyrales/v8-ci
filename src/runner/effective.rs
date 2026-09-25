use crate::config::SecretString;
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
        "otus_JenkinsExample_EDT",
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

pub struct EffectiveConfigBuilder {
    primary: PathBuf,
    step_root: PathBuf,
    assigned: AssignedInfobase,
    credentials: Option<AssignedCredentials>,
    clear_credentials: bool,
    prepare_va_params: bool,
    disable_server_va_licenses: bool,
}

impl EffectiveConfigBuilder {
    pub fn for_step(
        primary: impl Into<PathBuf>,
        step_root: impl Into<PathBuf>,
        assigned: AssignedInfobase,
    ) -> Self {
        Self {
            primary: primary.into(),
            step_root: step_root.into(),
            assigned,
            credentials: None,
            clear_credentials: false,
            prepare_va_params: false,
            disable_server_va_licenses: false,
        }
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

    pub fn with_server_va_licenses_disabled(mut self) -> Self {
        self.prepare_va_params = true;
        self.disable_server_va_licenses = true;
        self
    }

    pub fn with_va_params(mut self) -> Self {
        self.prepare_va_params = true;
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
        let mut config: Value = serde_yaml::from_slice(
            &fs::read(&self.primary).map_err(|error| io(&self.primary, error))?,
        )
        .map_err(EffectiveConfigError::Yaml)?;
        let overlay = primary_dir.join("v8project.local.yaml");
        if overlay.is_file() {
            let local =
                serde_yaml::from_slice(&fs::read(&overlay).map_err(|error| io(&overlay, error))?)
                    .map_err(EffectiveConfigError::Yaml)?;
            merge(&mut config, local);
        }

        let private = self.step_root.join("private");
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
        map_optional_path(
            &mut config,
            &["tools", "edt_cli", "path"],
            primary_dir,
            &mut mapper,
        )?;

        fs::create_dir_all(&self.step_root).map_err(|error| io(&self.step_root, error))?;
        let mapped_work =
            mapper(&self.step_root).ok_or_else(|| EffectiveConfigError::Unmappable {
                path: self.step_root.clone(),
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
                    &["infobase", "connection"],
                    Value::String(connection),
                )?;
                set(
                    &mut config,
                    &["infobase", "dbms", "kind"],
                    Value::String(dbms.kind),
                )?;
                set(
                    &mut config,
                    &["infobase", "dbms", "server"],
                    Value::String(dbms.server),
                )?;
                set(
                    &mut config,
                    &["infobase", "dbms", "name"],
                    Value::String(database_name),
                )?;
                set(
                    &mut config,
                    &["infobase", "dbms", "user"],
                    Value::String(dbms.user),
                )?;
                set(
                    &mut config,
                    &["infobase", "dbms", "password"],
                    Value::String(dbms.password.expose_secret().to_owned()),
                )?;
            }
            AssignedInfobase::File { database } => {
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
                    &["infobase", "connection"],
                    Value::String(format!("File={mapped}")),
                )?;
            }
        }
        if self.clear_credentials {
            if let Some(infobase) = config
                .as_mapping_mut()
                .and_then(|mapping| mapping.get_mut("infobase"))
                .and_then(Value::as_mapping_mut)
            {
                infobase.remove("user");
                infobase.remove("password");
            }
        } else if let Some(credentials) = self.credentials {
            set(
                &mut config,
                &["infobase", "user"],
                Value::String(credentials.user),
            )?;
            if let Some(password) = credentials.password {
                set(
                    &mut config,
                    &["infobase", "password"],
                    Value::String(password),
                )?;
            } else if let Some(infobase) = config
                .as_mapping_mut()
                .and_then(|mapping| mapping.get_mut("infobase"))
                .and_then(Value::as_mapping_mut)
            {
                infobase.remove("password");
            }
        }

        fs::create_dir_all(&private).map_err(|error| io(&private, error))?;
        let path = private.join("effective.yaml");
        let effective = serde_yaml::to_string(&config).map_err(EffectiveConfigError::Yaml)?;
        let mut files = Vec::new();
        if let Some((params_path, params)) = va_params {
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
        Ok(EffectiveConfigGuard { path, files })
    }

    pub fn build(
        self,
        executor: &ExecutorContext<'_>,
    ) -> Result<EffectiveConfigGuard, EffectiveConfigError> {
        self.build_with_mapper(|path| executor.map_path(path).ok())
    }
}

pub struct EffectiveConfigGuard {
    path: PathBuf,
    files: Vec<PathBuf>,
}

impl EffectiveConfigGuard {
    pub fn path(&self) -> &Path {
        &self.path
    }
}

impl Drop for EffectiveConfigGuard {
    fn drop(&mut self) {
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
    #[error("primary config has no parent directory")]
    MissingParent,
    #[error("effective config path cannot be mapped: {path}")]
    Unmappable { path: PathBuf },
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

fn prepare_va_params(
    config: &mut Value,
    primary_dir: &Path,
    private: &Path,
    disable_server_va_licenses: bool,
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

fn write_private(path: &Path, contents: &str) -> Result<(), EffectiveConfigError> {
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
fn secure_windows_acl(path: &Path) -> Result<(), EffectiveConfigError> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{
        CloseHandle, ERROR_INSUFFICIENT_BUFFER, ERROR_SUCCESS, HANDLE,
    };
    use windows_sys::Win32::Security::Authorization::{SE_FILE_OBJECT, SetNamedSecurityInfoW};
    use windows_sys::Win32::Security::{
        ACCESS_ALLOWED_ACE, ACL, ACL_REVISION, AddAccessAllowedAceEx, DACL_SECURITY_INFORMATION,
        GetLengthSid, GetTokenInformation, InitializeAcl, PROTECTED_DACL_SECURITY_INFORMATION,
        TOKEN_QUERY, TOKEN_USER, TokenUser,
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
            || unsafe { AddAccessAllowedAceEx(acl, ACL_REVISION, 0, FILE_ALL_ACCESS, sid) } == 0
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
