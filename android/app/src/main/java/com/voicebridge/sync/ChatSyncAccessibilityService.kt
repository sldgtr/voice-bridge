package com.voicebridge.sync

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.graphics.Path
import android.graphics.Rect
import android.os.Handler
import android.os.Looper
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import kotlin.random.Random

class ChatSyncAccessibilityService : AccessibilityService() {
    private val handler = Handler(Looper.getMainLooper())
    private val seen = SyncCore.LruSet(300)
    private val inFlight = mutableSetOf<String>()
    @Volatile private var activePackage = ""
    private var backfillProgress = BackfillProgress()
    private var backfillContact: String? = null
    private var backfillBusy = false
    private val flush = Runnable { scanAndSync() }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) {
        event ?: return
        val pkg = event.packageName?.toString() ?: return
        val prefs = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        if (prefs.getBoolean(MainActivity.KEY_BACKFILL_ARMED, false)) {
            if (pkg == packageName && backfillContact == null) return
            if ((pkg != PKG_WECHAT && pkg != PKG_QQ) || !isPackageEnabled(pkg, prefs)) {
                stopBackfill("已停止：已离开微信/QQ或监听已关闭")
                return
            }
            activePackage = pkg
            if (event.eventType == AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED ||
                event.eventType == AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED) {
                handler.removeCallbacks(flush)
                handler.postDelayed({ validateBackfillWindow() }, 180)
            }
            return
        }
        if (pkg != PKG_WECHAT && pkg != PKG_QQ) return
        activePackage = pkg
        if (!isPackageEnabled(pkg, prefs)) return
        if (event.eventType != AccessibilityEvent.TYPE_WINDOW_CONTENT_CHANGED &&
            event.eventType != AccessibilityEvent.TYPE_WINDOW_STATE_CHANGED) return
        handler.removeCallbacks(flush)
        handler.postDelayed(flush, 1500)
    }

    override fun onInterrupt() {
        handler.removeCallbacks(flush)
        if (getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE).getBoolean(MainActivity.KEY_BACKFILL_ARMED, false)) {
            stopBackfill("已停止：无障碍服务被中断")
        }
    }

    override fun onDestroy() { handler.removeCallbacks(flush); super.onDestroy() }

    private fun isPackageEnabled(pkg: String, prefs: android.content.SharedPreferences): Boolean = when (pkg) {
        PKG_WECHAT -> prefs.getBoolean(MainActivity.KEY_WECHAT, true)
        PKG_QQ -> prefs.getBoolean(MainActivity.KEY_QQ, false)
        else -> false
    }

    private fun validateBackfillWindow() {
        if (!isArmed()) return
        val snapshot = inspectCurrentChat(extractMessages = false) ?: run {
            stopBackfill("已停止：当前窗口不是可识别的单聊")
            return
        }
        if (snapshot.pkg != activePackage || !SyncCore.isEligibleBackfillTitle(snapshot.title, configuredTargets())) {
            stopBackfill("已停止：已离开目标联系人单聊")
            return
        }
        val contact = SyncCore.matchContactTitle(snapshot.title, configuredTargets()) ?: run {
            stopBackfill("已停止：当前标题不匹配目标联系人")
            return
        }
        if (backfillContact == null) {
            backfillContact = contact
            backfillProgress = BackfillProgress()
            setBackfillStatus("已锁定 $contact，准备回溯…")
            performBackfillGesture()
        } else if (contact != backfillContact) {
            stopBackfill("已停止：联系人已切换")
        }
    }

    private fun performBackfillGesture() {
        if (!isArmed() || backfillBusy) return
        val snapshot = inspectCurrentChat(extractMessages = false)
        val targets = configuredTargets()
        val contact = snapshot?.let { SyncCore.matchContactTitle(it.title, targets) }
        if (snapshot == null || snapshot.pkg != activePackage || contact == null ||
            !SyncCore.isEligibleBackfillTitle(snapshot.title, targets) || contact != backfillContact) {
            stopBackfill("已停止：目标单聊已离开")
            return
        }
        val metrics = resources.displayMetrics
        val path = Path().apply {
            moveTo(metrics.widthPixels * 0.5f, metrics.heightPixels * 0.32f)
            lineTo(metrics.widthPixels * 0.5f, metrics.heightPixels * 0.74f)
        }
        val gesture = GestureDescription.Builder()
            .addStroke(GestureDescription.StrokeDescription(path, 0, 320))
            .build()
        backfillBusy = true
        setBackfillStatus("$contact · 第 ${backfillProgress.pages + 1} 页：正在向上读取…")
        val dispatched = dispatchGesture(gesture, object : GestureResultCallback() {
            override fun onCompleted(gestureDescription: GestureDescription?) {
                handler.postDelayed({ uploadBackfillPage(contact, snapshot.pkg) }, Random.nextLong(800, 1401))
            }

            override fun onCancelled(gestureDescription: GestureDescription?) {
                backfillBusy = false
                stopBackfill("已停止：滑动手势被系统取消")
            }
        }, handler)
        if (!dispatched) {
            backfillBusy = false
            stopBackfill("已停止：系统未接受滑动手势")
        }
    }

    private fun uploadBackfillPage(contact: String, pkg: String) {
        if (!isArmed()) { backfillBusy = false; return }
        val snapshot = inspectCurrentChat()
        val titleMatch = snapshot?.let { SyncCore.matchContactTitle(it.title, configuredTargets()) }
        if (snapshot == null || snapshot.pkg != pkg || titleMatch != contact ||
            !SyncCore.isEligibleBackfillTitle(snapshot.title, configuredTargets())) {
            backfillBusy = false
            stopBackfill("已停止：滑动后已离开目标单聊")
            return
        }
        val batch = snapshot.messages
        val prefs = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        val base = prefs.getString(MainActivity.KEY_SERVER, "").orEmpty()
        val token = prefs.getString(MainActivity.KEY_TOKEN, "").orEmpty()
        if (base.isBlank() || token.isBlank()) {
            backfillBusy = false
            stopBackfill("已停止：服务器连接设置不完整")
            return
        }
        Thread({
            val inserted = if (batch.isEmpty()) 0 else postMessages(base, token, contact, pkg, batch)
            handler.post {
                backfillBusy = false
                if (!isArmed()) return@post
                if (inserted == null) {
                    stopBackfill("已停止：服务器上传失败，请检查连接后重试")
                    return@post
                }
                val (next, reason) = SyncCore.recordBackfillPage(
                    backfillProgress,
                    inserted,
                    prefs.getInt(MainActivity.KEY_BACKFILL_MAX_PAGES, 15)
                )
                backfillProgress = next
                when (reason) {
                    BackfillStopReason.REACHED_TOP -> stopBackfill("回溯完成：连续两页没有新消息，已到历史顶部")
                    BackfillStopReason.MAX_PAGES -> stopBackfill("回溯完成：已处理 ${next.pages} 页")
                    BackfillStopReason.NONE -> {
                        setBackfillStatus("$contact · 已处理 ${next.pages} 页 · 新增 $inserted 条，继续…")
                        handler.postDelayed({ performBackfillGesture() }, 250)
                    }
                }
            }
        }, "VoiceBridgeSync-backfill").start()
    }

    private fun inspectCurrentChat(extractMessages: Boolean = true): ChatSnapshot? {
        val sourcePackage = activePackage
        if (sourcePackage != PKG_WECHAT && sourcePackage != PKG_QQ) return null
        val prefs = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        if (!isPackageEnabled(sourcePackage, prefs)) return null
        val root = rootInActiveWindow ?: return null
        val nodes = mutableListOf<AccessibilityNodeInfo>()
        try {
            if (root.packageName?.toString() != sourcePackage) return null
            val metrics = resources.displayMetrics
            collect(root, nodes)
            val title = nodes.firstNotNullOfOrNull { node ->
                if (node.isEditable || !node.isVisibleToUser) return@firstNotNullOfOrNull null
                if (node.className?.toString()?.endsWith("TextView") != true) return@firstNotNullOfOrNull null
                val text = (node.text ?: node.contentDescription)?.toString()?.trim().orEmpty()
                val bounds = Rect().also(node::getBoundsInScreen)
                text.takeIf { it.isNotEmpty() && bounds.top < metrics.heightPixels * 0.16f && bounds.width() > 0 }
            } ?: return null
            val matched = if (SyncCore.isGroupTitle(title)) null else SyncCore.matchContactTitle(title, configuredTargets())
            if (matched == null || SyncCore.isGroupTitle(title)) return ChatSnapshot(sourcePackage, title, matched, emptyList())
            if (!extractMessages) return ChatSnapshot(sourcePackage, title, matched, emptyList())
            val batch = nodes.mapNotNull { node ->
                if (node.isEditable || !node.isVisibleToUser) return@mapNotNull null
                val text = node.text?.toString()?.trim().orEmpty()
                if (text.isEmpty() || shouldIgnore(text)) return@mapNotNull null
                val bounds = Rect().also(node::getBoundsInScreen)
                val centerY = bounds.centerY()
                if (centerY <= metrics.heightPixels * 0.14f || centerY >= metrics.heightPixels * 0.85f) return@mapNotNull null
                val direction = SyncCore.direction(bounds.centerX(), metrics.widthPixels)
                if (direction == BubbleDirection.IGNORE) return@mapNotNull null
                val wireDirection = if (direction == BubbleDirection.INCOMING) "incoming" else "outgoing"
                val hash = SyncCore.messageHash(title, wireDirection, text)
                synchronized(inFlight) {
                    if (seen.contains(hash) || !inFlight.add(hash)) null else CapturedMessage(hash, wireDirection, text)
                }
            }.distinctBy { it.hash }.take(100)
            return ChatSnapshot(sourcePackage, title, matched, batch)
        } finally {
            nodes.forEach { runCatching { it.recycle() } }
            root.recycle()
        }
    }

    private fun scanAndSync() {
        val prefs = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        val base = prefs.getString(MainActivity.KEY_SERVER, "").orEmpty()
        val token = prefs.getString(MainActivity.KEY_TOKEN, "").orEmpty()
        if (base.isBlank() || token.isBlank()) return
        val snapshot = inspectCurrentChat() ?: return
        val contact = snapshot.contact ?: return
        if (snapshot.messages.isNotEmpty()) Thread({ postMessages(base, token, contact, snapshot.pkg, snapshot.messages) }, "VoiceBridgeSync-post").start()
    }

    private fun configuredTargets(): List<String> = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        .getString(MainActivity.KEY_TARGETS, "").orEmpty().let(SyncCore::parseTargets)

    private fun isArmed(): Boolean = getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE)
        .getBoolean(MainActivity.KEY_BACKFILL_ARMED, false)

    private fun setBackfillStatus(value: String) {
        getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE).edit().putString(MainActivity.KEY_BACKFILL_STATUS, value).apply()
    }

    private fun stopBackfill(reason: String) {
        handler.removeCallbacks(flush)
        backfillBusy = false
        backfillContact = null
        backfillProgress = BackfillProgress(stopped = true)
        getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE).edit()
            .putBoolean(MainActivity.KEY_BACKFILL_ARMED, false)
            .putString(MainActivity.KEY_BACKFILL_STATUS, reason)
            .apply()
    }

    private fun collect(node: AccessibilityNodeInfo, out: MutableList<AccessibilityNodeInfo>) {
        out += AccessibilityNodeInfo.obtain(node)
        for (i in 0 until node.childCount) {
            val child = node.getChild(i) ?: continue
            collect(child, out)
            child.recycle()
        }
    }

    private fun shouldIgnore(text: String): Boolean {
        val value = text.trim()
        if (value.length > 10000 || value.matches(Regex("\\d{1,2}:\\d{2}(:\\d{2})?"))) return true
        if (value == "昨天" || value == "前天" || value.startsWith("星期") || Regex("^周[一二三四五六日天].*$").matches(value)) return true
        val lower = value.lowercase()
        return listOf("撤回了一条消息", "拍了拍", "加入群聊", "开启了朋友验证", "以下是新朋友", "消息免打扰", "已开启", "已关闭", "system message").any(lower::contains)
    }

    private fun postMessages(base: String, token: String, contact: String, pkg: String, messages: List<CapturedMessage>): Int? {
        var connection: HttpURLConnection? = null
        try {
            connection = URL(SyncCore.normalizeBaseUrl(base) + "/api/v1/copilot/ingest-messages").openConnection() as HttpURLConnection
            connection.requestMethod = "POST"
            connection.connectTimeout = 8000
            connection.readTimeout = 10000
            connection.doOutput = true
            connection.setRequestProperty("Authorization", "Bearer $token")
            connection.setRequestProperty("Content-Type", "application/json; charset=utf-8")
            val rows = JSONArray()
            messages.forEach { rows.put(JSONObject().put("direction", it.direction).put("text", it.text).put("sent_at", "")) }
            val body = JSONObject().put("contact_name", contact)
                .put("source", if (pkg == PKG_WECHAT) "android_wechat" else "android_qq")
                .put("messages", rows).toString()
            connection.outputStream.use { it.write(body.toByteArray(Charsets.UTF_8)) }
            if (connection.responseCode in 200..299) {
                synchronized(seen) { messages.forEach { seen.add(it.hash) } }
                val inserted = runCatching { JSONObject(connection.inputStream.bufferedReader().use { it.readText() }).optInt("inserted", messages.size) }.getOrDefault(messages.size)
                val app = if (pkg == PKG_WECHAT) "微信" else "QQ"
                val time = java.text.SimpleDateFormat("HH:mm", java.util.Locale.getDefault()).format(java.util.Date())
                getSharedPreferences(MainActivity.PREFS, MODE_PRIVATE).edit()
                    .putString(MainActivity.KEY_LAST_SYNC, "$time · $app · $contact · 新增 $inserted 条").apply()
                return inserted
            }
        } catch (_: Exception) {
            // Keep failed hashes unseen so later scans can retry them.
        } finally {
            connection?.disconnect()
            synchronized(inFlight) { messages.forEach { inFlight.remove(it.hash) } }
        }
        return null
    }

    private data class CapturedMessage(val hash: String, val direction: String, val text: String)
    private data class ChatSnapshot(val pkg: String, val title: String, val contact: String?, val messages: List<CapturedMessage>)

    companion object {
        const val PKG_WECHAT = "com.tencent.mm"
        const val PKG_QQ = "com.tencent.mobileqq"
    }
}
