package com.lucyremota.nucleo.ai

import com.lucyremota.nucleo.execution.ExecutionResult
import com.lucyremota.nucleo.execution.FollowUp
import com.lucyremota.nucleo.interpreter.TextNormalizer
import com.lucyremota.nucleo.model.ErrorKind

/** Traduce frases cortas (modo intérprete). */
interface Translator {
    fun isAvailable(): Boolean
    /** La traducción, o null si no se pudo (sin conexión, sin clave). */
    suspend fun translate(text: String, language: String): String?
}

/**
 * Modo intérprete: «modo intérprete al inglés». Lo que decís en español lo repite en el otro idioma
 * con una voz de ese idioma, y vuelve a escuchar, hasta que digas «listo» o «terminá».
 */
object Interpreter {
    const val SKILL = "interprete"

    /** nombre hablado (sin tildes) → (nombre para decir, idioma para la voz). */
    val LANGUAGES = linkedMapOf(
        "ingles" to ("inglés" to "en-US"),
        "portugues" to ("portugués" to "pt-BR"),
        "brasilero" to ("portugués" to "pt-BR"),
        "italiano" to ("italiano" to "it-IT"),
        "frances" to ("francés" to "fr-FR"),
        "aleman" to ("alemán" to "de-DE"),
        "japones" to ("japonés" to "ja-JP"),
        "chino" to ("chino" to "zh-CN"),
        "ruso" to ("ruso" to "ru-RU"),
        "coreano" to ("coreano" to "ko-KR"),
    )

    private val STOP = Regex("^(listo|basta|termina|terminar|terminamos|termino|chau|sali|salir|para|parar|frena|stop|ya esta|fin|cortala|cancela|cancelar)( (el )?(modo )?(interprete|traductor|de traducir))?$")

    fun start(translator: Translator?, spokenLanguage: String?): ExecutionResult {
        val key = TextNormalizer.normalize(spokenLanguage.orEmpty())
        val (label, tag) = LANGUAGES[key] ?: LANGUAGES.getValue("ingles")
        if (translator == null || !translator.isAvailable()) {
            return ExecutionResult(false, "Para el modo intérprete necesito la IA activada en Ajustes.", ErrorKind.EXECUTION_FAILED, informative = true)
        }
        return ExecutionResult(true, "", followUp = FollowUp(
            "Modo intérprete al $label. Hablá y lo digo en $label. Para terminar decí «listo».",
            endless = true, onAnswer = step(translator, label, tag),
        ))
    }

    private fun step(translator: Translator, label: String, tag: String): suspend (String) -> ExecutionResult = { said ->
        if (STOP.matches(TextNormalizer.normalize(said).trim())) {
            ExecutionResult(true, "Listo, salgo del modo intérprete.")
        } else {
            val translated = translator.translate(said, label)
            if (translated.isNullOrBlank()) {
                ExecutionResult(false, "No pude traducir, salgo del modo intérprete.", ErrorKind.NETWORK, informative = true)
            } else {
                ExecutionResult(true, "", followUp = FollowUp(translated, language = tag, endless = true, onAnswer = step(translator, label, tag)))
            }
        }
    }
}
