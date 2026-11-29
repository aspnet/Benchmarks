use medium_event_pipeline_rust04::{AppError, Application, Config};

#[cfg(unix)]
struct StopSignals {
    term: tokio::signal::unix::Signal,
    interrupt: tokio::signal::unix::Signal,
}

#[cfg(unix)]
impl StopSignals {
    fn install() -> Result<Self, AppError> {
        use tokio::signal::unix::{SignalKind, signal};
        Ok(Self {
            term: signal(SignalKind::terminate())?,
            interrupt: signal(SignalKind::interrupt())?,
        })
    }

    async fn wait(&mut self) -> Result<(), AppError> {
        tokio::select! {
            _ = self.interrupt.recv() => {},
            _ = self.term.recv() => {},
        }
        Ok(())
    }
}

#[cfg(windows)]
struct StopSignals {
    interrupt: tokio::signal::windows::CtrlC,
    break_signal: tokio::signal::windows::CtrlBreak,
}

#[cfg(windows)]
impl StopSignals {
    fn install() -> Result<Self, AppError> {
        Ok(Self {
            interrupt: tokio::signal::windows::ctrl_c()?,
            break_signal: tokio::signal::windows::ctrl_break()?,
        })
    }

    async fn wait(&mut self) -> Result<(), AppError> {
        tokio::select! {
            _ = self.interrupt.recv() => {},
            _ = self.break_signal.recv() => {},
        }
        Ok(())
    }
}

#[tokio::main]
async fn main() -> Result<(), AppError> {
    let mut signals = StopSignals::install()?;
    let config = Config::from_environment()?;
    let mut app = Application::start(config).await?;
    println!("listening {}", app.address);
    let signal_result = tokio::select! {
        result = signals.wait() => result,
        _ = app.wait_for_drain_request() => Ok(()),
    };
    let stats = app.drain().await;
    println!("final stats: {}", serde_json::to_string(&stats)?);
    signal_result?;
    if stats.drain_dropped > 0 || stats.active_intake > 0 {
        eprintln!("forced/incomplete drain");
        std::process::exit(1);
    }
    println!("clean drain");
    Ok(())
}
