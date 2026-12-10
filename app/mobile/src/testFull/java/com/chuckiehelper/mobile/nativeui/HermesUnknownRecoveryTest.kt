package com.chuckiehelper.mobile.nativeui

import android.app.Application
import android.os.Looper
import androidx.lifecycle.ViewModelStore
import java.net.InetAddress
import java.net.ServerSocket
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import org.json.JSONObject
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
class HermesUnknownRecoveryTest {
    private fun await(condition: () -> Boolean) {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(8)
        while (!condition() && System.nanoTime() < deadline) {
            shadowOf(Looper.getMainLooper()).idleFor(20, TimeUnit.MILLISECONDS)
            Thread.sleep(10)
        }
        assertTrue("Recovery operation did not finish", condition())
    }

    private class Fixture : AutoCloseable {
        val requests = CopyOnWriteArrayList<Pair<String, String>>()
        val receipt = obj("run_id" to "old", "session_id" to "one", "status" to "unknown", "admission_id" to "native-admission", "execution_generation" to 5)
        private val server = ServerSocket(0, 10, InetAddress.getByName("127.0.0.1"))
        private val workers = Executors.newCachedThreadPool { Thread(it).apply { isDaemon = true } }
        private val listener = Thread {
            try {
                while (!server.isClosed) {
                    val socket = server.accept()
                    workers.execute {
                        socket.use {
                            val reader = it.getInputStream().bufferedReader()
                            val request = reader.readLine()
                            var length = 0
                            while (true) {
                                val header = reader.readLine().orEmpty()
                                if (header.isEmpty()) break
                                if (header.startsWith("Content-Length:", true)) length = header.substringAfter(':').trim().toInt()
                            }
                            val chars = CharArray(length)
                            var read = 0
                            while (read < length) { val count = reader.read(chars, read, length - read); if (count < 0) break; read += count }
                            requests += request to String(chars, 0, read)
                            val post = request.startsWith("POST ")
                            val body = if (post) obj("message" to "execution changed") else receipt
                            val bytes = body.toString().toByteArray()
                            it.getOutputStream().apply {
                                write("HTTP/1.1 ${if (post) 409 else 200} Result\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n".toByteArray())
                                write(bytes); flush()
                            }
                        }
                    }
                }
            } catch (_: java.io.IOException) { }
        }.apply { isDaemon = true; start() }
        private val app = RuntimeEnvironment.getApplication()
        private val device = "unknown-${UUID.randomUUID()}"
        private val prefs = app.getSharedPreferences("hermes-$device", 0).apply {
            edit().putString("session", "one").putString("run", "old").putString("runSession", "one").commit()
        }
        val model = HermesModel(app, device, "hermes")
        val alternateConnection get() = NativeApi("http://localhost:${server.localPort}", noRetry = true)
        private val models = ViewModelStore().apply { put("recovery", model) }
        init {
            HermesModel::class.java.getDeclaredField("api").apply { isAccessible = true }.set(model, NativeApi("http://127.0.0.1:${server.localPort}", noRetry = true))
            model.capabilities.put("chuckie_features", obj("run_unknown_resolution" to true))
        }
        override fun close() {
            model.setObserving(false); models.clear(); server.close(); workers.shutdownNow(); listener.join(1000)
            prefs.edit().clear().commit()
        }
    }

    @Test fun pollingUnknownStateNeverDiscardsTheNativeTurnAutomatically() {
        Fixture().use { fixture ->
            fixture.model.setObserving(true)
            await { fixture.model.hermesRecovery != null }
            assertEquals("old", fixture.model.runId)
            assertEquals("上轮结果待确认", fixture.model.state)
            assertTrue(fixture.model.canRecoverHermesRun)
            assertTrue(fixture.requests.none { it.first.startsWith("POST ") })
        }
    }

    @Test fun switchingConnectionsClearsThePreviousRecoveryReceipt() {
        Fixture().use { fixture ->
            fixture.model.observeHermesRecovery(fixture.receipt)
            assertNotNull(fixture.model.hermesRecovery)
            fixture.model.bind(fixture.alternateConnection)
            assertNull(fixture.model.hermesRecovery)
            assertFalse(fixture.model.canRecoverHermesRun)
            assertTrue(fixture.requests.none { it.first.startsWith("POST ") })
        }
    }

    @Test fun explicitRecoveryUsesNativeFencingAndRetainsStateOnConflict() {
        Fixture().use { fixture ->
            fixture.model.setObserving(true)
            await { fixture.model.hermesRecovery != null }
            val recovery = fixture.model.recoverHermesRun(JSONObject(fixture.receipt.toString()))
            await { recovery.isCompleted }
            val posts = fixture.requests.filter { it.first.startsWith("POST ") }
            assertEquals(1, posts.size)
            val body = JSONObject(posts.single().second)
            assertEquals(setOf("admission_id", "execution_generation"), body.keys().asSequence().toSet())
            assertEquals("native-admission", body.getString("admission_id"))
            assertEquals(5, body.getInt("execution_generation"))
            assertNotNull(fixture.model.hermesRecovery)
            assertEquals("old", fixture.model.runId)
            assertTrue(fixture.model.error.orEmpty().contains("恢复结果待核对"))
        }
    }
}
