package com.voicebridge.sync

import java.util.Base64
import org.json.JSONObject
import java.net.URI
import java.security.MessageDigest
import java.util.LinkedHashMap

 data class ConnectionInfo(val serverBaseUrl: String, val token: String)

enum class BubbleDirection { INCOMING, OUTGOING, IGNORE }

data class BackfillProgress(val pages: Int = 0, val consecutiveEmptyPages: Int = 0, val stopped: Boolean = false)
enum class BackfillStopReason { NONE, REACHED_TOP, MAX_PAGES }

object SyncCore {
    fun parseShareCode(raw: String): ConnectionInfo {
        val code = raw.trim()
        require(code.startsWith("vb1://", ignoreCase = true)) { "连接码必须以 vb1:// 开头" }
        val encoded = code.substringAfter("vb1://").trim().replace('-', '+').replace('_', '/')
        val padded = encoded + "=".repeat((4 - encoded.length % 4) % 4)
        val json = JSONObject(String(Base64.getDecoder().decode(padded), Charsets.UTF_8))
        val ws = json.optString("ws").trim()
        val token = json.optString("token").trim()
        require(ws.isNotBlank() && token.isNotBlank()) { "连接码缺少 ws 或 token" }
        val http = when {
            ws.startsWith("wss://", true) -> "https://" + ws.substring(6)
            ws.startsWith("ws://", true) -> "http://" + ws.substring(5)
            ws.startsWith("https://", true) || ws.startsWith("http://", true) -> ws
            else -> throw IllegalArgumentException("连接码中的服务地址协议无效")
        }
        return ConnectionInfo(stripBridgePath(http), token)
    }

    fun normalizeBaseUrl(raw: String): String {
        val value = raw.trim().trimEnd('/')
        require(value.startsWith("http://", true) || value.startsWith("https://", true)) {
            "服务器地址须以 http:// 或 https:// 开头"
        }
        return stripBridgePath(value)
    }

    private fun stripBridgePath(raw: String): String {
        val uri = URI(raw)
        val cleanPath = uri.path.orEmpty().trimEnd('/').removeSuffix("/ws/bridge").trimEnd('/')
        val authority = uri.rawAuthority ?: throw IllegalArgumentException("服务器地址无效")
        return "${uri.scheme}://$authority$cleanPath".trimEnd('/')
    }

    fun parseTargets(raw: String): List<String> = raw.split(',', '，', '\n')
        .map(String::trim).filter(String::isNotEmpty).distinctBy { it.lowercase() }

    fun matchContactTitle(title: String, targets: List<String>): String? {
        val normalized = title.trim().lowercase()
        if (normalized.isEmpty()) return null
        return targets.firstOrNull { target ->
            val candidate = target.trim().lowercase()
            candidate.isNotEmpty() && (normalized == candidate || normalized.contains(candidate) || candidate.contains(normalized))
        }
    }

    fun isGroupTitle(title: String): Boolean {
        val value = title.trim()
        return value.matches(Regex(".*\\(\\d{1,3}\\)$")) || value.contains("群聊") || value.contains("群组") ||
            value.contains("QQ群", true) || value.contains("group chat", true) ||
            value.split(',', '，', '、').map(String::trim).count(String::isNotEmpty) > 1
    }

    fun isEligibleBackfillTitle(title: String, targets: List<String>): Boolean =
        !isGroupTitle(title) && matchContactTitle(title, targets) != null

    fun recordBackfillPage(progress: BackfillProgress, inserted: Int, maxPages: Int): Pair<BackfillProgress, BackfillStopReason> {
        if (progress.stopped) return progress to BackfillStopReason.NONE
        val pages = progress.pages + 1
        val emptyPages = if (inserted > 0) 0 else progress.consecutiveEmptyPages + 1
        val reason = when {
            emptyPages >= 2 -> BackfillStopReason.REACHED_TOP
            pages >= maxPages.coerceAtLeast(1) -> BackfillStopReason.MAX_PAGES
            else -> BackfillStopReason.NONE
        }
        return BackfillProgress(pages, emptyPages, reason != BackfillStopReason.NONE) to reason
    }

    fun direction(centerX: Int, screenWidth: Int): BubbleDirection = when {
        screenWidth <= 0 -> BubbleDirection.IGNORE
        centerX < screenWidth * 0.48 -> BubbleDirection.INCOMING
        centerX > screenWidth * 0.52 -> BubbleDirection.OUTGOING
        else -> BubbleDirection.IGNORE
    }

    fun messageHash(contactTitle: String, direction: String, text: String): String {
        val bytes = MessageDigest.getInstance("SHA-256")
            .digest("$contactTitle|$direction|$text".toByteArray(Charsets.UTF_8))
        return bytes.joinToString("") { "%02x".format(it) }
    }

    class LruSet(private val maxSize: Int = 300) {
        private val values = object : LinkedHashMap<String, Unit>(maxSize, 0.75f, true) {}
        @Synchronized fun contains(value: String) = values.containsKey(value)
        @Synchronized fun add(value: String) {
            values[value] = Unit
            while (values.size > maxSize) values.entries.iterator().run { next(); remove() }
        }
    }
}

