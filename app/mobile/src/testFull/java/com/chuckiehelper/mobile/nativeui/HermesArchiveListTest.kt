package com.chuckiehelper.mobile.nativeui

import android.app.Application
import android.os.Looper
import androidx.lifecycle.ViewModelStore
import java.net.InetAddress
import java.net.ServerSocket
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.LooperMode

@RunWith(RobolectricTestRunner::class)
@Config(sdk = [28], application = Application::class)
@LooperMode(LooperMode.Mode.PAUSED)
class HermesArchiveListTest {
    private fun await(condition: () -> Boolean) {
        val deadline = System.nanoTime() + 8_000_000_000L
        while (!condition() && System.nanoTime() < deadline) {
            shadowOf(Looper.getMainLooper()).idle()
            Thread.sleep(10)
        }
        assertTrue("Archive request did not complete", condition())
    }

    @Test fun archivedPagesAndBackgroundPollingStayInTheSelectedView() {
        val server = ServerSocket(0, 10, InetAddress.getByName("127.0.0.1"))
        val paths = CopyOnWriteArrayList<String>()
        val responder = Thread {
            try {
                while (!server.isClosed) server.accept().use { socket ->
                    val reader = socket.getInputStream().bufferedReader()
                    val path = reader.readLine().split(' ')[1]
                    paths += path
                    while (reader.readLine().orEmpty().isNotEmpty()) { }
                    val body = if (path.contains("/sessions/archived")) {
                        val second = path.contains("offset=50")
                        obj("data" to JSONArray().put(obj("id" to (if (second) "older" else "archived"), "archived" to true, "source" to "cli")),
                            "has_more" to !second, "limit" to 50, "offset" to if (second) 50 else 0)
                    } else obj()
                    val bytes = body.toString().toByteArray()
                    socket.getOutputStream().apply {
                        write("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n".toByteArray())
                        write(bytes)
                        flush()
                    }
                }
            } catch (_: java.io.IOException) { }
        }.apply { isDaemon = true; start() }
        val app = RuntimeEnvironment.getApplication()
        val device = "archive-${UUID.randomUUID()}"
        val prefs = app.getSharedPreferences("hermes-$device", 0)
        val offline = "[{\"id\":\"current-offline\"}]"
        prefs.edit().putString("offlineSessions", offline).commit()
        val model = HermesModel(app, device, "hermes")
        val models = ViewModelStore().apply { put("archive", model) }
        HermesModel::class.java.getDeclaredField("api").apply { isAccessible = true }.set(model, NativeApi("http://127.0.0.1:${server.localPort}"))
        try {
            model.setSessionArchiveView(true)
            await { !model.sessionListRefreshing && model.sessions.any { it.optString("id") == "archived" } }
            assertTrue(model.hasMore)
            val more = model.moreSessions()
            await { more.isCompleted }
            assertTrue(model.sessions.any { it.optString("id") == "older" })
            assertFalse(model.hasMore)
            val poll = model.pollSessionStates()
            await { poll.isCompleted }
            assertTrue(model.sessions.any { it.optString("id") == "older" })
            assertTrue(paths.any { it.contains("/sessions/archived?offset=50") })
            assertFalse(paths.any { it == "/api/hermes/sessions" })
            assertTrue(model.sessions.all { it.optBoolean("archived") })
            assertEquals(offline, prefs.getString("offlineSessions", null))
        } finally {
            models.clear()
            server.close()
            responder.join(1000)
            app.getSharedPreferences("hermes-$device", 0).edit().clear().commit()
        }
    }
}
