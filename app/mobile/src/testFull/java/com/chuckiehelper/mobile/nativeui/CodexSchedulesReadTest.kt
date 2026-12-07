package com.chuckiehelper.mobile.nativeui

import android.app.Application
import android.os.Looper
import androidx.lifecycle.ViewModelStore
import java.net.InetAddress
import java.net.ServerSocket
import java.util.UUID
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import org.json.JSONArray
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
class CodexSchedulesReadTest {
    private fun await(condition: () -> Boolean) {
        val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(8)
        while (!condition() && System.nanoTime() < deadline) {
            shadowOf(Looper.getMainLooper()).idleFor(20, TimeUnit.MILLISECONDS)
            Thread.sleep(10)
        }
        assertTrue("Schedule operation did not finish", condition())
    }

    private fun items(id: String) = obj("items" to JSONArray().put(obj("id" to id, "status" to "pending", "created_at" to 1)))

    private class Fixture(val reply: (String) -> Pair<Int, JSONObject>) : AutoCloseable {
        val requests = CopyOnWriteArrayList<String>()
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
                            while (reader.readLine().orEmpty().isNotEmpty()) { }
                            requests += request
                            val (status, body) = reply(request)
                            val bytes = body.toString().toByteArray()
                            it.getOutputStream().apply {
                                write("HTTP/1.1 $status Result\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\nConnection: close\r\n\r\n".toByteArray())
                                write(bytes)
                                flush()
                            }
                        }
                    }
                }
            } catch (_: java.io.IOException) { }
        }.apply { isDaemon = true; start() }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
        private val app = RuntimeEnvironment.getApplication()
        private val device = "schedule-test-${UUID.randomUUID()}"
        private val prefs = app.getSharedPreferences("codex-$device", 0).apply {
            edit().putString("session", "one").commit()
        }
        val model = HermesModel(app, device, "codex")
        private val models = ViewModelStore().apply { put("schedule", model) }
        init {
            HermesModel::class.java.getDeclaredField("api").apply { isAccessible = true }.set(model,
                NativeApi("http://127.0.0.1:${server.localPort}", noRetry = true))
        }
        override fun close() {
            scope.cancel(); models.clear(); server.close(); workers.shutdownNow(); listener.join(1000)
            prefs.edit().clear().commit()
        }
    }

    @Test fun transientReadRetriesOnceBeforeShowingAnError() {
        val calls = AtomicInteger()
        Fixture { if (calls.incrementAndGet() == 1) 503 to obj("message" to "temporarily unavailable") else 200 to items("recovered") }.use { fixture ->
            val job = fixture.scope.launch { fixture.model.loadSchedules() }
            await { job.isCompleted }
            assertEquals(2, calls.get())
            assertEquals("recovered", fixture.model.schedules.single().getString("id"))
            assertNull(fixture.model.schedulesReadError)
            assertFalse(fixture.model.schedulesLoading)
            assertTrue(fixture.requests.all { it.startsWith("GET /api/codex/schedules?sessionId=one ") })
        }
    }

    @Test fun persistentFailureKeepsRecordsAndTheNextReadClearsTheError() {
        val fail = AtomicBoolean(false)
        Fixture { if (fail.get()) 503 to obj("message" to "temporarily unavailable") else 200 to items("retained") }.use { fixture ->
            var job = fixture.scope.launch { fixture.model.loadSchedules() }
            await { job.isCompleted }
            fail.set(true)
            job = fixture.scope.launch { fixture.model.loadSchedules() }
            await { job.isCompleted }
            assertEquals(3, fixture.requests.size)
            assertEquals("retained", fixture.model.schedules.single().getString("id"))
            assertNotNull(fixture.model.schedulesReadError)
            fail.set(false)
            job = fixture.scope.launch { fixture.model.loadSchedules() }
            await { job.isCompleted }
            assertNull(fixture.model.schedulesReadError)
        }
    }

    @Test fun duplicateReadsCoalesceButCancellationForcesAFreshRead() {
        val release = CountDownLatch(1)
        val reads = AtomicInteger()
        Fixture { request ->
            if (request.startsWith("DELETE ")) 200 to obj()
            else if (reads.incrementAndGet() == 1) {
                check(release.await(8, TimeUnit.SECONDS))
                200 to items("old")
            } else 200 to items("fresh")
        }.use { fixture ->
            try {
                val first = fixture.scope.launch { fixture.model.loadSchedules() }
                await { reads.get() == 1 }
                val duplicate = fixture.scope.launch { fixture.model.loadSchedules() }
                await { duplicate.isCompleted }
                assertEquals(1, reads.get())
                val cancel = fixture.scope.launch { assertTrue(fixture.model.cancelSchedule("item")) }
                await { cancel.isCompleted }
                assertEquals("fresh", fixture.model.schedules.single().getString("id"))
                release.countDown()
                await { first.isCompleted }
                assertEquals("fresh", fixture.model.schedules.single().getString("id"))
                assertEquals(1, fixture.requests.count { it.startsWith("DELETE ") })
                assertEquals(2, reads.get())
                assertNull(fixture.model.schedulesReadError)
            } finally { release.countDown() }
        }
    }
}
