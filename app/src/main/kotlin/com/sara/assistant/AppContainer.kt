package com.sara.assistant

import android.Manifest
import android.app.Application
import android.app.role.RoleManager
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.PowerManager
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.ProcessLifecycleOwner
import com.sara.assistant.audio.AndroidActivationFeedback
import com.sara.assistant.audio.AndroidVolumeControl
import com.sara.assistant.audio.AudioFocusHelper
import com.sara.assistant.audio.ChimePlayer
import com.sara.assistant.audio.MicrophoneSource
import com.sara.assistant.azure.AzureCredentials
import com.sara.assistant.azure.AzureNeuralVoiceEngine
import com.sara.assistant.azure.AzureSpeechRecognitionEngine
import com.sara.assistant.data.ConnectivityMonitor
import com.sara.assistant.data.DiagnosticsLog
import com.sara.assistant.data.FileCommandHistory
import com.sara.assistant.data.SecretStore
import com.sara.assistant.media.AndroidMediaControl
import com.sara.assistant.settings.OfflineRecognizerType
import com.sara.assistant.settings.OnlineRecognizerType
import com.sara.assistant.settings.OnlineVoiceType
import com.sara.assistant.settings.SaraSettings
import com.sara.assistant.settings.SettingsRepository
import com.sara.assistant.settings.WakeEngineType
import com.sara.assistant.speech.AndroidSpeechRecognitionEngine
import com.sara.assistant.speech.vosk.VoskModelManager
import com.sara.assistant.speech.vosk.VoskSpeechRecognitionEngine
import com.sara.assistant.speech.vosk.VoskWakeWordEngine
import com.sara.assistant.voice.AndroidTtsVoiceEngine
import com.sara.assistant.voice.SharedTextToSpeech
import com.sara.assistant.wakeword.PorcupineFiles
import com.sara.assistant.wakeword.PorcupineWakeWordEngine
import com.sara.core.assistant.AssistantConfig
import com.sara.core.assistant.AssistantOrchestrator
import com.sara.core.engine.EngineProvider
import com.sara.core.engine.SpeechRecognitionEngine
import com.sara.core.engine.VoiceEngine
import com.sara.core.engine.VoiceParams
import com.sara.core.engine.WakeWordEngine
import com.sara.core.execution.DefaultCommandExecutor
import com.sara.core.interpreter.CompositeCommandInterpreter
import com.sara.core.interpreter.RuleBasedCommandInterpreter
import com.sara.core.permissions.PermissionSnapshot
import com.sara.core.util.AudioLevelMeter
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch

/**
 * Inyección de dependencias manual: un único grafo de objetos por proceso. Se eligió en lugar de
 * un framework porque el grafo es pequeño y así se evita procesamiento de anotaciones.
 */
private const val BLUETOOTH_VOICE_GAIN = 2f
private const val POCKET_VOICE_GAIN = 3f

class AppContainer(private val app: Application) {
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    /** La app está abierta o en Recientes (para la escucha «con la app abierta»). */
    val appTaskAlive = kotlinx.coroutines.flow.MutableStateFlow(false)
    val logger = DiagnosticsLog(app)
    val levels = AudioLevelMeter()
    val settings = SettingsRepository(app, scope)
    val secrets = SecretStore(app)
    val connectivity = ConnectivityMonitor(app)
    /** Micrófono de las órdenes con Bluetooth conectado (auto, auriculares). */
    val micRouter = com.sara.assistant.audio.MicRouter(app, { settings.settings.value.micChoice }, logger) { settings.settings.value.voiceOverCall }
    /** En el bolsillo la tela apaga la voz: ahí (y sólo ahí) el micrófono se refuerza al triple. */
    val pocket = com.sara.assistant.audio.PocketDetector(app).also { it.start() }
    // Con Bluetooth (el auto) el teléfono queda lejos: la voz se refuerza al doble.
    val microphone = MicrophoneSource(app, levels, { settings.settings.value.echoCancellation }, { micRouter.captureDevice() }) {
        (if (micRouter.bluetoothAudioConnected()) BLUETOOTH_VOICE_GAIN else 1f) * (if (pocket.inPocket) POCKET_VOICE_GAIN else 1f) *
            settings.settings.value.micBoost.toFloat()
    }
    private val phraseCache = com.sara.assistant.voice.PhraseCache(app)
    val voskModels = VoskModelManager(app, logger)
    val porcupineFiles = PorcupineFiles(app)
    val history = FileCommandHistory(app) { settings.settings.value.saveHistory }
    val focus = AudioFocusHelper(app)
    private val tts = SharedTextToSpeech(app)
    val azure = AzureCredentials(secrets) { settings.settings.value.azureRegion }

