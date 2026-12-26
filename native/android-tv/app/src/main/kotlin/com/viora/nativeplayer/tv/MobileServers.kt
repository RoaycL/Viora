package com.viora.nativeplayer.tv

import android.content.Intent
import android.net.Uri
import android.view.View
import java.lang.ref.WeakReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import uniffi.viora_engine.ServerKind
import uniffi.viora_engine.isLanHost

/** Preserve an existing password only when the account and all destinations are unchanged. */
internal fun ServerDraft.mobileEdit(
    old: ServerDraft?, allowEmpty: Boolean, linesText: String, mergedRoutes: Boolean = false,
): ServerDraft {
    val rows = ServerDraft.split(listOf("" to linesText))
    if (rows.isEmpty()) throw FormException("请填写至少一条服务器线路")
    val protocols = rows.mapNotNull { (_, address) ->
        if ("://" in address) ServerDraft.schemeIn(address) ?: throw FormException("线路只支持 HTTP 或 HTTPS") else null
    }.distinct()
    if (protocols.size > 1) throw FormException("同一台服务器请使用相同协议，检查每条线路的 HTTP 或 HTTPS")
    val secure = protocols.singleOrNull() ?: https
    val addresses = rows.map {
        val endpoint = ServerDraft.withoutScheme(it.second).trimEnd('/')
        if (endpoint.isEmpty() || '?' in endpoint || '#' in endpoint || "://" in endpoint) throw FormException("请填写不带参数的服务器地址")
        mobileUrl((if (secure) "https://" else "http://") + endpoint)
    }
    if (addresses.distinct().size != addresses.size) throw FormException("服务器线路重复，请删除重复地址")
    val changed = old != null && (mergedRoutes || old.kind != kind || old.username != username.trim() ||
        old.https != secure || old.proxied != proxied ||
        old.lines.map { ServerDraft.withoutScheme(it.second).trimEnd('/') }.toSet() != addresses.map { ServerDraft.withoutScheme(it) }.toSet())
    val secret = mobilePassword(old?.password.orEmpty(), password, allowEmpty, changed)
    if (kind == ServerKind.PLEX && username.isBlank() && secret.isEmpty()) throw FormException("请先使用 Plex 授权或输入令牌")
    return copy(lines = rows, https = secure, password = secret)
}

internal fun MobileActivity.editServer(id: String? = null) {
    if (browser.settings.parental().enabled) { toast("请先退出儿童模式"); return }
    page(if (id == null) "添加服务器" else "编辑服务器") { body ->
        val draft = browser.draft(id)
        if (draft.id != id || browser.settings.parental().enabled) {
            toast("服务器已移除或隐藏")
            return@page
        }
        with(MobileForm(this, body)) { edit(draft) }
    }
}

