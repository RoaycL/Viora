//! LAN sync between two engines over loopback: discovery, wrong codes, import.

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

fn free_port() -> u16 {
    std::net::TcpListener::bind("127.0.0.1:0")
        .unwrap()
        .local_addr()
        .unwrap()
        .port()
}

#[tokio::test]
async fn a_payload_goes_across_with_the_right_code() {
    let handler = Arc::new(Recorder::default());
    let taken = std::net::TcpListener::bind("0.0.0.0:0").unwrap();
    let busy = taken.local_addr().unwrap().port();
    let port = free_port();
    // The first port is busy: the next one is used.
    let receiver = lan_receive(
        "客厅<TV>".into(),
        "0.2.0".into(),
        handler.clone(),
        Some(vec![busy, port]),
    )
    .await
    .unwrap();
    assert_eq!(receiver.port(), port);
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
    assert_ne!(
        receiver.code(),
        code,
        "the code changed (1 in 9000 it repeats)"
    );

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
