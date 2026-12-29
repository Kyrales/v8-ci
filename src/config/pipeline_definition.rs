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

        let value = serde_yaml::Value::deserialize(deserializer)?;
        let entries = value.as_sequence().or_else(|| value.get("steps")?.as_sequence());
        if let Some(entries) = entries {
            for (index, entry) in entries.iter().enumerate() {
                if entry.as_str() == Some("gateway") {
                    return Err(serde::de::Error::custom("gateway requires expanded step syntax"));
                }
                if entry.get("step").and_then(serde_yaml::Value::as_str) == Some("gateway") {
                    let allowed = ["id", "step", "phase", "name", "needs", "success_of", "then", "else"];
                    if let Some(fields) = entry.as_mapping()
                        && let Some(field) = fields.keys().find(|field| !field.as_str().is_some_and(|field| allowed.contains(&field)))
                    {
                        return Err(serde::de::Error::custom(format!("invalid gateway field {field:?}")));
                    }
                    serde_yaml::from_value::<super::RawExtendedStep>(entry.clone()).map_err(|error| {
                        let label = entry.get("id").and_then(serde_yaml::Value::as_str)
                            .map_or_else(|| format!("steps[{}]", index + 1), |id| format!("gateway {id}"));
                        serde::de::Error::custom(format!("{label}: {error}"))
                    })?;
                }
            }
        }
        let pipeline = match serde_yaml::from_value::<Form>(value).map_err(serde::de::Error::custom)? {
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
            if step.step != "gateway" && step.gateway_fields_present() {
                return Err(serde::de::Error::custom("gateway fields require step: gateway"));
            }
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
        super::gateway::validate_references(&pipeline.steps).map_err(serde::de::Error::custom)?;
        Ok(pipeline)
    }
}

pub(super) fn validate_legacy_steps(steps: &[RawStepSpec]) -> Result<(), &'static str> {
    for step in steps {
        if let RawStepSpec::Extended(step) = step
            && (step.step == "gateway"
                || step.id.is_some()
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
            if self.steps.iter().any(|step| matches!(step, RawStepSpec::Extended(step) if step.step == "gateway")) {
                let steps = self.steps.iter().map(|step| {
                    let mut value = serde_yaml::to_value(step).map_err(serde::ser::Error::custom)?;
                    if let RawStepSpec::Extended(step) = step
                        && step.step == "gateway"
                        && let Some(fields) = value.as_mapping_mut()
                    {
                        fields.remove("timeout");
                    }
                    Ok(value)
                }).collect::<Result<Vec<_>, S::Error>>()?;
                ExpandedPipeline { description: self.description.clone(), steps }.serialize(serializer)
            } else {
                ExpandedPipeline { description: self.description.clone(), steps: &self.steps }.serialize(serializer)
            }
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

#[cfg(test)]
mod gateway_yaml_tests {
    use crate::config::RawConfig;

    #[test]
    fn gateway_yaml_contract_roundtrip() {
        let config: RawConfig = serde_yaml::from_str(include_str!("../../tests/fixtures/config/pipeline-gateway.yaml")).unwrap();
        let yaml = serde_yaml::to_string(&config).unwrap();
        assert!(yaml.contains("phase: checks"));
        assert!(!yaml.contains("success_of:"));
        let _: RawConfig = serde_yaml::from_str(&yaml).unwrap();
    }

    #[test]
    fn gateway_yaml_reports_the_stage_and_invalid_phase() {
        let error = serde_yaml::from_str::<super::PipelineDefinition>(
            "steps: [{id: quality, step: gateway, phase: unknown, needs: [unit], then: [build]}]",
        ).unwrap_err().to_string();
        assert!(error.contains("gateway quality"), "{error}");
        assert!(error.contains("unknown variant"), "{error}");
    }

    #[test]
    fn gateway_yaml_contract_rejects_invalid_fields() {
        for node in [
            "gateway",
            "{step: gateway, phase: checks, needs: [unit], then: [va]}",
            "{id: gate, step: gateway, phase: unknown, needs: [unit], then: [va]}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], then: [va], command: test}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], then: [va], timeout: null}",
            "{id: gate, step: gateway, phase: checks, needs: null, then: [va]}",
            "{id: gate, step: gateway, phase: checks, needs: [], then: [va]}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], success_of: [], then: [va]}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], success_of: null, then: [va]}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], then: [], else: []}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], then: [missing]}",
            "{id: gate, step: gateway, phase: checks, needs: [unit], then: [va], else: [va]}",
        ] {
            let yaml = format!("steps:\n  - {{id: unit, step: v8.test.yaxunit}}\n  - {node}\n  - {{id: va, step: v8.test.va}}\n");
            assert!(serde_yaml::from_str::<super::super::PipelineDefinition>(&yaml).is_err(), "{node}");
        }
        assert!(serde_yaml::from_str::<super::super::PipelineDefinition>("[gateway]").is_err());
    }
}
