//! LAN sync between two engines over loopback: discovery, wrong codes, import.
mod common;

use std::sync::{Arc, Mutex};

use viora_engine::lan_sync::{
    lan_discover, lan_parse_address, lan_receive, lan_send, LanImportHandler, LanImportReply,
};
use viora_engine::Error;

#[derive(Default)]
struct Recorder {
    got: Mutex<Vec<(String, String)>>,
    changes: Mutex<u32>,
}

impl LanImportHandler for Recorder {
    fn import(&self, payload: String, from: String) -> LanImportReply {
        let ok = !payload.contains("\"bad\"");
        self.got.lock().unwrap().push((payload, from));
        LanImportReply {
            ok,
            message: if ok {
                "新增服务器 1 台".into()
            } else {
                "不是 Viora 的配置".into()
            },
        }
    }
    fn changed(&self) {
        *self.changes.lock().unwrap() += 1;
    }
}

#[tokio::test]
async fn a_payload_goes_across_with_the_right_code() {
    let handler = Arc::new(Recorder::default());
    let taken = std::net::TcpListener::bind("0.0.0.0:0").unwrap();
    let busy = taken.local_addr().unwrap().port();
    // Keep the first port occupied. The OS must assign the fallback atomically.
    let receiver = lan_receive(
        "客厅<TV>".into(),
        "0.2.0".into(),
        handler.clone(),
        Some(vec![busy, 0]),
    )
    .await
    .unwrap();
    let port = receiver.port();
    assert_ne!(port, 0);
    assert_ne!(port, busy);
    assert!(receiver.is_running());
    let code = receiver.code();
    assert_eq!(code.len(), 4);

    let found = lan_discover(
        1000,
        Some(vec!["127.0.0.1".into(), "192.0.2.1".into()]),
        Some(port),
    )
    .await
    .unwrap();
    assert_eq!(found.len(), 1);
    assert_eq!(
        (found[0].name.as_str(), found[0].version.as_deref()),
        ("客厅<TV>", Some("0.2.0"))
    );

    let page = reqwest::get(format!("http://127.0.0.1:{port}/?code={code}"))
        .await
        .unwrap()
        .text()
        .await
        .unwrap();
    assert!(page.contains("导入配置到 客厅&lt;TV&gt;") && !page.contains("<TV>"));

    let address = format!("127.0.0.1:{port}");
    let payload = r#"{"viora":1,"from":"书房电脑","tmdb":{"apiKey":"k"}}"#;
    let wrong = if code == "1111" { "2222" } else { "1111" };
    match lan_send(address.clone(), wrong.into(), payload.into()).await {
        Err(Error::AuthRejected(m)) => assert!(m.contains("配对码不对")),
        other => panic!("{other:?}"),
    }
    assert!(handler.got.lock().unwrap().is_empty());
    assert_eq!(
        lan_send(address.clone(), format!(" {code} "), payload.into())
            .await
            .unwrap(),
        "新增服务器 1 台"
    );
    {
        let got = handler.got.lock().unwrap();
        assert_eq!(got[0].1, "书房电脑");
        assert!(got[0].0.contains("\"apiKey\":\"k\""));
    }
    match lan_send(
        address.clone(),
        code.clone(),
        r#"{"viora":1,"bad":true}"#.into(),
    )
    .await
    {
        Err(Error::InvalidArgument(m)) => assert_eq!(m, "不是 Viora 的配置"),
        other => panic!("{other:?}"),
    }

    // Five wrong codes in a row: a new code, the screen is told.
    for _ in 0..5 {
        assert!(lan_send(address.clone(), wrong.into(), payload.into())
            .await
            .is_err());
    }
    assert_eq!(*handler.changes.lock().unwrap(), 1);
    assert_ne!(receiver.code(), code);

    // Too big, wrong path.
    let http = reqwest::Client::new();
    let big = http
        .post(format!("http://{address}/viora/import"))
        .body(vec![b' '; 600 * 1024])
        .send()
        .await
        .unwrap();
    assert_eq!(big.status().as_u16(), 413);
    assert_eq!(
        http.get(format!("http://{address}/nope"))
            .send()
            .await
            .unwrap()
            .status()
            .as_u16(),
        404
    );

    receiver.stop();
    assert!(!receiver.is_running());
    assert!(lan_send(address, receiver.code(), payload.into())
        .await
        .is_err());
}

#[test]
fn addresses_people_type() {
    assert_eq!(
        lan_parse_address("192.168.1.20".into()).as_deref(),
        Some("192.168.1.20:8090")
    );
    assert_eq!(
        lan_parse_address(" 192.168.1.20:8091 ".into()).as_deref(),
        Some("192.168.1.20:8091")
    );
    assert_eq!(
        lan_parse_address("http://192.168.1.20:8092/?code=1".into()).as_deref(),
        Some("192.168.1.20:8092")
    );
    assert_eq!(lan_parse_address("".into()), None);
}

#[tokio::test]
async fn a_successful_http_status_without_import_confirmation_is_not_a_success() {
    let (base, log) = common::serve(Box::new(|_| {
        (200, r#"{"ok":false,"message":"refused"}"#.into())
    }));
    let result = lan_send(base.clone(), "1234".into(), r#"{"viora":1}"#.into()).await;
    assert!(
        matches!(result, Err(Error::InvalidResponse(_))),
        "{result:?}"
    );
    assert!(matches!(
        lan_send(base, "1234".into(), "{}".into()).await,
        Err(Error::InvalidArgument(_))
    ));
    assert_eq!(log.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn closing_receiver_also_cancels_an_incomplete_import() {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    let handler = Arc::new(Recorder::default());
    let receiver = lan_receive("test".into(), "v".into(), handler.clone(), Some(vec![0]))
        .await
        .unwrap();
    let address = format!("127.0.0.1:{}", receiver.port());
    let mut stalled = tokio::net::TcpStream::connect(&address).await.unwrap();
    let body = serde_json::json!({"code":receiver.code(),"payload":{"viora":1}}).to_string();
    let headers = format!(
        "POST /viora/import HTTP/1.1\r\nHost: {address}\r\nContent-Length: {}\r\n\r\n",
        body.len()
    );
    stalled.write_all(headers.as_bytes()).await.unwrap();
    // A later request proves the first connection has been accepted.
    reqwest::Client::builder()
        .no_proxy()
        .build()
        .unwrap()
        .get(format!("http://{address}/viora/ping"))
        .send()
        .await
        .unwrap()
        .error_for_status()
        .unwrap();
    receiver.stop();
    let _ = stalled.write_all(body.as_bytes()).await;
    let mut reply = Vec::new();
    let _ = tokio::time::timeout(
        std::time::Duration::from_secs(2),
        stalled.read_to_end(&mut reply),
    )
    .await
    .unwrap();
    assert!(handler.got.lock().unwrap().is_empty());
}
