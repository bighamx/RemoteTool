package com.chuckiehelper.mobile.nativeui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.widget.TextView
import android.view.MotionEvent
import android.view.ViewConfiguration
import android.text.Spanned
import android.text.Layout
import android.text.style.ClickableSpan
import android.util.TypedValue
import kotlin.math.ceil
import kotlin.math.max
import kotlin.math.min
import io.noties.markwon.Markwon
import io.noties.markwon.ext.tables.TableRowSpan
import io.noties.markwon.ext.tables.TableSpan

internal fun messageFooterFits(lastLineRight: Float, width: Int, footerWidth: Float, gap: Float): Boolean =
    lastLineRight + footerWidth + gap <= width + 0.5f

/** Draw metadata outside selectable Markdown; reserve its space using real line metrics. */
internal class MessageTextView(context: Context) : TextView(context) {
    init {
        // Chat output includes long paths, URLs and machine-generated tokens.
        // The theme's optimal paragraph breaking can spend seconds in Minikin
        // (WordBreaker/breakLineOptimal) while measuring a selectable message.
        // Greedy wrapping preserves the source and uses bounded line decisions.
        breakStrategy = android.graphics.text.LineBreaker.BREAK_STRATEGY_SIMPLE
        hyphenationFrequency = Layout.HYPHENATION_FREQUENCY_NONE
    }

    var onBubbleTap: ((androidx.compose.ui.geometry.Offset) -> Unit)? = null
    /** 已应用到视图的链接色：recomposition 高频期跳过同值 setLinkTextColor 的无效重绘。 */
    var appliedLinkColor: Int = 0
    private var renderedSource: String? = null
    private var renderedMarkdown = false
    private var renderedMarkwon: Markwon? = null

    fun renderMarkdown(source: String, parsed: Spanned, markwon: Markwon) {
        if (renderedSource == source && renderedMarkdown && renderedMarkwon === markwon) return
        markwon.setParsedMarkdown(this, parsed)
        renderedSource = source
        renderedMarkdown = true
        renderedMarkwon = markwon
    }

    fun renderMessage(source: String, markdown: Boolean, markwon: Markwon) {
        if (renderedSource == source && renderedMarkdown == markdown && (!markdown || renderedMarkwon === markwon)) return
        val previous = renderedSource
        if (markdown) markwon.setMarkdown(this, source)
        else if (!renderedMarkdown && previous != null && source.startsWith(previous))
            append(source, previous.length, source.length)
        else setText(source, BufferType.EDITABLE)
        renderedSource = source
        renderedMarkdown = markdown
        renderedMarkwon = if (markdown) markwon else null
    }

    // Read-only messages have no caret to follow. TextView's pre-draw otherwise
    // reveals its collapsed selection after each update, scrolling the Compose
    // list towards the old cursor while chat following scrolls towards the tail.
    // A real text selection still needs native scrolling for its handles.
    override fun bringPointIntoView(offset: Int): Boolean =
        hasSelection() && super.bringPointIntoView(offset)


