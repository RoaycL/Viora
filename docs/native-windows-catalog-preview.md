# Windows 原生片库调试预览

只在 Debug 构建并显式设置 `VIORA_DEBUG_CATALOG=1` 时显示卡片。它只读应用专用目录里的固定合成范围，支持显示 Java VCS1 测试快照（最多预览前 20 条），按 Esc 或返回按钮回到原卡片。检测丢失、损坏、范围错误与确认空库；不连接真实服务器，也不改旧版配置。只有指定的合成影片可从这里打开 WinUI 原生播放器；样片内嵌且校验摘要，不读取片库里的地址，不保存进度，Release 不包含样片。测试数据由 JDK DataOutputStream.writeUTF 生成，含中文与非 BMP 字符。完整 WinUI 窗口与焦点需 Windows 真机另验。
