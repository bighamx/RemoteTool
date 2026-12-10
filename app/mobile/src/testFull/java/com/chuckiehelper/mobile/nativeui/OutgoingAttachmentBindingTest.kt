package com.chuckiehelper.mobile.nativeui

import org.json.JSONArray
import org.junit.Assert.*
import org.junit.Test

class OutgoingAttachmentBindingTest {
    private val root = "C:/ProgramData/RemoteTool/codex-attachments/session/outbox/request/"
    private val catalog = (1..31).map { n -> obj("id" to "file-$n", "name" to "$n.txt",
        "mediaPath" to "$root$n.txt", "deliveryRoot" to root.substringBefore("/outbox/"),
        "messageKey" to "request", "outgoing" to true) }
    private val text = "[First](<${root}2.txt>)\n[Second](<${root}11.txt>)\n[Third](<${root}31.txt>)"

    @Test fun finalMessageSelectsThreeDeliveriesFromThirtyOneRunFiles() {
        assertEquals(listOf("file-2", "file-11", "file-31"),
            outgoingMessageFiles(text, "request", emptyList(), catalog).map { it.getString("id") })
        assertEquals(emptyList<String>(), outgoingMessageFiles("No downloads", "request", emptyList(), catalog).map { it.getString("id") })
    }

    @Test fun restoredLegacyReceiptIsReconciledAgainstFinalReferences() {
        val pending = OutgoingFiles("session", "run", "item", "turn", text, 1L,
            catalog.map { it.getString("id") }, "request", 5000L)
        val restored = restoreOutgoingFiles(JSONArray(listOf(pending.json())).toString()).single()
        val selected = outgoingMessageFiles(restored.text, restored.messageKey, catalog, catalog)
        assertEquals(31, restored.ids.size)
        assertEquals(listOf("file-2", "file-11", "file-31"), selected.map { it.getString("id") })
    }

    @Test fun deliveriesRespectRunIdentityAndIgnoreCodeExamples() {
        val legacy = "MEDIA:${root}2.txt\n\n```text\n[Example](<${root}11.txt>)\n```"
        assertEquals(listOf("file-2"), outgoingMessageFiles(legacy, "request", emptyList(), catalog).map { it.getString("id") })
        assertTrue(outgoingMessageFiles(text, "other-request", emptyList(), catalog).isEmpty())
        assertEquals(listOf("file-2"), outgoingMessageFiles("Generated file", "request", listOf(catalog[1]), catalog).map { it.getString("id") })
    }
}
