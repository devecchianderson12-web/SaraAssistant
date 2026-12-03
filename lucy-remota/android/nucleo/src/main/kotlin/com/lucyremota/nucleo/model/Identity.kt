package com.lucyremota.nucleo.model

/**
 * Quién es la asistente en esta plataforma: «Sara» en Android, «Lucy» en Windows. El cerebro
 * (reglas, memoria, habilidades, IA) es el mismo; sólo cambian el nombre y el dispositivo.
 */
object AssistantIdentity {
    @Volatile var name: String = "Sara"
    /** Cómo se nombra el aparato en las respuestas: «teléfono» o «computadora». */
    @Volatile var device: String = "teléfono"
    /** Para la IA: «un teléfono Android» o «una computadora con Windows». */
    @Volatile var platform: String = "un teléfono Android"
    /** Respuesta a «¿qué podés hacer?». */
    @Volatile var capabilities: String = "Música, volumen, apps, WhatsApp y preguntas."

    /** Personalidad elegida en Ajustes: «amiga», «formal» (al estilo JARVIS) o «humor». */
    @Volatile var personality: String = "amiga"

    /** Cómo habla según la personalidad (para la IA). */
    val personalityPrompt: String get() = when (personality) {
        "formal" -> "Tu estilo es el de JARVIS: educada, precisa y serena, como una mayordoma de confianza, con una ironía fina y elegante de vez en cuando. Nada de muletillas ni exclamaciones."
        "humor" -> "Tu estilo es divertido: respondés con picardía y algún chiste corto cuando viene bien, como una amiga graciosa, pero sin dejar de ser útil ni alargar las respuestas."
        else -> "Tu estilo es cálido y cercano, como una amiga que te da una mano, con humor suave."
    }

    /** «Okey, voy.» según la personalidad (frase pregrabada al hacer una orden). */
    val acknowledgement: String get() = when (personality) {
        "formal" -> "Enseguida."
        "humor" -> "Hecho, como por arte de magia."
        else -> "Okey, voy."
    }

    /** Nombres con los que se la llama (las dos versiones), para quitarlos del principio de una orden. */
    const val NAMES = "sara|sarah|zara|zarah|lucy|luci|lusi|lucie|luchi"
}
