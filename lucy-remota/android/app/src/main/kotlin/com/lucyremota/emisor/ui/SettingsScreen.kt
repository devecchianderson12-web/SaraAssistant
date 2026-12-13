package com.lucyremota.emisor.ui

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.horizontalScroll
import androidx.compose.material3.AssistChip
import androidx.compose.material3.AssistChipDefaults
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInParent
import com.lucyremota.emisor.BuildConfig
import com.lucyremota.emisor.audio.MicChoice
import com.lucyremota.emisor.audio.MusicWhileListening
import kotlinx.coroutines.launch
import com.lucyremota.emisor.settings.OfflineRecognizerType
import com.lucyremota.emisor.settings.OnlineRecognizerType
import com.lucyremota.emisor.settings.OnlineVoiceType
import com.lucyremota.emisor.settings.SaraSettings
import com.lucyremota.emisor.settings.WakeEngineType
import com.lucyremota.emisor.speech.vosk.ModelState
import com.lucyremota.emisor.ui.theme.SaraColors
import com.lucyremota.emisor.update.UpdateState
import com.lucyremota.nucleo.assistant.Acknowledgement
import com.lucyremota.nucleo.engine.EngineMode
import com.lucyremota.nucleo.engine.VoiceOption
import kotlin.math.roundToInt

/** Acciones del sistema que la pantalla delega en la actividad. */
class SettingsActions(
    val update: ((SaraSettings) -> SaraSettings) -> Unit,
    val onWakeToggle: (Boolean) -> Unit,
    val testVoice: () -> Unit,
    val loadVoices: (online: Boolean) -> Unit,
    val saveAzure: (key: String?, region: String) -> Unit,
    val clearAzure: () -> Unit,
    val savePorcupineKey: (String?) -> Unit,
    val importPorcupineKeyword: () -> Unit,
    val importPorcupineModel: () -> Unit,
    val downloadModel: () -> Unit,
    val importModel: () -> Unit,
    val deleteModel: () -> Unit,
    val requestMic: () -> Unit,
    val openNotificationAccess: () -> Unit,
    val openAppSettings: () -> Unit,
    val openAssistantSettings: () -> Unit,
    val openBatterySettings: () -> Unit,
    val clearHistory: () -> Unit,
    val clearDiagnostics: () -> Unit,
    val shareDiagnostics: () -> Unit = {},
    val refresh: () -> Unit,
    val checkUpdates: () -> Unit,
    val openOverlaySettings: () -> Unit,
    val openAccessibilitySettings: () -> Unit = {},
    val saveAiKey: (com.lucyremota.emisor.settings.AiProvider, String?) -> Unit = { _, _ -> },
    val clearAiKey: (com.lucyremota.emisor.settings.AiProvider) -> Unit = {},
    val forget: (String) -> Unit = {},
    val grant: (com.lucyremota.nucleo.model.PermissionKind) -> Unit = {},
    val grantAll: () -> Unit = {},
    val toggleRoutine: (com.lucyremota.emisor.skills.ScheduledRoutine) -> Unit = {},
    val deleteRoutine: (com.lucyremota.emisor.skills.ScheduledRoutine) -> Unit = {},
    val deleteReminder: (com.lucyremota.emisor.skills.Reminder) -> Unit = {},
    val compareMicrophones: () -> Unit = {},
    val dismissMicCompare: () -> Unit = {},
    val installUpdate: (com.lucyremota.emisor.update.ReleaseInfo) -> Unit = {},
    val downloadPiper: (force: Boolean) -> Unit = {},
)

/** Apartados (para el índice de arriba) y su color. */
private val SECTIONS = listOf(
    "Activación" to SaraColors.Violet, "Micrófono" to SaraColors.Cyan, "Voz" to SaraColors.Pink, "Reconocimiento" to SaraColors.Amber,
    "IA" to SaraColors.Green, "Mensajes" to SaraColors.Cyan, "Rutinas" to SaraColors.Violet, "Permisos" to SaraColors.Amber,
    "Privacidad" to SaraColors.Green, "Sistema" to SaraColors.Muted,
)

@Composable
private fun Hint(text: String) = Text(text, style = MaterialTheme.typography.bodyMedium, color = SaraColors.Muted)

/** Arriba de todo: la versión y el botón para buscar (y, si hay, instalar) la actualización. */
@Composable
private fun UpdateCard(state: UpdateState, actions: SettingsActions) {
    val available = state as? UpdateState.Available
    SectionCard(
        "Actualizaciones",
        subtitle = "Versión instalada v${BuildConfig.VERSION_NAME}",
        accent = if (available != null) SaraColors.Green else SaraColors.Cyan,
    ) {
        Text(
            when (state) {
                UpdateState.Checking -> "Buscando…"
                UpdateState.UpToDate -> "Tenés la última versión."
                is UpdateState.Available -> "¡Hay una versión nueva! ${state.release.tag}"
                is UpdateState.Downloading -> "Descargando ${(state.progress * 100).roundToInt()} %…"
                is UpdateState.Installing -> "Instalando…"
                is UpdateState.NeedsPermission -> "Falta permitir «instalar apps desconocidas»."
                is UpdateState.Failed -> state.message
                else -> "Tocá el botón para ver si hay una versión nueva."
            },
            style = MaterialTheme.typography.bodyLarge,
        )
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            ActionButton(
                if (state == UpdateState.Checking) "Buscando…" else "Buscar actualización",
                enabled = state != UpdateState.Checking && state !is UpdateState.Downloading && state !is UpdateState.Installing,
                onClick = actions.checkUpdates,
            )
            val release = available?.release ?: (state as? UpdateState.NeedsPermission)?.release ?: (state as? UpdateState.Failed)?.release
            if (release != null) ActionButton("Actualizar", color = SaraColors.Green) { actions.installUpdate(release) }
        }
    }
}

private const val PHONE = "telefono"

