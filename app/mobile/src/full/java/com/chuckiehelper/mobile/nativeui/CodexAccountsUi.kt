@file:OptIn(androidx.compose.material3.ExperimentalMaterial3Api::class)
package com.chuckiehelper.mobile.nativeui

import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.clickable
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.platform.LocalContext
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.MoreVert
import androidx.compose.material.icons.outlined.Refresh
import androidx.compose.material.icons.outlined.ChevronRight
import androidx.compose.material.icons.outlined.ErrorOutline
import androidx.compose.material.icons.outlined.Info
import androidx.compose.ui.unit.dp
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.window.DialogProperties
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.repeatOnLifecycle
import kotlinx.coroutines.delay
import org.json.JSONObject
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

private data class ResetCreditChoice(val id: String?, val title: String)

private fun resetCreditTime(value: Long): String = DateTimeFormatter.ofPattern("yyyy年M月d日 HH:mm")
    .withZone(ZoneId.systemDefault()).format(Instant.ofEpochSecond(value))

private fun resetOutcomeText(value: String): String? = when (value) {
    "reset" -> "额度已重置，最新用量已刷新。"
    "nothingToReset" -> "当前没有符合条件的额度窗口，未执行重置。"
    "noCredit" -> "没有可用的额度重置。"
    "alreadyRedeemed" -> "该请求已成功处理，没有重复消耗。"
    else -> null
}

private fun quotaWindow(usage: JSONObject?, minutes: Int): JSONObject? {
    val limits = mutableListOf<JSONObject>()
    usage?.optJSONObject("rateLimits")?.let { limits += it }
    usage?.optJSONObject("rateLimitsByLimitId")?.let { all ->
        all.keys().forEach { key -> all.optJSONObject(key)?.let { limits += it } }
    }
    return limits.flatMap { listOfNotNull(it.optJSONObject("primary"), it.optJSONObject("secondary")) }
        .firstOrNull { it.optInt("windowDurationMins") == minutes }
}

/** 列表页顶部用的额度条数据：标签 + 剩余百分比。 */
internal fun codexUsageBars(usage: JSONObject?): List<Pair<String, Int>> {
    fun part(label: String, minutes: Int): Pair<String, Int>? {
        val window = quotaWindow(usage, minutes) ?: return null
        val used = window.optDouble("usedPercent", -1.0)
        if (used < 0 || !used.isFinite()) return null
        return label to (100 - used).coerceIn(0.0, 100.0).toInt()
    }
    return listOfNotNull(part("5h", 300), part("周", 10080))
}

@Composable
fun CodexUsage(model: HermesModel, compact: Boolean, onClick: () -> Unit = {}) {
    CodexUsageValues(model.usage, compact, onClick)
}

@Composable
private fun CodexUsageValues(usage: JSONObject?, compact: Boolean, onClick: () -> Unit = {}) {
    Row(Modifier.fillMaxWidth().padding(horizontal = if (compact) 12.dp else 0.dp, vertical = if (compact) 2.dp else 6.dp)
        .clickable(enabled = compact, onClick = onClick), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
        listOf("5 小时" to 300, "周额度" to 10080).forEach { (label, duration) ->
            val window = quotaWindow(usage, duration)
            val used = window?.optDouble("usedPercent", -1.0) ?: -1.0
            val remaining = if (used >= 0 && used.isFinite()) (100 - used).coerceIn(0.0, 100.0) else null
            Column(Modifier.weight(1f)) {
                Text("$label · ${remaining?.let { "剩余 ${it.toInt()}%" } ?: "暂无数据"}", style = MaterialTheme.typography.labelSmall)
                if (remaining != null) LinearProgressIndicator(gapSize = 0.dp, progress = { remaining.toFloat() / 100f },
                    modifier = Modifier.fillMaxWidth().padding(top = if (compact) 2.dp else 4.dp).height(if (compact) 2.dp else 3.dp),
                    color = if (remaining < 20) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.primary,
                    drawStopIndicator = {})
                if (!compact && window != null && window.optLong("resetsAt") > 0) {
                    val time = DateTimeFormatter.ofPattern("M月d日 HH:mm:ss").withZone(ZoneId.systemDefault())
                        .format(Instant.ofEpochSecond(window.getLong("resetsAt")))
                    Text("重置：$time", style = MaterialTheme.typography.labelSmall)
                }
            }
        }
    }
}

