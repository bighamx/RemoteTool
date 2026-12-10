package com.chuckiehelper.mobile.nativeui

import org.json.JSONObject

/** An outbox also holds intermediate files; only message deliveries belong to a reply. */
internal fun outgoingMessageFiles(text: String, messageKey: String, attached: List<JSONObject>,
    available: List<JSONObject>): List<JSONObject> {
    val candidates = (attached + available).filter { it.optBoolean("outgoing") &&
        messageKey.isNotBlank() && it.optString("messageKey") == messageKey }.distinctBy { it.optString("id") }
    val explicit = extractHermesMedia(text).paths.isNotEmpty() || markdownFilePaths(text).isNotEmpty()
    if (explicit) return presentHermesMessage(text, emptyList(), candidates).files
    val confirmed = attached.map { it.optString("id") }.toSet()
    return candidates.filter { it.optString("id") in confirmed }
}
