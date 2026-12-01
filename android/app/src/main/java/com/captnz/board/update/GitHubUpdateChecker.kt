package com.captnz.board.update

import com.captnz.board.BuildConfig
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.util.concurrent.TimeUnit

data class UpdateInfo(
    val versionName: String,
    val downloadUrl: String
)

object GitHubUpdateChecker {

    private const val LATEST_RELEASE_API =
        "https://api.github.com/repos/caption-ajuz/Captainz-board/releases/latest"

    private val client = OkHttpClient.Builder()
        .connectTimeout(6, TimeUnit.SECONDS)
        .readTimeout(6, TimeUnit.SECONDS)
        .build()

    suspend fun checkForUpdate(): UpdateInfo? = withContext(Dispatchers.IO) {
        try {
            val req = Request.Builder()
                .url(LATEST_RELEASE_API)
                .header("Accept", "application/vnd.github+json")
                .header("User-Agent", "CaptnzBoard-Android/${BuildConfig.VERSION_NAME}")
                .build()

            client.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return@withContext null
                val body = resp.body?.string() ?: return@withContext null
                val json = JSONObject(body)
                val tagName = json.optString("tag_name").trim()
                val remoteVersion = tagName.removePrefix("v").removePrefix("V")
                if (remoteVersion.isBlank()) return@withContext null

                if (!isNewerVersion(remoteVersion, BuildConfig.VERSION_NAME)) {
                    return@withContext null
                }

                var apkUrl = ""
                val assets = json.optJSONArray("assets")
                if (assets != null) {
                    for (i in 0 until assets.length()) {
                        val asset = assets.optJSONObject(i) ?: continue
                        val name = asset.optString("name")
                        if (name.endsWith(".apk", ignoreCase = true)) {
                            apkUrl = asset.optString("browser_download_url")
                            break
                        }
                    }
                }
                if (apkUrl.isBlank()) {
                    apkUrl = json.optString("html_url")
                }
                if (apkUrl.isBlank()) return@withContext null
                UpdateInfo(remoteVersion, apkUrl)
            }
        } catch (_: Exception) {
            null
        }
    }

    internal fun isNewerVersion(remote: String, current: String): Boolean {
        val rParts = remote.split(".", "-").mapNotNull { it.toIntOrNull() }
        val cParts = current.split(".", "-").mapNotNull { it.toIntOrNull() }
        val maxLen = maxOf(rParts.size, cParts.size)
        for (i in 0 until maxLen) {
            val r = rParts.getOrElse(i) { 0 }
            val c = cParts.getOrElse(i) { 0 }
            if (r > c) return true
            if (r < c) return false
        }
        return false
    }
}
