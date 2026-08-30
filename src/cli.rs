use clap::{Parser, Subcommand};
use std::path::PathBuf;

#[derive(Parser)]
#[command(name = "v8-ci", version)]
pub struct Cli {
    #[arg(long, default_value = "v8ci.yaml")]
    pub config: PathBuf,
    #[arg(long, env = "V8_CI_POLICY")]
    pub policy: Option<PathBuf>,
    #[command(subcommand)]
    pub command: Command,
}

#[derive(Subcommand)]
pub enum Command {
    Validate {
        #[arg(long)]
        profile: Option<String>,
        #[arg(long)]
        pipeline: Option<String>,
    },
    Plan {
        pipeline: String,
        #[arg(long)]
        profile: Option<String>,
    },
    Run {
        pipeline: Option<String>,
        #[arg(long)]
        profile: Option<String>,
        #[arg(long)]
        keep_failed_infobase: bool,
        #[arg(long, requires_all = ["context", "handoff_out"])]
        through: Option<String>,
        #[arg(long, requires_all = ["through", "handoff_out"])]
        context: Option<PathBuf>,
        #[arg(long, requires_all = ["through", "context"])]
        handoff_out: Option<PathBuf>,
    },
    Continue {
        #[arg(long)]
        handoff: Option<PathBuf>,
        #[arg(long)]
        handoff_out: Option<PathBuf>,
        #[arg(long, required = true)]
        context: PathBuf,
        #[arg(long, required = true)]
        through: String,
    },
    Cleanup {
        #[arg(long, value_parser = parse_uuid)]
        run_id: String,
        #[arg(long)]
        root_id: Option<String>,
    },
}

fn parse_uuid(value: &str) -> Result<String, String> {
    uuid::Uuid::parse_str(value)
        .map(|value| value.to_string())
        .map_err(|_| "run-id must be a UUID".to_owned())
}
