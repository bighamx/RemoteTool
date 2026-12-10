package com.chuckiehelper.mobile

import android.os.Bundle
import android.content.Intent
import androidx.activity.viewModels
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.lifecycle.viewmodel.compose.viewModel
import com.chuckiehelper.mobile.nativeui.NativeApp
import com.chuckiehelper.mobile.nativeui.receiveEditionIntent
import com.chuckiehelper.mobile.nativeui.CloudAccountModel
import com.chuckiehelper.mobile.nativeui.ImeEditingCompat
import com.chuckiehelper.mobile.nativeui.OutsideEditorTap
import com.chuckiehelper.mobile.nativeui.OutsideEditorFocusBridge
import android.view.MotionEvent
import android.view.View

class NativeActivity : ComponentActivity() {
    private val cloud: CloudAccountModel by viewModels()
    private var composeEditorView: View? = null
    private var composeEditorActive: () -> Boolean = { false }
    private val outsideEditorTap = OutsideEditorTap {
        currentFocus?.takeIf { it.onCheckIsTextEditor() } ?: composeEditorView?.takeIf { composeEditorActive() }
    }

    internal fun registerEditorFocusClearer(view: View, active: () -> Boolean, clear: (View) -> Boolean): () -> Unit {
        composeEditorView = view
        composeEditorActive = active
        outsideEditorTap.clearComposeFocus = clear
        return { if (outsideEditorTap.clearComposeFocus === clear) {
            outsideEditorTap.clearComposeFocus = null
            composeEditorView = null
            composeEditorActive = { false }
        } }
    }

    override fun dispatchTouchEvent(event: MotionEvent): Boolean {
        outsideEditorTap.beforeDispatch(event)
        val handled = super.dispatchTouchEvent(event)
        outsideEditorTap.afterDispatch(event)
        return handled
    }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        if (savedInstanceState == null && !receiveCloud(intent)) receiveEditionIntent(this, intent)
        setContent { OutsideEditorFocusBridge { ImeEditingCompat { NativeApp(viewModel()) } } }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (!receiveCloud(intent)) receiveEditionIntent(this, intent)
    }

    private fun receiveCloud(intent: Intent): Boolean =
        com.chuckiehelper.mobile.nativeui.CloudCallbackRouter.forwardIfNeeded(this, intent.data) || cloud.receiveCallback(intent.data)
}
