package com.lucyremota.remoto

import com.lucyremota.nucleo.interpreter.TextNormalizer

/** Servicios de música de la PC («¿qué servicio de música preferís?»): lo que se dice → su id. */
object MusicServices {
    /** Recuerdo con el servicio elegido para la computadora. */
    const val KEY = "servicio de música de la pc"

    private val LABELS = linkedMapOf(
        "youtube_music" to "YouTube Music", "youtube" to "YouTube", "spotify" to "Spotify", "soundcloud" to "SoundCloud",
        "deezer" to "Deezer", "apple_music" to "Apple Music", "amazon_music" to "Amazon Music", "tidal" to "Tidal",
    )

    fun label(id: String) = LABELS[id] ?: id

    fun parse(text: String?): String? {
        val t = " " + TextNormalizer.normalize(text ?: return null) + " "
        fun has(vararg w: String) = w.any { t.contains(" $it ") || t.contains(" $it") && it.length > 5 }
        return when {
            has("spotify", "spotifai", "espotifai", "espotify", "sportify") -> "spotify"
            (has("youtube", "yutub", "youtub", "you tube", "yutu") && has("music", "musica", "music", "miusic")) || has("youtube music", "yt music") -> "youtube_music"
            has("youtube", "yutub", "youtub", "you tube", "yutu") -> "youtube"
            has("soundcloud", "sound cloud", "saundclaud", "saund claud", "soundclaud") -> "soundcloud"
            has("deezer", "diser", "dizer", "deser") -> "deezer"
            has("apple", "apel", "eipol") -> "apple_music"
            has("amazon") -> "amazon_music"
            has("tidal", "taidal") -> "tidal"
            else -> null
        }
    }
}
