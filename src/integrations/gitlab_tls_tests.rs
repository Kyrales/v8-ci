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
    serve_tls(vec![cert], key, response)
}

fn serve_tls(
    chain: Vec<CertificateDer<'static>>,
    key: PrivateKeyDer<'static>,
    response: String,
) -> (Url, JoinHandle<()>) {
    let config = rustls::ServerConfig::builder_with_provider(Arc::new(
        rustls::crypto::ring::default_provider(),
    ))
    .with_safe_default_protocol_versions()
    .unwrap()
    .with_no_client_auth()
    .with_single_cert(chain, key)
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
async fn gitlab_system_ca_store() {
    const CASE: &str = "V8_CI_TEST_GITLAB_CA_CASE";
    const ROOT: &str = include_str!("../../tests/fixtures/tls/chain-root.pem");
    const UPPER: &str = include_str!("../../tests/fixtures/tls/chain-upper.pem");
    const UNRELATED: &str = include_str!("../../tests/fixtures/tls/chain-unrelated.pem");
    const INVALID_DER: &str = "-----BEGIN CERTIFICATE-----\nAA==\n-----END CERTIFICATE-----\n";

    let Ok(case) = std::env::var(CASE) else {
        let dir = tempfile::tempdir().unwrap();
        for (case, bundle) in [
            ("trusted", Some(format!("{ROOT}\n{UPPER}"))),
            ("upper-only", Some(UPPER.into())),
            ("mixed", Some(format!("{UPPER}\n{INVALID_DER}"))),
            ("root-only", Some(ROOT.into())),
            ("unrelated", Some(UNRELATED.into())),
            ("default-self-signed", Some(ROOT.into())),
            ("explicit-self-signed", Some(ROOT.into())),
            ("wrong-host", Some(UPPER.into())),
            ("standard", Some(UPPER.into())),
            ("invalid-der", Some(INVALID_DER.into())),
            ("missing", None),
            ("bypass", None),
            ("http-mock", None),
        ] {
            let path = dir.path().join(case);
            if let Some(bundle) = bundle {
                std::fs::write(&path, bundle).unwrap();
            }
            let output = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "integrations::gitlab::tls_tests::gitlab_system_ca_store",
                    "--nocapture",
                ])
                .env(CASE, case)
                .env("SSL_CERT_FILE", path)
                .env_remove("SSL_CERT_DIR")
                .env("NO_PROXY", "127.0.0.1,localhost")
                .output()
                .unwrap();
            let stdout = String::from_utf8_lossy(&output.stdout);
            assert!(
                output.status.success() && stdout.contains("1 passed"),
                "{case}: {stdout}\n{}",
                String::from_utf8_lossy(&output.stderr)
            );
        }
        return;
    };

    let timeout = Duration::from_secs(3);
    let publisher = |url, bypass| {
        GitLabPublisher::new_with_tls_verification(
            url,
            "group/project".into(),
            String::new(),
            String::new(),
            timeout,
            bypass,
        )
    };
    if matches!(case.as_str(), "missing" | "invalid-der") {
        let error = publisher(Url::parse("https://127.0.0.1/").unwrap(), false)
            .err()
            .expect("invalid system store must fail during client construction");
        assert_eq!(
            error.to_string(),
            "Failed to load system CA certificates for GitLab publication"
        );
        return;
    }
    if case == "http-mock" {
        GitLabPublisher::for_local_test(
            Url::parse("http://127.0.0.1/").unwrap(),
            "group/project".into(),
            String::new(),
            String::new(),
            timeout,
        )
        .unwrap();
        return;
    }

    let chain = vec![
        CertificateDer::from(include_bytes!("../../tests/fixtures/tls/chain-leaf.der").as_slice()),
        CertificateDer::from(include_bytes!("../../tests/fixtures/tls/chain-lower.der").as_slice()),
    ];
    let key = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(
        include_bytes!("../../tests/fixtures/tls/chain-leaf-key.der").as_slice(),
    ));
    let response =
        "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".into();
    let (mut url, server) = if case.ends_with("self-signed") {
        tls_server(response)
    } else {
        serve_tls(chain, key, response)
    };
    if case == "wrong-host" {
        url.set_host(Some("localhost")).unwrap();
    }
    let client = match case.as_str() {
        "standard" => BoundedHttpClient::new(url, timeout).unwrap(),
        "default-self-signed" => {
            GitLabPublisher::new(
                url,
                "group/project".into(),
                String::new(),
                String::new(),
                timeout,
            )
            .unwrap()
            .client
        }
        _ => publisher(url, case == "bypass").unwrap().client,
    };
    let result = client
        .request(
            Method::GET,
            "probe",
            None,
            None,
            CancellationToken::new(),
            Instant::now() + timeout,
        )
        .await;
    server.join().unwrap();
    match case.as_str() {
        "root-only"
        | "unrelated"
        | "wrong-host"
        | "standard"
        | "default-self-signed"
        | "explicit-self-signed" => {
            assert!(matches!(result, Err(IntegrationError::Http)));
        }
        _ => assert_eq!(result.unwrap().0, StatusCode::UNAUTHORIZED),
    }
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
