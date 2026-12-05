package com.sara.assistant.audio

import android.media.AudioAttributes
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull

/**
 * Por dónde sale la voz de Sara.
 *
 * Normal: canal multimedia (en el auto, por el Bluetooth de música). Pero si el estéreo del auto está
 * en la radio (FM) y no en «Bluetooth», ese canal no se escucha y Sara parecía no contestar. En ese
 * caso Sara habla por el canal de llamada (manos libres), que el auto reproduce siempre, como una
 * llamada corta. [MicRouter] decide cuándo y abre ese canal.
 */
object SpeechRoute {
    /** true: hablar por el canal de llamada (manos libres del auto). */
    @Volatile var callChannel = false
        internal set

    /** Mientras se abre el canal de llamada (tarda hasta ~2 s); null si está listo o no se usa. */
    @Volatile internal var opening: (() -> Boolean)? = null

    fun attributes(): AudioAttributes = AudioAttributes.Builder()
        .setUsage(if (callChannel) AudioAttributes.USAGE_VOICE_COMMUNICATION else AudioAttributes.USAGE_ASSISTANT)
        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH)
        .build()

    /** Antes de hablar: espera a que el canal de llamada esté abierto (si se está abriendo). */
    suspend fun awaitReady() {
        val ready = opening ?: return
        withTimeoutOrNull(2_500) { while (!ready()) delay(100) }
        opening = null
    }
}