@Composable
fun CodexAccountsDialog(model: HermesModel, close: () -> Unit, onManageProviders: () -> Unit, accountChanged: () -> Unit) {
    var remove by remember { mutableStateOf<JSONObject?>(null) }
    var showProviders by remember { mutableStateOf(false) }
    var showUsage by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) { model.fetchProviders() }
    val lifecycle = LocalLifecycleOwner.current.lifecycle
    LaunchedEffect(model, lifecycle) {
        lifecycle.repeatOnLifecycle(Lifecycle.State.STARTED) {
            while (true) { model.fetchWorkspaceWarmup(); delay(10_000) }
        }
    }
    var resetWorkspace by remember { mutableStateOf<JSONObject?>(null) }
    if (showUsage) { CodexUsageDialog(model) { showUsage = false }; return }
    val source = model.workspaces
    val workspaces = source.array("data").objects()
    var accountMenu by remember { mutableStateOf(false) }
    var details by remember { mutableStateOf<String?>(null) }
    BasicAlertDialog(
        onDismissRequest = close,
        properties = DialogProperties(usePlatformDefaultWidth = false),
        modifier = Modifier.padding(horizontal = 16.dp).widthIn(max = 560.dp).fillMaxWidth(),
    ) {
        Surface(shape = MaterialTheme.shapes.extraLarge, color = MaterialTheme.colorScheme.surfaceContainerHigh) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text("工作空间与用量", Modifier.weight(1f), style = MaterialTheme.typography.titleLarge, maxLines = 1)
                IconButton(onClick = { model.fetchProviders(); model.fetchAccounts(forceUsages = true) }, enabled = model.workspaceUsageLoading.isEmpty() && !model.switchingAccount) { Icon(Icons.Outlined.Refresh, "刷新工作空间用量") }
                Box {
                    IconButton(onClick = { accountMenu = true }) { Icon(Icons.Outlined.MoreVert, "工作空间操作") }
                    DropdownMenu(accountMenu, { accountMenu = false }) {
                        DropdownMenuItem(text = { Text("同步电脑当前登录") }, enabled = !model.switchingAccount, onClick = {
                            accountMenu = false; model.importCurrentAccount()
                        })
                        if (model.loginInfo != null && !model.loginInfo!!.optBoolean("completed")) {
                            DropdownMenuItem(text = { Text("查看登录验证码") }, onClick = { accountMenu = false; model.showLogin() })
                        }
                        DropdownMenuItem(text = { Text("工作空间切换说明") }, onClick = {
                            accountMenu = false; details = "选择同一账户的个人／团队工作空间。切换会自动重启电脑 Codex，正在执行的任务会停止。"
                        })
                        model.workspaceWarmupError?.let { error ->
                            DropdownMenuItem(text = { Text("自动热身状态读取失败") }, onClick = { accountMenu = false; details = error })
                        }
                    }
                }
            }
            Column(Modifier.weight(1f, fill = false), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                val identityEmail = model.accounts.optJSONObject("current_identity")?.optString("email").orEmpty()
                val hasWorkspaces = source.array("data").objects().isNotEmpty()
                // 列表可能还没加载 / 未标 current：用 modelOptions 的当前 provider 兜底。
                val providerRowsNow = model.providers.array("endpoints").objects()
                val currentProviderId = codexCurrentProviderId(model.providers, model.modelOptions)
                val activeProviderName = providerRowsNow.firstOrNull { it.cleanSetting("id") == currentProviderId }?.cleanSetting("name").orEmpty()
                    .ifBlank { currentProviderId.takeUnless { it == "openai" }.orEmpty() }
                val officialInUse = codexOfficialProviderInUse(model.providers, model.modelOptions)
                Text(
                    when {
                        !officialInUse && activeProviderName.isNotBlank() -> "当前使用三方 Provider（$activeProviderName）"
                        identityEmail.isNotBlank() -> "当前账户：$identityEmail"
                        hasWorkspaces -> if (officialInUse) "当前使用官方账户" else "官方账户已保存，当前未使用"
                        else -> "当前账户尚未识别，可在菜单中同步电脑登录"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    maxLines = 2, overflow = TextOverflow.Ellipsis,
                )
                if (model.workspaceWarmup?.optBoolean("supported") == true) CodexWarmupSettings(model, compact = true)
                workspaces.forEach { account ->
                    key(account.getString("id")) {
                        val selected = officialInUse && source.optString("current") == account.getString("id")
                        OutlinedCard(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(horizontal = 10.dp, vertical = 6.dp)) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.weight(1f)) {
                                    val plan = account.optString("plan_type").replaceFirstChar { it.uppercase() }
                                    Text(listOf(account.optString("workspace_name"), plan).filter { it.isNotBlank() }.joinToString(" · "),
                                        style = MaterialTheme.typography.titleSmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                }
                                if (selected) Text("当前使用", color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.labelMedium)
                                else OutlinedButton(onClick = { model.switchAccount(account.getString("id"), true) { accountChanged(); close() } }, enabled = !model.switchingAccount) { Text("切换") }
                                var menu by remember { mutableStateOf(false) }
                                Box {
                                    IconButton(onClick = { menu = true }, enabled = !model.switchingAccount, modifier = Modifier.size(40.dp)) { Icon(Icons.Outlined.MoreVert, "管理工作空间") }
                                    DropdownMenu(menu, { menu = false }) {
                                        DropdownMenuItem(text = { Text("查看和使用额度重置") }, onClick = {
                                            menu = false; resetWorkspace = account; model.fetchWorkspaceResetCredits(account.getString("id"))
                                        })
                                        DropdownMenuItem(text = { Text("移除保存的登录") }, onClick = { menu = false; remove = account })
                                        DropdownMenuItem(text = { Text("查看工作空间信息") }, onClick = {
                                            menu = false; details = listOf(account.optString("workspace_name"), account.optString("name"), account.optString("plan_type"))
                                                .filter { it.isNotBlank() }.distinct().joinToString("\n")
                                        })
                                        model.workspaceWarmup?.array("items")?.objects()?.firstOrNull { it.optString("account_id") == account.optString("id") }?.let { warmup ->
                                            DropdownMenuItem(text = { Text("查看热身记录") }, onClick = {
                                                menu = false
                                                details = listOfNotNull(warmup.optString("message").takeIf { it.isNotBlank() },
                                                    warmup.optLong("last_warmup_at").takeIf { it > 0 }?.let { "上次热身 " + warmupTime(it) },
                                                    warmup.optLong("next_reset_at").takeIf { it > 0 }?.let { "下次重置 " + warmupTime(it) }).joinToString("\n")
                                            })
                                        }
                                    }
                                }
                            }
                            val quota = model.workspaceUsages[account.getString("id")]
                            if (quota?.optBoolean("available") == true) CodexUsageValues(quota.optJSONObject("usage"), compact = false)
                            else if (account.getString("id") in model.workspaceUsageLoading) {
                                Row(Modifier.padding(vertical = 8.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                    CircularProgressIndicator(Modifier.size(16.dp), strokeWidth = 2.dp)
                                    Text("正在读取此工作空间用量…", style = MaterialTheme.typography.labelSmall)
                                }
                            } else Text(quota?.optString("error") ?: "用量尚未加载", Modifier.padding(vertical = 6.dp).clickable {
                                details = quota?.optString("error") ?: "用量尚未加载"
                            }, maxLines = 2, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            }
                        }
                    }
                }
                val providerRows = model.providers.array("endpoints").objects()
                val activeProvider = providerRows.firstOrNull { it.cleanSetting("id") == currentProviderId }
                val providerInUse = currentProviderId.isNotBlank() && !officialInUse
                OutlinedCard(Modifier.fillMaxWidth()) {
                Row(Modifier.fillMaxWidth().clickable(enabled = !model.switchingAccount, role = Role.Button) {
                    model.fetchProviders(); showProviders = true
                }.padding(horizontal = 10.dp, vertical = 6.dp).heightIn(min = 40.dp), verticalAlignment = Alignment.CenterVertically) {
                        Text("三方 Provider", style = MaterialTheme.typography.titleSmall)
                        Text(
                            activeProvider?.takeIf { providerInUse }?.let { "当前：${it.optString("name")} · ${it.optString("model").ifBlank { "模型未指定" }}" }
                                ?: activeProviderName.takeIf { providerInUse && it.isNotBlank() }?.let { "当前：$it · ${model.sessionModel.ifBlank { model.modelOptions.optString("model") }}" }
                                ?: "未启用",
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.weight(1f).padding(horizontal = 8.dp),
                            maxLines = 1, overflow = TextOverflow.Ellipsis,
                        )
                    Icon(Icons.Outlined.ChevronRight, "打开三方 Provider", tint =
                        if (model.switchingAccount) MaterialTheme.colorScheme.onSurface.copy(alpha = 0.38f)
                        else MaterialTheme.colorScheme.onSurfaceVariant)
                }
                }
                model.providerNotice?.let { notice -> TextButton(onClick = { details = notice }) {
                    Text(notice, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall)
                } }
                model.error?.let { error -> TextButton(onClick = { details = error }) {
                    Text("操作失败，点击查看详情", color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                } }
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                TextButton(onClick = { showUsage = true }) { Text("用量图表") }
                TextButton(onClick = { model.beginAccountLogin("", true) {}; close() }, enabled = !model.switchingAccount && !model.loginStarting) { Text("登录其他工作空间") }
                TextButton(onClick = close) { Text("关闭") }
            }
        }
        }
    }
    details?.let { text -> AlertDialog(onDismissRequest = { details = null }, title = { Text("工作空间信息") },
        text = { Text(text) }, confirmButton = { TextButton(onClick = { details = null }) { Text("关闭") } }) }
    remove?.let { account ->
        ConfirmDialog("移除登录记录", "仅移除保存的登录记录。电脑当前 auth.json、配置和会话历史保持原样。", { remove = null }) {
            model.removeAccount(account.getString("id")); remove = null
        }
    }
    resetWorkspace?.let { account -> CodexResetCreditsDialog(model, account) { resetWorkspace = null } }
    if (showProviders) CodexProviderPickerDialog(model, onManageProviders = {
        showProviders = false
        onManageProviders()
    }) { showProviders = false }
}

