use super::{ConfigError, PipelineConfig, RawConfig, RawExecSpec, RawInfobaseConfig, Selection};

#[derive(Clone, Debug)]
pub struct PipelineStructure {
    pub profile: Option<String>,
    pub pipeline: String,
    pub(crate) version: u8,
    pub(crate) max_parallel: usize,
    pub(crate) definition: PipelineConfig<RawExecSpec>,
    pub(crate) expanded: Option<super::PipelineDefinition>,
    pub(crate) database_references: std::collections::BTreeMap<String, String>,
    pub(crate) va_databases: Option<Vec<String>>,
    pub(crate) fingerprint_source: Vec<u8>,
}

/// Parse the entire document's topology without consulting ENV, paths or runtime tools.
pub fn validate_structure(
    raw: &RawConfig,
    request: &Selection,
) -> Result<PipelineStructure, ConfigError> {
    let raw = raw.clone().into_normalized();
    super::validate::validate_syntax_modes(&raw.syntax)?;
    if raw.scheduling.max_parallel == 0 {
        return Err(ConfigError::InvalidScheduling);
    }
    if let Some(name) = &raw.default_pipeline
        && !raw.pipelines.contains_key(name)
    {
        return Err(ConfigError::UnknownDefaultPipeline { name: name.clone() });
    }
    let profile = request.profile.clone().or(raw.default_profile.clone());
    let selected_profile = profile
        .as_ref()
        .map(|name| {
            raw.profiles
                .get(name)
                .ok_or_else(|| ConfigError::UnknownProfile { name: name.clone() })
        })
        .transpose()?;
    let pipeline = request
        .pipeline
        .clone()
        .or(raw.default_pipeline.clone())
        .ok_or_else(|| ConfigError::UnknownDefaultPipeline {
            name: String::new(),
        })?;
    let infobase = selected_profile
        .and_then(|value| value.infobase.as_ref())
        .or(raw.infobase.as_ref());
    let va_databases = match infobase {
        Some(RawInfobaseConfig::Server { databases, .. }) => Some(
            databases
                .va_names()
                .into_iter()
                .map(str::to_owned)
                .collect::<Vec<_>>(),
        ),
        _ => None,
    };
    let mut selected = None;
    for (name, pipeline_definition) in &raw.pipelines {
        let steps = &pipeline_definition.steps;
        let definition = super::validate::parse_pipeline_form(steps, pipeline_definition.expanded, |spec| {
            if let Some(timeout) = &spec.timeout {
                super::validate::parse_duration(timeout)?;
            }
            Ok(spec.clone())
        })?;
        if name == &pipeline && !pipeline_definition.expanded && let Some(databases) = &va_databases {
            let groups = definition
                .steps
                .iter()
                .filter(|step| {
                    matches!(
                        step,
                        super::StepSpec::BuiltIn {
                            step: super::StepKind::Va,
                            ..
                        }
                    )
                })
                .count();
            if groups > 0 && groups != databases.len() {
                return Err(ConfigError::VaDatabaseCount {
                    pipeline: name.clone(),
                    groups,
                    databases: databases.len(),
                });
            }
        }
        let structure = PipelineStructure {
            profile: profile.clone(),
            pipeline: name.clone(),
            version: raw.version,
            max_parallel: raw.scheduling.max_parallel,
            definition,
            expanded: pipeline_definition.expanded.then(|| pipeline_definition.clone()),
            database_references: match infobase {
                Some(RawInfobaseConfig::Server { databases, .. }) if name == &pipeline =>
                    super::database_assignments::assign_server(
                        pipeline_definition, databases, profile.as_deref())?,
                _ => Default::default(),
            },
            va_databases: if name == &pipeline { va_databases.clone() } else { None },
            fingerprint_source: serde_json::to_vec(&(raw.version, &profile, name, pipeline_definition))
                .expect("raw steps are JSON serializable"),
        };
        // Shared planner rules reject duplicates, invalid references, cycles and v2 ordering.
        crate::planner::Planner::catalog(&structure).map_err(|error| {
            ConfigError::InvalidGraphInput {
                step: name.clone(),
                required: error.to_string(),
            }
        })?;
        if name == &pipeline {
            selected = Some(structure);
        }
    }
    selected.ok_or(ConfigError::UnknownDefaultPipeline { name: pipeline })
}
