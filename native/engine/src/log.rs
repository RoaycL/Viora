//! Engine log lines go to the host's logger (Logcat, the Windows log file).
//! Lines name the provider, method, path (never the query, which holds
//! tokens) and duration, so a failure can be traced from the log alone.
use std::sync::{Arc, RwLock};

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum Level {
    Debug,
    Info,
    Warn,
    Error,
}

#[uniffi::export(with_foreign)]
pub trait EngineLogger: Send + Sync {
    fn log(&self, level: Level, message: String);
}

static LOGGER: RwLock<Option<Arc<dyn EngineLogger>>> = RwLock::new(None);

/// Install once at start-up; replaces the previous logger.
#[uniffi::export]
pub fn set_logger(logger: Arc<dyn EngineLogger>) {
    *LOGGER.write().unwrap_or_else(|e| e.into_inner()) = Some(logger);
}

pub fn emit(level: Level, message: &str) {
    let logger = LOGGER.read().unwrap_or_else(|e| e.into_inner()).clone();
    if let Some(l) = logger {
        l.log(level, message.to_owned());
    }
}