private fun warmupTime(seconds: Long): String = DateTimeFormatter.ofPattern("MM-dd HH:mm:ss")
    .withZone(ZoneId.systemDefault()).format(Instant.ofEpochSecond(seconds))

@Composable
internal fun CodexWarmupSettings(model: HermesModel, compact: Boolean = false) {
    val state = model.workspaceWarmup ?: return
    var help by remember { mutableStateOf(false) }
    val feedback = when {
        model.workspaceWarmupSaving -> "正在保存…"
        state.optBoolean("checking") -> "正在检查工作空间…"
        model.workspaceWarmupError != null -> "状态读取失败，点击查看"
        state.optLong("last_check_at") > 0 -> "最近检查 " + warmupTime(state.optLong("last_check_at"))
        else -> null
    }
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(if (compact) 8.dp else 12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                Text("自动热身", style = MaterialTheme.typography.titleSmall)
                Box {
                    IconButton(onClick = { help = true }, modifier = if (compact) Modifier.size(32.dp) else Modifier) { Icon(Icons.Outlined.Info, "自动热身说明", modifier = Modifier.size(18.dp)) }
                    DropdownMenu(expanded = help, onDismissRequest = { help = false }) {
                        Text("每 10 分钟检查此服务端保存的全部官方账号和工作空间，符合条件时发送最小对话，开启下一轮 5 小时额度窗口。",
                            Modifier.widthIn(max = 280.dp).padding(12.dp), style = MaterialTheme.typography.bodySmall)
                        model.workspaceWarmupError?.let { Text(it, Modifier.widthIn(max = 280.dp).padding(12.dp), color = MaterialTheme.colorScheme.error) }
                        if (compact && feedback != null) Text(feedback, Modifier.padding(horizontal = 12.dp, vertical = 6.dp), style = MaterialTheme.typography.labelSmall)
                    }
                }
                }
                }
                Switch(checked = state.optBoolean("enabled"), onCheckedChange = { model.setWorkspaceWarmup(it) },
                    enabled = !model.workspaceWarmupSaving)
            }
            if (!compact && feedback != null) Text(feedback, style = MaterialTheme.typography.labelSmall)
            state.cleanSetting("error").takeIf { it.isNotBlank() }?.let { Text(it, color = MaterialTheme.colorScheme.error) }
        }
    }
}

