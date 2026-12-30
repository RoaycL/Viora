//! Keep the cache residency check in its own process. Other integration
//! tests legitimately fill and evict all four slots during a single await.
mod common;

use viora_engine::danmaku::{danmaku_load, DanmakuColorMode, DanmakuConfig, DanmakuConvert};

#[tokio::test]
async fn changing_filters_reuses_raw_comments_until_eviction() {
    let (server, seen) = common::serve(Box::new(|_| {
        (
            200,
            r#"{"comments":[{"p":"0,1,42","m":"a"},{"p":"1,1,42","m":"b"}]}"#.into(),
        )
    }));
    let mut cfg = DanmakuConfig {
        servers: vec![server.clone()],
        use_builtin: false,
        convert: DanmakuConvert::None,
        color_mode: DanmakuColorMode::All,
        block_words: "a".into(),
        search_block_words: String::new(),
        max_count: 0,
    };
    let load = |config, episode| danmaku_load(config, server.clone(), episode, "test".into());
    let initial = load(cfg.clone(), 1).await.unwrap();
    assert_eq!(initial.comments.len(), 1);
    assert_eq!(initial.comments[0].text, "b");
    cfg.block_words = "b".into();
    cfg.color_mode = DanmakuColorMode::White;
    let changed = load(cfg.clone(), 1).await.unwrap();
    assert_eq!(changed.comments.len(), 1);
    assert_eq!(changed.comments[0].text, "a");
    assert_eq!(changed.comments[0].color, 0xffffff);
    assert_eq!(seen.lock().unwrap().len(), 1);
    for episode in 2..=5 {
        load(cfg.clone(), episode).await.unwrap();
    }
    load(cfg, 1).await.unwrap();
    assert_eq!(seen.lock().unwrap().len(), 6);
}