private fun MobileForm.edit(draft: ServerDraft) {
    val editing = draft.id != null
    var provider = draft.kind
    var linking: Job? = null
    var selected: (ServerKind) -> Unit = {}
    if (editing) section(kindName(provider)) else choice("服务器类型", ServerKind.entries.map { it to kindName(it) }, provider) {
        if (provider != it) {
            provider = it
            selected(it)
        }
    }
    val original = draft.id?.let(browser::record)?.lines.orEmpty()
    val mixed = original.map { ServerDraft.schemeIn(it.url) to it.proxied }.distinct().size > 1
    val name = field("名称，可选", draft.name, "我的媒体库")
    val initial = if (mixed) original.map { it.name to it.url } else draft.lines
    val lines = field("服务器地址，每行一条", initial.joinToString("\n") { (n, url) ->
        if (n.isBlank()) url else "$n | $url"
    }, multiple = true)
    val explain = note("")
    val https = toggle("没有填写协议时使用 HTTPS", draft.https)
    val user = field("用户名", draft.username)
    val password = field("密码或令牌", hint = if (editing) "留空沿用当前密码" else "无密码时留空", secret = true)
    val empty = if (editing) toggle("改用空密码", false) else null
    val plex = action("使用 Plex 授权登录", "等待 Plex 授权…") {
        linking = currentCoroutineContext()[Job]
        val button = app.button("打开 plex.tv/link") {
            app.work { app.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://plex.tv/link"))) }
        }
        val code = note("正在申请授权码…")
        body.addView(button)
        try {
            val pin = browser.plexPin()
            code.text = "请在 plex.tv/link 输入授权码  ${pin.code}"
            code.setTextIsSelectable(true)
            code.post { code.requestRectangleOnScreen(android.graphics.Rect(0, 0, code.width, code.height)) }
            repeat(300) {
                delay(2_000)
                val token = browser.plexToken(pin)?.takeIf { it.isNotBlank() } ?: return@repeat
                if (provider != ServerKind.PLEX) return@action
                user.text.clear()
                empty?.isChecked = false
                password.setText(token)
                app.toast("授权成功，请确认 Plex 服务器地址后保存")
                return@action
            }
            throw FormException("Plex 授权码已过期，请重新申请")
        } finally {
            body.removeView(code)
            body.removeView(button)
        }
    }
    selected = { kind ->
        linking?.cancel()
        password.text.clear()
        plex.visibility = if (kind == ServerKind.PLEX) View.VISIBLE else View.GONE
        val port = when (kind) {
            ServerKind.EMBY, ServerKind.JELLYFIN -> "8096"
            ServerKind.PLEX -> "32400"
            ServerKind.FNOS -> "5666"
        }
        lines.hint = "192.168.1.10:$port"
        explain.text = "例如 内网 | 192.168.1.10:$port。支持直接粘贴完整地址。" +
            if (kind == ServerKind.PLEX) " 使用令牌或授权码时用户名留空。" else ""
    }
    selected(provider)
    section("连接选项")
    val agent = field("User-Agent，可选", draft.userAgent, "沿用全局设置")
    val proxy = toggle("通过反向代理连接外网线路", draft.proxied)
    val merge = if (mixed) {
        note("原线路使用不同的协议或代理设置。保存会将协议及代理开关统一应用到全部线路。仅修改单条线路的代理请返回管理页。")
        toggle("确认统一所有线路的设置", false)
    } else null
    val adult = toggle("儿童模式下隐藏此服务器", draft.adult)
    submit(if (editing) "保存并重新连接" else "连接并登录", "正在测试线路并登录…") {
        linking?.cancel()
        if (saved.parental().enabled) throw FormException("请先退出儿童模式")
        if (draft.id != null && browser.draft(draft.id) != draft) throw FormException("服务器配置已变更，请返回后重新编辑")
        if (merge?.isChecked == false) throw FormException("请先确认是否统一所有线路的设置")
        val next = draft.copy(kind = provider, name = name.typed, https = https.isChecked, username = user.typed,
            password = password.typed, userAgent = agent.typed, proxied = proxy.isChecked, adult = adult.isChecked)
            .mobileEdit(draft.takeIf { editing }, empty?.isChecked == true, lines.typed, mixed)
        val record = browser.saveServer(next)
        if (next.password.isNotEmpty() && !browser.hasPassword(record.id)) {
            app.toast("已登录，但系统未能保存密码，重启后可能需要重新登录")
        } else app.toast("已保存「${nameOf(record)}」")
        val engine = browser
        val activity = WeakReference(app)
        if (record.indexEnabled) engine.work.launch {
            try { engine.ensureIndex(record.id) }
            catch (cancelled: CancellationException) { throw cancelled }
            catch (error: Exception) {
                AppLog.write("operation=mobile_index outcome=failed errorCode=${error.javaClass.simpleName}")
                withContext(Dispatchers.Main.immediate) {
                    activity.get()?.takeUnless { it.isDestroyed }?.toast("索引未更新，可在服务器管理页重试")
                }
            }
        }
    }
}

internal fun MobileActivity.manageServer(id: String) {
    if (browser.settings.parental().enabled) { toast("请先退出儿童模式"); return }
    page("管理服务器") { body ->
        val server = browser.visibleServers().find { it.id == id }
        if (server == null || browser.settings.parental().enabled) {
            body.addView(label("服务器已移除或隐藏"))
            return@page
        }
        with(MobileForm(this, body)) {
            section(nameOf(server))
            note(listOf(kindName(server.kind), server.username).filter(String::isNotEmpty).joinToString(" · "))
            entry("编辑服务器", "账号、地址、密码和 R18 标记") { app.editServer(id) }
            action("重新登录", "正在登录…") { browser.signInAgain(id); app.toast("登录成功"); app.refresh() }
            section("线路")
            val items = listOf("" to "自动选择最快线路") + server.lines.map { line ->
                line.id to "${line.name} · ${line.latencyMs?.let { "$it ms" } ?: "未测速"}"
            }
            entry("使用线路", items.label(server.activeLineId.orEmpty())) {
                android.app.AlertDialog.Builder(app).setTitle("选择线路")
                    .setItems(items.map { it.second }.toTypedArray()) { _, i ->
                        app.work { browser.useLine(id, items[i].first.ifEmpty { null }); app.refresh() }
                    }.show()
            }
            for (line in server.lines) {
                val lan = hostOf(line.url)?.let(::isLanHost) == true
                note("${line.name} · ${line.url}" + if (lan) " · 内网直连" else "")
                if (!lan) toggle("${line.name}使用反向代理", line.proxied) {
                    if (it && saved.proxyBase.isEmpty()) throw FormException("请先在接口与网络中填写反向代理地址")
                    browser.setLineProxied(id, line.id, it)
                }
            }
            action("测试全部线路", "正在测速…") {
                val result = browser.probe(id)
                if (result?.lines?.none { it.latencyMs != null } != false) app.toast("未能连通服务器，请检查线路和网络")
                app.refresh()
            }
            section("片库")
            toggle("参与跨服资源聚合", server.aggregate) { browser.setAggregate(id, it) }
            entry(if (server.indexEnabled) "停用索引" else "启用索引", "电影 ${server.movieCount ?: "—"}  ·  剧集 ${server.seriesCount ?: "—"}") {
                fun change() = app.work {
                    try { browser.setIndexed(id, !server.indexEnabled) } finally {
                        if (currentCoroutineContext().isActive && body.isAttachedToWindow) app.refresh()
                    }
                }
                if (server.indexEnabled) confirm("停用本地索引？", "只清除此服务器的本地索引，不删除服务器上的影片。", "停用") { change() }
                else change()
            }
            if (server.indexEnabled) action("重新同步索引", "正在同步片库…") { browser.syncAgain(id); app.refresh() }
            entry("移除服务器", "仅移除本机账号、登录信息和索引") {
                confirm("移除「${nameOf(server)}」？", "媒体服务器上的文件不受影响。", "移除") {
                    app.work { browser.removeServer(id); app.back() }
                }
            }
        }
    }
}