/** 二级列表：选择一个三方 provider（写 config.toml 并重启运行时/桌面 Codex）。 */
@Composable
private fun CodexProviderPickerDialog(model: HermesModel, onManageProviders: () -> Unit, close: () -> Unit) {
    val rows = codexThirdPartyProviders(model.providers).sortedBy { isCcSwitchCompatibilityProvider(it) }
    var showCompatibilityInfo by remember { mutableStateOf(false) }
    LaunchedEffect(Unit) { model.fetchModels() }
    AlertDialog(
        onDismissRequest = { if (!model.switchingAccount) close() },
        title = { Text("三方 Provider") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                TextButton(onClick = onManageProviders, enabled = !model.switchingAccount) { Text("Provider 管理") }
                if (rows.isEmpty()) Text("还没有配置 Provider。可在“Provider 管理”里添加。", style = MaterialTheme.typography.bodySmall)
                LazyColumn(Modifier.heightIn(max = 320.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    items(rows, key = { it.optString("id") }) { row ->
                        val current = row.cleanSetting("id") == codexCurrentProviderId(model.providers, model.modelOptions)
                        val unsupported = isCcSwitchCompatibilityProvider(row)
                        var selectedModel by remember(row.optString("id"), row.optString("model")) { mutableStateOf(row.optString("model")) }
                        val choices = model.modelOptions.array("providers").objects().firstOrNull { it.optString("slug") == row.optString("id") }
                            ?.array("models")?.objects().orEmpty().map { it.cleanSetting("model").ifBlank { it.cleanSetting("id") } }.filter { it.isNotBlank() }.distinct()
                        OutlinedCard(Modifier.fillMaxWidth()) {
                            Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Column(Modifier.weight(1f)) {
                                        Text(row.optString("name"), style = MaterialTheme.typography.titleSmall)
                                        Text(row.optString("base_url"), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                        Text(
                                            row.optString("model").ifBlank { "模型未指定" } +
                                                if (row.optBoolean("uses_openai_auth")) " · 用官方登录凭据" else "",
                                            style = MaterialTheme.typography.labelSmall,
                                        )
                                    }
                                    if (unsupported) {
                                        Text("不支持", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                        IconButton(onClick = { showCompatibilityInfo = true }) {
                                            Icon(Icons.Outlined.ErrorOutline, "查看兼容性说明", tint = MaterialTheme.colorScheme.error)
                                        }
                                    } else if (current) Text("使用中", color = MaterialTheme.colorScheme.primary, style = MaterialTheme.typography.labelMedium)
                                    else OutlinedButton(
                                        enabled = !model.switchingAccount,
                                        onClick = { model.useProvider(row.optString("id"), selectedModel) { close() } },
                                    ) { Text("切换") }
                                }
                                if (!unsupported) ProviderModelField(selectedModel, choices, !model.switchingAccount) { selectedModel = it }
                                if (!unsupported && !row.optBoolean("has_api_key")) Text("尚未配置密钥", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.error)
                            }
                        }
                    }
                }
                Text("切换会重启电脑 Codex，正在执行的任务会停止。", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                model.error?.let { Text(it, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall) }
            }
        },
        confirmButton = { TextButton(onClick = { model.fetchProviders(); model.fetchModels(true) }, enabled = !model.switchingAccount) { Text("刷新") } },
        dismissButton = { TextButton(onClick = close) { Text("关闭") } },
    )
    if (showCompatibilityInfo) AlertDialog(
        onDismissRequest = { showCompatibilityInfo = false },
        title = { Text("CC Switch 兼容条目") },
        text = { Text("此 Provider 带有 CC Switch 的托管代理占位标记，依赖 CC Switch 的路由和凭据管理。RemoteTool 无法直接兼容并使用该条目，因此不支持选择。请添加实际 Provider 的 API 地址和凭据，或在 CC Switch 中管理此代理。") },
        confirmButton = { TextButton(onClick = { showCompatibilityInfo = false }) { Text("知道了") } },
    )
}

@Composable
private fun CodexResetCreditsDialog(model: HermesModel, workspace: JSONObject, close: () -> Unit) {
    val id = workspace.getString("id")
    val result = model.workspaceResetCredits[id]
    val summary = result?.optJSONObject("usage")?.optJSONObject("rateLimitResetCredits")
    val credits = summary?.optJSONArray("credits")?.objects().orEmpty()
    val count = summary?.optLong("availableCount", 0) ?: 0
    val applicableCount = summary?.let { if (it.has("applicableCount")) it.optLong("applicableCount") else count } ?: 0
    val loading = id in model.workspaceResetLoading
    val using = id in model.workspaceResetUsing
    val error = model.workspaceResetActionErrors[id] ?: model.workspaceResetErrors[id]
    var confirm by remember(id) { mutableStateOf<ResetCreditChoice?>(null) }
    AlertDialog(
        onDismissRequest = { if (!using) close() },
        title = {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("额度重置")
                    Text(workspace.optString("workspace_name"), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                IconButton(onClick = { model.fetchWorkspaceResetCredits(id) }, enabled = !loading && !using) {
                    Icon(Icons.Outlined.Refresh, "刷新额度重置")
                }
            }
        },
        text = {
            Column(Modifier.heightIn(max = 440.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                error?.let { message ->
                    Surface(color=MaterialTheme.colorScheme.errorContainer,shape=MaterialTheme.shapes.medium) {
                        Column(Modifier.fillMaxWidth().padding(12.dp)) {
                            Text(if(model.workspaceResetActionErrors.containsKey(id))"上次操作未完成：$message" else message,color=MaterialTheme.colorScheme.onErrorContainer,style=MaterialTheme.typography.bodySmall)
                            if(model.workspaceResetActionErrors.containsKey(id))TextButton(onClick={model.dismissWorkspaceResetFeedback(id)}){Text("关闭提示")}
                        }
                    }
                }
                model.workspaceResetActionNotices[id]?.let { Text(it,color=MaterialTheme.colorScheme.primary,style=MaterialTheme.typography.bodySmall) }
                Column(Modifier.weight(1f,false).verticalScroll(rememberScrollState()),verticalArrangement=Arrangement.spacedBy(10.dp)) {
                when {
                    loading && result == null -> {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp)
                            Text("正在读取可用额度重置…")
                        }
                    }
                    error != null && result == null -> {
                        TextButton(onClick = { model.fetchWorkspaceResetCredits(id) }, enabled = !loading) { Text("重试") }
                    }
                    summary == null -> Text("Codex 没有返回额度重置数据。", color = MaterialTheme.colorScheme.onSurfaceVariant)
                    else -> {
                        Text("可用数量：$count · 当前可使用：$applicableCount", style = MaterialTheme.typography.titleMedium)
                        Text("执行成功后会立即重置后端判定为符合条件的 Codex 额度窗口，并消耗一次可用重置。", style = MaterialTheme.typography.bodySmall)
                        resetOutcomeText(result.optString("outcome"))?.let {
                            Text(it, color = if (result.optString("outcome") == "reset") MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        credits.forEach { credit ->
                            val available = credit.optString("status") == "available"
                            val title = credit.optString("title").ifBlank { "Codex 额度重置" }
                            OutlinedCard(Modifier.fillMaxWidth()) {
                                Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Text(title, Modifier.weight(1f), style = MaterialTheme.typography.titleSmall)
                                        Text(if (available) "可用" else credit.optString("status", "状态未知"), style = MaterialTheme.typography.labelMedium,
                                            color = if (available) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant)
                                    }
                                    credit.optString("description").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
                                    credit.optLong("grantedAt").takeIf { it > 0 }?.let { Text("获得：${resetCreditTime(it)}", style = MaterialTheme.typography.labelSmall) }
                                    credit.optLong("expiresAt").takeIf { it > 0 }?.let { Text("有效期至：${resetCreditTime(it)}", style = MaterialTheme.typography.labelSmall) }
                                    if (available) Button(onClick = { confirm = ResetCreditChoice(credit.getString("id"), title) }, enabled = !using && applicableCount > 0) {
                                        Text(if (using) "正在使用…" else "使用")
                                    }
                                }
                            }
                        }
                        if (count > 0 && credits.none { it.optString("status") == "available" }) {
                            Text("服务端只返回了可用数量，没有返回具体条目。可以让 Codex 选择下一次可用重置。", style = MaterialTheme.typography.bodySmall)
                            Button(onClick = { confirm = ResetCreditChoice(null, "下一次可用额度重置") }, enabled = !using && applicableCount > 0) {
                                Text(if (using) "正在使用…" else "使用一次额度重置")
                            }
                        }
                        if (count == 0L) Text("当前没有可用的额度重置。", color = MaterialTheme.colorScheme.onSurfaceVariant)
                        else if (applicableCount == 0L) Text("当前额度窗口暂不符合重置条件。", color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
                }
            }
        },
        confirmButton = {},
        dismissButton = { TextButton(onClick = close, enabled = !using) { Text("关闭") } },
    )
    confirm?.let { choice ->
        ConfirmDialog("使用额度重置", "将使用“${choice.title}”。此操作会立即消耗一次可用重置，不能撤销；如果当前没有符合条件的额度窗口，Codex 会拒绝重置。", { confirm = null }) {
            model.consumeWorkspaceResetCredit(id, choice.id); confirm = null
        }
    }
}

@Composable
fun CodexSwitchingDialog(model: HermesModel) {
    if (!model.switchingAccount) return
    androidx.compose.ui.window.Dialog(onDismissRequest = {}, properties = androidx.compose.ui.window.DialogProperties(dismissOnBackPress = false, dismissOnClickOutside = false)) {
        Surface(shape = MaterialTheme.shapes.large) {
            Column(Modifier.fillMaxWidth().padding(24.dp), horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(16.dp)) {
                CircularProgressIndicator()
                Text("正在切换工作空间", style = MaterialTheme.typography.titleMedium)
                Text("正在重启 Codex、更新登录身份并恢复连接，请稍候。", style = MaterialTheme.typography.bodyMedium)
            }
        }
    }
}

@Composable
fun CodexLoginDialog(model: HermesModel) {
    if (!model.loginVisible) return
    val info = model.loginInfo
    val context = LocalContext.current
    AlertDialog(
        onDismissRequest = { model.dismissLogin() },
        title = { Text(if (info?.optBoolean("completed") == true) "登录结果" else "登录工作空间") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                when {
                    model.loginStarting -> {
                        CircularProgressIndicator(Modifier.size(28.dp))
                        Text("正在获取官方登录验证码…")
                    }
                    model.loginError != null -> Text(model.loginError!!, color = MaterialTheme.colorScheme.error)
                    info != null && !info.optBoolean("completed") -> {
                        Text("打开官方登录页，输入下方验证码，并选择需要保存的个人或团队工作空间。这里只保存登录，切换时才会重启电脑 Codex。")
                        SelectionContainer { Text(info.optString("userCode"), style = MaterialTheme.typography.headlineSmall) }
                        Text("如官方页面不允许设备验证码登录，请先在电脑或 CC Switch 登录目标空间，再使用“同步电脑当前登录”。", style = MaterialTheme.typography.bodySmall)
                    }
                    info?.optBoolean("success") == true -> Text("工作空间登录已保存，可返回工作空间列表切换。")
                }
            }
        },
        confirmButton = {
            if (model.loginError != null) TextButton(onClick = { model.beginAccountLogin("", true) {} }) { Text("重试") }
            else if (info != null && !info.optBoolean("completed")) TextButton(onClick = {
                context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(info.getString("verificationUrl"))))
            }) { Text("打开官方登录页") }
        },
        dismissButton = { TextButton(onClick = { model.dismissLogin() }) { Text("关闭") } },
    )
}

