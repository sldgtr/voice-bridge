package com.voicebridge.sync

import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.io.InterruptedIOException
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest

internal data class AppUpdate(
    val available: Boolean,
    val versionCode: Long,
    val versionName: String,
    val changelog: String,
    val sizeBytes: Long,
    val sha256: String,
)

internal fun parseAppUpdate(json: String): AppUpdate {
    val info = JSONObject(json)
    return AppUpdate(
        info.optBoolean("available", false), info.optLong("version_code", 1),
        info.optString("version_name", "1.0.0"), info.optString("changelog", ""),
        info.optLong("size_bytes", 0), info.optString("sha256", ""),
    )
}

internal fun isNewerVersion(remoteVersionCode: Long, localVersionCode: Long): Boolean = remoteVersionCode > localVersionCode

internal object UpdateClient {
    private fun connection(baseUrl: String, token: String, path: String): HttpURLConnection =
        (URL(baseUrl.trim().trimEnd('/') + path).openConnection() as HttpURLConnection).also {
            it.connectTimeout = 12_000
            it.readTimeout = if (path.endsWith("/version")) 8_000 else 120_000
            it.setRequestProperty("Authorization", "Bearer $token")
        }

    fun checkUpdate(baseUrl: String, token: String): AppUpdate {
        val connection = connection(baseUrl, token, "/api/v1/android/version")
        try {
            val code = connection.responseCode
            if (code !in 200..299) throw IOException("更新服务器返回 HTTP $code")
            return connection.inputStream.bufferedReader(Charsets.UTF_8).use { parseAppUpdate(it.readText()) }
        } finally { connection.disconnect() }
    }

    fun downloadApk(
        baseUrl: String,
        token: String,
        destFile: File,
        expectedSha256: String,
        onProgress: (Long, Long) -> Unit,
    ) {
        destFile.parentFile?.mkdirs()
        val connection = connection(baseUrl, token, "/api/v1/android/apk")
        try {
            connection.setRequestProperty("Accept", "application/vnd.android.package-archive")
            connection.setRequestProperty("Accept-Encoding", "identity")
            val code = connection.responseCode
            if (code !in 200..299) throw IOException("更新服务器返回 HTTP $code")
            val total = connection.contentLengthLong
            var received = 0L
            val digest = MessageDigest.getInstance("SHA-256")
            connection.inputStream.use { input ->
                destFile.outputStream().buffered().use { output ->
                    val buffer = ByteArray(32 * 1024)
                    while (true) {
                        if (Thread.currentThread().isInterrupted) throw InterruptedIOException("下载已取消")
                        val count = input.read(buffer)
                        if (count < 0) break
                        output.write(buffer, 0, count)
                        digest.update(buffer, 0, count)
                        received += count
                        onProgress(received, total)
                    }
                }
            }
            if (received == 0L || (total >= 0 && received != total)) throw IOException("安装包下载不完整，请重试")
            if (expectedSha256.isNotBlank()) {
                val actual = digest.digest().joinToString("") { "%02x".format(it) }
                if (!actual.equals(expectedSha256.trim(), ignoreCase = true)) {
                    destFile.delete()
                    throw IOException("安装包校验失败，请重新下载")
                }
            }
        } finally { connection.disconnect() }
    }
}
