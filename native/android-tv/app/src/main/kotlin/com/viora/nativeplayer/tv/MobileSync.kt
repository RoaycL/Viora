package com.viora.nativeplayer.tv

import android.graphics.Bitmap
import android.view.Gravity
import android.widget.ImageView
import android.widget.LinearLayout
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.awaitCancellation
import uniffi.viora_engine.LanReceiver
import uniffi.viora_engine.SyncMode
import uniffi.viora_engine.WebDavConfig
import uniffi.viora_engine.isLanHost
import uniffi.viora_engine.lanParseAddress
import uniffi.viora_engine.qrMatrix

internal fun MobileForm.mobileSync() {
    if (saved.parental().enabled) return
    val runner = browser.webDavSync
    val config = browser.webDav()
    section("WebDAV")
    open("连接设置", hostOf(config.url) ?: "未配置") {
        val current = browser.webDav()
        val url = field("WebDAV 地址", current.url, "https://dav.example.com/dav/")
        val user = field("用户名", current.username)
        val password = field("应用密码", hint = if (current.password.isNotEmpty()) "留空沿用当前密码" else "", secret = true)
        val clear = if (current.password.isNotEmpty()) toggle("改用空密码", false) else null
        val path = field("文件路径", current.path)
        val phrase = field("加密口令，可选", current.passphrase, secret = true)
        note("同步文件包含服务器密码和密钥。建议所有设备填写相同的加密口令。")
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
        entry(if (runner.enabled) "暂停 WebDAV 同步" else "启用 WebDAV 同步") {
            runner.enabled = !runner.enabled
            app.refresh()
        }
        if (runner.enabled) {
            val status = note("")
            val changed: () -> Unit = {
                app.runOnUiThread {
                    val state = runner.state
                    status.text = if (state.running) "正在同步…" else state.message ?: "已启用同步"
                }
            }
            app.work {
                runner.listeners.add(changed)
                try { changed(); awaitCancellation() } finally { runner.listeners.remove(changed) }
            }
            action("立即合并同步", "正在同步…") { app.toast(runner.sync()); app.refresh() }
            fun overwrite(label: String, mode: SyncMode) = entry(label) {
                confirm("$label？", "这会替换目标设备或云端的现有配置。", "确认覆盖") {
                    app.work { app.toast(runner.sync(mode)); app.refresh() }
                }
            }
            overwrite("用本机配置覆盖云端", SyncMode.UPLOAD)
            overwrite("用云端配置覆盖本机", SyncMode.DOWNLOAD)
        }
    }
    section("局域网")
    note("配置中含服务器账号、密码和密钥。局域网传输未加密，请仅在可信的家庭网络使用。")
    open("发送到电视或电脑", "在目标设备打开「接收配置」") { send() }
    open("接收配置", "显示配对码和二维码，离开此页停止接收") { receive() }
}

private fun MobileForm.send() {
    val address = field("接收端地址", hint = "192.168.1.20:8090")
    val pin = field("接收端显示的配对码", pin = true)
    action("发送配置") {
        val target = lanParseAddress(address.typed) ?: throw FormException("请填写接收端地址")
        if (hostOf("http://$target")?.let(::isLanHost) != true) throw FormException("请使用接收端显示的局域网 IP 地址")
        val code = mobilePin(pin.typed)
        confirm("发送到 $target？", "会通过局域网发送服务器配置、密码和密钥，请确认这是你的设备。", "发送") {
            app.work {
                val result = browser.lanSend(target, code)
                app.toast(result.ifBlank { "已发送" })
                app.back()
            }
        }
    }
    section("发现设备")
    val targets = LinearLayout(app).apply { orientation = LinearLayout.VERTICAL }
    action("查找附近设备", "正在查找…") {
        targets.removeAllViews()
        val found = browser.lanDiscover()
        if (found.isEmpty()) app.toast("没有发现接收端，可手动输入上方地址")
        for (device in found) {
            val target = "${device.host}:${device.port}"
            targets.addView(app.row(device.name, target) { address.setText(target); pin.requestFocus() })
        }
    }
    body.addView(targets)
}

private fun MobileForm.receive() {
    val status = note("正在开启接收…")
    val code = app.label("", 36, Tv.ACCENT, true).apply { gravity = Gravity.CENTER; letterSpacing = 0.16f }
    body.addView(code)
    val qr = ImageView(app).apply { contentDescription = "接收配置二维码" }
    body.addView(qr, LinearLayout.LayoutParams(app.dp(208), app.dp(208)).apply { gravity = Gravity.CENTER_HORIZONTAL })
    val result = note("")
    note("仅在可信网络使用。请在发送设备输入上方配对码。关闭页面或闲置 5 分钟后停止接收。")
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
        if (!running || url == null) { qr.setImageDrawable(null); return }
        val matrix = qrMatrix(url)
        val n = matrix.size
        val dots = IntArray(n * n) { if (matrix.dark[it]) android.graphics.Color.BLACK else Tv.WHITE }
        // qrMatrix excludes the four-module quiet zone on each side.
        val side = n * (app.dp(208) / (n + 8)).coerceAtLeast(1)
        qr.setBackgroundColor(Tv.WHITE)
        qr.scaleType = ImageView.ScaleType.CENTER
        qr.setImageBitmap(Bitmap.createScaledBitmap(Bitmap.createBitmap(dots, n, n, Bitmap.Config.ARGB_8888), side, side, false))
    }
    app.work {
        val receiver = try {
            browser.lanReceive({ app.runOnUiThread { draw() } }) { imported ->
                app.runOnUiThread { if (current != null) result.text = imported }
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