/** Voces neuronales de Azure de Argentina, Uruguay y Chile (las «Natural» de Edge). */
private val NATURAL_VOICES = listOf(
    "es-AR-ElenaNeural" to "Elena · Argentina", "es-AR-TomasNeural" to "Tomás · Argentina",
    "es-UY-ValentinaNeural" to "Valentina · Uruguay", "es-UY-MateoNeural" to "Mateo · Uruguay",
    "es-CL-CatalinaNeural" to "Catalina · Chile",
)

private val modeOptions = listOf(EngineMode.AUTOMATIC to "Automático", EngineMode.ONLINE to "Online", EngineMode.OFFLINE to "Offline")
private val languages = listOf("es-AR" to "Rioplatense", "es-US" to "Latino (EE. UU.)", "es-MX" to "México", "es-419" to "Latinoamérica", "es-ES" to "España")

@Composable
fun SettingsScreen(
    settings: SaraSettings,
    system: SystemStatus,
    modelState: ModelState,
    serviceRunning: Boolean,
    micActive: Boolean,
    voices: Map<Boolean, List<VoiceOption>>,
    diagnostics: List<String>,
    actions: SettingsActions,
    updateState: UpdateState = UpdateState.Idle,
    memories: Map<String, String> = emptyMap(),
    aiDialogRequested: Boolean = false,
    onAiDialogShown: () -> Unit = {},
    routines: List<com.lucyremota.emisor.skills.ScheduledRoutine> = emptyList(),
    reminders: List<com.lucyremota.emisor.skills.Reminder> = emptyList(),
    micCompare: String? = null,
    piperState: ModelState = ModelState.NotInstalled,
) {
    var aiDialog by remember { mutableStateOf(false) }
    LaunchedEffect(aiDialogRequested) {
        if (aiDialogRequested) {
            aiDialog = true
            onAiDialogShown()
        }
    }
    var voicePicker by remember { mutableStateOf<Boolean?>(null) }
    var azureDialog by remember { mutableStateOf(false) }
    var porcupineDialog by remember { mutableStateOf(false) }
    val permissions = system.permissions

    val scroll = rememberScrollState()
    val scope = rememberCoroutineScope()
    // Dónde empieza cada apartado, para el índice de arriba.
    val positions = remember { HashMap<String, Int>() }
    fun Modifier.anchor(name: String) = onGloballyPositioned { positions[name] = it.positionInParent().y.toInt() }

    Column(
        Modifier.fillMaxSize().verticalScroll(scroll).padding(horizontal = 16.dp, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(16.dp),
    ) {
        Text("Ajustes", style = MaterialTheme.typography.headlineMedium)

        // ---------------------------------------------------------------- Actualizaciones (lo primero)
        UpdateCard(updateState, actions)

        // ---------------------------------------------------------------- Índice
        Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            SECTIONS.forEach { (name, color) ->
                AssistChip(
                    onClick = { positions[name]?.let { y -> scope.launch { scroll.animateScrollTo(y) } } },
                    label = { Text(name) },
                    shape = RoundedCornerShape(50),
                    border = BorderStroke(1.dp, color.copy(alpha = 0.6f)),
                    colors = AssistChipDefaults.assistChipColors(containerColor = color.copy(alpha = 0.10f), labelColor = SaraColors.Text),
                )
            }
        }

        // ---------------------------------------------------------------- Activación
        SectionCard("Activación", Modifier.anchor("Activación"), "Cómo y cuándo te escucha", SaraColors.Violet) {
            SubHeader("Palabra de activación")
            SwitchRow("Detectar «${if (settings.heySara) "Ey Lucy" else "Lucy"}»", "Escucha continua procesada en el teléfono", settings.wakeWordEnabled, onChange = actions.onWakeToggle)
            OptionChips(
                "Palabra",
                listOf(false to "«Lucy» (reacciona al toque)", true to "«Ey Lucy» (más estricto)"),
                settings.heySara,
                subtitle = "«Ey Lucy» se activa menos por error pero puede costar más que te escuche.",
            ) { v -> actions.update { it.copy(heySara = v) } }
            SliderRow("Sensibilidad", settings.sensitivity, 0f..1f, { "${(it * 100).roundToInt()} %" }) { v ->
                actions.update { it.copy(sensitivity = (v * 20).roundToInt() / 20f) }
            }
            Hint("Más sensibilidad = responde más fácil, pero puede activarse por error.")
            OptionChips(
                "Al detectar «Lucy»",
                listOf(Acknowledgement.VOICE to "Dice «Decime» / «¿Sí?»", Acknowledgement.CHIME to "Señal sonora", Acknowledgement.VOICE_AND_CHIME to "Ambas", Acknowledgement.NONE to "Nada"),
                settings.acknowledgement,
            ) { v -> actions.update { it.copy(acknowledgement = v) } }

            SubHeader("Escucha y batería")
            Hint(
                "Lucy te escucha mientras la app está abierta o en Recientes. Si se conecta a un Bluetooth (el auto), se quita sola de " +
                    "Recientes y sigue escuchando hasta que lo desconectes; ahí se apaga del todo. Al sacarla de Recientes también se " +
                    "apaga. Para volver a usarla, abrí la app.",
            )
            StatusLine(
                "Llamarla con el botón, sin gastar batería",
                if (system.defaultAssistant) "Activado: mantené apretado el botón de encendido (o deslizá desde una esquina) y Lucy te escucha, en cualquier modo."
                else "Como el asistente de Google: elegí a Lucy como asistente predeterminado y la abrís con el botón de encendido o deslizando desde una esquina.",
                system.defaultAssistant, if (system.defaultAssistant) null else "Activar", if (system.defaultAssistant) null else actions.openAssistantSettings,
            )

            SubHeader("Velocidad")
            SwitchRow(
                "Respuesta rápida",
                "Apenas entiende una orden completa («pasá la canción», «subí el volumen», «cuánto es 35 % de 1000») la hace, sin esperar a que termines la pausa",
                settings.quickResponse,
            ) { v -> actions.update { it.copy(quickResponse = v) } }
            Hint("Para que arranque a escucharte antes: en «Al detectar «Lucy»» elegí «Señal sonora» (no dice «¿Sí?»). Y si igual tarda en cortar, bajá «Pausa permitida al hablar» en Reconocimiento.")

            SubHeader("Comportamiento")
            SwitchRow(
                "Charlar después de una pregunta",
                if (system.aiConfigured) "Cuando le preguntás algo (no una orden), sigue escuchando unos segundos para conversar sin decir «Lucy». Después de una orden se calla."
                else "Necesita la clave de IA (Inteligencia y memoria). Sin clave sólo charla básica.",
                settings.chatFollowUp,
            ) { v -> actions.update { it.copy(chatFollowUp = v) } }
            SwitchRow(
                "Repetir tu orden cuando la menciones",
                "Encendido: dice lo que hizo («Poniendo… en YouTube»). Apagado: cuando la hace suena un tono corto. Las respuestas a tus preguntas las dice siempre.",
                settings.repeatCommands,
            ) { v -> actions.update { it.copy(repeatCommands = v) } }
            SwitchRow(
                "Conversación continua",
                "Después de responder sigue escuchando unos segundos sin que la llames (apagado: hace la orden y se calla)",
                settings.continuousConversation,
            ) { v -> actions.update { it.copy(continuousConversation = v) } }
            SubHeader("Avisos por su cuenta (como VIERNES)")
            SwitchRow(
                "Anunciar llamadas",
                "«Te llama Miamol. ¿Atiendo?»: contestá «sí» o «no» y atiende o rechaza (también por WhatsApp)",
                settings.announceCalls,
            ) { v -> actions.update { it.copy(announceCalls = v) } }
            SwitchRow(
                "Leer mensajes nuevos con auriculares o en el auto",
                "Te los lee y podés responder hablando («respondele que llego en 10»). Sin auriculares no los lee en voz alta.",
                settings.readMessages,
            ) { v -> actions.update { it.copy(readMessages = v) } }
            SwitchRow(
                "Avisos",
                "Batería baja o completa, y un evento del calendario 10 minutos antes",
                settings.proactiveAlerts,
            ) { v -> actions.update { it.copy(proactiveAlerts = v) } }
            SwitchRow(
                "Resumen de buen día",
                "La primera vez que desbloqueás a la mañana: hora, clima, agenda, mensajes sin leer y batería. También con «buen día».",
                settings.morningBriefing,
            ) { v -> actions.update { it.copy(morningBriefing = v) } }
            SwitchRow(
                "Modo auto",
                "Al conectarte al auto ofrece tu música. Si creás un protocolo «modo auto» («creá el modo auto: poné música y navegá a casa»), hace ese.",
                settings.carMode,
            ) { v -> actions.update { it.copy(carMode = v) } }
            SubHeader("Conversación")
            SwitchRow(
                "Interrumpirla con su nombre",
                "Si decís «Lucy» mientras habla, se calla y te escucha (como JARVIS)",
                settings.bargeIn,
            ) { v -> actions.update { it.copy(bargeIn = v) } }
            OptionChips(
                "Personalidad",
                listOf("formal" to "JARVIS («señor»)", "formal-senora" to "JARVIS («señora»)", "informal" to "Informal (la de toda la vida)", "humor" to "Con humor"),
                settings.personality,
                subtitle = when {
                    settings.personality.startsWith("formal") -> "Como JARVIS: «Listo, ${if (settings.personality == "formal-senora") "señora" else "señor"}», «¿Algo más?». Siempre corto y al grano."
                    settings.personality == "humor" -> "Con picardía y algún chiste corto. Siempre al grano."
                    else -> "La Lucy de toda la vida: cercana y con «vos». Siempre corto y al grano."
                },
            ) { v -> actions.update { it.copy(personality = v) } }
            OptionChips(
                "Cómo se ve Lucy",
                LucyVisualView.OPTIONS,
                settings.visual,
                subtitle = "El mapa mental enciende la rama de lo que Lucy está haciendo.",
            ) { v -> actions.update { it.copy(visual = v) } }
            SwitchRow(
                "Esfera al llamarla",
                if (system.canOpenAppsFromBackground) "Aparece en el centro sobre cualquier pantalla, también bloqueada"
                else "Necesita «Mostrar sobre otras apps» (Permisos › Abrir apps)",
                settings.sphereOverlay,
            ) { v -> actions.update { it.copy(sphereOverlay = v) } }
            SwitchRow("Activación manual", "Tocar el círculo central para hablar", settings.manualActivationEnabled) { v ->
                actions.update { it.copy(manualActivationEnabled = v) }
            }

            SubHeader("Motor")
            OptionChips(
                "Motor de activación",
                listOf(WakeEngineType.VOSK to "Vosk (sin cuenta)", WakeEngineType.PORCUPINE to "Porcupine"),
                settings.wakeEngine,
            ) { v -> actions.update { it.copy(wakeEngine = v) } }
            ModelRow(modelState, actions)
            if (settings.wakeEngine == WakeEngineType.PORCUPINE) {
                StatusLine(
                    "Porcupine",
                    listOf(
                        if (system.porcupineKey) "AccessKey ✓" else "Falta AccessKey",
                        if (system.porcupineKeyword) ".ppn ✓" else "Falta .ppn",
                        if (system.porcupineModel) ".pv ✓" else "Falta .pv",
                    ).joinToString(" · "),
                    system.porcupineKey && system.porcupineKeyword && system.porcupineModel,
                    "Configurar",
                ) { porcupineDialog = true }
            }
        }

        // ---------------------------------------------------------------- Micrófono y Bluetooth
        SectionCard("Micrófono y auto", Modifier.anchor("Micrófono"), "Para que te escuche bien con el auto o auriculares Bluetooth", SaraColors.Cyan) {
            StatusLine("Ahora usa", system.micCurrent.ifBlank { "Del teléfono" }, true)
            SubHeader("Micrófono para las órdenes")
            OptionChips(
                "Con un Bluetooth conectado",
                listOf(MicChoice.AUTO to "Automático", MicChoice.PHONE to "Del teléfono", MicChoice.BLUETOOTH to "Del Bluetooth"),
                settings.micChoice,
                subtitle = when (settings.micChoice) {
                    MicChoice.AUTO -> "Empieza con el del teléfono y, si te escucha mal, prueba el del Bluetooth y se queda con el que mejor te escucha."
                    MicChoice.PHONE -> "Siempre el del teléfono (suele grabar mejor que el del auto, si el celular está cerca tuyo)."
                    MicChoice.BLUETOOTH -> "Siempre el del auto o los auriculares. Mientras te escucha, el auto pasa un momento a «modo llamada»."
                },
            ) { v -> actions.update { it.copy(micChoice = v) } }
            Hint("«Lucy» siempre se detecta con el micrófono del teléfono: usar el del Bluetooth todo el tiempo dejaría el auto en modo llamada.")
            StatusLine("Cómo te escucha cada uno", system.micQuality.ifBlank { "Todavía sin medir" }, true)
            ActionButton("Comparar micrófonos ahora", enabled = system.bluetoothMic, onClick = actions.compareMicrophones)
            if (!system.bluetoothMic) Hint("Conectá el auto o los auriculares para comparar.")

            SubHeader("Tu voz")
            OptionChips(
                "Potenciador del micrófono",
                listOf(1 to "×1", 2 to "×2", 3 to "×3", 4 to "×4", 6 to "×6", 8 to "×8"),
                settings.micBoost,
                subtitle = "Automático: sube tu voz cuando hablás bajo o lejos, hasta este máximo, y no la toca si ya hablás fuerte (no se deforma). Si se activa sola con ruidos, bajalo.",
            ) { v -> actions.update { it.copy(micBoost = v) } }
            SwitchRow(
                "Subir el volumen de tu voz",
                "Amplifica la voz baja al entender la orden (con el reconocimiento local; el de Google ajusta solo)",
                settings.voiceBoost,
            ) { v -> actions.update { it.copy(voiceBoost = v) } }
            SwitchRow("Escuchar con música de fondo", "Cancela el eco del parlante del teléfono mientras suena música (si el teléfono lo admite)", settings.echoCancellation) { v ->
                actions.update { it.copy(echoCancellation = v) }
            }

            SubHeader("Música mientras te escucho")
            OptionChips(
                "Qué hago con la música",
                listOf(
                    MusicWhileListening.DUCK to "Bajarla",
                    MusicWhileListening.PAUSE_BLUETOOTH to "Pausarla en el auto",
                    MusicWhileListening.PAUSE to "Pausarla siempre",
                ),
                settings.musicWhileListening,
                subtitle = "Pausada se reanuda sola cuando termino (salvo que me pidas pararla). «En el auto» = con audio Bluetooth conectado.",
            ) { v -> actions.update { it.copy(musicWhileListening = v) } }

            SwitchRow(
                "Hablar por el manos libres del auto",
                "Si no suena música por el Bluetooth (el auto puede estar en la radio), te contesto por el canal de llamada para que siempre me escuches",
                settings.voiceOverCall,
            ) { v -> actions.update { it.copy(voiceOverCall = v) } }

            SwitchRow(
                "Elegir entre 3 canciones",
                "Si me pedís música de un artista («poneme música de Linkin Park»), te digo sus 3 canciones más conocidas y elegís «la uno», «la dos» o «la tres»",
                settings.songChoices,
            ) { v -> actions.update { it.copy(songChoices = v) } }

            SubHeader("Reconocimiento en el auto")
            SwitchRow(
                "Entender con Google en el auto",
                "Con Bluetooth conectado usa el reconocimiento de Google (entiende mucho mejor con audio malo) aunque el modo sea Offline",
                settings.onlineInCar,
            ) { v -> actions.update { it.copy(onlineInCar = v) } }
        }

        // ---------------------------------------------------------------- Voz
        SectionCard("Voz", Modifier.anchor("Voz"), "Cómo te habla Lucy", SaraColors.Pink) {
            SubHeader("Voz de Lucy")
            val context = androidx.compose.ui.platform.LocalContext.current
            val current = when {
                settings.geminiVoice.isNotBlank() -> "jarvis:" + settings.geminiVoice
                settings.usePiper -> "piper:" + settings.piperVoice.name
                settings.voiceMode != EngineMode.OFFLINE && settings.onlineVoice == OnlineVoiceType.AZURE -> settings.onlineVoiceId ?: NATURAL_VOICES.first().first
                else -> PHONE
            }
            OptionChips(
                "Voces gratis y sin Internet (se bajan una vez)",
                com.lucyremota.nucleo.voice.PiperVoice.entries.map { "piper:" + it.name to (if (it == com.lucyremota.nucleo.voice.PiperVoice.DANIELA) "Lucy (Daniela) · Argentina" else "${it.label} · ${it.country}") },
                current,
                subtitle = if (settings.usePiper) "Mujer, de ${settings.piperVoice.country}. Pesa ${settings.piperVoice.megabytes} MB y se baja sola por Wi-Fi. No hay voces gratis de Chile, Uruguay ni Colombia."
                else "Daniela (Argentina), Claude (México) y Sharvard (España): todas las voces femeninas en español que hay gratis.",
            ) { id ->
                val voice = com.lucyremota.nucleo.voice.PiperVoice.valueOf(id.removePrefix("piper:"))
                actions.update { it.copy(usePiper = true, piperVoice = voice, geminiVoice = "") }
                actions.downloadPiper(false)
            }
            OptionChips(
                "Voces de Jarvis en español latino (Gemini, con Internet) · tocá una para escucharla",
                com.lucyremota.emisor.voice.GeminiVoice.entries.map { "jarvis:" + it.name to it.label },
                current,
                subtitle = com.lucyremota.emisor.voice.GeminiVoice.entries.firstOrNull { "jarvis:" + it.name == current }
                    ?.let { "${it.label}: ${it.description}. Gratis con cupo diario chico: si se acaba o no hay Internet, habla la voz de Lucy." }
                    ?: "Las 8 voces de Jarvis hablando en español. Si se acaba el cupo gratis o no hay Internet, habla la voz de Lucy.",
            ) { id ->
                // La voz de Lucy (Daniela) queda de respaldo.
                val voice = com.lucyremota.emisor.voice.GeminiVoice.valueOf(id.removePrefix("jarvis:"))
                actions.update { it.copy(geminiVoice = voice.name, usePiper = true) }
                actions.downloadPiper(false)
                com.lucyremota.emisor.voice.GeminiVoiceSample.play(context, voice) // la escuchás al elegirla
            }
            com.lucyremota.emisor.voice.GeminiVoice.entries.firstOrNull { "jarvis:" + it.name == current }?.let { voice ->
                androidx.compose.material3.OutlinedButton(onClick = { com.lucyremota.emisor.voice.GeminiVoiceSample.play(context, voice) }) {
                    androidx.compose.material3.Text("▶  Escuchar a ${voice.label}")
                }
            }
            OptionChips(
                "Otras",
                listOf(PHONE to "Voz del teléfono") + NATURAL_VOICES,
                current,
                subtitle = when {
                    current == PHONE -> "La voz que trae tu teléfono (más robótica)."
                    !settings.usePiper -> if (system.azureConfigured) "Voz natural de Microsoft (necesita Internet)." else "Esta voz necesita una clave de Azure Speech."
                    else -> "Las de Microsoft necesitan una clave de Azure Speech."
                },
            ) { id ->
                when (id) {
                    PHONE -> actions.update { it.copy(usePiper = false, geminiVoice = "", voiceMode = EngineMode.OFFLINE) }
                    else -> {
                        actions.update { it.copy(usePiper = false, geminiVoice = "", onlineVoice = OnlineVoiceType.AZURE, onlineVoiceId = id, voiceMode = EngineMode.AUTOMATIC) }
                        if (!system.azureConfigured) azureDialog = true
                    }
                }
            }
            if (settings.usePiper) {
                val (detail, ok) = when (piperState) {
                    ModelState.Ready -> "Lista: habla desde el teléfono, sin Internet" to true
                    ModelState.NotInstalled -> "Se baja sola cuando estés con Wi-Fi (mientras tanto habla la voz del teléfono)" to false
                    is ModelState.Downloading -> "Bajando ${(piperState.progress * 100).roundToInt()} %…" to false
                    ModelState.Installing -> "Instalando…" to false
                    is ModelState.Failed -> piperState.message to false
                }
                StatusLine("Voz ${settings.piperVoice.label}", detail, ok)
                if (piperState is ModelState.NotInstalled || piperState is ModelState.Failed) {
                    ActionButton("Bajar ahora (${settings.piperVoice.megabytes} MB)") { actions.downloadPiper(true) }
                }
            }
            ActionButton("Probar voz", onClick = actions.testVoice)
            SubHeader("Avanzado")
            OptionChips("Modo de voz", modeOptions, settings.voiceMode, "Automático: neuronal online con respaldo offline") { v ->
                actions.update { it.copy(voiceMode = v) }
            }
            OptionChips(
                "Proveedor online",
                listOf(OnlineVoiceType.AZURE to "Azure neuronal", OnlineVoiceType.SYSTEM_NETWORK to "Voces online del sistema"),
                settings.onlineVoice,
            ) { v -> actions.update { it.copy(onlineVoice = v, onlineVoiceId = null) } }
            if (settings.onlineVoice == OnlineVoiceType.AZURE) {
                StatusLine(
                    "Azure Speech",
                    if (system.azureConfigured) "Listo" + (settings.azureRegion.takeIf { it.isNotBlank() }?.let { " · tu clave, región $it" } ?: "") else "Falta la clave y la región",
                    system.azureConfigured,
                    "Configurar",
                ) { azureDialog = true }
            }
            SubHeader("Voces")
            VoiceRow("Voz online", settings.onlineVoiceId ?: if (settings.onlineVoice == OnlineVoiceType.AZURE) "es-AR-ElenaNeural (predeterminada)" else "Automática") {
                actions.loadVoices(true); voicePicker = true
            }
            VoiceRow("Voz offline", settings.offlineVoiceId ?: "Automática (preferencia rioplatense)") {
                actions.loadVoices(false); voicePicker = false
            }
            Hint("La voz offline usa las voces instaladas en el teléfono: su naturalidad depende del motor de texto a voz del dispositivo.")
            SliderRow("Velocidad", settings.speechRate, 0.6f..1.6f, { "%.1fx".format(it) }) { v ->
                actions.update { it.copy(speechRate = (v * 10).roundToInt() / 10f) }
            }
            SliderRow("Volumen de Lucy", settings.voiceVolume, 0.2f..1f, { "${(it * 100).roundToInt()} %" }) { v ->
                actions.update { it.copy(voiceVolume = v) }
            }
        }

        // ---------------------------------------------------------------- Reconocimiento
        SectionCard("Reconocimiento", Modifier.anchor("Reconocimiento"), "Cómo entiende lo que le decís", SaraColors.Amber) {
            OptionChips("Modo", modeOptions, settings.recognitionMode, "En Offline nunca se envía audio a Internet") { v ->
                actions.update { it.copy(recognitionMode = v) }
            }
            OptionChips(
                "Motor online",
                listOf(OnlineRecognizerType.SYSTEM to "Servicio del sistema", OnlineRecognizerType.AZURE to "Azure Speech"),
                settings.onlineRecognizer,
            ) { v -> actions.update { it.copy(onlineRecognizer = v) } }
            OptionChips(
                "Motor offline",
                listOf(OfflineRecognizerType.AUTO to "Automático", OfflineRecognizerType.VOSK to "Vosk", OfflineRecognizerType.ANDROID_ON_DEVICE to "Android (12+)"),
                settings.offlineRecognizer,
            ) { v -> actions.update { it.copy(offlineRecognizer = v) } }
            SliderRow("Pausa permitida al hablar", settings.speechPauseMillis / 1000f, 0.8f..3.5f, { "%.1f s".format(it) }) { v ->
                actions.update { it.copy(speechPauseMillis = (v * 10).roundToInt() * 100) }
            }
            Hint("Si Lucy te corta cuando hacés una pausa, subí este valor. Si no entiende, te pregunta de nuevo una vez.")
            SwitchRow("Respaldo offline en modo Online", "Si se corta la conexión, usar el motor local", settings.allowRecognitionFallback) { v ->
                actions.update { it.copy(allowRecognitionFallback = v) }
            }
            OptionChips("Idioma", languages, settings.language) { v -> actions.update { it.copy(language = v) } }
        }

        // ---------------------------------------------------------------- Inteligencia y memoria
        SectionCard("Inteligencia y memoria", Modifier.anchor("IA"), "Preguntas, búsquedas y lo que recuerda de vos", SaraColors.Green) {
            StatusLine(
                if (settings.aiProvider == com.lucyremota.emisor.settings.AiProvider.GOOGLE) "IA: Google (Gemini + búsqueda)" else "IA: Claude",
                if (system.aiConfigured) "Activa: responde preguntas, el clima y charla" else "Sin clave: sólo órdenes y charla básica",
                system.aiConfigured, "Configurar",
            ) { aiDialog = true }
            Hint("Enseñale cosas: «cada vez que te pida música abrí BitChord», «cuando te diga buenas noches, sacá la música».")
            SubHeader("Lo que recuerda")
            if (memories.isEmpty()) Hint("Todavía no recuerda nada.")
            memories.forEach { (key, value) ->
                StatusLine(
                    key.removePrefix(com.lucyremota.nucleo.memory.MemoryKeys.NOTE_PREFIX),
                    com.lucyremota.nucleo.memory.MemoryKeys.describe(key, value).replaceFirstChar { it.uppercase() },
                    true, "Olvidar",
                ) { actions.forget(key) }
            }
        }

        // ---------------------------------------------------------------- Mensajes
        SectionCard("Mensajes", Modifier.anchor("Mensajes"), "WhatsApp", SaraColors.Cyan) {
            SwitchRow(
                "Confirmar antes de enviar",
                if (settings.confirmMessages) "Lucy te lee el mensaje y espera un «sí»" else "Lucy manda el WhatsApp sin preguntar",
                settings.confirmMessages,
            ) { v -> actions.update { it.copy(confirmMessages = v) } }
        }

        // ---------------------------------------------------------------- Rutinas y recordatorios
        SectionCard("Rutinas y recordatorios", Modifier.anchor("Rutinas"), "Lo que Lucy hace sola a una hora", SaraColors.Violet) {
            Hint("Decí por ejemplo «todos los días a las 8 decime el clima» o «recordame mañana a las 9 llamar al médico».")
            if (routines.isEmpty() && reminders.isEmpty()) Hint("No hay rutinas ni recordatorios.")
            routines.forEach { r ->
                StatusLine(if (r.enabled) "Rutina" else "Rutina (pausada)", r.describe(), r.enabled, if (r.enabled) "Pausar" else "Activar") { actions.toggleRoutine(r) }
                ActionButton("Borrar rutina", color = SaraColors.Red) { actions.deleteRoutine(r) }
            }
            reminders.forEach { r ->
                StatusLine("Recordatorio", "${r.text} · ${com.lucyremota.emisor.skills.Scheduler.describeTime(r.at)}", true, "Borrar") { actions.deleteReminder(r) }
            }
        }

        // ---------------------------------------------------------------- Permisos
        SectionCard("Permisos", Modifier.anchor("Permisos"), if (system.missing.isEmpty()) "Todo activado" else "Faltan ${system.missing.size}", SaraColors.Amber) {
            if (system.missing.isNotEmpty()) ActionButton("Dar todos los permisos", onClick = actions.grantAll)
            com.lucyremota.nucleo.model.PermissionKind.entries.forEach { kind ->
                val info = com.lucyremota.emisor.permissions.PermissionCenter.info(kind)
                val ok = kind !in system.missing
                StatusLine(info.title, if (ok) "Activado" else info.why, ok, if (ok) null else "Activar", if (ok) null else ({ actions.grant(kind) }))
            }
        }

        // ---------------------------------------------------------------- Privacidad
        SectionCard("Privacidad", Modifier.anchor("Privacidad"), "Qué se guarda y qué sale del teléfono", SaraColors.Green) {
            StatusLine("Micrófono", if (micActive) "En uso por Lucy ahora" else "Cerrado", !micActive)
            StatusLine(
                "Permiso de micrófono", if (permissions?.recordAudio == true) "Concedido" else "No concedido",
                permissions?.recordAudio == true, if (permissions?.recordAudio == true) "Gestionar" else "Permitir",
            ) { if (permissions?.recordAudio == true) actions.openAppSettings() else actions.requestMic() }
            StatusLine(
                "Acceso a notificaciones", if (permissions?.notificationListener == true) "Concedido (control multimedia)" else "Necesario para controlar apps de música",
                permissions?.notificationListener == true, "Abrir",
                actions.openNotificationAccess,
            )
            StatusLine(
                "App de música",
                system.musicApp?.let { "$it · la que más usás, se ajusta sola" } ?: "Todavía aprendiendo cuál usás más",
                system.musicApp != null,
            )
            StatusLine("Palabra de activación", "Se procesa 100 % en el teléfono", true)
            StatusLine(
                "Audio online",
                when (settings.recognitionMode) {
                    EngineMode.OFFLINE -> "Nunca se envía audio" + if (settings.onlineInCar) " (salvo en el auto, si lo activaste)" else ""
                    else -> "Sólo la orden después de «Lucy», al proveedor online elegido"
                },
                settings.recognitionMode == EngineMode.OFFLINE,
            )
            SwitchRow("Guardar historial", "Sólo texto, sin audio, máximo 100 órdenes", settings.saveHistory) { v ->
                actions.update { it.copy(saveHistory = v) }
            }
            ActionButton("Borrar historial", color = SaraColors.Red, onClick = actions.clearHistory)
            Hint("Las claves de proveedores se guardan cifradas con el Keystore de Android y se excluyen de las copias de seguridad.")
        }

        // ---------------------------------------------------------------- Sistema
        SectionCard("Sistema", Modifier.anchor("Sistema"), "Servicio, batería y diagnóstico", SaraColors.Muted) {
            StatusLine("Servicio de escucha", if (serviceRunning) "En ejecución (notificación visible)" else "Detenido", serviceRunning)
            StatusLine(
                "Asistente predeterminado",
                if (system.defaultAssistant) "Lucy es el asistente digital" else "Necesario para abrir Lucy con el gesto de asistente y reactivarla sola tras reiniciar",
                system.defaultAssistant, "Cambiar", actions.openAssistantSettings,
            )
            StatusLine(
                "Abrir apps con la pantalla en otra app",
                if (system.canOpenAppsFromBackground) "Permitido: «Lucy, abrí YouTube» abre la app directo"
                else "Sin permiso: Lucy deja una notificación para tocar. Activá «Mostrar sobre otras apps»",
                system.canOpenAppsFromBackground, "Permitir", actions.openOverlaySettings,
            )
            StatusLine(
                "Cerrar apps en segundo plano",
                if (system.canCloseApps) "Activado: «Lucy, cerrá las apps» limpia Recientes"
                else "Activá a Lucy en Accesibilidad → Apps instaladas",
                system.canCloseApps, "Activar", actions.openAccessibilitySettings,
            )
            StatusLine(
                "Batería",
                if (system.batteryUnrestricted) "Sin restricciones" else "Optimizada: algunos fabricantes pueden cortar la escucha",
                system.batteryUnrestricted, "Ajustar", actions.openBatterySettings,
            )
            SubHeader("Diagnóstico")
            system.engines.forEach { StatusLine(it.name, it.detail, it.ok) }
            Hint("Android ${android.os.Build.VERSION.RELEASE} (API ${android.os.Build.VERSION.SDK_INT}) · ${android.os.Build.MANUFACTURER} ${android.os.Build.MODEL} · v${BuildConfig.VERSION_NAME}")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ActionButton("Actualizar estado", onClick = actions.refresh)
                ActionButton("Compartir registro", onClick = actions.shareDiagnostics)
                ActionButton("Limpiar", color = SaraColors.Muted, onClick = actions.clearDiagnostics)
            }
            Hint("Si algo falla o se cierra, tocá «Compartir registro» y mandalo: ahí queda qué pasó y por qué se cerró la última vez.")
            Text(
                diagnostics.takeLast(40).joinToString("\n").ifBlank { "Sin eventos" },
                fontFamily = FontFamily.Monospace, fontSize = 11.sp, color = SaraColors.Muted,
            )
        }
    }

    micCompare?.let { text ->
        AlertDialog(
            onDismissRequest = actions.dismissMicCompare,
            containerColor = SaraColors.SurfaceHigh,
            title = { Text("Comparar micrófonos") },
            text = { Text(text, style = MaterialTheme.typography.bodyLarge) },
            confirmButton = { ActionButton("Listo", onClick = actions.dismissMicCompare) },
        )
    }

    voicePicker?.let { online ->
        VoicePickerDialog(
            title = if (online) "Voz online" else "Voz offline",
            voices = voices[online],
            onDismiss = { voicePicker = null },
            onPick = { id ->
                voicePicker = null
                actions.update { if (online) it.copy(onlineVoiceId = id) else it.copy(offlineVoiceId = id) }
            },
        )
    }
    if (aiDialog) {
        AiKeyDialog(settings.aiProvider, system.googleKey, system.claudeKey, onDismiss = { aiDialog = false }, onSave = { provider, key ->
            aiDialog = false
            actions.saveAiKey(provider, key)
        }, onClear = { provider ->
            aiDialog = false
            actions.clearAiKey(provider)
        })
    }

    if (azureDialog) {
        AzureDialog(settings.azureRegion, system.azureConfigured, onDismiss = { azureDialog = false }, onSave = { key, region ->
            azureDialog = false
            actions.saveAzure(key, region)
        }, onClear = {
            azureDialog = false
            actions.clearAzure()
        })
    }
    if (porcupineDialog) {
        AlertDialog(
            onDismissRequest = { porcupineDialog = false },
            containerColor = SaraColors.SurfaceHigh,
            title = { Text("Picovoice Porcupine") },
            text = {
                var key by remember { mutableStateOf("") }
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text("1) Creá una AccessKey gratis en console.picovoice.ai.\n2) Entrená la palabra «Lucy» en español y descargá el .ppn para Android.\n3) Descargá porcupine_params_es.pv del repositorio de Porcupine.", style = MaterialTheme.typography.bodyMedium)
                    OutlinedTextField(key, { key = it }, label = { Text(if (system.porcupineKey) "AccessKey (guardada)" else "AccessKey") }, singleLine = true, visualTransformation = PasswordVisualTransformation())
                    ActionButton("Guardar AccessKey", onClick = { if (key.isNotBlank()) actions.savePorcupineKey(key); key = "" })
                    ActionButton("Importar .ppn", onClick = actions.importPorcupineKeyword)
                    ActionButton("Importar .pv", onClick = actions.importPorcupineModel)
                }
            },
            confirmButton = { ActionButton("Listo", onClick = { porcupineDialog = false }) },
        )
    }
}

