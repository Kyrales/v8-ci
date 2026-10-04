use clap::{Parser, Subcommand, ValueEnum};
use std::path::PathBuf;

#[derive(Parser)]
#[command(name = "v8-ci", version)]
pub struct Cli {
    #[arg(long, default_value = "v8ci.yaml")]
    pub config: PathBuf,
    #[arg(long, env = "V8_CI_POLICY")]
    pub policy: Option<PathBuf>,
    /// Emit protocol 1 JSON Lines on stdout; diagnostics remain on stderr.
    #[arg(long, global = true)]
    pub gui_events: bool,
    /// Read process-scoped protocol 1 cancellation commands from stdin.
    #[arg(long, global = true)]
    pub gui_control: bool,
    #[command(subcommand)]
    pub command: Command,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, ValueEnum)]
pub enum CiContextSource {
    Gitflic,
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
        #[arg(long, requires = "handoff_out")]
        through: Option<String>,
        #[arg(long, requires = "through", conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long, requires = "through")]
        ci_context: Option<CiContextSource>,
        #[arg(long, requires = "through")]
        handoff_out: Option<PathBuf>,
    },
    Continue {
        #[arg(long)]
        handoff: Option<PathBuf>,
        #[arg(long)]
        handoff_out: Option<PathBuf>,
        #[arg(long, conflicts_with = "ci_context")]
        context: Option<PathBuf>,
        #[arg(long)]
        ci_context: Option<CiContextSource>,
        #[arg(long, required = true)]
        through: String,
    },
    Cleanup {
        #[arg(long, value_parser = parse_uuid)]
        run_id: String,
        #[arg(long)]
        root_id: Option<String>,
    },
    Clean {
        #[arg(long, default_value = "24h", value_parser = parse_positive_duration)]
        older_than: std::time::Duration,
        #[arg(long)]
        root_id: Option<String>,
        #[arg(long)]
        dry_run: bool,
    },
}

fn parse_uuid(value: &str) -> Result<String, String> {
    uuid::Uuid::parse_str(value)
        .map(|value| value.to_string())
        .map_err(|_| "run-id must be a UUID".to_owned())
}

fn parse_positive_duration(value: &str) -> Result<std::time::Duration, String> {
    let duration = crate::config::parse_duration(value).map_err(|error| error.to_string())?;
    if duration.is_zero() {
        Err("duration must be greater than zero".to_owned())
    } else {
        Ok(duration)
    }
}
