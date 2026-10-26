mod context;
mod inputs;
pub use context::{SonarContext, resolve_sonar_context};
pub use inputs::SonarInputs;

#[derive(Debug, thiserror::Error)]
#[error("SonarQube: {0}")]
pub struct SonarError(pub String);

impl From<std::io::Error> for SonarError {
    fn from(error: std::io::Error) -> Self {
        Self(error.to_string())
    }
}
