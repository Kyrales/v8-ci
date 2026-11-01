use super::*;
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer};
use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::Arc;
use std::thread::{self, JoinHandle};

fn tls_server(response: String) -> (Url, JoinHandle<()>) {
    let cert = CertificateDer::from(
        include_bytes!("../../tests/fixtures/tls/localhost-cert.der").to_vec(),
    );
    let key = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(
        include_bytes!("../../tests/fixtures/tls/localhost-key.der").to_vec(),
    ));
    let config = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()
    .unwrap()
    .with_no_client_auth()
    .with_single_cert(vec![cert], key)
    .unwrap();
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let url = Url::parse(&format!("https://{}/", listener.local_addr().unwrap())).unwrap();
    let handle = thread::spawn(move || {
        let deadline = std::time::Instant::now() + Duration::from_secs(5);
        let socket = loop {
            match listener.accept() {
                Ok((socket, _)) => break socket,
                Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                    assert!(
                        std::time::Instant::now() < deadline,
                        "client never connected"
                    );
                    thread::sleep(Duration::from_millis(10));
                }
                Err(error) => panic!("accept: {error}"),
            }
        };
        socket.set_nonblocking(false).unwrap();
        socket
            .set_read_timeout(Some(Duration::from_secs(5)))
            .unwrap();
        socket
            .set_write_timeout(Some(Duration::from_secs(5)))
            .unwrap();
        let connection = rustls::ServerConnection::new(Arc::new(config)).unwrap();
        let mut stream = rustls::StreamOwned::new(connection, socket);
        let mut request = Vec::new();
        let mut buffer = [0; 1024];
        while !request.ends_with(b"\r\n\r\n") {
            match stream.read(&mut buffer) {
                Ok(0) | Err(_) => return,
                Ok(count) => request.extend_from_slice(&buffer[..count]),
            }
            assert!(request.len() <= 16384, "unexpectedly large request");
        }
        if stream.write_all(response.as_bytes()).is_ok() {
            stream.conn.send_close_notify();
            let _ = stream.flush();
        }
    });
    (url, handle)
}

#[tokio::test(flavor = "current_thread")]
async fn default_gitlab_constructor_rejects_self_signed_tls() {
    let (url, server) =
        tls_server("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".into());
    let publisher = GitLabPublisher::new(
        url,
        "group/project".into(),
        String::new(),
        String::new(),
        Duration::from_secs(2),
    )
    .unwrap();
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        publisher.client.request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    server.join().unwrap();
    assert!(matches!(
        result.expect("request timed out"),
        Err(IntegrationError::Http)
    ));
}

#[tokio::test(flavor = "current_thread")]
async fn explicit_false_rejects_self_signed_tls() {
    let (url, server) =
        tls_server("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".into());
    let publisher = GitLabPublisher::new_with_tls_verification(
        url,
        "group/project".into(),
        String::new(),
        String::new(),
        Duration::from_secs(2),
        false,
    )
    .unwrap();
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        publisher.client.request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    server.join().unwrap();
    assert!(matches!(
        result.expect("request timed out"),
        Err(IntegrationError::Http)
    ));
}

#[tokio::test(flavor = "current_thread")]
async fn gitlab_bypass_accepts_self_signed_tls_without_changing_standard_clients() {
    let (url, server) =
        tls_server("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".into());
    let publisher = GitLabPublisher::new_with_tls_verification(
        url,
        "group/project".into(),
        String::new(),
        String::new(),
        Duration::from_secs(2),
        true,
    )
    .unwrap();
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        publisher.client.request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    server.join().unwrap();
    let (status, body) = result.expect("request timed out").unwrap();
    assert_eq!(status, StatusCode::OK);
    assert_eq!(body, b"ok");

    let (url, server) =
        tls_server("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok".into());
    let strict = BoundedHttpClient::new(url, Duration::from_secs(2)).unwrap();
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        strict.request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    server.join().unwrap();
    assert!(matches!(
        result.expect("request timed out"),
        Err(IntegrationError::Http)
    ));
}

#[tokio::test(flavor = "current_thread")]
async fn bypass_rejects_cross_origin_before_connecting() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let address = listener.local_addr().unwrap();
    let origin = Url::parse(&format!("https://{address}/")).unwrap();
    let publisher = GitLabPublisher::new_with_tls_verification(
        origin,
        "group/project".into(),
        String::new(),
        String::new(),
        Duration::from_secs(2),
        true,
    )
    .unwrap();
    let other_origin = format!("https://localhost:{}/probe", address.port());
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        publisher.client.request(
            Method::GET,
            &other_origin,
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    assert!(result.expect("request timed out").is_err());
    assert!(
        matches!(listener.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock)
    );
}

#[tokio::test(flavor = "current_thread")]
async fn bypass_rejects_redirect_without_following_it() {
    let target = TcpListener::bind("127.0.0.1:0").unwrap();
    target.set_nonblocking(true).unwrap();
    let response = format!(
        "HTTP/1.1 302 Found\r\nLocation: https://{}/redirect-target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n",
        target.local_addr().unwrap()
    );
    let (url, server) = tls_server(response);
    let publisher = GitLabPublisher::new_with_tls_verification(
        url,
        "group/project".into(),
        String::new(),
        String::new(),
        Duration::from_secs(2),
        true,
    )
    .unwrap();
    let result = tokio::time::timeout(
        Duration::from_secs(6),
        publisher.client.request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(4),
        ),
    )
    .await;
    server.join().unwrap();
    assert!(matches!(
        result.expect("request timed out"),
        Err(IntegrationError::OriginDrift)
    ));
    assert!(
        matches!(target.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock)
    );
}
