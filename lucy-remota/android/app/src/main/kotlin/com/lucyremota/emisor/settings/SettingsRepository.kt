package com.lucyremota.emisor.settings

import android.content.Context
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.floatPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.lucyremota.nucleo.assistant.Acknowledgement
import com.lucyremota.nucleo.engine.EngineMode
import com.lucyremota.nucleo.util.WakeWordTuning
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

enum class WakeEngineType { VOSK, PORCUPINE }
enum class OnlineRecognizerType { SYSTEM, AZURE }
enum class OfflineRecognizerType { AUTO, VOSK, ANDROID_ON_DEVICE }
enum class OnlineVoiceType { AZURE, SYSTEM_NETWORK }
/** IA para preguntas (definida en el núcleo compartido con Lucy para Windows). */
typealias AiProvider = com.lucyremota.nucleo.ai.AiProvider

data class SaraSettings(
    // Activación
    val wakeWordEnabled: Boolean = false,
    val manualActivationEnabled: Boolean = true,
    val wakeEngine: WakeEngineType = WakeEngineType.VOSK,
    val sensitivity: Float = WakeWordTuning.DEFAULT_SENSITIVITY,
    // Lucy contesta al toque: sólo una señal (decir «¿Sí?» demora y en teléfonos lentos se nota).
    val acknowledgement: Acknowledgement = Acknowledgement.CHIME,
    val echoCancellation: Boolean = true,
    /** Silencio tolerado dentro de una orden (pausas al hablar). */
    val speechPauseMillis: Int = 1_700,
    // Voz
    val voiceMode: EngineMode = EngineMode.AUTOMATIC,
    val onlineVoice: OnlineVoiceType = OnlineVoiceType.AZURE,
    val onlineVoiceId: String? = null,
    val offlineVoiceId: String? = null,
    val speechRate: Float = 1.0f,
    val voiceVolume: Float = 1.0f,
    // Reconocimiento
    val recognitionMode: EngineMode = EngineMode.AUTOMATIC,
    val onlineRecognizer: OnlineRecognizerType = OnlineRecognizerType.SYSTEM,
    val offlineRecognizer: OfflineRecognizerType = OfflineRecognizerType.AUTO,
    val allowRecognitionFallback: Boolean = true,
    val language: String = "es-AR",
    // Privacidad / proveedores
    val saveHistory: Boolean = true,
    val azureRegion: String = "",
    // Mensajes
    /** Leer el mensaje y esperar un «sí» antes de mandarlo. */
    // Asistente autónomo: manda el mensaje tal como se lo pedís (sin «¿lo mando?»). Se puede activar.
    val confirmMessages: Boolean = false,
    val aiProvider: AiProvider = AiProvider.GOOGLE,
    /** Seguir escuchando unos segundos después de responder (charla sin repetir «Sara»). */
    /** Apagado por defecto: después de una orden el micrófono se cierra hasta que digas «Sara». */
    val continuousConversation: Boolean = false,
    /** Interrumpirla diciendo su nombre mientras habla (se calla y escucha). */
    val bargeIn: Boolean = true,
    /** Avisos por su cuenta (como VIERNES). */
    val announceCalls: Boolean = true,
    val readMessages: Boolean = true,
    val proactiveAlerts: Boolean = true,
    val morningBriefing: Boolean = true,
    val carMode: Boolean = true,
    /** Personalidad: «formal» (JARVIS, «señor»; la de fábrica), «formal-senora», «informal» (la de toda la vida) o «humor». */
    val personality: String = "formal",
    /** Activación con «Ey Sara» (true, menos falsas activaciones) o con «Sara» sola. */
    val heySara: Boolean = false,
    /** Mostrar la esfera a pantalla completa al llamarla fuera de la app (también bloqueado). */
    val sphereOverlay: Boolean = true,
    /** Cómo se ve Lucy en el inicio: «mapa» (mapa mental), «anillo», «galaxia», «cerebro»… */
    val visual: String = "mapa",
    // Micrófono y Bluetooth (auto, auriculares)
    /** Micrófono para las órdenes con un Bluetooth conectado. */
    val micChoice: com.lucyremota.emisor.audio.MicChoice = com.lucyremota.emisor.audio.MicChoice.AUTO,
    /** Amplificar la voz baja al reconocer la orden. */
    val voiceBoost: Boolean = true,
    /** Potenciador del micrófono (×1, ×2, ×3…): sube la señal para que «Lucy» se oiga aunque hables bajo o lejos. */
    val micBoost: Int = 8,
    /** Música mientras Sara escucha: bajarla, o pausarla (con Bluetooth o siempre). */
    val musicWhileListening: com.lucyremota.emisor.audio.MusicWhileListening = com.lucyremota.emisor.audio.MusicWhileListening.PAUSE_BLUETOOTH,
    /** En el auto sin música sonando, la voz sale por el canal de llamada (se escucha aunque esté la radio). */
    val voiceOverCall: Boolean = true,
    /** «Poneme música de Linkin Park»: ofrecer sus 3 canciones más conocidas para elegir. */
    val songChoices: Boolean = true,
    /** Con Bluetooth conectado, entender las órdenes con Google aunque el modo sea Offline. */
    val onlineInCar: Boolean = false,
    /** Respuesta rápida: ejecuta las órdenes completas sin esperar la pausa de fin de frase. */
    val quickResponse: Boolean = true,
    /** Charla: después de responder una pregunta sigue escuchando para conversar (no después de órdenes). */
    val chatFollowUp: Boolean = true,
    /** «Repetir tu orden cuando la menciones»: apagado = un tono cuando la hizo (no la dicta). */
    val repeatCommands: Boolean = false,
    /** Voz «Daniela» (Piper, Argentina, sin Internet). */
    val usePiper: Boolean = false,
    /** Cuál de las voces de Piper. */
    val piperVoice: com.lucyremota.nucleo.voice.PiperVoice = com.lucyremota.nucleo.voice.PiperVoice.DANIELA,
    /** Voz de Jarvis (Gemini) en español: «KORE», «CHARON»…; vacío = la voz de Lucy. */
    val geminiVoice: String = "KORE",
)

