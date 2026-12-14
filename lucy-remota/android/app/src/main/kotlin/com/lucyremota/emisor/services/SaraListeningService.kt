package com.lucyremota.emisor.services

import android.app.ForegroundServiceStartNotAllowedException
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.lifecycle.LifecycleService
import androidx.lifecycle.lifecycleScope
import com.lucyremota.emisor.R
import com.lucyremota.emisor.container
import com.lucyremota.emisor.ui.MainActivity
import com.lucyremota.nucleo.model.AssistantState
import com.lucyremota.nucleo.model.Trigger
import com.lucyremota.nucleo.permissions.ServiceStartPolicy
import com.lucyremota.nucleo.permissions.StartContext
import com.lucyremota.nucleo.permissions.StartDecision
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

object SaraNotifications {
    /** Canal mínimo: la notificación obligatoria del servicio queda plegada y sin ícono arriba. */
    const val CHANNEL_LISTENING = "lucy_listening_min"
    const val CHANNEL_ALERTS = "lucy_alerts"
    const val ID_LISTENING = 1
    const val ID_RESUME = 2
    const val ID_UPDATED = 3

    fun createChannels(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_LISTENING, "Escucha de Lucy", NotificationManager.IMPORTANCE_MIN).apply {
                description = "Indica que Lucy está esperando su nombre."
                setShowBadge(false)
            },
        )
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_ALERTS, "Avisos de Lucy", NotificationManager.IMPORTANCE_DEFAULT).apply {
                description = "Pedidos para reactivar la escucha."
            },
        )
    }

    /** Aviso tras instalar una versión nueva (Android no deja reabrir la app sola desde segundo plano). */
    fun postUpdated(context: Context) {
        val open = PendingIntent.getActivity(
            context, 11, Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val notification = NotificationCompat.Builder(context, CHANNEL_ALERTS)
            .setSmallIcon(R.drawable.ic_stat_sara)
            .setContentTitle("Lucy Remota se actualizó")
            .setContentText("Versión ${com.lucyremota.emisor.BuildConfig.VERSION_NAME} instalada. Tocá para abrir.")
            .setContentIntent(open)
            .setAutoCancel(true)
            .build()
        runCatching { context.getSystemService(NotificationManager::class.java).notify(ID_UPDATED, notification) }
    }

    /** Notificación que permite reactivar la escucha con un toque (excepción oficial de Android). */
    fun postResumeRequest(context: Context, reason: String) {
        val pending = PendingIntent.getForegroundService(
            context, 10,
            Intent(context, SaraListeningService::class.java).setAction(SaraListeningService.ACTION_START_FROM_NOTIFICATION),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val notification = NotificationCompat.Builder(context, CHANNEL_ALERTS)
            .setSmallIcon(R.drawable.ic_stat_sara)
            .setContentTitle("Tocá para activar a Lucy")
            .setContentText(reason)
            .setStyle(NotificationCompat.BigTextStyle().bigText(reason))
            .setContentIntent(pending)
            .setAutoCancel(true)
            .build()
        runCatching { context.getSystemService(NotificationManager::class.java).notify(ID_RESUME, notification) }
    }
}

/**
 * Servicio en primer plano de tipo "microphone" que mantiene la detección de "Lucy" con la
 * pantalla apagada, bloqueada o con otra app abierta. Muestra una notificación persistente
 * mientras el micrófono puede estar en uso y permite detenerlo desde ahí.
 */
class SaraListeningService : LifecycleService() {

    /** Cambios de conexión Bluetooth: se vuelve a evaluar si Sara sigue escuchando (ver [evaluate]). */
    private val conditionsReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) = evaluate()
    }
    private var receiverRegistered = false
    private var watching = false
    @Volatile private var listeningNow: Boolean? = null

    private val audioDevices = object : android.media.AudioDeviceCallback() {
        override fun onAudioDevicesAdded(added: Array<out android.media.AudioDeviceInfo>?) = evaluate()
        override fun onAudioDevicesRemoved(removed: Array<out android.media.AudioDeviceInfo>?) = evaluate()
    }

    private fun bluetoothAudio() = container.micRouter.bluetoothAudioConnected()
    private var lastBluetooth: Boolean? = null

    /**
     * Sara escucha mientras la app está abierta o en Recientes, o mientras sigue conectada a un
     * Bluetooth. Al conectarse a un Bluetooth se quita sola de Recientes; al desconectarlo (o al
     * sacarla de Recientes sin Bluetooth) se apaga del todo hasta que se vuelva a abrir la app.
     */
    private fun evaluate() {
        val c = container
        if (!c.settings.settings.value.wakeWordEnabled) return
        val bluetooth = bluetoothAudio()
        val appOpen = c.appTaskAlive.value
        if (lastBluetooth == false && bluetooth && appOpen) {
            c.logger.d(TAG, "Conectado a un Bluetooth: Lucy se quita de Recientes y sigue escuchando")
            c.appTaskAlive.value = false
            autoRemoved = true
            runCatching { getSystemService(android.app.ActivityManager::class.java).appTasks.forEach { it.finishAndRemoveTask() } }
        }
        // Se desconectó del Bluetooth: se apaga sola aunque la app haya quedado en Recientes.
        if (lastBluetooth == true && !bluetooth) btDropped = true
        if (bluetooth) btDropped = false
        lastBluetooth = bluetooth
        if (bluetooth || (c.appTaskAlive.value && !btDropped)) pendingOff?.let { handler.removeCallbacks(it); pendingOff = null }
        if ((!c.appTaskAlive.value || btDropped) && !bluetooth) {
            // Si está en plena orden o charla, se apaga al terminar.
            if (c.orchestrator.isInteractionActive) return
            // El Bluetooth del auto «parpadea» al conectarse (cambia de perfil): sólo se apaga si
            // sigue sin Bluetooth un rato (antes se apagaba a los 6 s de conectarse al auto).
            if (!confirmedOff) {
                if (pendingOff == null) {
                    val check = Runnable { pendingOff = null; confirmedOff = true; evaluate(); confirmedOff = false }
                    pendingOff = check
                    handler.postDelayed(check, OFF_GRACE_MS)
                }
                return
            }
            if (btDropped) {
                btDropped = false
                c.logger.d(TAG, "Se desconectó el Bluetooth: Lucy se apaga del todo")
                runCatching { getSystemService(android.app.ActivityManager::class.java).appTasks.forEach { it.finishAndRemoveTask() } }
                c.appTaskAlive.value = false
                shutDownCompletely(reason = "Se desconectó el Bluetooth")
                return
            }
            c.logger.d(TAG, "Sin la app abierta ni Bluetooth: Lucy se apaga del todo")
            c.orchestrator.setWakeWordEnabled(false)
            runCatching { androidx.core.app.NotificationManagerCompat.from(this).cancelAll() }
            stopSelfSafely()
            return
        }
        if (listeningNow != true) {
            listeningNow = true
            c.orchestrator.setWakeWordEnabled(true)
        }
    }

    private fun startWatching() {
        if (watching) return
        watching = true
        runCatching { container.proactive.start() }
        registerReceiver(conditionsReceiver, android.content.IntentFilter().apply {
            addAction(android.bluetooth.BluetoothAdapter.ACTION_CONNECTION_STATE_CHANGED)
        })
        receiverRegistered = true
        getSystemService(android.media.AudioManager::class.java).registerAudioDeviceCallback(audioDevices, null)
        // Cambios de ajustes, fin de cada interacción y el horario (cada minuto).
        lifecycleScope.launch { container.appTaskAlive.collect { evaluate() } }
        lifecycleScope.launch { container.orchestrator.state.collect { if (!container.orchestrator.isInteractionActive) evaluate() } }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        super.onStartCommand(intent, flags, startId)
        val c = container
        when (intent?.action) {
            ACTION_STOP -> {
                lifecycleScope.launch { c.settings.update { it.copy(wakeWordEnabled = false) } }
                c.orchestrator.setWakeWordEnabled(false)
                stopSelfSafely()
                return START_NOT_STICKY
            }
            ACTION_ACTIVATE -> {
                if (!enterForeground()) return START_NOT_STICKY
                c.orchestrator.activate(Trigger.NOTIFICATION)
            }
            else -> {
                // intent == null: el sistema relanzó el servicio tras cerrarlo (START_STICKY). En el modo
                // «sólo con la app abierta» no vuelve solo.
                if (intent == null && (!c.settings.settings.value.wakeWordEnabled || (!c.appTaskAlive.value && !bluetoothAudio()))) {
                    stopSelfSafely()
                    return START_NOT_STICKY
                }
                if (!enterForeground()) return START_NOT_STICKY
                getSystemService(NotificationManager::class.java).cancel(SaraNotifications.ID_RESUME)
                listeningNow = null
                startWatching()
                evaluate()
            }
        }
        // Si el sistema o el fabricante mata el proceso, Android vuelve a crear el servicio.
        return START_STICKY
    }

    /** Sacarla de Recientes: si no hay Bluetooth conectado se apaga del todo (ver [evaluate]). */
    override fun onTaskRemoved(rootIntent: Intent?) {
        super.onTaskRemoved(rootIntent)
        // Sólo cuenta si se cerró la app (su pantalla principal). La esfera y el desbloqueo corren en
        // tareas propias que se cierran solas al terminar cada orden: eso NO es cerrar la app (antes
        // eso apagaba todo en plena orden y parecía que «se cerraba sola sin hacer caso»).
        val closedApp = rootIntent?.component?.className?.endsWith(".ui.MainActivity") == true
        if (!closedApp) return
        container.appTaskAlive.value = false
        // La quitó la propia app (Bluetooth del auto): sigue escuchando.
        if (autoRemoved) { autoRemoved = false; evaluate(); return }
        // La cerraste vos (la sacaste de Recientes): se cierra del todo, sin dejar notificaciones.
        shutDownCompletely()
    }

    /** Apaga la escucha, borra todas las notificaciones y termina el proceso. */
    private fun shutDownCompletely(waited: Int = 0, reason: String = "Cerrada desde Recientes") {
        val c = container
        // En plena orden (por ejemplo, abriendo Ajustes de Bluetooth o la música) no se corta: se
        // termina la orden y después se apaga (antes se mataba el proceso a mitad de la orden).
        if (c.orchestrator.isInteractionActive && waited < 60) {
            if (waited == 0) c.logger.d(TAG, "Cerrada desde Recientes en plena orden: me apago al terminarla")
            handler.postDelayed({ shutDownCompletely(waited + 1, reason) }, 1_000)
            return
        }
        c.logger.d(TAG, "$reason: se apaga del todo")
        runCatching { c.orchestrator.setWakeWordEnabled(false) }
        runCatching { c.orchestrator.cancelInteraction() }
        runCatching { ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE) }
        runCatching { androidx.core.app.NotificationManagerCompat.from(this).cancelAll() }
        stopSelf()
        android.os.Handler(android.os.Looper.getMainLooper()).postDelayed({
            runCatching { androidx.core.app.NotificationManagerCompat.from(this).cancelAll() }
            android.os.Process.killProcess(android.os.Process.myPid())
        }, 400)
    }

    /** La app se sacó sola de Recientes (al conectarse al Bluetooth): no es un cierre. */
    @Volatile private var autoRemoved = false

    /** Estaba conectada a un Bluetooth y se desconectó: se apaga aunque la app siga en Recientes. */
    private var btDropped = false

    private val handler = android.os.Handler(android.os.Looper.getMainLooper())
    private var pendingOff: Runnable? = null
    private var confirmedOff = false

    private var observing = false

    private fun enterForeground(): Boolean {
        val notification = buildNotification(container.orchestrator.state.value)
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                ServiceCompat.startForeground(this, SaraNotifications.ID_LISTENING, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE)
            } else {
                startForeground(SaraNotifications.ID_LISTENING, notification)
            }
        } catch (e: Exception) {
            // Android 12+: ForegroundServiceStartNotAllowedException; Android 14+: SecurityException
            // si el permiso de micrófono no está vigente en este contexto.
            val notAllowed = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && e is ForegroundServiceStartNotAllowedException
            container.logger.w(TAG, "No se pudo iniciar en primer plano (${if (notAllowed) "segundo plano" else "permiso"})", e)
            SaraNotifications.postResumeRequest(this, "Android no permitió activar el micrófono en segundo plano.")
            _running.value = false
            stopSelf()
            return false
        }
        _running.value = true
        if (!observing) {
            observing = true
            lifecycleScope.launch {
                container.orchestrator.state
                    .map { statusText(it) }
                    .distinctUntilChanged()
                    .collect {
                        runCatching {
                            getSystemService(NotificationManager::class.java)
                                .notify(SaraNotifications.ID_LISTENING, buildNotification(container.orchestrator.state.value))
                        }
                    }
            }
        }
        return true
    }

    private fun buildNotification(state: AssistantState): Notification {
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val stop = PendingIntent.getService(
            this, 1, Intent(this, SaraListeningService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val talk = PendingIntent.getService(
            this, 2, Intent(this, SaraListeningService::class.java).setAction(ACTION_ACTIVATE),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return NotificationCompat.Builder(this, SaraNotifications.CHANNEL_LISTENING)
            .setSmallIcon(R.drawable.ic_stat_sara)
            .setContentTitle("Lucy Remota")
            .setContentText(statusText(state))
            .setContentIntent(open)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .addAction(0, "Hablar", talk)
            .addAction(0, "Detener", stop)
            .build()
    }

    private fun statusText(state: AssistantState) = when (state) {
        AssistantState.Inactive -> "En pausa · tocá «Hablar» o usá el botón de asistente"
        AssistantState.WaitingForWakeWord -> if (bluetoothAudio() && !container.appTaskAlive.value) "Esperando tu llamado · se apaga al desconectar el Bluetooth"
        else "Esperando tu llamado · se apaga al sacarla de Recientes"
        is AssistantState.Listening -> "Escuchando tu orden…"
        is AssistantState.Processing -> "Procesando…"
        is AssistantState.Executing -> "Ejecutando…"
        is AssistantState.Speaking -> "Hablando…"
        is AssistantState.Error -> "Atención: ${state.error.message}"
    }

    private fun stopSelfSafely() {
        _running.value = false
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    override fun onDestroy() {
        pendingOff?.let { handler.removeCallbacks(it) }
        runCatching { container.proactive.stop() }
        if (receiverRegistered) runCatching { unregisterReceiver(conditionsReceiver) }
        runCatching { getSystemService(android.media.AudioManager::class.java).unregisterAudioDeviceCallback(audioDevices) }
        _running.value = false
        container.orchestrator.setWakeWordEnabled(false)
        super.onDestroy()
    }

    companion object {
        private const val TAG = "ListeningService"
        private const val OFF_GRACE_MS = 30_000L
        const val ACTION_START = "com.lucyremota.emisor.START"
        const val ACTION_START_FROM_NOTIFICATION = "com.lucyremota.emisor.START_FROM_NOTIFICATION"
        const val ACTION_STOP = "com.lucyremota.emisor.STOP"
        const val ACTION_ACTIVATE = "com.lucyremota.emisor.ACTIVATE"

        private val _running = MutableStateFlow(false)
        val running: StateFlow<Boolean> = _running.asStateFlow()

        /** Inicia la detección respetando las reglas de cada versión de Android. */
        fun start(context: Context, from: StartContext): StartDecision {
            val decision = ServiceStartPolicy.decide(Build.VERSION.SDK_INT, from, context.container.microphone.hasPermission())
            when (decision) {
                StartDecision.StartNow -> runCatching {
                    context.startForegroundService(Intent(context, SaraListeningService::class.java).setAction(ACTION_START))
                }.onFailure {
                    context.container.logger.w(TAG, "startForegroundService rechazado", it)
                    SaraNotifications.postResumeRequest(context, "Android no permitió activar la escucha automáticamente.")
                }
                is StartDecision.AskUserViaNotification -> SaraNotifications.postResumeRequest(context, decision.reason)
                is StartDecision.NotAllowed -> context.container.logger.w(TAG, decision.reason)
            }
            return decision
        }

        fun stop(context: Context) {
            context.container.orchestrator.setWakeWordEnabled(false)
            context.stopService(Intent(context, SaraListeningService::class.java))
        }
    }
}

/** Tras actualizar la app avisa con una notificación. La escucha no arranca sola: sólo al abrir la app. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED && intent.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        val pending = goAsync()
        val c = context.container
        c.scope.launch {
            try {
                // Al actualizar, Xiaomi/POCO apaga la Accesibilidad: con acceso total se vuelve a prender.
                com.lucyremota.emisor.permissions.SystemAccess.heal(context).takeIf { it.isNotEmpty() }?.let {
                    c.logger.d("Permisos", "Volví a prender: ${it.joinToString()}")
                }
                // Sin notificaciones con la app cerrada (tampoco la de «se actualizó»).
            } finally {
                pending.finish()
            }
        }
    }
}
