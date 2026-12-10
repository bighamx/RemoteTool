@file:OptIn(androidx.compose.ui.ExperimentalComposeUiApi::class)

package com.chuckiehelper.mobile.nativeui

import android.graphics.Rect
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.view.inputmethod.InputMethodManager
import android.content.ContextWrapper
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.ui.platform.InterceptPlatformTextInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.PlatformTextInputInterceptor
import com.chuckiehelper.mobile.NativeActivity
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.focusTarget

/** Android view focus and Compose editor focus are separate and must both be cleared. */
@Composable
internal fun OutsideEditorFocusBridge(content: @Composable () -> Unit) {
    val context = LocalContext.current
    val activity = generateSequence(context) { (it as? ContextWrapper)?.baseContext }
        .filterIsInstance<NativeActivity>().firstOrNull()
    val view = LocalView.current
    val backgroundFocus = remember { FocusRequester() }
    val editors = remember { mutableStateOf(0) }
    val interceptor = remember {
        PlatformTextInputInterceptor { request, next ->
            editors.value++
            try { next.startInputMethod(request) } finally { editors.value-- }
        }
    }
    DisposableEffect(activity, view, backgroundFocus) {
        val unregister = activity?.registerEditorFocusClearer(view, { editors.value > 0 }) { editor ->
            // Transfer focus within Compose. Clearing the Android owner can make
            // the platform immediately restore focus to its first editable child.
            if (editor === view) { backgroundFocus.requestFocus(); true } else false
        }
        onDispose { unregister?.invoke() }
    }
    InterceptPlatformTextInput(interceptor) {
        Box(Modifier.fillMaxSize().focusRequester(backgroundFocus).focusTarget()) { content() }
    }
}

/** Observe taps without consuming them, so the same tap still activates its target. */
internal class OutsideEditorTap(private val focusedView: () -> View?) {
    var clearComposeFocus: ((View) -> Boolean)? = null
    private var editor: View? = null
    private var startX = 0f
    private var startY = 0f
    private var downAt = 0L
    private var slopSquared = 0f
    private val bounds = Rect()

    fun beforeDispatch(event: MotionEvent) {
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                editor = null
                val focused = focusedView() ?: return
                // AndroidComposeView exposes its focused composable's rectangle here;
                // using the full host view bounds would treat the entire page as input.
                editorBounds(focused, bounds)
                if (bounds.contains(event.rawX.toInt(), event.rawY.toInt())) return
                editor = focused
                startX = event.rawX; startY = event.rawY; downAt = event.eventTime
                val slop = ViewConfiguration.get(focused.context).scaledTouchSlop.toFloat()
                slopSquared = slop * slop
            }
            MotionEvent.ACTION_MOVE -> {
                val dx = event.rawX - startX; val dy = event.rawY - startY
                if (dx * dx + dy * dy > slopSquared) editor = null
            }
            MotionEvent.ACTION_CANCEL, MotionEvent.ACTION_POINTER_DOWN -> editor = null
        }
    }

    fun afterDispatch(event: MotionEvent) {
        if (event.actionMasked != MotionEvent.ACTION_UP) return
        val previous = editor ?: return
        editor = null
        if (event.eventTime - downAt >= ViewConfiguration.getLongPressTimeout()) return
        val dx = event.rawX - startX; val dy = event.rawY - startY
        if (dx * dx + dy * dy > slopSquared) return
        val focused = focusedView()
        if (focused != null) {
            editorBounds(focused, bounds)
            // Children have already handled the tap. Switching to another editor
            // must retain its new focus and keep the keyboard open.
            if (bounds.contains(event.rawX.toInt(), event.rawY.toInt())) return
        }
        if (clearComposeFocus?.invoke(previous) != true) previous.clearFocus()
        val keyboard = previous.context.getSystemService(InputMethodManager::class.java)
        keyboard?.hideSoftInputFromWindow(previous.windowToken, 0)
    }

    private fun editorBounds(view: View, result: Rect) {
        view.getFocusedRect(result)
        val location = IntArray(2)
        view.getLocationOnScreen(location)
        result.offset(location[0], location[1])
    }
}