private val Context.dataStore by preferencesDataStore(name = "lucy_settings")

/** Ajustes persistentes (DataStore). No guarda credenciales: ver [SecretStore]. */
class SettingsRepository(context: Context, scope: CoroutineScope) {
    private val store = context.applicationContext.dataStore
    private val _settings = MutableStateFlow(SaraSettings())
    val settings: StateFlow<SaraSettings> = _settings.asStateFlow()

    init {
        scope.launch { store.data.map { it.toSettings() }.collect { _settings.value = it } }
    }

    suspend fun current(): SaraSettings = store.data.first().toSettings().also { _settings.value = it }

    suspend fun update(transform: (SaraSettings) -> SaraSettings) {
        store.edit { prefs ->
            val updated = transform(prefs.toSettings())
            prefs.write(updated)
            _settings.value = updated
        }
    }

    private object Keys {
        val wakeWordEnabled = booleanPreferencesKey("wake_enabled")
        val manualActivation = booleanPreferencesKey("manual_enabled")
        val wakeEngine = stringPreferencesKey("wake_engine")
        val sensitivity = floatPreferencesKey("sensitivity")
        val acknowledgement = stringPreferencesKey("ack_v2")
        val echoCancellation = booleanPreferencesKey("echo_cancellation")
        val speechPause = androidx.datastore.preferences.core.intPreferencesKey("speech_pause_ms")
        val voiceMode = stringPreferencesKey("voice_mode")
        val onlineVoice = stringPreferencesKey("online_voice")
        val onlineVoiceId = stringPreferencesKey("online_voice_id")
        val offlineVoiceId = stringPreferencesKey("offline_voice_id")
        val speechRate = floatPreferencesKey("speech_rate")
        val voiceVolume = floatPreferencesKey("voice_volume")
        val recognitionMode = stringPreferencesKey("recognition_mode")
        val onlineRecognizer = stringPreferencesKey("online_recognizer")
        val offlineRecognizer = stringPreferencesKey("offline_recognizer")
        val allowFallback = booleanPreferencesKey("allow_fallback")
        val language = stringPreferencesKey("language")
        val saveHistory = booleanPreferencesKey("save_history")
        val azureRegion = stringPreferencesKey("azure_region")
        val confirmMessages = booleanPreferencesKey("confirm_messages_v2")
        val aiProvider = stringPreferencesKey("ai_provider")
        val continuousConversation = booleanPreferencesKey("continuous_conversation_v4")
        val bargeIn = booleanPreferencesKey("barge_in")
        val announceCalls = booleanPreferencesKey("announce_calls")
        val readMessages = booleanPreferencesKey("read_messages")
        val proactiveAlerts = booleanPreferencesKey("proactive_alerts")
        val morningBriefing = booleanPreferencesKey("morning_briefing")
        val carMode = booleanPreferencesKey("car_mode")
        val personality = stringPreferencesKey("personality")
        val heySara = booleanPreferencesKey("hey_sara_v2")
        val sphereOverlay = booleanPreferencesKey("sphere_overlay")
        val visual = stringPreferencesKey("visual")
        val micChoice = stringPreferencesKey("mic_choice")
        val voiceBoost = booleanPreferencesKey("voice_boost")
        val micBoost = intPreferencesKey("mic_boost_lejos")
        val musicWhileListening = stringPreferencesKey("music_while_listening")
        val voiceOverCall = booleanPreferencesKey("voice_over_call")
        val songChoices = booleanPreferencesKey("song_choices")
        val onlineInCar = booleanPreferencesKey("online_in_car")
        val quickResponse = booleanPreferencesKey("quick_response")
        val chatFollowUp = booleanPreferencesKey("chat_follow_up")
        val repeatCommands = booleanPreferencesKey("repeat_commands")
        val usePiper = booleanPreferencesKey("use_piper")
        val piperVoice = stringPreferencesKey("piper_voice")
        val geminiVoice = stringPreferencesKey("gemini_voice")
    }