@Composable
private fun ModelRow(state: ModelState, actions: SettingsActions) {
    val (detail, ok) = when (state) {
        ModelState.Ready -> "Instalado · reconocimiento local listo" to true
        ModelState.NotInstalled -> "No instalado (40 MB)" to false
        is ModelState.Downloading -> "Descargando ${(state.progress * 100).roundToInt()} %" to false
        ModelState.Installing -> "Instalando…" to false
        is ModelState.Failed -> state.message to false
    }
    StatusLine("Modelo de voz en español (Vosk)", detail, ok)
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        if (state is ModelState.Ready) {
            ActionButton("Eliminar modelo", color = SaraColors.Red, onClick = actions.deleteModel)
        } else if (state !is ModelState.Downloading && state != ModelState.Installing) {
            ActionButton("Descargar", onClick = actions.downloadModel)
            ActionButton("Importar .zip", color = SaraColors.Muted, onClick = actions.importModel)
        }
    }
}

@Composable
private fun VoiceRow(title: String, value: String, onClick: () -> Unit) {
    Column(Modifier.fillMaxWidth().clickable(onClick = onClick).padding(vertical = 4.dp)) {
        Text(title, style = MaterialTheme.typography.bodyLarge)
        Text(value, style = MaterialTheme.typography.bodyMedium, color = SaraColors.Cyan)
    }
}

