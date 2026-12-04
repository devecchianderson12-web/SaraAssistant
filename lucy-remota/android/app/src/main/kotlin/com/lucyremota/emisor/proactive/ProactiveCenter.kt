package com.lucyremota.emisor.proactive

import android.app.Notification
import android.app.RemoteInput
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.os.BatteryManager
import android.os.Bundle
import android.provider.CalendarContract
import android.service.notification.StatusBarNotification
import androidx.core.app.NotificationCompat
import com.lucyremota.emisor.media.SaraNotificationListener
import com.lucyremota.nucleo.assistant.AssistantOrchestrator
import com.lucyremota.nucleo.execution.ExecutionResult
import com.lucyremota.nucleo.execution.FollowUp
import com.lucyremota.nucleo.interpreter.TextNormalizer
import com.lucyremota.nucleo.model.ErrorKind
import com.lucyremota.nucleo.skills.Skill
import com.lucyremota.nucleo.skills.SkillAction
import com.lucyremota.nucleo.skills.SkillResult
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.time.LocalDate
import java.time.LocalTime

/**
 * Lo que hace que se adelante, como VIERNES: avisa sin que le preguntes.
 * - Llamadas: «Te llama Miamol. ¿Atiendo?» → atiende o rechaza con los botones de la notificación.
 * - Mensajes nuevos (con auriculares o en el auto): los lee y te deja responder hablando, con la
 *   respuesta rápida de la notificación (sin abrir WhatsApp).
 * - Batería baja o carga completa, y un evento del calendario 10 minutos antes.
 * - El resumen de buen día la primera vez que desbloqueás el teléfono a la mañana.
 */