@Composable
fun CodexQuestions(request: JSONObject, busy: Boolean = false, submit: (JSONObject) -> Unit) {
    var answers by remember(request.optString("request_id")) { mutableStateOf(mapOf<String, String>()) }
    var multiple by remember(request.optString("request_id")) { mutableStateOf(mapOf<String, List<String>>()) }
    val questions = request.array("questions").objects()
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        questions.forEachIndexed { index, question ->
            val id = question.getString("id")
            if (index > 0) HorizontalDivider(Modifier.padding(vertical = 8.dp))
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Surface(shape = MaterialTheme.shapes.small, color = MaterialTheme.colorScheme.primaryContainer) {
                    Text("${index + 1}", Modifier.padding(horizontal = 9.dp, vertical = 4.dp),
                        style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onPrimaryContainer)
                }
                Text(question.optString("question"), style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
            }
            question.array("options").objects().forEach { option ->
                val label = option.optString("label")
                val multi = question.optBoolean("multiSelect")
                val selected = if (multi) label in multiple[id].orEmpty() else answers[id] == label
                Surface(shape = MaterialTheme.shapes.medium,
                    color = if (selected) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.surfaceContainerLow,
                    border = BorderStroke(1.dp, if (selected) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant)) {
                    Row(Modifier.fillMaxWidth().selectable(selected = selected, role = Role.RadioButton,
                        onClick = { if (multi) multiple = multiple + (id to (if (selected) multiple[id].orEmpty() - label else multiple[id].orEmpty() + label)) else answers = answers + (id to label) }).padding(vertical = 6.dp, horizontal = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                        if (multi) Checkbox(selected, onCheckedChange = null, modifier = Modifier.padding(10.dp)) else RadioButton(selected, onClick = null, modifier = Modifier.padding(10.dp))
                        Column(Modifier.weight(1f)) {
                            Text(option.optString("label"), style = MaterialTheme.typography.bodyMedium)
                            if (option.optString("description").isNotBlank()) Text(option.optString("description"), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                }
            }
            OutlinedTextField(answers[id].orEmpty(), { answers = answers + (id to it) }, label = { Text(if (question.array("options").length() > 0) "或输入其他回答" else "你的回答") }, modifier = Modifier.fillMaxWidth(),
                visualTransformation = if (question.optBoolean("isSecret")) androidx.compose.ui.text.input.PasswordVisualTransformation() else androidx.compose.ui.text.input.VisualTransformation.None)
        }
        Button(onClick = {
            val body = JSONObject()
            questions.forEach { question -> val id = question.getString("id"); body.put(id, obj("answers" to org.json.JSONArray(agentQuestionAnswers(question, answers[id].orEmpty(), multiple[id].orEmpty())))) }
            submit(body)
        }, modifier = Modifier.fillMaxWidth(), enabled = !busy && questions.all { agentQuestionAnswers(it, answers[it.getString("id")].orEmpty(), multiple[it.getString("id")].orEmpty()).isNotEmpty() }) { Text("发送回答") }
    }
}
