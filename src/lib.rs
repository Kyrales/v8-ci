pub mod cli;
pub mod config;
pub mod domain;
pub mod executor;
pub mod infobase;
pub mod integrations;
pub mod metrics;
pub mod planner;
pub mod process;
pub mod run_store;
pub mod runner;
pub mod scheduler;
pub mod steps;

use cli::{Cli, Command};
use domain::AppExitCode;
use std::error::Error;
use std::fmt::{self, Display, Formatter};

#[derive(Debug)]
pub enum AppError {
    Config(&'static str),
    Unavailable(&'static str),
}

impl AppError {
    pub const fn exit_code(&self) -> AppExitCode {
        match self {
            Self::Config(_) => AppExitCode::Config,
            Self::Unavailable(_) => AppExitCode::Infra,
        }
    }
}

impl Display for AppError {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Self::Config(message) | Self::Unavailable(message) => formatter.write_str(message),
        }
    }
}

impl Error for AppError {}

pub async fn run_cli(cli: Cli) -> Result<AppExitCode, AppError> {
    match cli.command {
        Command::Run { pipeline: None, .. } => Err(AppError::Config(
            "a pipeline is required until configuration-based selection is available",
        )),
        Command::Validate { .. } => Err(AppError::Unavailable(
            "validate is not available until configuration loading is implemented",
        )),
        Command::Plan { .. }
        | Command::Run {
            pipeline: Some(_), ..
        } => Err(AppError::Unavailable(
            "execution is not available until configuration loading is implemented",
        )),
    }
}