class ProactiveCenter(
    private val context: Context,
    private val orchestrator: AssistantOrchestrator,
    private val options: () -> Options,
    private val weather: () -> Skill?,
    private val calendar: () -> Skill?,
    private val bluetoothAudio: () -> Boolean,
    private val logger: SaraLogger,
    private val scope: CoroutineScope,
    /** «Poné música» (tus gustos), para el modo auto. */
    private val playMusic: suspend () -> ExecutionResult = { ExecutionResult(false, "") },
    /** Hay una rutina «modo auto» guardada (entonces se hace esa). */
    private val hasCarRoutine: () -> Boolean = { false },
    /** Entra una llamada (Lucy la avisa también en la computadora y pausa la música de ahí). */
    private val onIncomingCall: (caller: String) -> Unit = {},
) {
    data class Options(
        val calls: Boolean, val messages: Boolean, val alerts: Boolean, val morning: Boolean, val enabled: Boolean,
        val carMode: Boolean = true,
    )

    private val prefs = context.getSharedPreferences("proactivo", Context.MODE_PRIVATE)
    private val audio = context.getSystemService(AudioManager::class.java)
    private val lastSpoken = HashMap<String, String>()
    private val announcedEvents = HashSet<String>()
    private var lowWarned = false
    private var fullWarned = false
    private var started = false
    private var calendarJob: Job? = null

    private val receiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, intent: Intent) {
            when (intent.action) {
                Intent.ACTION_BATTERY_CHANGED -> onBattery(intent)
                Intent.ACTION_USER_PRESENT -> onUnlocked()
                android.bluetooth.BluetoothA2dp.ACTION_CONNECTION_STATE_CHANGED -> onCarAudio(intent)
            }
        }
    }

    @Synchronized
    fun start() {
        if (started) return
        started = true
        runCatching {
            val filter = IntentFilter().apply { addAction(Intent.ACTION_BATTERY_CHANGED); addAction(Intent.ACTION_USER_PRESENT)
                addAction(android.bluetooth.BluetoothA2dp.ACTION_CONNECTION_STATE_CHANGED)
            }
            if (android.os.Build.VERSION.SDK_INT >= 33) context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
            else context.registerReceiver(receiver, filter)
        }.onFailure { logger.w(TAG, "No pude escuchar batería y desbloqueo", it) }
        calendarJob = scope.launch {
            while (isActive) {
                runCatching { checkCalendar() }
                delay(60_000)
            }
        }
        instance = this
    }

    @Synchronized
    fun stop() {
        if (!started) return
        started = false
        runCatching { context.unregisterReceiver(receiver) }
        calendarJob?.cancel()
        if (instance === this) instance = null
    }

    // ------------------------------------------------------------------ Llamadas y mensajes

    fun onPosted(sbn: StatusBarNotification) {
        val o = options()
        if (!o.enabled || sbn.packageName == context.packageName) return
        val n = sbn.notification ?: return
        if (n.flags and Notification.FLAG_GROUP_SUMMARY != 0) return
        if (System.currentTimeMillis() - sbn.postTime > 15_000) return
        when {
            n.category == Notification.CATEGORY_CALL -> if (o.calls) onCall(sbn, n)
            o.messages && (n.category == Notification.CATEGORY_MESSAGE || sbn.packageName in MESSAGING) -> onMessage(sbn, n)
        }
    }

    private fun actionLabel(a: Notification.Action) = TextNormalizer.normalize(a.title?.toString().orEmpty())

    private fun onCall(sbn: StatusBarNotification, n: Notification) {
        val actions = n.actions.orEmpty()
        val answer = actions.firstOrNull { ANSWER.containsMatchIn(actionLabel(it)) } ?: return // sólo llamadas entrantes
        val decline = actions.firstOrNull { DECLINE.containsMatchIn(actionLabel(it)) }
        val caller = n.extras.getCharSequence(Notification.EXTRA_TITLE)?.toString()?.trim()?.ifBlank { null } ?: "alguien"
        val key = "call:" + sbn.key
        if (lastSpoken[key] == caller) return
        lastSpoken[key] = caller
        val app = if (sbn.packageName.contains("whatsapp")) " por WhatsApp" else ""
        runCatching { onIncomingCall(caller + app) }
        orchestrator.announce("Te llama $caller$app.", FollowUp("¿Atiendo?") { reply ->
            val r = TextNormalizer.normalize(reply)
            when {
                NO.containsMatchIn(r) || DECLINE.containsMatchIn(r) -> {
                    if (decline != null && send(decline)) ExecutionResult(true, "Rechacé la llamada.")
                    else ExecutionResult(true, "No la atiendo.")
                }
                YES.containsMatchIn(r) || ANSWER.containsMatchIn(r) ->
                    if (send(answer)) ExecutionResult(true, "") else ExecutionResult(false, "No pude atender.", ErrorKind.EXECUTION_FAILED)
                else -> ExecutionResult(true, "No toqué nada.")
            }
        })
    }

    private fun onMessage(sbn: StatusBarNotification, n: Notification) {
        if (n.flags and Notification.FLAG_ONGOING_EVENT != 0) return
        if (!listeningPrivately() || inCall()) return
        val style = runCatching { NotificationCompat.MessagingStyle.extractMessagingStyleFromNotification(n) }.getOrNull()
        val last = style?.messages?.lastOrNull()
        val text = (last?.text ?: n.extras.getCharSequence(Notification.EXTRA_TEXT))?.toString()?.trim().orEmpty()
        if (text.isEmpty() || SUMMARY.matches(TextNormalizer.normalize(text))) return
        val person = last?.person?.name?.toString() ?: n.extras.getCharSequence(Notification.EXTRA_TITLE)?.toString().orEmpty()
        val group = style?.conversationTitle?.toString()?.takeIf { style.isGroupConversation }
        val who = when {
            group != null && person.isNotBlank() -> "$person en $group"
            person.isNotBlank() -> person
            else -> "alguien"
        }
        val key = "msg:" + sbn.key
        if (lastSpoken[key] == text) return
        lastSpoken[key] = text
        if (lastSpoken.size > 200) lastSpoken.clear()
        val reply = n.actions.orEmpty().firstOrNull { !it.remoteInputs.isNullOrEmpty() }
        val said = "Mensaje de $who: ${text.take(300)}"
        if (reply == null) {
            orchestrator.announce(said)
            return
        }
        orchestrator.announce(said, FollowUp("¿Le respondo?") { answer -> handleReply(reply, answer) })
    }

    private fun handleReply(action: Notification.Action, answer: String): ExecutionResult {
        val n = TextNormalizer.normalize(answer)
        if (NO.containsMatchIn(n) && n.split(' ').size <= 3) return ExecutionResult(true, "Okey.")
        val body = answer.trim().replace(LEADING_REPLY, "").trim().trim(',', '.', ' ')
        if (body.isEmpty() || YES_ONLY.matches(n)) {
            return ExecutionResult(true, "", followUp = FollowUp("¿Qué le digo?") { text -> sendReply(action, text) })
        }
        return sendReply(action, body)
    }

    private fun sendReply(action: Notification.Action, text: String): ExecutionResult {
        val body = text.trim().replaceFirstChar { it.uppercase() }
        val inputs = action.remoteInputs ?: return ExecutionResult(false, "No puedo responder desde acá.", ErrorKind.EXECUTION_FAILED)
        return runCatching {
            val intent = Intent()
            val results = Bundle().apply { inputs.forEach { putCharSequence(it.resultKey, body) } }
            RemoteInput.addResultsToIntent(inputs, intent, results)
            action.actionIntent.send(context, 0, intent)
            ExecutionResult(true, "Listo, le respondí.")
        }.getOrElse { ExecutionResult(false, "No pude responder.", ErrorKind.EXECUTION_FAILED) }
    }

    private fun send(action: Notification.Action): Boolean = runCatching { action.actionIntent.send(); true }.getOrDefault(false)

    /** Con auriculares o en el auto: leer en voz alta no lo escucha nadie más. */
    private fun listeningPrivately(): Boolean {
        if (bluetoothAudio()) return true
        val outs = runCatching { audio.getDevices(AudioManager.GET_DEVICES_OUTPUTS) }.getOrNull().orEmpty()
        return outs.any {
            it.type in setOf(AudioDeviceInfo.TYPE_WIRED_HEADSET, AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_USB_HEADSET, AudioDeviceInfo.TYPE_BLUETOOTH_A2DP)
        }
    }

    private fun inCall() = audio.mode == AudioManager.MODE_IN_CALL || audio.mode == AudioManager.MODE_IN_COMMUNICATION

    // ------------------------------------------------------------------ Batería y agenda

    private fun onBattery(intent: Intent) {
        val level = intent.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = intent.getIntExtra(BatteryManager.EXTRA_SCALE, 100).coerceAtLeast(1)
        if (level < 0) return
        val percent = level * 100 / scale
        val status = intent.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
        val charging = status == BatteryManager.BATTERY_STATUS_CHARGING || status == BatteryManager.BATTERY_STATUS_FULL
        if (charging) lowWarned = false else fullWarned = false
        val o = options()
        if (!o.enabled || !o.alerts) return
        if (!charging && percent <= LOW_BATTERY && !lowWarned) {
            lowWarned = true
            orchestrator.announce("Te queda $percent % de batería. Conectá el cargador.")
        }
        val hour = LocalTime.now().hour
        if (charging && percent >= 100 && !fullWarned && hour in 8..22) {
            fullWarned = true
            orchestrator.announce("La batería está completa.")
        }
    }

    private fun checkCalendar() {
        val o = options()
        if (!o.enabled || !o.alerts) return
        if (androidx.core.content.ContextCompat.checkSelfPermission(context, android.Manifest.permission.READ_CALENDAR) != android.content.pm.PackageManager.PERMISSION_GRANTED) return
        val now = System.currentTimeMillis()
        CalendarContract.Instances.query(
            context.contentResolver,
            arrayOf(CalendarContract.Instances.EVENT_ID, CalendarContract.Instances.TITLE, CalendarContract.Instances.BEGIN, CalendarContract.Instances.ALL_DAY),
            now + 9 * 60_000, now + 11 * 60_000,
        )?.use { c ->
            while (c.moveToNext()) {
                if (c.getInt(3) == 1) continue
                val begin = c.getLong(2)
                if (begin < now + 9 * 60_000 || begin > now + 11 * 60_000) continue
                val id = "${c.getLong(0)}@$begin"
                if (!announcedEvents.add(id)) continue
                val title = c.getString(1)?.ifBlank { null } ?: "un evento"
                orchestrator.announce("En 10 minutos tenés $title.")
            }
        }
    }

    // ------------------------------------------------------------------ Modo auto

    private var lastCar = 0L

    /**
     * Te subiste al auto (se conectó un equipo de auto o manos libres): hace tu rutina «modo auto»
     * si la creaste; si no, ofrece tu música. Los mensajes nuevos ya se leen solos con el Bluetooth.
     */
    @Suppress("MissingPermission", "DEPRECATION")
    private fun onCarAudio(intent: Intent) {
        val o = options()
        if (!o.enabled || !o.carMode) return
        if (intent.getIntExtra(android.bluetooth.BluetoothProfile.EXTRA_STATE, -1) != android.bluetooth.BluetoothProfile.STATE_CONNECTED) return
        val device = intent.getParcelableExtra<android.bluetooth.BluetoothDevice>(android.bluetooth.BluetoothDevice.EXTRA_DEVICE) ?: return
        val cls = runCatching { device.bluetoothClass?.deviceClass }.getOrNull()
        if (cls != android.bluetooth.BluetoothClass.Device.AUDIO_VIDEO_CAR_AUDIO && cls != android.bluetooth.BluetoothClass.Device.AUDIO_VIDEO_HANDSFREE) return
        val now = System.currentTimeMillis()
        if (now - lastCar < 10 * 60_000) return // reconexiones del mismo viaje
        lastCar = now
        scope.launch {
            delay(4_000) // que termine de conectarse el audio (y arranque la música si el auto la pide sola)
            when {
                hasCarRoutine() -> orchestrator.submitText("modo auto")
                audio.isMusicActive -> Unit
                else -> orchestrator.announce("Listo, conectada al auto.", FollowUp("¿Pongo tu música?") { reply ->
                    val r = TextNormalizer.normalize(reply)
                    if (YES.containsMatchIn(r) || Regex("\\b(pone|ponela|musica)\\b").containsMatchIn(r)) playMusic()
                    else ExecutionResult(true, "Okey, buen viaje.")
                })
            }
        }
    }

    // ------------------------------------------------------------------ Buen día

    private fun onUnlocked() {
        val o = options()
        if (!o.enabled || !o.morning) return
        val today = LocalDate.now().toString()
        if (LocalTime.now().hour !in 5..11 || prefs.getString(KEY_BRIEF, null) == today) return
        prefs.edit().putString(KEY_BRIEF, today).apply()
        scope.launch {
            delay(1_200)
            orchestrator.announce(briefing())
        }
    }

    /** «Buen día. Son las 7:10. Hoy 18 grados y soleado. Hoy tenés 2 eventos… Batería al 80 %.» */
    suspend fun briefing(): String {
        val now = LocalTime.now()
        val greeting = when (now.hour) {
            in 5..11 -> "Buen día."
            in 12..19 -> "Buenas tardes."
            else -> "Buenas noches."
        }
        val parts = mutableListOf(greeting, "Son las ${now.hour}:${now.minute.toString().padStart(2, '0')}.")
        runCatching { weather()?.run("consultar", mapOf("dia" to "hoy")) }.getOrNull()
            ?.takeIf { it is SkillResult.Done }?.message?.let(parts::add)
        if (androidx.core.content.ContextCompat.checkSelfPermission(context, android.Manifest.permission.READ_CALENDAR) == android.content.pm.PackageManager.PERMISSION_GRANTED) {
            runCatching { calendar()?.run("ver", mapOf("dia" to "hoy")) }.getOrNull()
                ?.takeIf { it is SkillResult.Done }?.message?.let(parts::add)
        }
        unreadSummary()?.let(parts::add)
        batteryPercent()?.let { parts += "Batería al $it %." }
        return parts.joinToString(" ")
    }

    private fun unreadSummary(): String? {
        val listener = SaraNotificationListener.instance ?: return null
        val chats = runCatching { listener.activeNotifications }.getOrNull().orEmpty()
            .filter { it.packageName in MESSAGING && it.notification.flags and Notification.FLAG_GROUP_SUMMARY == 0 }
            .mapNotNull { it.notification.extras.getCharSequence(Notification.EXTRA_TITLE)?.toString()?.trim()?.ifBlank { null } }
            .distinct()
        if (chats.isEmpty()) return null
        val names = if (chats.size <= 3) chats.joinToString(", ") else chats.take(3).joinToString(", ") + " y ${chats.size - 3} más"
        return if (chats.size == 1) "Tenés mensajes sin leer de $names." else "Tenés mensajes sin leer de $names."
    }

    private fun batteryPercent(): Int? =
        context.getSystemService(BatteryManager::class.java)?.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)?.takeIf { it in 0..100 }

    companion object {
        private const val TAG = "Proactivo"
        private const val KEY_BRIEF = "resumen_dia"
        private const val LOW_BATTERY = 15
        @Volatile var instance: ProactiveCenter? = null
            private set

        val MESSAGING = setOf(
            "com.whatsapp", "com.whatsapp.w4b", "org.telegram.messenger", "org.thunderdog.challegram",
            "com.google.android.apps.messaging", "com.samsung.android.messaging", "com.android.mms", "com.facebook.orca",
            "com.instagram.android", "org.thoughtcrime.securesms",
        )
        private val ANSWER = Regex("\\b(responder|contestar|atender|answer|aceptar|accept)\\b")
        private val DECLINE = Regex("\\b(rechazar|colgar|decline|reject|ignorar|cortar|corta|colga|rechaza)\\b")
        private val YES = Regex("\\b(si|dale|ok|okey|atende|atendela|contesta|contestala|bueno|claro|obvio)\\b")
        private val NO = Regex("\\b(no|nada|despues|dejalo|deja|ignoralo|ignora|ahora no)\\b")
        private val YES_ONLY = Regex("^(si|dale|ok|okey|bueno|claro|si respondele|respondele|contestale)$")
        private val LEADING_REPLY = Regex("(?i)^\\s*((s[ií]|dale|bueno|ok|okey)[,.]?\\s*)?((decile|respondele|contestale|ponele|escribile|mandale)\\s*)?(que\\s+)?")
        private val SUMMARY = Regex("^\\d+ (mensajes?|chats?)( nuevos?)?.*|.*buscando mensajes nuevos.*|checking for new messages")
    }
}

/** «Buen día» / «resumen del día»: el mismo resumen que te da a la mañana. */
class BriefingSkill(private val center: () -> ProactiveCenter?) : Skill {
    override val id = "resumen"
    override val description = "Resumen del día: hora, clima, agenda, mensajes sin leer y batería."
    override val actions = listOf(SkillAction("dia", "Dice el resumen del día (como el «buen día» de la mañana)."))

    override suspend fun run(action: String, args: Map<String, String>): SkillResult =
        center()?.let { SkillResult.Done(it.briefing()) } ?: SkillResult.Failed("No pude armar el resumen.")
}
