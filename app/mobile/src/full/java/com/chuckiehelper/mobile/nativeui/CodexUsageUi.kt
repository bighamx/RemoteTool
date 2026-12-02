package com.chuckiehelper.mobile.nativeui

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import org.json.JSONObject
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import java.time.*
import java.time.format.DateTimeFormatter

private data class UsageEvent(val workspace: String, val name: String, val at: Long, val expiry: Boolean, val title: String, val estimated: Boolean = false, val startAt: Long? = null)

internal data class CodexAxisWindow(val end: Long, val duration: Long, val remaining: Double?)

internal fun codexAxisWindow(usage: JSONObject?, weekly: Boolean): CodexAxisWindow? {
    val minutes = if (weekly) 10080 else 300
    val groups = listOfNotNull(usage?.optJSONObject("rateLimits")) + usage?.optJSONObject("rateLimitsByLimitId")?.let { all ->
        all.keys().asSequence().mapNotNull { all.optJSONObject(it) }.toList()
    }.orEmpty()
    val raw = groups.flatMap { listOfNotNull(it.optJSONObject("primary"), it.optJSONObject("secondary")) }
        .firstOrNull { it.optInt("windowDurationMins") == minutes } ?: return null
    val end = raw.optLong("resetsAt").takeIf { it > 0 } ?: return null
    val used = raw.optDouble("usedPercent", Double.NaN)
    return CodexAxisWindow(end, minutes * 60L, used.takeIf { it.isFinite() }?.let { (100 - it).coerceIn(0.0, 100.0) })
}

