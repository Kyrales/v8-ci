use super::{AllureAuth, BoundedHttpClient, IntegrationError, allure_api_base};
use crate::{AppError, config::SecretString, domain::AppExitCode};
use reqwest::{
    Method, StatusCode,
    header::{COOKIE, HeaderMap, HeaderValue, SET_COOKIE},
};
use serde::Deserialize;
use std::{io::Read, time::Duration};
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

const NEED_AUTH: &str = "На сервере включена авторизация. Укажите логин и пароль администратора.";
const NO_AUTH: &str = "На сервере авторизация отключена. Снимите флажок «Включена авторизация».";
const FORBIDDEN: &str = "Для публикации требуется роль Admin. Проверьте права пользователя.";
const INVALID: &str = "По указанному адресу не обнаружен Allure Docker Service.";
const SESSION: &str = "Сессия Allure недействительна или истекла. Повторите вход.";

pub(super) fn status_error(status: StatusCode, authenticated: bool) -> IntegrationError {
    match status {
        StatusCode::UNAUTHORIZED => {
            IntegrationError::Allure(if authenticated { SESSION } else { NEED_AUTH })
        }
        StatusCode::FORBIDDEN => {
            IntegrationError::Allure(if authenticated { FORBIDDEN } else { NEED_AUTH })
        }
        _ => IntegrationError::Remote(status),
    }
}

fn cookie(headers: &HeaderMap, name: &str, https: bool) -> Result<HeaderValue, IntegrationError> {
    let bad = IntegrationError::Allure("Allure не вернул корректные cookie для авторизации.");
    for header in headers.get_all(SET_COOKIE) {
        let Ok(line) = header.to_str() else { continue };
        let mut parts = line.split(';');
        let Some((key, value)) = parts.next().and_then(|s| s.split_once('=')) else {
            continue;
        };
        if key.trim() != name || value.is_empty() {
            continue;
        }
        if !https && parts.any(|part| part.trim().eq_ignore_ascii_case("secure")) {
            return Err(IntegrationError::Allure(
                "Для входа в Allure требуется HTTPS.",
            ));
        }
        let mut h = HeaderValue::from_str(value).map_err(|_| bad)?;
        h.set_sensitive(true);
        return Ok(h);
    }
    Err(bad)
}

