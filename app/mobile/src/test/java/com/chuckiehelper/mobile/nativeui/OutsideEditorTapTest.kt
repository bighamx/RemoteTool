package com.chuckiehelper.mobile.nativeui

import android.os.SystemClock
import android.view.MotionEvent
import android.view.inputmethod.InputMethodManager
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.test.*
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.compose.ui.unit.dp
import com.chuckiehelper.mobile.NativeActivity
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [28], qualifiers = "w360dp-h800dp-mdpi", application = android.app.Application::class)
@GraphicsMode(GraphicsMode.Mode.LEGACY)
class OutsideEditorTapTest {
    @get:Rule val compose = createAndroidComposeRule<NativeActivity>()
    private var clicks = 0

    private fun setupEditors() {
        androidx.test.platform.app.InstrumentationRegistry.getInstrumentation().setInTouchMode(true)
        compose.runOnUiThread { compose.activity.setContent {
            MaterialTheme { OutsideEditorFocusBridge { ImeEditingCompat {
                var first by remember { mutableStateOf("Draft stays intact") }
                var second by remember { mutableStateOf("") }
                Column(Modifier.fillMaxSize().padding(16.dp)) {
                    Box(Modifier.fillMaxWidth().height(120.dp).testTag("background"))
                    BasicTextField(first, { first = it }, Modifier.fillMaxWidth().height(64.dp).testTag("first"))
                    BasicTextField(second, { second = it }, Modifier.fillMaxWidth().height(64.dp).testTag("second"))
                    Button({ clicks++ }, Modifier.testTag("action")) { Text("Action") }
                }
            } } }
        } }
        compose.runOnUiThread { compose.activity.window.decorView.dispatchWindowFocusChanged(true) }
        compose.waitForIdle()
    }

    private fun gesture(tag: String, drag: Boolean = false, longPress: Boolean = false) {
        val bounds = compose.onNodeWithTag(tag).fetchSemanticsNode().boundsInWindow
        val point = bounds.center
        compose.runOnIdle {
            val down = SystemClock.uptimeMillis()
            fun send(action: Int, at: Long, x: Float, y: Float) {
                val event = MotionEvent.obtain(down, at, action, x, y, 0)
                try { compose.activity.dispatchTouchEvent(event) } finally { event.recycle() }
            }
            send(MotionEvent.ACTION_DOWN, down, point.x, point.y)
            if (drag) send(MotionEvent.ACTION_MOVE, down + 30, point.x, point.y + 48)
            send(MotionEvent.ACTION_UP, down + if (longPress) 700 else 60, point.x, point.y + if (drag) 48 else 0)
        }
        androidx.compose.runtime.snapshots.Snapshot.sendApplyNotifications()
        compose.mainClock.advanceTimeByFrame()
        compose.waitForIdle()
    }

    private fun focusFirst() {
        gesture("first")
        compose.onNodeWithTag("first").assertIsFocused()
        compose.runOnIdle {
            compose.activity.getSystemService(InputMethodManager::class.java)
                .showSoftInput(compose.activity.currentFocus, 0)
        }
    }

    @Test fun backgroundTapClearsRealComposeFocusAndHidesKeyboardWithoutChangingDraft() {
        setupEditors(); focusFirst()
        gesture("background")
        compose.onNodeWithTag("first").assertIsNotFocused().assertTextEquals("Draft stays intact")
        compose.runOnIdle { assertFalse(shadowOf(compose.activity.getSystemService(InputMethodManager::class.java)).isSoftInputVisible) }
    }

    @Test fun outsideButtonStillActivatesOnTheSameTap() {
        setupEditors(); focusFirst()
        gesture("action")
        compose.onNodeWithTag("first").assertIsNotFocused()
        compose.runOnIdle { assertEquals(1, clicks) }
    }

    @Test fun tappingInsideOrSwitchingEditorsKeepsTheCorrectEditorActive() {
        setupEditors(); focusFirst()
        gesture("first")
        compose.onNodeWithTag("first").assertIsFocused()
        gesture("second")
        compose.onNodeWithTag("second").assertIsFocused()
        compose.onNodeWithTag("first").assertTextEquals("Draft stays intact")
        compose.runOnIdle { assertTrue(shadowOf(compose.activity.getSystemService(InputMethodManager::class.java)).isSoftInputVisible) }
    }

    @Test fun draggingAndLongPressingOutsideDoNotStealSelectionFocus() {
        setupEditors(); focusFirst()
        gesture("background", drag = true)
        compose.onNodeWithTag("first").assertIsFocused()
        gesture("background", longPress = true)
        compose.onNodeWithTag("first").assertIsFocused()
    }
}
