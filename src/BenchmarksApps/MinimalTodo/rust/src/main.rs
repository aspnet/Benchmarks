use std::{net::Ipv4Addr, process::ExitCode, time::Duration};

use tokio::{net::TcpListener, sync::oneshot};

const SHUTDOWN_TIMEOUT: Duration = Duration::from_secs(10);

#[tokio::main]
async fn main() -> ExitCode {
    let port_env = match std::env::var("PORT") {
        Ok(value) => Some(value),
        Err(std::env::VarError::NotPresent) => None,
        Err(std::env::VarError::NotUnicode(_)) => {
            eprintln!("error: invalid PORT: value is not valid Unicode");
            return ExitCode::FAILURE;
        }
    };
    let port = match minimal_todo::parse_port(port_env.as_deref()) {
        Ok(port) => port,
        Err(message) => {
            eprintln!("error: {message}");
            return ExitCode::FAILURE;
        }
    };

    let listener = match TcpListener::bind((Ipv4Addr::UNSPECIFIED, port)).await {
        Ok(listener) => listener,
        Err(err) => {
            eprintln!("error: failed to bind 0.0.0.0:{port}: {err}");
            return ExitCode::FAILURE;
        }
    };

    let shutdown = match shutdown_signal() {
        Ok(shutdown) => shutdown,
        Err(err) => {
            eprintln!("error: failed to install termination signal handlers: {err}");
            return ExitCode::FAILURE;
        }
    };

    let (signalled_tx, signalled_rx) = oneshot::channel();
    let server = axum::serve(listener, minimal_todo::app()).with_graceful_shutdown(async move {
        shutdown.await;
        println!("Shutdown signal received; stopping.");
        let _ = signalled_tx.send(());
    });

    println!("Listening on 0.0.0.0:{port}");
    println!("Application started.");

    // The deadline only starts counting once a shutdown signal has arrived.
    let deadline = async {
        if signalled_rx.await.is_ok() {
            tokio::time::sleep(SHUTDOWN_TIMEOUT).await;
        } else {
            std::future::pending::<()>().await;
        }
    };

    tokio::select! {
        result = server.into_future() => match result {
            Ok(()) => {
                println!("Application stopped.");
                ExitCode::SUCCESS
            }
            Err(err) => {
                eprintln!("error: server failed: {err}");
                ExitCode::FAILURE
            }
        },
        () = deadline => {
            eprintln!(
                "error: graceful shutdown timed out after {}s; forcing exit",
                SHUTDOWN_TIMEOUT.as_secs()
            );
            ExitCode::FAILURE
        }
    }
}

/// Registers termination-signal handlers immediately (so a signal arriving
/// right after readiness is announced is not missed) and returns a future
/// that completes when SIGTERM or SIGINT/Ctrl+C is received.
fn shutdown_signal() -> std::io::Result<impl Future<Output = ()>> {
    #[cfg(unix)]
    {
        use tokio::signal::unix::{SignalKind, signal};
        let mut terminate = signal(SignalKind::terminate())?;
        let mut interrupt = signal(SignalKind::interrupt())?;
        Ok(async move {
            tokio::select! {
                _ = terminate.recv() => {}
                _ = interrupt.recv() => {}
            }
        })
    }
    #[cfg(not(unix))]
    {
        let mut ctrl_c = tokio::signal::windows::ctrl_c()?;
        Ok(async move {
            ctrl_c.recv().await;
        })
    }
}