pub(super) async fn login(
    client: &mut BoundedHttpClient,
    auth: &AllureAuth,
    cancellation: &CancellationToken,
    deadline: Instant,
) -> Result<(), IntegrationError> {
    let builder = client.request_builder(Method::POST, "allure-docker-service/login")?
        .json(&serde_json::json!({"username":auth.username.expose_secret(),"password":auth.password.expose_secret()}));
    let (status, headers, body) = client
        .send_bounded(builder, 128 * 1024, cancellation, deadline)
        .await?;
    if !status.is_success() {
        return Err(match status {
            StatusCode::UNAUTHORIZED => {
                IntegrationError::Allure("Неверный логин или пароль Allure.")
            }
            StatusCode::NOT_FOUND => IntegrationError::Allure(NO_AUTH),
            _ => status_error(status, true),
        });
    }
    let payload: serde_json::Value =
        serde_json::from_slice(&body).map_err(|_| IntegrationError::Allure(INVALID))?;
    let roles = payload
        .pointer("/data/roles")
        .and_then(|v| v.as_array())
        .ok_or(IntegrationError::Allure(INVALID))?;
    if !roles.iter().any(|r| r == "admin") {
        return Err(IntegrationError::Allure(
            if roles.iter().any(|r| r == "viewer") {
                "Вход выполнен с ролью Viewer. Для публикации нужна роль Admin."
            } else {
                FORBIDDEN
            },
        ));
    }
    let https = client.origin.scheme() == "https";
    let access = cookie(&headers, "access_token_cookie", https)?;
    let csrf = cookie(&headers, "csrf_access_token", https)?;
    let mut value = HeaderValue::from_str(&format!(
        "access_token_cookie={}",
        access
            .to_str()
            .map_err(|_| IntegrationError::Allure(SESSION))?
    ))
    .map_err(|_| IntegrationError::Allure(SESSION))?;
    value.set_sensitive(true);
    client.headers.insert(COOKIE, value);
    client.headers.insert("x-csrf-token", csrf);
    Ok(())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Probe {
    service_url: String,
    username: Option<String>,
    password: Option<String>,
}

impl Probe {
    async fn run(self, cancel: CancellationToken) -> Result<String, IntegrationError> {
        let url = Url::parse(&self.service_url).map_err(|_| IntegrationError::UntrustedOrigin)?;
        if url.query().is_some() {
            return Err(IntegrationError::UntrustedOrigin);
        }
        let mut client = BoundedHttpClient::new(allure_api_base(url), Duration::from_secs(8))?;
        let deadline = Instant::now() + Duration::from_secs(15);
        let (status, body) = client
            .request(
                Method::GET,
                "allure-docker-service/version",
                None,
                None,
                cancel.clone(),
                deadline,
            )
            .await?;
        let version = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|v| v.pointer("/data/version")?.as_str().map(str::to_owned))
            .filter(|s| {
                status.is_success()
                    && !s.is_empty()
                    && s.len() <= 40
                    && s.bytes().all(|c| c.is_ascii_digit() || c == b'.')
            })
            .ok_or(IntegrationError::Allure(INVALID))?;
        let enabled = match (self.username, self.password) {
            (Some(user), Some(pass)) if !user.trim().is_empty() && !pass.trim().is_empty() => {
                let auth = AllureAuth {
                    username: SecretString::new(user),
                    password: SecretString::new(pass),
                };
                login(&mut client, &auth, &cancel, deadline).await?;
                true
            }
            (None, None) => false,
            _ => {
                return Err(IntegrationError::Allure(
                    "Укажите логин и пароль администратора.",
                ));
            }
        };
        let (status, body) = client
            .request(
                Method::GET,
                "allure-docker-service/config",
                None,
                None,
                cancel,
                deadline,
            )
            .await?;
        if !status.is_success() {
            return Err(status_error(status, enabled));
        }
        let protection = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|v| v.pointer("/data/security_enabled")?.as_u64());
        let details = match (enabled, protection) {
            (true, Some(1)) => "Права Admin подтверждены.",
            (false, Some(0)) => "Авторизация отключена.",
            (true, Some(0)) => return Err(IntegrationError::Allure(NO_AUTH)),
            (false, Some(1)) => return Err(IntegrationError::Allure(NEED_AUTH)),
            _ => return Err(IntegrationError::Allure(INVALID)),
        };
        Ok(format!(
            "Подключение установлено. Allure {version}. {details}"
        ))
    }
}

pub(crate) async fn check_connection(cancel: CancellationToken) -> Result<AppExitCode, AppError> {
    let mut bytes = Vec::new();
    let invalid = || AppError::Config("Некорректные данные проверки Allure.".into());
    std::io::stdin()
        .lock()
        .take(65537)
        .read_to_end(&mut bytes)
        .map_err(|_| invalid())?;
    if bytes.len() > 65536 {
        return Err(invalid());
    }
    let probe: Probe = serde_json::from_slice(&bytes).map_err(|_| invalid())?;
    match probe.run(cancel).await {
        Ok(message) => {
            println!("{message}");
            Ok(AppExitCode::Success)
        }
        Err(e) => {
            let reason = match e {
                IntegrationError::Allure(reason) => reason,
                IntegrationError::Deadline => "Истекло время ожидания ответа Allure.",
                IntegrationError::Http => {
                    "Не удалось подключиться к Allure. Проверьте адрес и доступность сервера."
                }
                IntegrationError::OriginDrift => {
                    "Сервер перенаправляет запрос. Укажите прямой адрес API Allure."
                }
                IntegrationError::Tls => "Не удалось проверить TLS-сертификат Allure.",
                _ => INVALID,
            };
            println!("{reason}");
            Ok(AppExitCode::Infra)
        }
    }
}