    private val tap = BubbleTapGesture(ViewConfiguration.get(context).scaledTouchSlop.toFloat(), ViewConfiguration.getLongPressTimeout().toLong())
    private var pressedLink: ClickableSpan? = null
    private fun linkAt(event: MotionEvent): ClickableSpan? {
        val styled = text as? Spanned ?: return null
        val lines = layout ?: return null
        val x = event.x - totalPaddingLeft + scrollX
        val y = event.y - totalPaddingTop + scrollY
        // Footer and padding must not resolve to the nearest link character.
        if (y < 0 || y >= lines.height) return null
        val line = lines.getLineForVertical(y.toInt())
        if (x < lines.getLineLeft(line) || x > lines.getLineRight(line)) return null
        val offset = lines.getOffsetForHorizontal(line, x)
        return styled.getSpans(offset, offset, ClickableSpan::class.java).firstOrNull {
            styled.getSpanStart(it) <= offset && offset < styled.getSpanEnd(it)
        }
    }
    override fun onTouchEvent(event: MotionEvent): Boolean {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                tap.down(event.x, event.y, event.eventTime)
                pressedLink = linkAt(event)
                if (hasSelection()) tap.cancel()
            }
            MotionEvent.ACTION_MOVE -> tap.move(event.x, event.y)
            MotionEvent.ACTION_CANCEL, MotionEvent.ACTION_POINTER_DOWN -> { tap.cancel(); pressedLink = null }
        }
        val clicked = event.actionMasked == MotionEvent.ACTION_UP && tap.up(event.x, event.y, event.eventTime) && !hasSelection()
        if (event.actionMasked == MotionEvent.ACTION_UP) {
            val link = pressedLink
            pressedLink = null
            if (clicked && link != null && linkAt(event) === link) {
                // Selectable TextView uses selection movement, not link movement.
                // Dispatch exactly once and cancel its native touch sequence so
                // it cannot also open the link or activate the bubble menu.
                val cancel = MotionEvent.obtain(event).apply { action = MotionEvent.ACTION_CANCEL }
                try { super.onTouchEvent(cancel) } finally { cancel.recycle() }
                link.onClick(this)
                return true
            }
            if (link != null) return super.onTouchEvent(event)
        }
        val handled = super.onTouchEvent(event)
        if (clicked) onBubbleTap?.let { action ->
            val location = IntArray(2)
            getLocationInWindow(location)
            val point = androidx.compose.ui.geometry.Offset(location[0] + event.x, location[1] + event.y)
            post { action(point) }
        }
        return handled
    }
    private val footerPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private var footer = ""
    private var footerBaseline = 0f
    private var footerWidth = 0f
    private val gap get() = 8f * resources.displayMetrics.density

    fun setFooter(value: String, color: Int) {
        val size = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 10f, resources.displayMetrics)
        if (footer != value || footerPaint.color != color || footerPaint.textSize != size) {
            footer = value
            footerPaint.color = color
            footerPaint.textSize = size
            footerWidth = footerPaint.measureText(value)
            requestLayout()
            invalidate()
        }
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        super.onMeasure(widthMeasureSpec, heightMeasureSpec)
        val maxWidth = when (MeasureSpec.getMode(widthMeasureSpec)) {
            MeasureSpec.UNSPECIFIED -> Int.MAX_VALUE
            else -> MeasureSpec.getSize(widthMeasureSpec)
        }
        // Markwon 的表格在测量阶段报不出真实宽度，wrap-content 的 TextView 会被压成
        // 很窄的一条，列里每个字符都被折行。带表格的消息直接按可用宽度铺满。
        val spannedText = text as? Spanned
        val table = spannedText != null && (spannedText.getSpans(0, text.length, TableRowSpan::class.java).isNotEmpty() || spannedText.getSpans(0, text.length, TableSpan::class.java).isNotEmpty())
        if (table && maxWidth != Int.MAX_VALUE && measuredWidth != maxWidth)
            super.onMeasure(MeasureSpec.makeMeasureSpec(maxWidth, MeasureSpec.EXACTLY), heightMeasureSpec)
        if (footer.isEmpty()) return
        // A short bubble grows horizontally to include metadata, instead of adding a line.
        val textLayout = layout ?: return
        val last = textLayout.lineCount - 1
        if (last < 0) return
        val desiredWidth = max(measuredWidth, ceil(textLayout.getLineRight(last) + gap + footerWidth).toInt())
        val width = min(desiredWidth, maxWidth)
        if (width != measuredWidth)
            super.onMeasure(MeasureSpec.makeMeasureSpec(width, MeasureSpec.EXACTLY), heightMeasureSpec)
        val finalLayout = layout ?: return
        val finalLine = finalLayout.lineCount - 1
        val metrics = footerPaint.fontMetrics
        if (messageFooterFits(finalLayout.getLineRight(finalLine), measuredWidth, footerWidth, gap)) {
            footerBaseline = finalLayout.getLineBaseline(finalLine).toFloat()
        } else {
            val top = max(measuredHeight, finalLayout.getLineBottom(finalLine))
            footerBaseline = top - metrics.ascent
            setMeasuredDimension(measuredWidth, top + ceil(metrics.descent - metrics.ascent).toInt())
        }
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        if (footer.isNotEmpty()) canvas.drawText(footer, width - footerWidth, footerBaseline, footerPaint)
    }
}
