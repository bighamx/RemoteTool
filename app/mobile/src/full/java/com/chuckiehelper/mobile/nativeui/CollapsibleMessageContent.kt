package com.chuckiehelper.mobile.nativeui

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.layout.SubcomposeLayout
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp

/**
 * 单条消息气泡的折叠阈值：内容自然高度超过它时默认折叠，点击展开。
 * 800dp 约 38 行正文——再长的回答整段铺开会把时间线撑到几千像素。
 */
internal val MessageCollapseHeight: Dp = 800.dp

/**
 * 包住一条消息的正文：自然高度不超过 [maxCollapsedHeight] 时原样显示；
 * 超过时默认折叠到 [maxCollapsedHeight]（clipToBounds 截断），底部出现「展开全文」，
 * 点击展开（也可直接点气泡本体），展开后变「收起」。
 *
 * 用 SubcomposeLayout 先以无限高度量一次自然高度再决定是否截断：直接 heightIn(max=…)
 * 只能截断，无法知道内容是否真的溢出，「展开全文」按钮就无从出现。
 *
 * [collapseKey] 是这条消息的稳定标识（messageUid / localKey / serverId）：
 * 流式追加正文不会重置展开状态，切换到另一条消息才重新从头折叠。
 */
@Composable
internal fun CollapsibleMessageContent(
    collapseKey: Any?,
    modifier: Modifier = Modifier,
    maxCollapsedHeight: Dp = MessageCollapseHeight,
    content: @Composable () -> Unit,
) {
    var expanded by remember(collapseKey) { mutableStateOf(false) }
    var overflowing by remember(collapseKey) { mutableStateOf(false) }
    val density = LocalDensity.current
    Column(modifier.fillMaxWidth()) {
        SubcomposeLayout(Modifier.fillMaxWidth().clipToBounds()) { constraints ->
            val limit = with(density) { maxCollapsedHeight.roundToPx() }
            val body = subcompose("body") {
                Box(
                    Modifier.fillMaxWidth()
                        .clickable(enabled = overflowing && !expanded, onClickLabel = "展开全文") { expanded = true },
                ) { content() }
            }.map { it.measure(Constraints(0, constraints.maxWidth, 0, Constraints.Infinity)) }
            val natural = body.maxOfOrNull { it.height } ?: 0
            val over = natural > limit
            if (over != overflowing) overflowing = over
            val shown = if (over && !expanded) limit else natural
            val toggle = if (over) subcompose("toggle") {
                Text(
                    text = if (expanded) "收起 ▴" else "展开全文 ▾",
                    color = MaterialTheme.colorScheme.primary,
                    style = MaterialTheme.typography.labelLarge,
                    modifier = Modifier
                        .clickable { expanded = !expanded }
                        .padding(horizontal = 14.dp, vertical = 6.dp),
                )
            }.map { it.measure(Constraints(0, constraints.maxWidth, 0, Constraints.Infinity)) } else emptyList()
            val toggleHeight = toggle.maxOfOrNull { it.height } ?: 0
            layout(constraints.maxWidth, shown + toggleHeight) {
                body.forEach { it.placeRelative(0, 0) }
                toggle.forEach { it.placeRelative(0, shown) }
            }
        }
    }
}
