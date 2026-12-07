package com.chuckiehelper.mobile.nativeui

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class CodexQuotaWindowsTest {
    @Test
    fun keyedCodexDoesNotBorrowMissingWindowFromAnotherSnapshot() {
        val quota = parse("""
            {
              "rateLimits": {"limitId":"codex","primary":{"windowDurationMins":300,"usedPercent":60,"resetsAt":200}},
              "rateLimitsByLimitId": {
                "other": {"primary":{"windowDurationMins":300,"usedPercent":85,"resetsAt":300}},
                "codex": {"secondary":{"windowDurationMins":10080,"usedPercent":20,"resetsAt":700}}
              }
            }
        """)
        assertNull(quota.fiveHour)
        assertEquals(CodexQuotaWindow(700L, 604800L, 80.0), quota.weekly)
    }

    @Test
    fun keyedOnlyWindowsPreserveZeroAndIndependentlyMissingFields() {
        val quota = parse("""
            {"rateLimitsByLimitId":{"codex":{
              "primary":{"windowDurationMins":10080,"usedPercent":100},
              "secondary":{"windowDurationMins":300,"usedPercent":null,"resetsAt":200}
            }}}
        """)
        assertEquals(CodexQuotaWindow(null, 604800L, 0.0), quota.weekly)
        assertEquals(CodexQuotaWindow(200L, 18000L, null), quota.fiveHour)
    }

    @Test
    fun legacyFallbackAcceptsCodexButNotOtherBuckets() {
        val snapshot = JSONObject("""{"secondary":{"windowDurationMins":10080,"usedPercent":20,"resetsAt":400}}""")
        val usage = JSONObject().put("rateLimits", snapshot)
        assertEquals(CodexQuotaWindow(400L, 604800L, 80.0), codexQuotaWindows(usage).weekly)
        snapshot.put("limitId", "codex")
        assertEquals(80.0, codexQuotaWindows(usage).weekly!!.remaining!!, 0.0)
        snapshot.put("limitId", "other")
        usage.put("rateLimitsByLimitId", JSONObject().put("other", snapshot))
        assertNull(codexQuotaWindows(usage).weekly)
        usage.remove("rateLimits")
        assertNull(codexQuotaWindows(usage).weekly)
    }

    private fun parse(json: String) = codexQuotaWindows(JSONObject(json))
}