    private inline fun <reified T : Enum<T>> String?.toEnum(default: T): T =
        this?.let { value -> enumValues<T>().firstOrNull { it.name == value } } ?: default

    private fun Preferences.toSettings(): SaraSettings {
        val d = SaraSettings()
        return SaraSettings(
            wakeWordEnabled = this[Keys.wakeWordEnabled] ?: d.wakeWordEnabled,
            manualActivationEnabled = this[Keys.manualActivation] ?: d.manualActivationEnabled,
            wakeEngine = this[Keys.wakeEngine].toEnum(d.wakeEngine),
            sensitivity = this[Keys.sensitivity] ?: d.sensitivity,
            acknowledgement = this[Keys.acknowledgement].toEnum(d.acknowledgement),
            echoCancellation = this[Keys.echoCancellation] ?: d.echoCancellation,
            speechPauseMillis = this[Keys.speechPause] ?: d.speechPauseMillis,
            voiceMode = this[Keys.voiceMode].toEnum(d.voiceMode),
            onlineVoice = this[Keys.onlineVoice].toEnum(d.onlineVoice),
            onlineVoiceId = this[Keys.onlineVoiceId],
            offlineVoiceId = this[Keys.offlineVoiceId],
            speechRate = this[Keys.speechRate] ?: d.speechRate,
            voiceVolume = this[Keys.voiceVolume] ?: d.voiceVolume,
            recognitionMode = this[Keys.recognitionMode].toEnum(d.recognitionMode),
            onlineRecognizer = this[Keys.onlineRecognizer].toEnum(d.onlineRecognizer),
            offlineRecognizer = this[Keys.offlineRecognizer].toEnum(d.offlineRecognizer),
            allowRecognitionFallback = this[Keys.allowFallback] ?: d.allowRecognitionFallback,
            language = this[Keys.language] ?: d.language,
            saveHistory = this[Keys.saveHistory] ?: d.saveHistory,
            azureRegion = this[Keys.azureRegion] ?: d.azureRegion,
            confirmMessages = this[Keys.confirmMessages] ?: d.confirmMessages,
            bargeIn = this[Keys.bargeIn] ?: d.bargeIn,
            announceCalls = this[Keys.announceCalls] ?: d.announceCalls,
            readMessages = this[Keys.readMessages] ?: d.readMessages,
            proactiveAlerts = this[Keys.proactiveAlerts] ?: d.proactiveAlerts,
            morningBriefing = this[Keys.morningBriefing] ?: d.morningBriefing,
            carMode = this[Keys.carMode] ?: d.carMode,
            // «amiga» era la de fábrica de antes: ahora la de fábrica es JARVIS (la informal se elige en Ajustes).
            personality = (this[Keys.personality] ?: d.personality).let { if (it == "amiga") "formal" else it },
            aiProvider = this[Keys.aiProvider].toEnum(d.aiProvider),
            continuousConversation = this[Keys.continuousConversation] ?: d.continuousConversation,
            heySara = this[Keys.heySara] ?: d.heySara,
            sphereOverlay = this[Keys.sphereOverlay] ?: d.sphereOverlay,
            visual = this[Keys.visual] ?: d.visual,
            micChoice = this[Keys.micChoice].toEnum(d.micChoice),
            voiceBoost = this[Keys.voiceBoost] ?: d.voiceBoost,
            micBoost = (this[Keys.micBoost] ?: d.micBoost).coerceIn(1, 16),
            musicWhileListening = this[Keys.musicWhileListening].toEnum(d.musicWhileListening),
            voiceOverCall = this[Keys.voiceOverCall] ?: d.voiceOverCall,
            songChoices = this[Keys.songChoices] ?: d.songChoices,
            onlineInCar = this[Keys.onlineInCar] ?: d.onlineInCar,
            quickResponse = this[Keys.quickResponse] ?: d.quickResponse,
            chatFollowUp = this[Keys.chatFollowUp] ?: d.chatFollowUp,
            repeatCommands = this[Keys.repeatCommands] ?: d.repeatCommands,
            // Sólo las 8 voces de Jarvis: las de Piper (Daniela, Claude, Sharvard) ya no se usan.
            usePiper = false,
            piperVoice = this[Keys.piperVoice].toEnum(d.piperVoice),
            geminiVoice = (this[Keys.geminiVoice] ?: d.geminiVoice).ifBlank { "KORE" },
        )
    }

