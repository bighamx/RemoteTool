package com.chuckiehelper.mobile.nativeui

import org.json.JSONObject

internal data class CodexQuotaWindow(val end: Long?, val duration: Long, val remaining: Double?)

internal data class CodexQuotaWindows(val weekly: CodexQuotaWindow?, val fiveHour: CodexQuotaWindow?)

internal fun codexQuotaWindows(usage: JSONObject?): CodexQuotaWindows {
    // Resolve the Codex bucket once, without filling a missing window from another bucket.
    val bucket = usage?.optJSONObject("rateLimitsByLimitId")?.optJSONObject("codex")
        ?: usage?.optJSONObject("rateLimits")?.takeIf { legacy ->
            val id = if (legacy.isNull("limitId")) "" else legacy.optString("limitId")
            id.isEmpty() || id == "codex"
        }
    val windows = listOfNotNull(bucket?.optJSONObject("primary"), bucket?.optJSONObject("secondary"))
    fun window(minutes: Int): CodexQuotaWindow? {
        val raw = windows.firstOrNull { it.optInt("windowDurationMins") == minutes } ?: return null
        val end = raw.optLong("resetsAt").takeIf { it > 0 }
        val remaining = raw.optDouble("usedPercent", Double.NaN).takeIf { it.isFinite() }
            ?.let { (100 - it).coerceIn(0.0, 100.0) }
        return CodexQuotaWindow(end, minutes * 60L, remaining)
    }
    return CodexQuotaWindows(weekly = window(10080), fiveHour = window(300))
}
