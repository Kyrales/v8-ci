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
    let interrupt = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::interrupt());
    async move {
        match (terminate, interrupt) {
            (Ok(mut terminate), Ok(mut interrupt)) => tokio::select! {
                _ = interrupt.recv() => {}
                _ = terminate.recv() => {}
            },
            (Ok(mut terminate), Err(_)) => {
                terminate.recv().await;
            }
            (Err(_), Ok(mut interrupt)) => {
                interrupt.recv().await;
            }
            (Err(_), Err(_)) => std::future::pending().await,
        }
    }
}

#[cfg(windows)]
fn shutdown_signal() -> impl std::future::Future<Output = ()> {
    let ctrl_break = tokio::signal::windows::ctrl_break();
    let ctrl_c = tokio::signal::windows::ctrl_c();
    async move {
        match (ctrl_break, ctrl_c) {
            (Ok(mut ctrl_break), Ok(mut ctrl_c)) => tokio::select! {
                _ = ctrl_c.recv() => {}
                _ = ctrl_break.recv() => {}
            },
            (Ok(mut ctrl_break), Err(_)) => {
                ctrl_break.recv().await;
            }
            (Err(_), Ok(mut ctrl_c)) => {
                ctrl_c.recv().await;
            }
            (Err(_), Err(_)) => std::future::pending().await,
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