    val activityStarter = com.sara.assistant.apps.ActivityStarter(app, ::isAppInForeground)
    val appLauncher = com.sara.assistant.apps.AndroidAppLauncher(app, activityStarter, logger)
    val musicUsage = com.sara.assistant.media.MusicUsageTracker(app, logger) { taste -> memory.put(com.sara.core.memory.MemoryKeys.MUSIC_TASTE, taste) }
    val mediaControl = AndroidMediaControl(app, activityStarter, appLauncher, musicUsage, logger)
    private val messenger = com.sara.assistant.apps.WhatsAppMessenger(app, activityStarter, logger)

    /** Preferencias y rutinas que el usuario le enseña a Sara. */
    val memory = com.sara.assistant.data.PrefsMemoryStore(app)
    private val rules = RuleBasedCommandInterpreter()

    // ---------------------------------------------------------------- Habilidades y cerebro
    val scheduler = com.sara.assistant.skills.Scheduler(app)
    private val location = com.sara.assistant.skills.LocationProvider(app)
    private val lists = com.sara.core.skills.ListBook(com.sara.assistant.skills.PrefsTextStore(app, "sara_lists"))
    private val plannerSupport = com.sara.core.ai.PlannerSupport({ skills }, memory)
    private val claude = com.sara.core.ai.ClaudeAssistant({ secrets.get(SecretStore.ANTHROPIC_KEY) }, plannerSupport, logger)
    private val gemini = com.sara.core.ai.GeminiAssistant({ secrets.get(SecretStore.GEMINI_KEY)?.takeIf { it.isNotBlank() } ?: BuildConfig.GEMINI_DEFAULT_KEY.takeIf { it.isNotBlank() } }, memory, logger, plannerSupport)
    /** IA: Google para preguntas con datos actuales; Claude (si hay clave) para planificar. */
    val ai = com.sara.core.ai.AiRouter({ settings.settings.value.aiProvider }, gemini, claude)

    /** Hace [action] cuando Sara termina de hablar y se cierra la esfera (p. ej. bloquear la pantalla). */
    private suspend fun waitForIdleThen(action: suspend () -> Unit) {
        kotlinx.coroutines.delay(300)
        kotlinx.coroutines.withTimeoutOrNull(20_000) { while (orchestrator.isInteractionActive) kotlinx.coroutines.delay(150) }
        kotlinx.coroutines.delay(700)
        action()
    }

    /** Todas las habilidades que Sara (y la IA) pueden usar. */
    val skills: com.sara.core.skills.SkillRegistry by lazy {
        com.sara.core.skills.SkillRegistry(
            listOf(
                com.sara.core.skills.CommandSkills { executor },
                com.sara.core.skills.ListsSkill(lists),
                com.sara.core.skills.CalculatorSkill(),
                com.sara.core.skills.MusicTasteSkill(memory),
                com.sara.assistant.skills.AlarmSkill(app, activityStarter),
                com.sara.assistant.skills.ReminderSkill(scheduler),
                com.sara.assistant.skills.RoutineSkill(scheduler),
                com.sara.assistant.skills.WeatherSkill(location),
                com.sara.assistant.skills.DeviceSkill(app, activityStarter) { action -> scope.launch { waitForIdleThen(action) } },
                com.sara.assistant.skills.CallsSkill(app, activityStarter),
                com.sara.assistant.skills.CalendarSkill(app, activityStarter),
                com.sara.assistant.skills.MapsSkill(activityStarter, location),
                com.sara.assistant.skills.NotificationsSkill(app),
                com.sara.assistant.skills.WhatsAppReadSkill(app, activityStarter, memory),
                com.sara.assistant.skills.GoogleSkill(ai),
                com.sara.assistant.skills.TranslatorSkill(ai),
                com.sara.assistant.skills.SmartHomeSkill(app, activityStarter),
                com.sara.assistant.proactive.BriefingSkill { proactive },
                com.sara.assistant.camera.CameraSkill(app, activityStarter) { gemini },
                com.sara.assistant.skills.DiagnosticsSkill(
                    missing = { com.sara.assistant.permissions.PermissionCenter.missing(app).filter { it in com.sara.assistant.permissions.PermissionCenter.ESSENTIAL } },
                    describe = { com.sara.assistant.permissions.PermissionCenter.info(it).title.lowercase() },
                    checks = { diagnosticChecks() },
                ),
            ),
            isGranted = { com.sara.assistant.permissions.PermissionCenter.isGranted(app, it) },
        )
    }

