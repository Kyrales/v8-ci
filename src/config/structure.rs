use super::{ConfigError, PipelineConfig, RawConfig, RawExecSpec, RawInfobaseConfig, Selection};

#[derive(Clone, Debug)]
pub struct PipelineStructure {
    pub profile: Option<String>,
    pub pipeline: String,
    pub(crate) version: u8,
    pub(crate) max_parallel: usize,
    pub(crate) definition: PipelineConfig<RawExecSpec>,
    pub(crate) expanded: Option<super::PipelineDefinition>,
    pub(crate) databases: Option<super::DatabaseAssignments>,
    pub(crate) fingerprint_source: Vec<u8>,
}

/// Parse the entire document's topology without consulting ENV, paths or runtime tools.
pub fn validate_structure(
    raw: &RawConfig,
    request: &Selection,
) -> Result<PipelineStructure, ConfigError> {
    validate_normalized_structure(&raw.clone().into_normalized(), request)
}

pub(super) fn validate_normalized_structure(
    raw: &super::NormalizedRawConfig,
    request: &Selection,
) -> Result<PipelineStructure, ConfigError> {
    let structure = normalized_selection_structure(raw, request)?;
    if structure.databases.is_some() {
        let catalog = crate::planner::Planner::catalog(&structure)
            .map_err(|error| ConfigError::InvalidGraphInput {
                step: structure.pipeline.clone(),
                required: error.to_string(),
            })?;
        super::validate_stage_databases(&catalog, None)?;
    }
    Ok(structure)
}

/// Build the full topology and resolve positions before checking selected database assignments.
pub fn selection_structure(
    raw: &RawConfig,
    request: &Selection,
) -> Result<PipelineStructure, ConfigError> {
    normalized_selection_structure(&raw.clone().into_normalized(), request)
}

fn normalized_selection_structure(
    raw: &super::NormalizedRawConfig,
    request: &Selection,
) -> Result<PipelineStructure, ConfigError> {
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
    let databases = match infobase {
        Some(RawInfobaseConfig::Server { databases, .. }) => Some(databases),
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
        let structure = PipelineStructure {
            profile: profile.clone(),
            pipeline: name.clone(),
            version: raw.version,
            max_parallel: raw.scheduling.max_parallel,
            definition,
            expanded: pipeline_definition.expanded.then(|| pipeline_definition.clone()),
            databases: if name == &pipeline { databases.cloned() } else { None },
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
