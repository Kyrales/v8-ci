use super::{ConfigError, Presence, RawExtendedStep, RawStepSpec};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, BTreeSet};

#[derive(Clone, Copy, Debug, Deserialize, Eq, Ord, PartialEq, PartialOrd, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum GatewayPhase {
    Prepare,
    Checks,
    Result,
}

#[derive(Clone, Debug)]
pub struct GatewaySpec {
    pub phase: GatewayPhase,
    pub name: Option<String>,
    pub needs: Vec<String>,
    pub success_of: Option<Vec<String>>,
    pub then_ids: Vec<String>,
    pub else_ids: Vec<String>,
}

impl RawExtendedStep {
    pub(super) fn gateway_fields_present(&self) -> bool {
        self.phase.is_present()
            || self.name.is_present()
            || self.success_of.is_present()
            || self.then_ids.is_present()
            || self.else_ids.is_present()
    }
}

fn invalid(step: &RawExtendedStep, message: impl Into<String>) -> ConfigError {
    ConfigError::InvalidGraphInput {
        step: step.id.clone().unwrap_or_else(|| step.step.clone()),
        required: message.into(),
    }
}

pub(super) fn gateway_spec(step: &RawExtendedStep) -> Result<GatewaySpec, ConfigError> {
    let list = |value: &Presence<Vec<String>>, field: &str| match value {
        Presence::Missing => Ok(None),
        Presence::Value(names) if names.iter().collect::<BTreeSet<_>>().len() == names.len() => {
            Ok(Some(names.clone()))
        }
        _ => Err(invalid(
            step,
            format!("{field} must be a list of unique ids"),
        )),
    };
    if step.id.is_none() {
        return Err(invalid(step, "gateway requires an id"));
    }
    let phase = *step
        .phase
        .value()
        .ok_or_else(|| invalid(step, "gateway requires a phase"))?;
    let name = match &step.name {
        Presence::Missing => None,
        Presence::Value(name) if !name.trim().is_empty() && !name.chars().any(char::is_control) => {
            Some(name.clone())
        }
        _ => return Err(invalid(step, "gateway name must be nonempty")),
    };
    let needs = list(&step.needs, "needs")?
        .filter(|needs| !needs.is_empty())
        .ok_or_else(|| invalid(step, "gateway requires nonempty needs"))?;
    let success_of = list(&step.success_of, "success_of")?;
    if let Some(selected) = &success_of
        && (selected.is_empty() || selected.iter().any(|id| !needs.contains(id)))
    {
        return Err(invalid(
            step,
            "success_of must be a nonempty subset of needs",
        ));
    }
    let then_ids = list(&step.then_ids, "then")?.unwrap_or_default();
    let else_ids = list(&step.else_ids, "else")?.unwrap_or_default();
    if (then_ids.is_empty() && else_ids.is_empty())
        || then_ids.iter().any(|id| else_ids.contains(id))
    {
        return Err(invalid(
            step,
            "gateway requires distinct targets and at least one route",
        ));
    }
    Ok(GatewaySpec {
        phase,
        name,
        needs,
        success_of,
        then_ids,
        else_ids,
    })
}

pub(super) fn validate_references(steps: &[RawStepSpec]) -> Result<(), ConfigError> {
    let mut ids = BTreeMap::new();
    let mut blocks = BTreeSet::new();
    let mut gateways = Vec::new();
    for spec in steps {
        if let RawStepSpec::Extended(step) = spec {
            if let Some(id) = &step.id {
                ids.insert(id, step);
            }
            if let Some(block) = &step.block {
                blocks.insert(block);
            }
            if step.step == "gateway" {
                gateways.push((step, gateway_spec(step)?));
            }
        }
    }
    let mut owners = BTreeSet::new();
    for (step, gateway) in gateways {
        for reference in gateway
            .needs
            .iter()
            .chain(&gateway.then_ids)
            .chain(&gateway.else_ids)
        {
            let valid = match ids.get(reference) {
                Some(node) => {
                    node.block.is_none()
                        && !blocks.contains(reference)
                        && node.step != "v8.cleanup"
                        && node.id != step.id
                }
                None => blocks.contains(reference),
            };
            if !valid {
                return Err(invalid(
                    step,
                    format!("invalid gateway reference {reference}"),
                ));
            }
        }
        for reference in gateway.then_ids.iter().chain(&gateway.else_ids) {
            if !owners.insert(reference.clone()) {
                return Err(invalid(
                    step,
                    format!("multiple controllers for {reference}"),
                ));
            }
        }
    }
    Ok(())
}