    /** Avisos por su cuenta (llamadas, mensajes, batería, agenda, buen día). */
    val proactive: com.sara.assistant.proactive.ProactiveCenter by lazy {
        com.sara.assistant.proactive.ProactiveCenter(
            app, orchestrator,
            options = {
                settings.settings.value.let {
                    com.sara.assistant.proactive.ProactiveCenter.Options(it.announceCalls, it.readMessages, it.proactiveAlerts, it.morningBriefing, enabled = true, carMode = it.carMode)
                }
            },
            weather = { skills.skill("clima") },
            calendar = { skills.skill("calendario") },
            bluetoothAudio = { micRouter.bluetoothAudioConnected() },
            logger = logger, scope = scope,
            playMusic = { executor.execute(com.sara.core.model.CommandIntent.PlayMusic()) },
            hasCarRoutine = { memory.get(com.sara.core.memory.MemoryKeys.routineKey("modo auto")) != null },
        )
    }

    private val executor: DefaultCommandExecutor by lazy {
        DefaultCommandExecutor(
            mediaControl, AndroidVolumeControl(app), hasMediaSessionAccess = mediaControl::hasNotificationAccess, apps = appLauncher,
            messenger = messenger, confirmMessages = { settings.settings.value.confirmMessages },
            memory = memory, assistant = com.sara.core.ai.FastKnowledgeAssistant(ai, com.sara.core.ai.Wikipedia(logger)), skills = skills, planner = ai, translator = gemini,
            songs = com.sara.core.skills.InternetSongCatalog(logger), songChoices = { settings.settings.value.songChoices },
        )
    }

    /** Lo que el diagnóstico revisa además de los permisos. */
    private suspend fun diagnosticChecks(): List<String> = buildList {
        if (!connectivity.isOnline()) add("no hay conexión a Internet")
        if (!com.sara.assistant.permissions.SystemAccess.canWriteSecure(app)) add("falta el acceso total: conectá el teléfono por USB a la PC y en Lucy Remota tocá «Dar todos los permisos al teléfono (USB)»")
        if (!ai.isAvailable()) add("no hay clave de IA cargada (sólo funciones locales)")
        if (com.sara.assistant.apps.SaraAccessibilityService.isEnabled(app) && !com.sara.assistant.apps.SaraAccessibilityService.isWorking(app)) {
            add("la accesibilidad está activada pero trabada: apagala y prendela")
        }
        val wake = engines.wakeWordEngine()
        val availability = runCatching { wake?.availability() }.getOrNull()
        if (availability is com.sara.core.engine.Availability.Unavailable) add("la detección de «Sara» no está lista: ${availability.detail}")
        if (!scheduler.exactAlarmsAllowed()) add("las alarmas exactas están limitadas: los recordatorios pueden demorarse unos minutos")
    }
    val updates = com.sara.assistant.update.UpdateManager(app, logger)

    // Motores (instancias reutilizables; la selección depende de los ajustes vigentes).
    val voskWake = VoskWakeWordEngine(voskModels, microphone, logger)
    private val porcupineWake = PorcupineWakeWordEngine(app, secrets, porcupineFiles, microphone)
    val voskRecognizer = VoskSpeechRecognitionEngine(voskModels, microphone) { settings.settings.value.voiceBoost }
    private val onDeviceRecognizer = AndroidSpeechRecognitionEngine(app, onDevice = true, levels, logger)
    // El reconocedor de Google graba él mismo (pasarle el audio de Sara lo hacía fallar en algunos teléfonos).
    private val systemRecognizer = AndroidSpeechRecognitionEngine(app, onDevice = false, levels, logger)
    private val azureRecognizer = AzureSpeechRecognitionEngine(azure, microphone)
    val offlineTts = AndroidTtsVoiceEngine(app, tts, focus, phraseCache, networkVoices = false)
    val systemNetworkTts = AndroidTtsVoiceEngine(app, tts, focus, phraseCache, networkVoices = true)
    /** Voz Daniela (Piper): se baja sola por Wi-Fi; mientras tanto habla la voz del teléfono. */
    val piperModels = com.sara.assistant.voice.PiperModelManager(app, logger) { settings.settings.value.piperVoice }
    val piperVoice = com.sara.assistant.voice.PiperVoiceEngine(piperModels, { settings.settings.value.piperVoice }, offlineTts, focus, levels, logger)

