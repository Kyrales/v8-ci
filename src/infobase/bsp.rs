use crate::steps::prepare::PrepareError;
use std::path::{Path, PathBuf};

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum SourceFormat {
    Edt,
    Designer,
}

#[derive(Clone, Debug, Eq, PartialEq)]
struct ConfigurationSource {
    path: PathBuf,
    format: SourceFormat,
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct SourceSet {
    configurations: Vec<ConfigurationSource>,
}

impl SourceSet {
    pub fn configuration(path: impl AsRef<Path>, format: SourceFormat) -> Self {
        Self::configurations([(path, format)])
    }

    pub fn configurations<I, P>(entries: I) -> Self
    where
        I: IntoIterator<Item = (P, SourceFormat)>,
        P: AsRef<Path>,
    {
        Self {
            configurations: entries
                .into_iter()
                .map(|(path, format)| ConfigurationSource {
                    path: path.as_ref().to_path_buf(),
                    format,
                })
                .collect(),
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum BspMode {
    Plain,
    Bsp,
}

pub fn detect_bsp(source_set: &SourceSet) -> Result<BspMode, PrepareError> {
    let [configuration] = source_set.configurations.as_slice() else {
        return Err(PrepareError::AmbiguousConfigurationSource {
            count: source_set.configurations.len(),
        });
    };
    let relative = match configuration.format {
        SourceFormat::Edt => "src/CommonModules/ОбновлениеИнформационнойБазыБСП/Module.bsl",
        SourceFormat::Designer => "CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl",
    };
    Ok(if configuration.path.join(relative).is_file() {
        BspMode::Bsp
    } else {
        BspMode::Plain
    })
}
