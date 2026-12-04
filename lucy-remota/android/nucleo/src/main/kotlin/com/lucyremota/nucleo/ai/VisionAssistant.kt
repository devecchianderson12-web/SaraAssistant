package com.lucyremota.nucleo.ai

/** Alguien que puede mirar una imagen (pantalla de la PC, foto de la cámara) y describirla. */
interface VisionAssistant {
    fun isAvailable(): Boolean
    /** Respuesta corta para decir en voz alta (nunca lanza: los errores vuelven como texto). */
    suspend fun see(image: ByteArray, mime: String, question: String): String
}
