package com.viora.nativeplayer.tv

import android.graphics.Bitmap
import android.view.Gravity
import android.view.View
import android.widget.ImageView
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.awaitCancellation
import uniffi.viora_engine.LanReceiver
import uniffi.viora_engine.SyncMode
import uniffi.viora_engine.SyncSection
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.isLanHost
import uniffi.viora_engine.lanParseAddress
import uniffi.viora_engine.qrMatrix

internal fun MobileForm.mobileSync() {
    if (saved.parental().enabled) return
    val runner = browser.webDavSync
    val config = browser.webDav()
    section("WebDAV")
    open("连接设置", hostOf(config.url) ?: "未配置", Icon.LINK, SKY) {
        val current = browser.webDav()
        val url = field("WebDAV 地址", current.url, "https://dav.example.com/dav/")
        val user = field("用户名", current.username, "输入 WebDAV 账号")
        val password = field("应用密码", hint = if (current.password.isNotEmpty()) "留空沿用当前密码" else "输入应用密码", secret = true)
        val clear = if (current.password.isNotEmpty()) toggle("改用空密码", false) else null
        section("同步选项")
        val path = field("文件路径", current.path)
        val phrase = field("加密口令（可选）", current.passphrase, "各设备使用同一口令", secret = true)
        note("同步文件含服务器密码和密钥，建议设置加密口令。")
        val auto = toggle("启动及修改配置后自动同步", runner.auto)
        submit("测试并保存", "正在测试连接…") {
            val address = mobileUrl(url.typed)
            if (address.isEmpty()) throw FormException("请填写 WebDAV 地址")
            val secret = mobilePassword(current.password, password.typed, clear?.isChecked == true,
                current.url != address || current.username != user.typed.trim())
            runner.save(WebDavConfig(address, path.typed, user.typed, secret, phrase.typed), auto.isChecked)
            app.toast("已保存 WebDAV 设置")
        }
    }
    if (config.url.isNotEmpty()) {
        entry(if (runner.enabled) "暂停 WebDAV 同步" else "启用 WebDAV 同步", "",
            if (runner.enabled) Icon.PAUSE_CIRCLE_OUTLINE else Icon.PLAY_CIRCLE_OUTLINED, MINT) {
            runner.enabled = !runner.enabled
            app.refresh()
        }
        if (runner.enabled) {
            val status = note("")
            val changed: () -> Unit = {
                app.runOnUiThread {
                    val state = runner.state
                    status.setTextColor(if (state.failed && !state.running) Tv.ADULT else Tv.TEXT2)
                    status.text = if (state.running) "正在同步…" else state.message ?: "已启用同步"
                }
            }
            app.work {
                runner.listeners.add(changed)
                try { changed(); awaitCancellation() } finally { runner.listeners.remove(changed) }
            }
            action("立即合并同步", "正在同步…", primary = true) { app.toast(runner.sync()); app.refresh() }
            fun overwrite(label: String, mode: SyncMode, icon: Icon) = entry(label, "", icon) {
                confirm("$label？", "这会替换目标设备或云端的现有配置。", "确认覆盖") {
                    app.work { app.toast(runner.sync(mode)); app.refresh() }
                }
            }
            overwrite("用本机配置覆盖云端", SyncMode.UPLOAD, Icon.CLOUD_UPLOAD_OUTLINED)
            overwrite("用云端配置覆盖本机", SyncMode.DOWNLOAD, Icon.CLOUD_DOWNLOAD_OUTLINED)
        }
    }
    section("局域网")
    open("发送到电视或电脑", "在对方设备打开「接收配置」", Icon.FILE_UPLOAD_OUTLINED, MINT) { send() }
    open("接收配置", "显示配对码和二维码", Icon.QR_CODE2, SKY) { receive() }
    note("账号、密码与密钥通过局域网明文传输，请仅在可信的家庭网络使用。")
}