    /** Baja la voz Daniela si está elegida y falta (por Wi-Fi, o [force] desde el botón de Ajustes). */
    fun ensurePiper(force: Boolean = false) {
        piperModels.refresh()
        if (!settings.settings.value.usePiper || piperModels.isInstalled()) return
        if (piperModels.state.value is com.sara.assistant.speech.vosk.ModelState.Downloading) return
        if (force || piperModels.onUnmeteredNetwork()) scope.launch { piperModels.download() }
    }

    val azureVoice = AzureNeuralVoiceEngine(azure, focus, levels, phraseCache)

    /** Voces de Jarvis (Gemini) en español; sin red o sin cupo habla la voz de Sara. */
    val geminiVoice = com.sara.assistant.voice.GeminiVoiceEngine(
        key = { secrets.get(SecretStore.GEMINI_KEY)?.takeIf { it.isNotBlank() } ?: BuildConfig.GEMINI_DEFAULT_KEY.takeIf { it.isNotBlank() } },
        selected = { settings.settings.value.geminiVoice.takeIf { it.isNotBlank() }?.let { v -> com.sara.assistant.voice.GeminiVoice.entries.firstOrNull { it.name == v } } },
        fallback = { if (settings.settings.value.usePiper) piperVoice else offlineTts },
        focus = focus,
        cache = phraseCache,
        logger = logger,
    )

    val engines = object : EngineProvider {
        private val s: SaraSettings get() = settings.settings.value

        override fun wakeWordEngine(): WakeWordEngine = when (s.wakeEngine) {
            WakeEngineType.VOSK -> voskWake
            WakeEngineType.PORCUPINE -> porcupineWake
        }

        override fun onlineRecognizer(): SpeechRecognitionEngine = when (s.onlineRecognizer) {
            OnlineRecognizerType.SYSTEM -> systemRecognizer
            OnlineRecognizerType.AZURE -> azureRecognizer
        }

        override fun offlineRecognizer(): SpeechRecognitionEngine = when (s.offlineRecognizer) {
            OfflineRecognizerType.VOSK -> voskRecognizer
            OfflineRecognizerType.ANDROID_ON_DEVICE -> onDeviceRecognizer
            OfflineRecognizerType.AUTO ->
                if (voskModels.isInstalled() || Build.VERSION.SDK_INT < Build.VERSION_CODES.S) voskRecognizer else onDeviceRecognizer
        }

        override fun onlineVoice(): VoiceEngine = when (s.onlineVoice) {
            OnlineVoiceType.AZURE -> azureVoice
            OnlineVoiceType.SYSTEM_NETWORK -> systemNetworkTts
        }

        override fun offlineVoice(): VoiceEngine = when {
            s.geminiVoice.isNotBlank() -> geminiVoice
            s.usePiper -> piperVoice
            else -> offlineTts
        }

        override fun foreignVoice(): VoiceEngine = offlineTts
    }

    val orchestrator = AssistantOrchestrator(
        scope = scope,
        engines = engines,
        interpreter = CompositeCommandInterpreter(rules, memory = memory, aiAvailable = ai::isAvailable, plannerAvailable = ai::isAvailable),
        executor = executor,
        connectivity = connectivity,
        configProvider = { settings.current().toAssistantConfig() },
        feedback = AndroidActivationFeedback(ChimePlayer(), focus, logger, micRouter) { settings.settings.value.musicWhileListening },
        history = history,
        logger = logger,
    )

