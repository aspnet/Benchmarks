//! Read-only Minimal Todo HTTP API.

use axum::{
    Json, Router,
    extract::{Path, rejection::PathRejection},
    http::StatusCode,
    routing::get,
};
use serde::Serialize;

pub const DEFAULT_PORT: u16 = 8080;

#[derive(Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Todo {
    pub id: u32,
    pub title: &'static str,
    pub due_by: Option<&'static str>,
    pub is_complete: bool,
}

/// The fixed, immutable dataset, in ascending `id` order.
pub static TODOS: [Todo; 5] = [
    Todo {
        id: 1,
        title: "Walk the dog",
        due_by: None,
        is_complete: false,
    },
    Todo {
        id: 2,
        title: "Do the dishes",
        due_by: Some("2026-01-01"),
        is_complete: false,
    },
    Todo {
        id: 3,
        title: "Do the laundry",
        due_by: Some("2026-01-02"),
        is_complete: false,
    },
    Todo {
        id: 4,
        title: "Clean the bathroom",
        due_by: None,
        is_complete: false,
    },
    Todo {
        id: 5,
        title: "Clean the car",
        due_by: Some("2026-01-03"),
        is_complete: false,
    },
];

/// Builds the application router. Unmatched paths yield an empty `404` and
/// unsupported methods on known routes yield an empty `405`.
pub fn app() -> Router {
    Router::new()
        .route("/todos", get(list_todos))
        .route("/todos/{id}", get(get_todo))
        .route("/healthz", get(healthz))
}

async fn list_todos() -> Json<&'static [Todo]> {
    Json(&TODOS)
}

async fn get_todo(
    id: Result<Path<String>, PathRejection>,
) -> Result<Json<&'static Todo>, StatusCode> {
    let Ok(Path(id)) = id else {
        return Err(StatusCode::NOT_FOUND);
    };
    parse_id(&id)
        .and_then(|id| TODOS.iter().find(|todo| todo.id == id))
        .map(Json)
        .ok_or(StatusCode::NOT_FOUND)
}

async fn healthz() -> &'static str {
    "ready"
}

/// Accepts only canonical decimal IDs: ASCII digits, no sign, no leading zero.
fn parse_id(raw: &str) -> Option<u32> {
    if raw.is_empty() || raw.starts_with('0') || !raw.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    raw.parse().ok()
}

/// Parses the `PORT` setting. `None` (unset) selects the default port.
pub fn parse_port(value: Option<&str>) -> Result<u16, String> {
    let Some(raw) = value else {
        return Ok(DEFAULT_PORT);
    };
    let invalid =
        || format!("invalid PORT {raw:?}: expected a decimal integer from 1 through 65535");
    if raw.is_empty() || !raw.bytes().all(|b| b.is_ascii_digit()) {
        return Err(invalid());
    }
    match raw.parse::<u16>() {
        Ok(port) if port != 0 => Ok(port),
        _ => Err(invalid()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_canonical_ids_only() {
        assert_eq!(parse_id("1"), Some(1));
        assert_eq!(parse_id("42"), Some(42));
        for bad in ["", "0", "01", "-1", "+1", "abc", "1a", "99999999999"] {
            assert_eq!(parse_id(bad), None, "{bad:?}");
        }
    }

    #[test]
    fn parses_port_setting() {
        assert_eq!(parse_port(None), Ok(8080));
        assert_eq!(parse_port(Some("1")), Ok(1));
        assert_eq!(parse_port(Some("65535")), Ok(65535));
        for bad in ["", "0", "65536", "-1", "+80", " 80", "80 ", "abc", "8080.0"] {
            assert!(parse_port(Some(bad)).is_err(), "{bad:?}");
        }
    }
}