@Composable
private fun VoicePickerDialog(title: String, voices: List<VoiceOption>?, onDismiss: () -> Unit, onPick: (String?) -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = SaraColors.SurfaceHigh,
        title = { Text(title) },
        text = {
            if (voices == null) {
                Text("Cargando voces…", color = SaraColors.Muted)
            } else {
                LazyColumn(Modifier.heightIn(max = 420.dp)) {
                    item {
                        Text("Automática", Modifier.fillMaxWidth().clickable { onPick(null) }.padding(vertical = 12.dp), color = SaraColors.Cyan)
                    }
                    items(voices, key = { it.id }) { voice ->
                        Column(Modifier.fillMaxWidth().clickable { onPick(voice.id) }.padding(vertical = 10.dp)) {
                            Text(voice.name, style = MaterialTheme.typography.bodyLarge)
                            Text("${voice.locale} · ${voice.description}", style = MaterialTheme.typography.bodyMedium, color = SaraColors.Muted)
                        }
                    }
                }
            }
        },
        confirmButton = { ActionButton("Cerrar", onClick = onDismiss) },
    )
}

@Composable
private fun AiKeyDialog(
    current: com.lucyremota.emisor.settings.AiProvider,
    googleKey: Boolean,
    claudeKey: Boolean,
    onDismiss: () -> Unit,
    onSave: (com.lucyremota.emisor.settings.AiProvider, String?) -> Unit,
    onClear: (com.lucyremota.emisor.settings.AiProvider) -> Unit,
) {
    var provider by remember { mutableStateOf(current) }
    var key by remember { mutableStateOf("") }
    val google = provider == com.lucyremota.emisor.settings.AiProvider.GOOGLE
    val hasKey = if (google) googleKey else claudeKey
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = SaraColors.SurfaceHigh,
        title = { Text("Inteligencia de Lucy") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OptionChips(
                    "Usar",
                    listOf(com.lucyremota.emisor.settings.AiProvider.GOOGLE to "Google", com.lucyremota.emisor.settings.AiProvider.CLAUDE to "Claude"),
                    provider,
                ) { provider = it; key = "" }
                Text(
                    if (google) "Busca todo en Google. Clave gratis: entrá a aistudio.google.com › «Get API key» › «Create API key», copiala y pegala acá."
                    else "Creá una clave en platform.claude.com › API Keys. Cada pregunta tiene un costo pequeño en tu cuenta de Anthropic.",
                    style = MaterialTheme.typography.bodyMedium,
                )
                OutlinedTextField(
                    key, { key = it }, singleLine = true,
                    label = { Text(if (hasKey) "Clave (guardada, dejá vacío para conservarla)" else if (google) "Clave (AIza…)" else "Clave (sk-ant-…)") },
                    visualTransformation = PasswordVisualTransformation(),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                )
                if (hasKey) ActionButton("Eliminar clave guardada", color = SaraColors.Red, onClick = { onClear(provider) })
            }
        },
        confirmButton = { ActionButton("Guardar", onClick = { onSave(provider, key.ifBlank { null }) }) },
        dismissButton = { ActionButton("Cancelar", onClick = onDismiss) },
    )
}

