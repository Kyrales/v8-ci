use clap::Parser;
use std::process::ExitCode;
use v8_ci::{cli::Cli, domain::AppExitCode};

#[tokio::main(flavor = "current_thread")]
async fn main() -> ExitCode {
    let cancellation = tokio_util::sync::CancellationToken::new();
    let signal_cancellation = cancellation.clone();
    let shutdown_signal = shutdown_signal();
    tokio::spawn(async move {
        shutdown_signal.await;
        signal_cancellation.cancel();
    });
    match v8_ci::run_cli_with_cancellation(Cli::parse(), cancellation).await {
        Ok(code) => exit_code(code),
        Err(error) => {
            eprintln!("v8-ci: {error}");
            exit_code(error.exit_code())
        }
    }
}

#[cfg(unix)]
fn shutdown_signal() -> impl std::future::Future<Output = ()> {
    let terminate = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate());
    let ctrl_c = tokio::signal::ctrl_c();
    async move {
        if let Ok(mut terminate) = terminate {
            tokio::select! {
                _ = ctrl_c => {}
                _ = terminate.recv() => {}
            }
        } else {
            let _ = ctrl_c.await;
        }
    }
}

#[cfg(windows)]
fn shutdown_signal() -> impl std::future::Future<Output = ()> {
    let ctrl_break = tokio::signal::windows::ctrl_break();
    let ctrl_c = tokio::signal::ctrl_c();
    async move {
        if let Ok(mut ctrl_break) = ctrl_break {
            tokio::select! {
                _ = ctrl_c => {}
                _ = ctrl_break.recv() => {}
            }
        } else {
            let _ = ctrl_c.await;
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