    init {
        // Programado a pedido: «conectate al auto» (prende el Bluetooth si hace falta y se conecta al
        // Gol G3) y «desconectate» (se desconecta del Gol G3 y deja el Bluetooth prendido).
        listOf("conectate al auto" to "conectate al gol g3", "desconectate" to "desconectate del gol g3").forEach { (say, order) ->
            val key = com.sara.core.memory.MemoryKeys.routineKey(say)
            if (memory.get(key) == null) memory.put(key, order)
        }
        scope.launch { history.load() }
        ensurePiper()
        if (mediaControl.hasNotificationAccess()) musicUsage.start()
        // Recordatorios y rutinas: al iniciar el proceso se vuelven a programar por si se perdieron.
        scope.launch { runCatching { scheduler.rescheduleAll() } }
        // Si una orden necesita un permiso y Sara está en segundo plano, deja una notificación con
        // el botón que lleva directo a activarlo (en primer plano lo muestra la pantalla de inicio).
        // Calidad de cada micrófono: cuánto se destaca la voz en cada orden (para el modo Automático).
        scope.launch {
            val samples = ArrayList<Float>()
            var listening = false
            var bluetooth = false
            launch { levels.level.collect { if (listening) synchronized(samples) { samples += it } } }
            orchestrator.state.collect { state ->
                val now = state is com.sara.core.model.AssistantState.Listening
                if (now && !listening) {
                    synchronized(samples) { samples.clear() }
                    bluetooth = micRouter.bluetoothActive
                } else if (!now && listening && micRouter.bluetoothMic() != null) {
                    micRouter.contrastOf(synchronized(samples) { samples.toList() })?.let { micRouter.record(bluetooth, it) }
                }
                listening = now
            }
        }
        scope.launch {
            orchestrator.events.collect { event ->
                if (event is com.sara.core.model.AssistantEvent.PermissionNeeded && !isAppInForeground()) {
                    com.sara.assistant.permissions.PermissionCenter.notify(app, event.kind)
                }
                // La esfera aparece sobre lo que sea (inicio, otra app, bloqueo) al llamarla.
                if (event is com.sara.core.model.AssistantEvent.Activated && settings.settings.value.sphereOverlay &&
                    event.trigger != com.sara.core.model.Trigger.ASSIST_GESTURE
                ) {
                    kotlinx.coroutines.withContext(Dispatchers.Main) { com.sara.assistant.ui.SphereActivity.show(app, isAppInForeground()) }
                }
            }
        }
    }

    fun SaraSettings.toAssistantConfig() = AssistantConfig(
        bargeIn = bargeIn,
        wakeWordSensitivity = sensitivity,
        acknowledgement = acknowledgement,
        // En el auto (Bluetooth conectado) se puede pedir Google aunque el modo sea Offline.
        recognitionMode = if (onlineInCar && recognitionMode == com.sara.core.engine.EngineMode.OFFLINE && micRouter.bluetoothAudioConnected()) com.sara.core.engine.EngineMode.AUTOMATIC else recognitionMode,
        allowRecognitionFallback = allowRecognitionFallback,
        // Daniela es local: con ella elegida no se usan voces online.
        voiceMode = if (usePiper || geminiVoice.isNotBlank()) com.sara.core.engine.EngineMode.OFFLINE else voiceMode,
        languageTag = language,
        endSilenceMillis = speechPauseMillis.toLong(),
        continuousConversation = continuousConversation.also { com.sara.core.model.AssistantIdentity.personality = personality },
        quickResponse = quickResponse,
        chatFollowUp = chatFollowUp,
        repeatCommands = repeatCommands,
        wakeRequiresPrefix = heySara,
        onlineVoice = VoiceParams(onlineVoiceId, speechRate, voiceVolume, language),
        offlineVoice = VoiceParams(offlineVoiceId, speechRate, voiceVolume, language),
    )

    /**
     * «Comparar micrófonos»: graba 3 s con el del teléfono y 3 s con el del Bluetooth mientras
     * hablás, mide en cuál se destaca más tu voz y lo anota para el modo Automático.
     */
    suspend fun compareMicrophones(): String = orchestrator.withMicrophoneReleased {
        if (micRouter.bluetoothMic() == null) return@withMicrophoneReleased "No hay un Bluetooth con micrófono conectado."
        suspend fun measure(): Float? {
            val values = ArrayList<Float>()
            val start = System.currentTimeMillis()
            microphone.capture(echoCancellation = false) { buf, len ->
                values += com.sara.core.util.AudioLevelMeter.levelOfPcm16(buf, len)
                System.currentTimeMillis() - start < 3_000
            }
            return micRouter.contrastOf(values)
        }
        val phone = measure()
        micRouter.beginInteraction(force = true)
        val bt = try { if (micRouter.bluetoothActive) measure() else null } finally { micRouter.endInteraction() }
        phone?.let { micRouter.record(false, it) }
        bt?.let { micRouter.record(true, it) }
        fun pct(v: Float?) = v?.let { "${(it * 100).toInt()}/100" } ?: "no se pudo medir"
        val better = when {
            phone == null || bt == null -> null
            bt > phone + 0.03f -> "el del Bluetooth"
            else -> "el del teléfono"
        }
        "Teléfono: ${pct(phone)} · Bluetooth: ${pct(bt)}." + (better?.let { " Te escucha mejor $it; en Automático uso ese." } ?: "")
    }

