use super::{ConfigError, Presence, RawStepSpec};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::collections::BTreeSet;

#[derive(Clone, Debug)]
pub struct PipelineDefinition {
    pub description: Option<String>,
    pub steps: Vec<RawStepSpec>,
    pub(crate) expanded: bool,
}

impl From<Vec<RawStepSpec>> for PipelineDefinition {
    fn from(steps: Vec<RawStepSpec>) -> Self {
        Self {
            description: None,
            steps,
            expanded: false,
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ExpandedPipeline<T> {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    description: Option<String>,
    steps: T,
}

impl<'de> Deserialize<'de> for PipelineDefinition {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        #[serde(untagged)]
        enum Form {
            Legacy(Vec<RawStepSpec>),
            Expanded(ExpandedPipeline<Vec<RawStepSpec>>),
        }

        let pipeline = match Form::deserialize(deserializer)? {
            Form::Legacy(steps) => Self::from(steps),
            Form::Expanded(value) => Self {
                description: value.description,
                steps: value.steps,
                expanded: true,
            },
        };
        if !pipeline.expanded {
            validate_legacy_steps(&pipeline.steps).map_err(serde::de::Error::custom)?;
        }
        let mut ids = BTreeSet::new();
        for step in &pipeline.steps {
            let RawStepSpec::Extended(step) = step else {
                continue;
            };
            if let Some(id) = &step.id {
                if !valid_id(id) || !ids.insert(id) {
                    return Err(serde::de::Error::custom(format!(
                        "invalid or duplicate step id {id}"
                    )));
                }
            }
            if let Some(block) = &step.block
                && !valid_id(block)
            {
                return Err(serde::de::Error::custom(format!(
                    "invalid block id {block}"
                )));
            }
            if matches!(step.database, Presence::Value(ref name) if name.trim().is_empty())
                || step.databases_by_profile.values().flatten().any(|name| name.trim().is_empty())
                || step.legacy_va_index == Some(0)
                || (step.database.is_present() && step.legacy_va_index.is_some())
            {
                return Err(serde::de::Error::custom("invalid step database assignment"));
            }
        }
        Ok(pipeline)
    }
}

pub(super) fn validate_legacy_steps(steps: &[RawStepSpec]) -> Result<(), &'static str> {
    for step in steps {
        if let RawStepSpec::Extended(step) = step
            && (step.id.is_some()
                || step.block.is_some()
                || step.database.is_present()
                || !step.databases_by_profile.is_empty()
                || step.legacy_va_index.is_some())
        {
            return Err("step assignments require expanded pipeline syntax");
        }
    }
    Ok(())
}

fn valid_id(id: &str) -> bool {
    let mut bytes = id.bytes();
    bytes.next().is_some_and(|byte| byte.is_ascii_alphabetic())
        && bytes.all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
}

impl Serialize for PipelineDefinition {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        if self.expanded {
            ExpandedPipeline {
                description: self.description.clone(),
                steps: &self.steps,
            }
            .serialize(serializer)
        } else {
            self.steps.serialize(serializer)
        }
    }
}

pub fn decode_pipeline(value: serde_yaml::Value) -> Result<PipelineDefinition, ConfigError> {
    serde_yaml::from_value(value).map_err(|error| ConfigError::Yaml {
        message: error.to_string(),
    })
}