    private fun androidx.datastore.preferences.core.MutablePreferences.write(s: SaraSettings) {
        this[Keys.wakeWordEnabled] = s.wakeWordEnabled
        this[Keys.manualActivation] = s.manualActivationEnabled
        this[Keys.wakeEngine] = s.wakeEngine.name
        this[Keys.sensitivity] = s.sensitivity
        this[Keys.acknowledgement] = s.acknowledgement.name
        this[Keys.echoCancellation] = s.echoCancellation
        this[Keys.speechPause] = s.speechPauseMillis
        this[Keys.voiceMode] = s.voiceMode.name
        this[Keys.onlineVoice] = s.onlineVoice.name
        if (s.onlineVoiceId != null) this[Keys.onlineVoiceId] = s.onlineVoiceId else remove(Keys.onlineVoiceId)
        if (s.offlineVoiceId != null) this[Keys.offlineVoiceId] = s.offlineVoiceId else remove(Keys.offlineVoiceId)
        this[Keys.speechRate] = s.speechRate
        this[Keys.voiceVolume] = s.voiceVolume
        this[Keys.recognitionMode] = s.recognitionMode.name
        this[Keys.onlineRecognizer] = s.onlineRecognizer.name
        this[Keys.offlineRecognizer] = s.offlineRecognizer.name
        this[Keys.allowFallback] = s.allowRecognitionFallback
        this[Keys.language] = s.language
        this[Keys.saveHistory] = s.saveHistory
        this[Keys.azureRegion] = s.azureRegion
        this[Keys.confirmMessages] = s.confirmMessages
        this[Keys.bargeIn] = s.bargeIn
        this[Keys.announceCalls] = s.announceCalls
        this[Keys.readMessages] = s.readMessages
        this[Keys.proactiveAlerts] = s.proactiveAlerts
        this[Keys.morningBriefing] = s.morningBriefing
        this[Keys.carMode] = s.carMode
        this[Keys.personality] = s.personality
        this[Keys.aiProvider] = s.aiProvider.name
        this[Keys.continuousConversation] = s.continuousConversation
        this[Keys.heySara] = s.heySara
        this[Keys.sphereOverlay] = s.sphereOverlay
        this[Keys.visual] = s.visual
        this[Keys.micChoice] = s.micChoice.name
        this[Keys.voiceBoost] = s.voiceBoost
        this[Keys.micBoost] = s.micBoost
        this[Keys.musicWhileListening] = s.musicWhileListening.name
        this[Keys.voiceOverCall] = s.voiceOverCall
        this[Keys.songChoices] = s.songChoices
        this[Keys.onlineInCar] = s.onlineInCar
        this[Keys.quickResponse] = s.quickResponse
        this[Keys.chatFollowUp] = s.chatFollowUp
        this[Keys.repeatCommands] = s.repeatCommands
        this[Keys.usePiper] = s.usePiper
        this[Keys.piperVoice] = s.piperVoice.name
        this[Keys.geminiVoice] = s.geminiVoice
    }
}