    fun isAppInForeground(): Boolean =
        ProcessLifecycleOwner.get().lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)

    fun permissionSnapshot(): PermissionSnapshot = PermissionSnapshot(
        sdkInt = Build.VERSION.SDK_INT,
        recordAudio = app.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED,
        postNotifications = Build.VERSION.SDK_INT < 33 ||
            app.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED,
        notificationListener = mediaControl.hasNotificationAccess(),
    )

    fun isDefaultAssistant(): Boolean {
        if (Build.VERSION.SDK_INT < 29) return false
        val roleManager = app.getSystemService(RoleManager::class.java) ?: return false
        return runCatching { roleManager.isRoleHeld(RoleManager.ROLE_ASSISTANT) }.getOrDefault(false)
    }

    fun isIgnoringBatteryOptimizations(): Boolean =
        app.getSystemService(PowerManager::class.java)?.isIgnoringBatteryOptimizations(app.packageName) == true
}

val Context.container: AppContainer get() = (applicationContext as SaraApp).container

class SaraApp : Application() {
    lateinit var container: AppContainer
        private set

    /** Por qué terminó la vez anterior (Android 11+): cerrada por el sistema, por memoria, error, etc. */
    private fun logLastExit() {
        if (android.os.Build.VERSION.SDK_INT < 30) return
        runCatching {
            val am = getSystemService(android.app.ActivityManager::class.java)
            val last = am.getHistoricalProcessExitReasons(packageName, 0, 1).firstOrNull() ?: return
            val why = when (last.reason) {
                android.app.ApplicationExitInfo.REASON_LOW_MEMORY -> "Android la cerró por falta de memoria"
                android.app.ApplicationExitInfo.REASON_CRASH, android.app.ApplicationExitInfo.REASON_CRASH_NATIVE -> "se cerró por un error"
                android.app.ApplicationExitInfo.REASON_ANR -> "se trabó (no respondía) y Android la cerró"
                android.app.ApplicationExitInfo.REASON_USER_REQUESTED -> "la cerraste (o se forzó la detención)"
                android.app.ApplicationExitInfo.REASON_USER_STOPPED -> "se forzó la detención"
                android.app.ApplicationExitInfo.REASON_EXIT_SELF -> "se cerró sola (apagado normal)"
                android.app.ApplicationExitInfo.REASON_SIGNALED -> "Android la terminó"
                android.app.ApplicationExitInfo.REASON_EXCESSIVE_RESOURCE_USAGE -> "Android la cerró por usar mucha batería o CPU"
                android.app.ApplicationExitInfo.REASON_DEPENDENCY_DIED -> "se cerró porque otra parte del sistema se cayó"
                android.app.ApplicationExitInfo.REASON_PERMISSION_CHANGE -> "se cerró por un cambio de permisos"
                android.app.ApplicationExitInfo.REASON_PACKAGE_UPDATED -> "se actualizó"
                else -> "motivo ${last.reason}"
            }
            val at = java.text.SimpleDateFormat("dd/MM HH:mm:ss", java.util.Locale.ROOT).format(java.util.Date(last.timestamp))
            container.logger.d("Inicio", "La vez anterior ($at) $why. ${last.description.orEmpty()}".trim())
        }
    }

    companion object {
        fun containerOrNull(context: Context): AppContainer? =
            (context.applicationContext as? SaraApp)?.takeIf { it::container.isInitialized }?.container
    }

    override fun onCreate() {
        super.onCreate()
        container = AppContainer(this)
        // Si se cierra por un error, queda anotado en el registro (para saber por qué).
        val previous = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, error ->
            runCatching { container.logger.w("CIERRE", "Error que cerró la app en ${thread.name}: ${error.stackTraceToString().take(3000)}", null) }
            previous?.uncaughtException(thread, error)
        }
        logLastExit()
        // Acceso total: vuelve a prender la Accesibilidad y las notificaciones si el teléfono las apagó.
        if (com.sara.assistant.permissions.SystemAccess.canWriteSecure(this)) {
            val fixed = com.sara.assistant.permissions.SystemAccess.heal(this)
            container.logger.d("Permisos", "Acceso total activo" + if (fixed.isNotEmpty()) ". Volví a prender: ${fixed.joinToString()}" else "")
        } else {
            container.logger.d("Permisos", "Sin acceso total: dalo una vez desde Lucy PC (teléfono por USB) para que no vuelva a pedir permisos.")
        }
        com.sara.assistant.services.SaraNotifications.createChannels(this)
    }
}