@Composable
internal fun CodexUsageDialog(model: HermesModel, close: () -> Unit) {
    var weekly by remember { mutableStateOf(true) }
    var rangeShift by remember { mutableIntStateOf(0) }
    var filter by remember { mutableStateOf("") }
    var detail by remember { mutableStateOf<UsageEvent?>(null) }
    var refresh by remember { mutableIntStateOf(0) }
    val spaces = model.workspaces.array("data").objects()
    val ids = spaces.map { it.optString("id") }
    LaunchedEffect(Unit) { model.fetchAccounts(forceUsages = true) }
    LaunchedEffect(ids, refresh) { if (filter.isNotBlank() && filter !in ids) filter = ""; ids.forEach { model.fetchWorkspaceResetCredits(it) } }
    val zone = ZoneId.systemDefault()
    val expiryColor = if (MaterialTheme.colorScheme.background.luminance() < 0.5f) Color(0xFFFFC66B) else Color(0xFF8C6000)
    fun timestamp(at: Long) = DateTimeFormatter.ofPattern("MM-dd HH:mm:ss").withZone(zone).format(Instant.ofEpochSecond(at))
    var now by remember { mutableLongStateOf(Instant.now().epochSecond) }
    LaunchedEffect(Unit) {
        while (isActive) { delay(30_000); now = Instant.now().epochSecond }
    }
    val visible = spaces.filter { filter.isBlank() || it.optString("id") == filter }
    val events = visible.flatMap { space ->
        val id = space.optString("id")
        val name = space.optString("workspace_name").ifBlank { space.optString("name") }
        val usage = model.workspaceResetCredits[id]?.optJSONObject("usage") ?: model.workspaceUsages[id]?.optJSONObject("usage")
        val limits = usage?.optJSONObject("rateLimits")
        val weekly = listOfNotNull(limits?.optJSONObject("primary"), limits?.optJSONObject("secondary")).firstOrNull { it.optInt("windowDurationMins") == 10080 }
        val reset = weekly?.optLong("resetsAt") ?: 0
        val cards = usage?.optJSONObject("rateLimitResetCredits")?.array("credits")?.objects().orEmpty()
        listOfNotNull(reset.takeIf { it > now }?.let { UsageEvent(id, name, it, false, "周额度重置") }) +
            cards.filter { it.optString("status") == "available" && it.optLong("expiresAt") > now }.distinctBy { it.optString("id") }.map {
                UsageEvent(id, name, it.optLong("expiresAt"), true, it.optString("title").ifBlank { "重置卡到期" })
            }
    }.sortedBy { it.at }
    Dialog(close, DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
            Column(Modifier.safeDrawingPadding().padding(horizontal = 12.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    TextButton(onClick = close) { Text("返回") }
                    Text("Codex 用量", Modifier.weight(1f), style = MaterialTheme.typography.titleLarge)
                    TextButton(onClick = { model.fetchAccounts(forceUsages = true); refresh++ }) { Text("刷新") }
                }
                Text(zone.id + " · 当前快照", style = MaterialTheme.typography.labelSmall)
                LazyColumn(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(10.dp), contentPadding = PaddingValues(vertical = 10.dp)) {
                    model.error?.let { error -> item { Text(error, color = MaterialTheme.colorScheme.error) } }
                    item {
                        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                            FilterChip(selected = filter.isEmpty(), onClick = { filter = "" }, label = { Text("全部") })
                            spaces.forEach { space -> FilterChip(selected = filter == space.optString("id"), onClick = { filter = space.optString("id") }, label = { Text(space.optString("workspace_name")) }) }
                        }
                    }
                    items(visible, key = { it.optString("id") }) { space ->
                        val id = space.optString("id")
                        val result = model.workspaceResetCredits[id] ?: model.workspaceUsages[id]
                        val usage = result?.optJSONObject("usage")
                        val limits = usage?.optJSONObject("rateLimits")
                        val weekly = listOfNotNull(limits?.optJSONObject("primary"), limits?.optJSONObject("secondary")).firstOrNull { it.optInt("windowDurationMins") == 10080 }
                        val used = weekly?.optDouble("usedPercent", Double.NaN) ?: Double.NaN
                        val credits = usage?.optJSONObject("rateLimitResetCredits")
                        OutlinedCard(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                Text(space.optString("workspace_name"), style = MaterialTheme.typography.titleMedium)
                                codexAxisWindow(usage, false)?.let { short ->
                                    Text("5 小时剩余 " + (short.remaining?.let { "${it.toInt()}%" } ?: "未知") + " · 重置 " + timestamp(short.end), style = MaterialTheme.typography.bodySmall)
                                }
                                Text(if (used.isFinite()) "周额度剩余 ${(100 - used).coerceIn(0.0, 100.0).toInt()}%" else "周额度未知")
                                if (used.isFinite()) LinearProgressIndicator(progress = { ((100 - used).coerceIn(0.0, 100.0) / 100).toFloat() }, modifier = Modifier.fillMaxWidth())
                                weekly?.optLong("resetsAt")?.takeIf { it > 0 }?.let { Text("周重置 " + timestamp(it), style = MaterialTheme.typography.bodySmall) }
                                Text("有效卡 " + (credits?.takeIf { !it.isNull("availableCount") }?.optInt("availableCount")?.toString() ?: "未知") + " 张 · 当前可用 " + (credits?.takeIf { !it.isNull("applicableCount") }?.optInt("applicableCount")?.toString() ?: "未知") + " 张", style = MaterialTheme.typography.bodySmall)
                                if (id in model.workspaceResetLoading) Text("正在读取…")
                                model.workspaceResetErrors[id]?.let { Text(it + " · 到期详情待刷新", color = MaterialTheme.colorScheme.error) }
                            }
                        }
                    }
                    item {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            FilterChip(selected = !weekly, onClick = { weekly = false; rangeShift = 0 }, label = { Text("5 小时") })
                            Spacer(Modifier.width(6.dp))
                            FilterChip(selected = weekly, onClick = { weekly = true; rangeShift = 0 }, label = { Text("每周") })
                            Spacer(Modifier.weight(1f))
                            TextButton(onClick = { rangeShift-- }) { Text("‹") }
                            TextButton(onClick = { rangeShift = 0 }) { Text("本期") }
                            TextButton(onClick = { rangeShift++ }) { Text("›") }
                        }
                        val origin = if (weekly) Instant.ofEpochSecond(now).atZone(zone).toLocalDate().minusDays(1).atStartOfDay(zone).plusDays(rangeShift * 14L)
                            else Instant.ofEpochSecond(now).atZone(zone).withMinute(0).withSecond(0).withNano(0).minusHours(6).plusHours(rangeShift * 24L)
                        val start = origin.toEpochSecond()
                        val end = (if (weekly) origin.plusDays(14) else origin.plusHours(24)).toEpochSecond()
                        val span = (end - start).toFloat()
                        val ticks = (0 until if (weekly) 14 else 12).map { if (weekly) origin.plusDays(it.toLong()) else origin.plusHours(it * 2L) }
                        Text(timestamp(start) + " — " + timestamp(end), style = MaterialTheme.typography.labelSmall)
                        Box(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState())) {
                            Column(Modifier.width(840.dp).padding(horizontal = 12.dp)) {
                                val width = 816.dp
                                Box(Modifier.fillMaxWidth().height(30.dp)) {
                                    ticks.forEach { tick ->
                                        Text(tick.format(DateTimeFormatter.ofPattern(if (weekly) "MM/dd" else "HH:mm")),
                                            Modifier.offset(x = width * ((tick.toEpochSecond() - start) / span)), style = MaterialTheme.typography.labelSmall)
                                    }
                                }
                                visible.forEach { space ->
                                    val id = space.optString("id")
                                    val name = space.optString("workspace_name")
                                    val usage = (model.workspaceResetCredits[id] ?: model.workspaceUsages[id])?.optJSONObject("usage")
                                    val quota = codexAxisWindow(usage, weekly)
                                    Text(name, style = MaterialTheme.typography.titleSmall)
                                    val primary = MaterialTheme.colorScheme.primary
                                    val muted = MaterialTheme.colorScheme.onSurfaceVariant
                                    Box(Modifier.fillMaxWidth().height(104.dp)) {
                                        Canvas(Modifier.matchParentSize()) {
                                            ticks.forEach { tick ->
                                                val x = size.width * ((tick.toEpochSecond() - start) / span)
                                                drawLine(muted.copy(alpha = 0.15f), Offset(x, 0f), Offset(x, size.height))
                                            }
                                            if (now in start..end) {
                                                val x = size.width * ((now - start) / span)
                                                drawLine(muted, Offset(x, 0f), Offset(x, size.height), strokeWidth = 1.dp.toPx())
                                            }
                                        }
                                        if (quota != null) {
                                            val segments = listOf(Triple(quota.end - quota.duration, quota.end, false)) +
                                                if (quota.end > now) listOf(Triple(quota.end, quota.end + quota.duration, true)) else emptyList()
                                            segments.filter { it.second > start && it.first < end }.forEach { (from, to, estimated) ->
                                                val left = (maxOf(from, start) - start) / span
                                                val length = (minOf(to, end) - maxOf(from, start)) / span
                                                val label = if (estimated) "后续窗口（推算）" else if (quota.end <= now) "已结束，待刷新" else "剩余 " + (quota.remaining?.let { "${it.toInt()}%" } ?: "未知")
                                                val outline = if (estimated) muted else primary
                                                Box(Modifier.offset(x = width * left, y = 36.dp).width(width * length).height(32.dp)
                                                    .drawBehind { drawRect(outline.copy(alpha = if (estimated) 0f else 0.15f)); drawRect(outline, style = Stroke(width = 1.dp.toPx(), pathEffect = if (estimated) PathEffect.dashPathEffect(floatArrayOf(6.dp.toPx(), 4.dp.toPx())) else null)) }
                                                    .clickable { detail = UsageEvent(id, name, to, false, if (estimated) "后续窗口（推算）" else if (weekly) "每周配额窗口" else "5 小时配额窗口", estimated, from) }
                                                    .padding(horizontal = 6.dp), contentAlignment = Alignment.CenterStart) {
                                                    Text(label, maxLines = 1, style = MaterialTheme.typography.labelSmall)
                                                }
                                            }
                                        }
                                        events.filter { it.expiry && it.workspace == id && it.at >= start && it.at < end }.forEachIndexed { index, event ->
                                            TextButton(onClick = { detail = event }, modifier = Modifier.offset(x = width * ((event.at - start) / span) - 12.dp, y = (index % 2 * 12).dp).size(24.dp), contentPadding = PaddingValues(0.dp)) {
                                                Text("◆", color = expiryColor)
                                            }
                                        }
                                        if (now in start..end) Text("现在", Modifier.offset(x = width * ((now - start) / span), y = 80.dp), style = MaterialTheme.typography.labelSmall)
                                    }
                                    Text(if (quota == null) "配额窗口未知，请刷新" else "当前窗口 " + timestamp(quota.end - quota.duration) + " — " + timestamp(quota.end), style = MaterialTheme.typography.labelSmall)
                                    Spacer(Modifier.height(14.dp))
                                }
                            }
                        }
                        Text("▰ 当前窗口　▱ 后续窗口（推算）　◆ 卡到期　│ 现在", style = MaterialTheme.typography.labelSmall)
                    }
                    item { Text("全部重置卡 · 按到期时间", style = MaterialTheme.typography.titleMedium) }
                    items(events.filter { it.expiry }) { event -> TextButton(onClick = { detail = event }) { Text("${timestamp(event.at)} · ${event.name}") } }
                }
            }
        }
    }
    detail?.let { event ->
        val result = model.workspaceResetCredits[event.workspace]?.optJSONObject("usage")?.optJSONObject("rateLimitResetCredits")
        AlertDialog(onDismissRequest = { detail = null }, title = { Text(event.name) }, text = {
            Column { Text(event.title); Text(timestamp(event.at) + " · " + zone.id)
                event.startAt?.let { Text("窗口开始 " + timestamp(it)) }
                if (event.estimated) Text("按当前窗口长度推算，实际重置时间以服务端更新为准。")
                if (event.expiry) Text(if (model.workspaceResetErrors[event.workspace] != null) "当前状态待刷新" else result?.takeIf { !it.isNull("applicableCount") }?.let { if (it.optInt("applicableCount") > 0) "当前符合使用条件" else "当前不可用" } ?: "使用条件未知")
            }
        }, confirmButton = { TextButton(onClick = { detail = null }) { Text("关闭") } })
    }
}
