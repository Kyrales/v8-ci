use clap::Parser;
use std::process::ExitCode;
use v8_ci::{cli::Cli, domain::AppExitCode};

#[cfg(target_os = "linux")]
mod maintenance_lock;

#[tokio::main(flavor = "current_thread")]
async fn main() -> ExitCode {
    let cli = Cli::parse();
    #[cfg(target_os = "linux")]
    let _maintenance = if matches!(
        cli.command,
        v8_ci::cli::Command::Run { .. }
            | v8_ci::cli::Command::Continue { .. }
            | v8_ci::cli::Command::Clean { .. }
            | v8_ci::cli::Command::Cleanup { .. }
            | v8_ci::cli::Command::ReconcileAllure { .. }
    ) {
        match maintenance_lock::enter() {
            Ok(lock) => lock,
            Err(error) => {
                eprintln!("v8-ci: обслуживание сервера или недоступна его блокировка ({error}).");
                return exit_code(AppExitCode::Infra);
            }
        }
    } else {
        None
    };
    if matches!(
        cli.command,
        v8_ci::cli::Command::Clean { .. } | v8_ci::cli::Command::Cleanup { .. }
    ) {
        eprintln!("{}", version_banner());
    }
    let cancellation = tokio_util::sync::CancellationToken::new();
    let signal_cancellation = cancellation.clone();
    let shutdown = listen_for_shutdown(signal_cancellation);
    tokio::spawn(async move {
        shutdown.await;
    });
    match v8_ci::run_cli_with_cancellation(cli, cancellation).await {
        Ok(code) => exit_code(code),
        Err(error) => {
            eprintln!("{}", version_banner());
            eprintln!("v8-ci: {error}");
            exit_code(error.exit_code())
        }
    }
}

fn version_banner() -> String {
    format!("v8-ci version {}", env!("CARGO_PKG_VERSION"))
}

#[cfg(unix)]
fn listen_for_shutdown(
    cancellation: tokio_util::sync::CancellationToken,
) -> impl std::future::Future<Output = ()> {
    let terminate = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate());
    let interrupt = tokio::signal::unix::signal(tokio::signal::unix::SignalKind::interrupt());
    async move {
        match (terminate, interrupt) {
            (Ok(mut terminate), Ok(mut interrupt)) => {
                let mut received = false;
                loop {
                    tokio::select! {
                        _ = interrupt.recv() => {}
                        _ = terminate.recv() => {}
                    }
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Ok(mut signal), Err(_)) => {
                let mut received = false;
                loop {
                    signal.recv().await;
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Err(_), Ok(mut signal)) => {
                let mut received = false;
                loop {
                    signal.recv().await;
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Err(_), Err(_)) => {
                std::future::pending::<()>().await;
            }
        }
    }
}

#[cfg(windows)]
fn listen_for_shutdown(
    cancellation: tokio_util::sync::CancellationToken,
) -> impl std::future::Future<Output = ()> {
    let ctrl_break = tokio::signal::windows::ctrl_break();
    let ctrl_c = tokio::signal::windows::ctrl_c();
    async move {
        match (ctrl_break, ctrl_c) {
            (Ok(mut ctrl_break), Ok(mut ctrl_c)) => {
                let mut received = false;
                loop {
                    tokio::select! {
                        _ = ctrl_c.recv() => {}
                        _ = ctrl_break.recv() => {}
                    }
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Ok(mut signal), Err(_)) => {
                let mut received = false;
                loop {
                    signal.recv().await;
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Err(_), Ok(mut signal)) => {
                let mut received = false;
                loop {
                    signal.recv().await;
                    if record_signal(&mut received) {
                        std::process::exit(130);
                    }
                    cancellation.cancel();
                }
            }
            (Err(_), Err(_)) => {
                std::future::pending::<()>().await;
            }
        }
    }
}

fn record_signal(received: &mut bool) -> bool {
    std::mem::replace(received, true)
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

#[cfg(test)]
mod tests {
    #[test]
    fn version_banner_identifies_v8_ci_before_work_starts() {
        assert_eq!(
            super::version_banner(),
            "v8-ci version ".to_owned() + env!("CARGO_PKG_VERSION")
        );
    }

    #[test]
    fn first_signal_cancels_and_second_signal_escalates() {
        let mut received = false;
        assert!(!super::record_signal(&mut received));
        assert!(super::record_signal(&mut received));
    }
}
