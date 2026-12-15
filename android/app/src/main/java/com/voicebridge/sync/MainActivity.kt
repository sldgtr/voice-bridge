package com.voicebridge.sync

import android.app.Activity
import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.Editable
import android.text.TextWatcher
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.inputmethod.EditorInfo
import androidx.core.content.FileProvider
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import android.provider.Settings.Secure
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.io.File
import java.util.concurrent.Executors

class MainActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private lateinit var shareCode: EditText
    private lateinit var serverUrl: EditText
    private lateinit var tokenInput: EditText
    private lateinit var targetsInput: EditText
    private lateinit var serviceStatus: TextView
    private lateinit var lastSync: TextView
    private lateinit var wechatSwitch: Switch
    private lateinit var qqSwitch: Switch
    private lateinit var updateStatus: TextView
    private lateinit var installUpdateButton: Button
    private lateinit var backfillPagesInput: EditText
    private lateinit var backfillButton: Button
    private lateinit var backfillStatus: TextView
    private val statusHandler = Handler(Looper.getMainLooper())
    private val statusRefresh = object : Runnable {
        override fun run() {
            if (::backfillStatus.isInitialized) refreshBackfillStatus()
            statusHandler.postDelayed(this, 700)
        }
    }
    private var remoteUpdate: AppUpdate? = null
    private var downloadedApk: File? = null
    private var updateCheckRunning = false
    private var parsingShare = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.statusBarColor = Color.rgb(12, 18, 24)
        window.navigationBarColor = Color.rgb(12, 18, 24)
        window.decorView.systemUiVisibility = 0

        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val scroll = ScrollView(this).apply { setBackgroundColor(BG) }
        val page = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(22), dp(24), dp(22), dp(32))
        }
        scroll.addView(page)
        setContentView(scroll)

        page.addView(label("VOICEBRIDGE", 12, MINT, true))
        page.addView(label("聊天记忆同步", 28, TEXT, true, top = 5))
        page.addView(label("只读取你选定联系人当前打开的微信或 QQ 对话。", 14, MUTED, top = 7, bottom = 20))

        val connection = card(page, "连接服务端", "连接码自动解析；也可直接填 HTTP(S) 地址和 Token。")
        shareCode = input(connection, "VoiceBridge 连接码（vb1://…）", "粘贴电脑端分享码", single = true).apply {
            setText(prefs.getString(KEY_SHARE, ""))
            addTextChangedListener(object : TextWatcher {
                override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
                override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {
                    if (parsingShare || !s.toString().trim().startsWith("vb1://", true)) return
                    runCatching { SyncCore.parseShareCode(s.toString()) }.onSuccess { info ->
                        parsingShare = true
                        serverUrl.setText(info.serverBaseUrl)
                        tokenInput.setText(info.token)
                        parsingShare = false
                    }
                }
                override fun afterTextChanged(s: Editable?) = Unit
            })
        }
        serverUrl = input(connection, "服务器 HTTP URL", "http://192.168.1.8:18100 或 https://…", single = true).apply { setText(prefs.getString(KEY_SERVER, "")) }
        tokenInput = input(connection, "Token", "连接码会自动填入", single = true, password = true).apply { setText(prefs.getString(KEY_TOKEN, "")) }
        actionButton(connection, "保存连接设置", primary = true) { saveSettings() }

        val updateCard = card(page, "应用自动更新", "当前版本 ${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})")
        updateStatus = label("尚未检查更新", 13, MUTED)
        updateCard.addView(updateStatus)
        actionButton(updateCard, "检查更新", primary = false) { checkForUpdate(silent = false) }
        installUpdateButton = button("下载并安装", true) { downloadAndInstall() }.apply { visibility = View.GONE }
        updateCard.addView(installUpdateButton, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(46)).apply { topMargin = dp(9) })

        val contactCard = card(page, "同步范围", "标题必须匹配下面的联系人名或别名；群聊与其他会话会直接跳过。")
        targetsInput = input(contactCard, "目标联系人匹配名（逗号分隔）", "例如：Alice, Bob", single = false).apply { setText(prefs.getString(KEY_TARGETS, "")) }
        actionButton(contactCard, "从电脑拉取联系人", primary = false) { saveSettings(); fetchContacts() }

        val apps = card(page, "监听应用", "只在所选应用位于前台时读取可见聊天文本。")
        wechatSwitch = switchRow(apps, "监听微信", "com.tencent.mm", prefs.getBoolean(KEY_WECHAT, true)) { checked -> prefs.edit().putBoolean(KEY_WECHAT, checked).apply() }
        qqSwitch = switchRow(apps, "监听 QQ", "com.tencent.mobileqq", prefs.getBoolean(KEY_QQ, false)) { checked -> prefs.edit().putBoolean(KEY_QQ, checked).apply() }

        val backfill = card(page, "回溯抓取历史", "先武装任务，再切换到目标联系人的微信或 QQ 单聊；群聊与非目标会话会停止任务。")
        backfillPagesInput = input(backfill, "最多滑动页数", "默认 15 页", single = true).apply {
            inputType = android.text.InputType.TYPE_CLASS_NUMBER
            setText(prefs.getInt(KEY_BACKFILL_MAX_PAGES, 15).toString())
        }
        backfillButton = button("开始回溯抓取", true) { toggleBackfill() }
        backfill.addView(backfillButton, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(46)).apply { topMargin = dp(9) })
        backfillStatus = label(prefs.getString(KEY_BACKFILL_STATUS, "尚未启动" ) ?: "尚未启动", 13, MUTED, top = 10)
        backfill.addView(backfillStatus)

        val status = card(page, "状态", "连接检测仅检查 VoiceBridge Copilot API 与鉴权。")
        serviceStatus = label("无障碍服务：检查中", 14, TEXT, top = 2)
        status.addView(serviceStatus)
        val buttons = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
        buttons.addView(button("打开无障碍设置") { startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS)) }, weight = 1f)
        buttons.addView(button("测试连接", true) { saveSettings(); testConnection() }, weight = 1f, left = 8)
        status.addView(buttons)
        lastSync = label("最近同步：${prefs.getString(KEY_LAST_SYNC, "暂无")}", 13, MUTED, top = 14)
        status.addView(lastSync)

        page.addView(label("消息正文会经本机网络发送到你配置的 VoiceBridge 服务端。聊天内容属于敏感数据，请只连接你信任的服务器。", 12, MUTED, top = 18))
        if (prefs.getString(KEY_SERVER, "").orEmpty().isNotBlank() && prefs.getString(KEY_TOKEN, "").orEmpty().isNotBlank()) checkForUpdate(silent = true)
    }

    override fun onResume() {
        super.onResume()
        if (!::serviceStatus.isInitialized) return
        val enabled = isAccessibilityEnabled()
        serviceStatus.text = if (enabled) "无障碍服务：已开启" else "无障碍服务：未开启"
        serviceStatus.setTextColor(if (enabled) MINT else AMBER)
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        lastSync.text = "最近同步：${prefs.getString(KEY_LAST_SYNC, "暂无")}"
        refreshBackfillStatus()
        statusHandler.removeCallbacks(statusRefresh)
        statusHandler.post(statusRefresh)
        if (android.os.Build.VERSION.SDK_INT < 26 || packageManager.canRequestPackageInstalls()) {
            downloadedApk?.takeIf(File::isFile)?.let { downloadedApk = null; installApk(it) }
        }
    }

    override fun onPause() {
        statusHandler.removeCallbacks(statusRefresh)
        super.onPause()
    }

    private fun toggleBackfill() {
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        if (prefs.getBoolean(KEY_BACKFILL_ARMED, false)) {
            prefs.edit().putBoolean(KEY_BACKFILL_ARMED, false).putString(KEY_BACKFILL_STATUS, "已手动停止").apply()
            refreshBackfillStatus()
            return
        }
        val targets = SyncCore.parseTargets(targetsInput.text.toString())
        if (targets.isEmpty()) { toast("请先设置目标联系人匹配名"); return }
        val maxPages = backfillPagesInput.text.toString().toIntOrNull()
        if (maxPages == null || maxPages !in 1..100) { toast("页数请填写 1 到 100 的整数"); return }
        if (prefs.getString(KEY_SERVER, "").orEmpty().isBlank() || prefs.getString(KEY_TOKEN, "").orEmpty().isBlank()) {
            if (!saveSettings()) return
        } else {
            prefs.edit().putString(KEY_TARGETS, targetsInput.text.toString().trim()).apply()
        }
        prefs.edit()
            .putInt(KEY_BACKFILL_MAX_PAGES, maxPages)
            .putBoolean(KEY_BACKFILL_ARMED, true)
            .putString(KEY_BACKFILL_STATUS, "已武装 · 等待切换到目标联系人单聊")
            .apply()
        refreshBackfillStatus()
        toast("回溯任务已武装；切换到目标联系人单聊后开始抓取")
    }

    private fun refreshBackfillStatus() {
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val armed = prefs.getBoolean(KEY_BACKFILL_ARMED, false)
        backfillStatus.text = prefs.getString(KEY_BACKFILL_STATUS, "尚未启动") ?: "尚未启动"
        backfillStatus.setTextColor(if (armed) MINT else MUTED)
        backfillButton.text = if (armed) "停止抓取" else "开始回溯抓取"
        backfillButton.background = android.graphics.drawable.GradientDrawable().apply {
            setColor(if (armed) AMBER else MINT); cornerRadius = dp(12).toFloat()
        }
        backfillButton.setTextColor(Color.rgb(8, 25, 28))
    }

    private fun saveSettings(): Boolean {
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val code = shareCode.text.toString().trim()
        var base = serverUrl.text.toString().trim()
        var token = tokenInput.text.toString().trim()
        if (code.startsWith("vb1://", true)) {
            val parsed = runCatching { SyncCore.parseShareCode(code) }.getOrElse { toast(it.message ?: "连接码无效"); return false }
            base = parsed.serverBaseUrl
            token = parsed.token
            serverUrl.setText(base)
            tokenInput.setText(token)
        }
        if (base.isBlank() || token.isBlank()) { toast("请先填写连接码，或填写服务器地址和 Token"); return false }
        base = runCatching { SyncCore.normalizeBaseUrl(base) }.getOrElse { toast(it.message ?: "服务器地址无效"); return false }
        prefs.edit()
            .putString(KEY_SHARE, code)
            .putString(KEY_SERVER, base)
            .putString(KEY_TOKEN, token)
            .putString(KEY_TARGETS, targetsInput.text.toString().trim())
            .apply()
        toast("设置已保存")
        return true
    }

    private fun fetchContacts() {
        val (base, token) = credentials() ?: return
        setBusy(true, "正在读取联系人…")
        io.execute {
            val result = runCatching {
                val response = request(base, token, "/api/v1/memory/contacts")
                val list = response.optJSONArray("contacts") ?: error("服务端没有返回 contacts")
                val names = mutableListOf<String>()
                for (i in 0 until list.length()) {
                    val item = list.optJSONObject(i) ?: continue
                    val name = item.optString("name").trim()
                    if (name.isBlank()) continue
                    names += name
                    val aliases = item.opt("aliases_json")
                    val aliasList = when (aliases) {
                        is org.json.JSONArray -> aliases
                        is String -> runCatching { org.json.JSONArray(aliases) }.getOrNull()
                        else -> null
                    }
                    if (aliasList != null) for (j in 0 until aliasList.length()) aliasList.optString(j).trim().takeIf(String::isNotBlank)?.let(names::add)
                }
                names.distinctBy { it.lowercase() }.joinToString(", ")
            }
            runOnUiThread {
                setBusy(false)
                result.onSuccess { names ->
                    targetsInput.setText(names)
                    getSharedPreferences(PREFS, MODE_PRIVATE).edit().putString(KEY_TARGETS, names).apply()
                    toast(if (names.isBlank()) "服务端没有联系人" else "已导入联系人和别名")
                }.onFailure { toast("拉取失败：${it.message ?: "连接错误"}") }
            }
        }
    }

    private fun testConnection() {
        val (base, token) = credentials() ?: return
        setBusy(true, "正在检查 Copilot 服务…")
        io.execute {
            val result = runCatching { request(base, token, "/api/v1/copilot/status") }
            runOnUiThread {
                setBusy(false)
                result.onSuccess { data ->
                    val ready = data.optBoolean("memory_db_ready", false)
                    toast(if (ready) "连接成功 · 记忆库就绪" else "连接成功 · 记忆库尚未就绪")
                }.onFailure { toast("连接失败：${it.message ?: "请求错误"}") }
            }
        }
    }

    private fun checkForUpdate(silent: Boolean) {
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val base = prefs.getString(KEY_SERVER, "").orEmpty()
        val token = prefs.getString(KEY_TOKEN, "").orEmpty()
        if (base.isBlank() || token.isBlank() || updateCheckRunning) return
        updateCheckRunning = true
        updateStatus.text = "正在检查更新…"
        io.execute {
            val result = runCatching { UpdateClient.checkUpdate(SyncCore.normalizeBaseUrl(base), token) }
            runOnUiThread {
                updateCheckRunning = false
                result.onSuccess { update ->
                    remoteUpdate = update
                    val newer = update.available && isNewerVersion(update.versionCode, BuildConfig.VERSION_CODE.toLong())
                    installUpdateButton.visibility = if (newer) View.VISIBLE else View.GONE
                    installUpdateButton.text = if (newer) "下载并安装 v${update.versionName}" else "下载并安装"
                    updateStatus.text = when {
                        !update.available -> "服务器尚未发布 Android 安装包。"
                        newer -> "发现新版本 ${update.versionName} (${update.versionCode})\n${update.changelog}\n${formatBytes(update.sizeBytes)}"
                        else -> "已是最新版本。服务器版本：${update.versionName} (${update.versionCode})"
                    }
                    updateStatus.setTextColor(if (newer) MINT else MUTED)
                }.onFailure { if (!silent) updateStatus.text = "检查失败：${it.message ?: "连接错误"}" }
            }
        }
    }

    private fun downloadAndInstall() {
        val update = remoteUpdate ?: return
        if (!update.available || !isNewerVersion(update.versionCode, BuildConfig.VERSION_CODE.toLong())) return
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val base = runCatching { SyncCore.normalizeBaseUrl(prefs.getString(KEY_SERVER, "").orEmpty()) }.getOrNull() ?: return
        val token = prefs.getString(KEY_TOKEN, "").orEmpty()
        val apk = File(cacheDir, "updates/VoiceBridgeSync.apk")
        installUpdateButton.isEnabled = false
        io.execute {
            val result = runCatching {
                UpdateClient.downloadApk(base, token, apk, update.sha256) { received, total ->
                    runOnUiThread { updateStatus.text = "下载中：${formatBytes(received)} / ${if (total >= 0) formatBytes(total) else "未知"}" }
                }
                apk
            }
            runOnUiThread {
                installUpdateButton.isEnabled = true
                result.onSuccess { downloadedApk = it; installApk(it) }
                    .onFailure { updateStatus.text = "下载失败：${it.message ?: "网络错误"}" }
            }
        }
    }

    private fun installApk(apk: File) {
        if (android.os.Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
            downloadedApk = apk
            startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES).apply {
                data = android.net.Uri.parse("package:$packageName")
            })
            toast("请允许 VoiceBridge Sync 安装未知应用，然后返回继续安装")
            return
        }
        val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", apk)
        startActivity(Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        })
    }

    private fun formatBytes(bytes: Long): String = when {
        bytes >= 1024L * 1024L -> "%.1f MB".format(bytes / (1024.0 * 1024.0))
        bytes >= 1024L -> "%.0f KB".format(bytes / 1024.0)
        else -> "$bytes B"
    }

    private fun credentials(): Pair<String, String>? {
        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        val base = runCatching { SyncCore.normalizeBaseUrl(prefs.getString(KEY_SERVER, "").orEmpty()) }.getOrElse { toast("请先保存有效的服务器地址和 Token"); return null }
        val token = prefs.getString(KEY_TOKEN, "").orEmpty()
        if (token.isBlank()) { toast("请先保存有效的服务器地址和 Token"); return null }
        return base to token
    }

    private fun request(base: String, token: String, path: String): JSONObject {
        val connection = URL(SyncCore.normalizeBaseUrl(base) + path).openConnection() as HttpURLConnection
        try {
            connection.requestMethod = "GET"
            connection.connectTimeout = 8000
            connection.readTimeout = 10000
            connection.setRequestProperty("Authorization", "Bearer $token")
            connection.setRequestProperty("Accept", "application/json")
            val code = connection.responseCode
            val stream = if (code in 200..299) connection.inputStream else connection.errorStream
            val body = stream?.bufferedReader()?.use { it.readText() }.orEmpty()
            if (code !in 200..299) error("HTTP $code ${runCatching { JSONObject(body).optString("detail") }.getOrDefault("")}".trim())
            return JSONObject(body)
        } finally { connection.disconnect() }
    }

    private fun setBusy(busy: Boolean, title: String = "") {
        serviceStatus.text = if (busy) title else if (isAccessibilityEnabled()) "无障碍服务：已开启" else "无障碍服务：未开启"
        serviceStatus.setTextColor(if (busy) MUTED else if (isAccessibilityEnabled()) MINT else AMBER)
    }

    private fun isAccessibilityEnabled(): Boolean {
        val expected = "$packageName/${ChatSyncAccessibilityService::class.java.name}"
        val enabled = Secure.getString(contentResolver, Secure.ENABLED_ACCESSIBILITY_SERVICES).orEmpty()
        return enabled.split(':').any { it.equals(expected, ignoreCase = true) }
    }

    private fun card(parent: LinearLayout, title: String, subtitle: String): LinearLayout {
        val box = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16), dp(16), dp(16), dp(16))
            background = android.graphics.drawable.GradientDrawable().apply { setColor(CARD); cornerRadius = dp(18).toFloat(); setStroke(dp(1), BORDER) }
        }
        val lp = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { bottomMargin = dp(14) }
        parent.addView(box, lp)
        box.addView(label(title, 17, TEXT, true))
        box.addView(label(subtitle, 12, MUTED, top = 5, bottom = 11))
        return box
    }

    private fun input(parent: LinearLayout, title: String, hint: String, single: Boolean, password: Boolean = false): EditText {
        parent.addView(label(title, 12, MUTED, top = 7, bottom = 6))
        val field = EditText(this).apply {
            setTextColor(TEXT); setHintTextColor(MUTED); this.hint = hint; textSize = 14f
            setPadding(dp(12), dp(8), dp(12), dp(8))
            background = android.graphics.drawable.GradientDrawable().apply { setColor(INPUT); cornerRadius = dp(10).toFloat(); setStroke(dp(1), BORDER) }
            minHeight = dp(if (single) 48 else 76)
            isSingleLine = single
            if (!single) { minLines = 2; gravity = Gravity.TOP or Gravity.START }
            inputType = if (password) android.text.InputType.TYPE_CLASS_TEXT or android.text.InputType.TYPE_TEXT_VARIATION_PASSWORD else android.text.InputType.TYPE_CLASS_TEXT or if (single) android.text.InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS else android.text.InputType.TYPE_TEXT_FLAG_MULTI_LINE
            imeOptions = if (single) EditorInfo.IME_ACTION_NEXT else EditorInfo.IME_ACTION_NONE
        }
        parent.addView(field, LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT).apply { bottomMargin = dp(3) })
        return field
    }

    private fun switchRow(parent: LinearLayout, title: String, detail: String, checked: Boolean, onChanged: (Boolean) -> Unit): Switch {
        val control = Switch(this).apply { text = "$title  ·  $detail"; textSize = 14f; setTextColor(TEXT); isChecked = checked; setPadding(0, dp(6), 0, dp(6)); setOnCheckedChangeListener { _, value -> onChanged(value) } }
        parent.addView(control)
        return control
    }

    private fun actionButton(parent: LinearLayout, text: String, primary: Boolean, action: () -> Unit) {
        parent.addView(button(text, primary, action), LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(46)).apply { topMargin = dp(9) })
    }

    private fun button(text: String, primary: Boolean = false, action: () -> Unit): Button = Button(this).apply {
        this.text = text; textSize = 13f; isAllCaps = false; setTextColor(if (primary) Color.rgb(8, 25, 28) else TEXT)
        background = android.graphics.drawable.GradientDrawable().apply { setColor(if (primary) MINT else INPUT); cornerRadius = dp(12).toFloat(); if (!primary) setStroke(dp(1), BORDER) }
        setOnClickListener { action() }
    }

    private fun LinearLayout.addView(view: View, weight: Float, left: Int = 0) {
        addView(view, LinearLayout.LayoutParams(0, dp(46), weight).apply { marginStart = dp(left) })
    }

    private fun label(text: String, size: Int, color: Int, bold: Boolean = false, top: Int = 0, bottom: Int = 0) = TextView(this).apply {
        this.text = text; textSize = size.toFloat(); setTextColor(color)
        if (bold) setTypeface(typeface, android.graphics.Typeface.BOLD)
        setPadding(0, dp(top), 0, dp(bottom))
    }

    private fun toast(message: String) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()
    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    companion object {
        const val PREFS = "voicebridge_sync"
        const val KEY_SHARE = "share_code"
        const val KEY_SERVER = "server_base_url"
        const val KEY_TOKEN = "server_token"
        const val KEY_TARGETS = "target_contacts"
        const val KEY_WECHAT = "listen_wechat"
        const val KEY_QQ = "listen_qq"
        const val KEY_LAST_SYNC = "last_sync"
        const val KEY_BACKFILL_ARMED = "backfill_armed"
        const val KEY_BACKFILL_MAX_PAGES = "backfill_max_pages"
        const val KEY_BACKFILL_STATUS = "backfill_status"
        private val BG = Color.rgb(12, 18, 24)
        private val CARD = Color.rgb(21, 30, 39)
        private val INPUT = Color.rgb(13, 20, 27)
        private val BORDER = Color.rgb(43, 58, 70)
        private val TEXT = Color.rgb(235, 242, 245)
        private val MUTED = Color.rgb(145, 162, 174)
        private val MINT = Color.rgb(115, 224, 193)
        private val AMBER = Color.rgb(244, 187, 105)
    }
}