private fun MobileForm.send() {
    val address = field("接收端地址", hint = "192.168.1.20:8090")
    val pin = field("接收端显示的配对码", pin = true)
    section("发送内容")
    val labels = mapOf(
        SyncSection.SERVERS to "服务器和账号密码", SyncSection.NETWORK to "反向代理与播放 UA",
        SyncSection.TMDB to "TMDB", SyncSection.DANMAKU to "弹幕", SyncSection.SEGMENTS to "片头片尾",
        SyncSection.RATINGS to "外部评分", SyncSection.SUBTITLES to "在线字幕",
        SyncSection.WEBDAV to "WebDAV 密码与加密口令",
    )
    val choices = labels.mapValues { (_, title) -> toggle(title, true) }
    action("发送配置", primary = true) {
        val target = lanParseAddress(address.typed) ?: throw FormException("请填写接收端地址")
        if (hostOf("http://$target")?.let(::isLanHost) != true) throw FormException("请使用接收端显示的局域网 IP 地址")
        val code = mobilePin(pin.typed)
        val selected = choices.filterValues { it.isChecked }.keys.toList()
        if (selected.isEmpty()) throw FormException("请至少选择一项发送内容")
        val summary = selected.joinToString("、") { labels.getValue(it) }
        confirm("发送到 $target？", "将明文发送$summary，可能包含密码和密钥。请确认这是你的设备。", "发送") {
            app.work {
                val result = browser.lanSend(target, code, selected)
                app.toast(result.ifBlank { "已发送" })
                app.back()
            }
        }
    }
    section("发现设备")
    val targets = app.column()
    action("查找附近设备", "正在查找…") {
        targets.removeAllViews()
        val found = browser.lanDiscover()
        if (found.isEmpty()) app.toast("没有发现接收端，可手动输入上方地址")
        val list = MobileForm(app, targets)
        for (device in found) {
            val target = "${device.host}:${device.port}"
            list.entry(device.name, target, Icon.DNS_OUTLINED, SKY) { address.setText(target); pin.requestFocus() }
        }
    }
    body.addView(targets, linear(FILL, top = app.dp(10)))
}

private fun MobileForm.receive() {
    val status = note("正在开启接收…").apply { gravity = Gravity.CENTER }
    val code = app.label("", 36, Tv.ACCENT, true).apply {
        gravity = Gravity.CENTER
        letterSpacing = 0.16f
        visibility = View.GONE
    }
    group().addView(code, linear(FILL))
    val qr = ImageView(app).apply {
        contentDescription = "接收配置二维码"
        visibility = View.GONE
        background = Tv.round(Tv.WHITE, app.dp(14).toFloat())
        scaleType = ImageView.ScaleType.CENTER
    }
    group().addView(qr, linear(app.dp(208), app.dp(208), top = app.dp(12), bottom = app.dp(8)).apply {
        gravity = Gravity.CENTER_HORIZONTAL
    })
    val result = note("").apply { gravity = Gravity.CENTER; visibility = View.GONE }
    note("请在发送设备输入配对码。离开本页或闲置 5 分钟后停止接收。")
    action("重新开始接收") { app.refresh() }
    var current: LanReceiver? = null
    fun draw() {
        val receiver = current ?: return
        val url = receiver.url()
        val running = receiver.isRunning()
        val hosts = receiver.addresses()
        status.text = when {
            receiver.closedByTimeout() -> "5 分钟无操作，已自动停止接收"
            !running -> "已停止接收"
            hosts.isEmpty() -> "未找到局域网地址，请连接 Wi-Fi 后重试"
            else -> "地址 ${hosts.first()}:${receiver.port()}  ·  配对码"
        }
        code.text = if (running) receiver.code() else ""
        code.visibility = if (running) View.VISIBLE else View.GONE
        if (!running || url == null) { qr.visibility = View.GONE; return }
        val matrix = qrMatrix(url)
        val n = matrix.size
        val dots = IntArray(n * n) { if (matrix.dark[it]) android.graphics.Color.BLACK else Tv.WHITE }
        // qrMatrix excludes the four-module quiet zone on each side.
        val side = n * (app.dp(208) / (n + 8)).coerceAtLeast(1)
        qr.visibility = View.VISIBLE
        qr.setImageBitmap(Bitmap.createScaledBitmap(Bitmap.createBitmap(dots, n, n, Bitmap.Config.ARGB_8888), side, side, false))
    }
    app.work {
        val receiver = try {
            browser.lanReceive({ app.runOnUiThread { draw() } }) { imported ->
                app.runOnUiThread {
                    if (current != null) {
                        result.text = imported
                        result.visibility = View.VISIBLE
                    }
                }
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            status.text = "无法接收配置，请检查局域网连接后重试"
            throw failure
        }
        current = receiver
        try {
            draw()
            awaitCancellation()
        } finally {
            current = null
            try { receiver.stop() } finally { receiver.close() }
        }
    }
}
