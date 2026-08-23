use clap::Parser;
use std::process::ExitCode;
use v8_ci::{cli::Cli, domain::AppExitCode, run_cli};

#[tokio::main(flavor = "current_thread")]
async fn main() -> ExitCode {
    match run_cli(Cli::parse()).await {
        Ok(code) => exit_code(code),
        Err(error) => {
            eprintln!("v8-ci: {error}");
            exit_code(error.exit_code())
        }
    }
}

fn exit_code(code: AppExitCode) -> ExitCode {
    match code {
        AppExitCode::Success => ExitCode::SUCCESS,
        AppExitCode::Test => ExitCode::from(1),
        AppExitCode::Config => ExitCode::from(2),
        AppExitCode::Infra => ExitCode::from(3),
        AppExitCode::Cancelled => ExitCode::from(130),
    }
}