@Composable
private fun AzureDialog(region: String, hasKey: Boolean, onDismiss: () -> Unit, onSave: (String?, String) -> Unit, onClear: () -> Unit) {
    var key by remember { mutableStateOf("") }
    var regionText by remember { mutableStateOf(region) }
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = SaraColors.SurfaceHigh,
        title = { Text("Azure AI Speech") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("Creá un recurso «Speech» en portal.azure.com (tiene nivel gratuito) y copiá la clave y la región. Se usa para la voz neuronal es-AR-ElenaNeural y, si lo elegís, para el reconocimiento online.", style = MaterialTheme.typography.bodyMedium)
                OutlinedTextField(
                    key, { key = it }, singleLine = true,
                    label = { Text(if (hasKey) "Clave (guardada, dejá vacío para conservarla)" else "Clave") },
                    visualTransformation = PasswordVisualTransformation(),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                )
                OutlinedTextField(regionText, { regionText = it }, singleLine = true, label = { Text("Región (ej.: eastus, brazilsouth)") })
                if (hasKey) ActionButton("Eliminar clave guardada", color = SaraColors.Red, onClick = onClear)
            }
        },
        confirmButton = { ActionButton("Guardar", onClick = { onSave(key.ifBlank { null }, regionText) }) },
        dismissButton = { ActionButton("Cancelar", onClick = onDismiss) },
    )
}
