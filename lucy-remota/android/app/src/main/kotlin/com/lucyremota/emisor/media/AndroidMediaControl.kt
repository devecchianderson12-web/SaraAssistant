package com.lucyremota.emisor.media

import android.app.SearchManager
import android.content.ComponentName
import com.lucyremota.emisor.apps.ActivityStarter
import com.lucyremota.emisor.apps.AndroidAppLauncher
import com.lucyremota.emisor.apps.StartOutcome
import android.content.Context
import android.content.Intent
import android.media.AudioManager
import android.media.session.MediaController
import android.media.session.MediaSessionManager
import android.media.session.PlaybackState
import android.os.Bundle
import android.os.SystemClock
import android.provider.MediaStore
import android.service.notification.NotificationListenerService
import android.view.KeyEvent
import androidx.core.app.NotificationManagerCompat
import com.lucyremota.nucleo.apps.InstalledApp
import com.lucyremota.nucleo.apps.MusicUsage
import com.lucyremota.nucleo.execution.MediaAction
import com.lucyremota.nucleo.execution.MediaActionResult
import com.lucyremota.nucleo.execution.MediaControl
import com.lucyremota.nucleo.util.SaraLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext

/**
 * Servicio vacío que sólo existe para que el usuario pueda otorgar "Acceso a notificaciones":
 * es el mecanismo oficial que habilita [MediaSessionManager.getActiveSessions] para leer y
 * controlar las sesiones multimedia de otras apps. Sara no lee ni guarda notificaciones.
 */
class SaraNotificationListener : NotificationListenerService() {
    override fun onListenerDisconnected() {
        if (instance === this) instance = null
    }

    companion object {
        /** Para leer el resumen de notificaciones cuando el usuario lo pide. */
        @Volatile var instance: SaraNotificationListener? = null
            private set
    }

    override fun onNotificationPosted(sbn: android.service.notification.StatusBarNotification?) {
        sbn ?: return
        runCatching { com.lucyremota.emisor.proactive.ProactiveCenter.instance?.onPosted(sbn) }
    }

    override fun onListenerConnected() {
        instance = this
        // Recién concedido el acceso: empezar a aprender qué app de música se usa más.
        com.lucyremota.emisor.SaraApp.containerOrNull(applicationContext)?.musicUsage?.start()
    }
}

/**
 * Control de reproducción mediante MediaSession/MediaController.
 * Con acceso a notificaciones: elige la sesión activa, verifica las acciones admitidas y confirma
 * el cambio de estado. Sin acceso: envía teclas multimedia al reproductor más reciente sin poder
 * verificar el resultado (y lo informa).
 */
class AndroidMediaControl(
    private val context: Context,
    private val starter: ActivityStarter,
    private val apps: AndroidAppLauncher,
    private val usage: MusicUsageTracker,
    private val logger: SaraLogger,
) : MediaControl {
    private val audioManager = context.getSystemService(AudioManager::class.java)
    private val sessionManager = context.getSystemService(MediaSessionManager::class.java)

    fun hasNotificationAccess(): Boolean =
        NotificationManagerCompat.getEnabledListenerPackages(context).contains(context.packageName)

    override suspend fun perform(action: MediaAction, query: String?, app: String?): MediaActionResult {
        if ((action == MediaAction.PLAY || action == MediaAction.RESUME) && (query != null || app != null)) {
            return playSearch(query, app)
        }
        return performOnSessions(action)
    }

    /**
     * App de música habitual: la que más reprodujo en los últimos días; si todavía no hay datos,
     * la última que tuvo sesión multimedia o, si no, una app de música conocida instalada.
     */
    suspend fun preferredMusicApp(): InstalledApp? {
        val installed = apps.installedApps().associateBy { it.id }
        usage.favorite { it in installed }?.let { return installed[it] }
        val recent = withContext(Dispatchers.Main) { activeControllers()?.map { it.packageName } }.orEmpty()
        recent.firstNotNullOfOrNull { installed[it] }?.let { return it }
        return MusicUsage.KNOWN_MUSIC_APPS.firstNotNullOfOrNull { installed[it] }
    }

    /**
     * «Poné X», «poné X en Spotify». Siempre en la app del usuario: la pedida en la orden o, si no, la
     * elegida («a partir de ahora usá BitChord») o la que más usa. Nunca se cambia sola por otra.
     * Cómo se busca adentro, de lo más directo a lo más lento:
     * 1) la sesión multimedia de la app (funciona en segundo plano),
     * 2) la búsqueda de Android que algunas apps ponen solas,
     * 3) como lo harías vos: abre la app, toca la lupa, escribe y toca el resultado (accesibilidad).
     */
    override suspend fun play(query: String?, app: String?, preferred: String?): MediaActionResult = when {
        query != null -> playSearch(query, app ?: preferred)
        else -> perform(MediaAction.PLAY, null, app ?: preferred)
    }

    /**
     * Lo que se manda a buscar: «new division de linkin park» -> «new division linkin park» (el «de»
     * entre canción y artista confunde a los buscadores de música).
     */
    private fun searchText(query: String): String {
        val i = query.lastIndexOf(" de ")
        if (i <= 0) return query
        val artist = query.substring(i + 4).trim()
        return if (artist.isNotEmpty() && artist.split(' ').size <= 4) query.substring(0, i).trim() + " " + artist else query
    }

    private suspend fun playSearch(rawQuery: String?, appName: String?): MediaActionResult {
        val query = rawQuery?.let(::searchText)
        val playingApp = if (appName == null) {
            withContext(Dispatchers.Main) { activeControllers()?.firstOrNull { it.isPlaying() }?.packageName }
        } else null
        val target = when {
            appName != null -> apps.find(appName) ?: return MediaActionResult.Failed("No encontré la app $appName.")
            playingApp != null -> apps.installedApps().firstOrNull { it.id == playingApp }
            else -> preferredMusicApp()
        }
        logger.d(TAG, "Buscar «$query» en ${target?.label ?: "cualquier app"}")
        val label = target?.label ?: appName
        val before = playingSnapshot()
        // 1) Sesión multimedia.
        val result = withContext(Dispatchers.Main) {
            val session = activeControllers()?.firstOrNull { target == null || it.packageName == target.id }
            if (session != null && query != null && session.playbackState?.let { it.actions and PlaybackState.ACTION_PLAY_FROM_SEARCH != 0L } == true) {
                val was = session.metadata?.description?.title
                session.transportControls.playFromSearch(query, Bundle())
                val r = confirm(session, appName(session), tries = 24) { it.isPlaying() && it.metadata?.description?.title != was }
                if (r is MediaActionResult.Done) return@withContext r.also { logger.d(TAG, "Sonando por la sesión de ${appName(session)}") }
                logger.d(TAG, "La sesión de ${appName(session)} no puso «$query»")
                return@withContext null
            }
            if (session != null && query == null) {
                session.transportControls.play()
                return@withContext confirm(session, appName(session)) { it.isPlaying() }
            }
            null
        }
        if (result != null) return result
        val pm = context.packageManager
        // 2) Búsqueda de Android (la app pone la canción sola).
        val playIntent = query?.let {
            Intent(MediaStore.INTENT_ACTION_MEDIA_PLAY_FROM_SEARCH).putExtra(SearchManager.QUERY, it)
                .putExtra(MediaStore.EXTRA_MEDIA_FOCUS, "vnd.android.cursor.item/*")
                .also { i -> target?.let { t -> i.setPackage(t.id) } }
                .takeIf { i -> i.resolveActivity(pm) != null }
        }
        if (playIntent != null) {
            logger.d(TAG, "Le pido a ${label ?: "Android"} que la busque y la ponga")
            when (withContext(Dispatchers.Main) { starter.start(playIntent, label ?: "la música") }) {
                is StartOutcome.Started -> {
                    val r = waitForMusic(label, before, seconds = 7)
                    if (r is MediaActionResult.Done || query == null || target == null) return r
                }
                StartOutcome.NeedsTap -> return MediaActionResult.NeedsTap(label)
                is StartOutcome.Failed -> Unit
            }
        }
        if (target == null) return MediaActionResult.NoMediaApp
        if (query == null) {
            val launch = pm.getLaunchIntentForPackage(target.id) ?: return MediaActionResult.NoMediaApp
            return when (withContext(Dispatchers.Main) { starter.start(launch, target.label) }) {
                is StartOutcome.Started -> waitForMusic(target.label, before, pressPlayPkg = target.id)
                StartOutcome.NeedsTap -> MediaActionResult.NeedsTap(target.label)
                is StartOutcome.Failed -> MediaActionResult.Failed("No pude abrir ${target.label}.")
            }
        }
        // 3) Como una persona: abrir la app, buscar y tocar el resultado.
        return searchInsideApp(target, query, before)
    }

    /** Abre la app, busca [query] con la accesibilidad (lupa, escribir, tocar el resultado) y verifica que suene. */
    private suspend fun searchInsideApp(target: InstalledApp, query: String, before: Map<String, String?>): MediaActionResult {
        val launch = context.packageManager.getLaunchIntentForPackage(target.id) ?: return MediaActionResult.Failed("No pude abrir ${target.label}.")
        logger.d(TAG, "${target.label} no deja buscar desde afuera: la abro y busco «$query» adentro")
        when (withContext(Dispatchers.Main) { starter.start(launch, target.label) }) {
            is StartOutcome.Started -> Unit
            StartOutcome.NeedsTap -> return MediaActionResult.NeedsTap(target.label)
            is StartOutcome.Failed -> return MediaActionResult.Failed("No pude abrir ${target.label}.")
        }
        return when (com.lucyremota.emisor.apps.SaraAccessibilityService.searchAndPlay(context, target.id, query)) {
            null -> MediaActionResult.Failed("Para buscar adentro de ${target.label} necesito la Accesibilidad activada.").also {
                logger.d(TAG, "Sin accesibilidad: no puedo buscar dentro de ${target.label}")
            }
            false -> MediaActionResult.Failed("Abrí ${target.label} pero no encontré «$query» adentro.")
            true -> waitForMusic(target.label, before, seconds = 8)
        }
    }

    /** Qué suena ahora (app -> título): lo que ya sonaba no cuenta como «puse lo pedido». */
    private suspend fun playingSnapshot(): Map<String, String?> = withContext(Dispatchers.Main) {
        activeControllers()?.filter { it.isPlaying() }?.associate { it.packageName to it.metadata?.description?.title?.toString() }
    }.orEmpty()

    /**
     * Espera a que suene algo NUEVO (otra app u otro tema que lo que sonaba en [before]). Con
     * [pressPlayPkg] (sólo «poné música», sin canción) le da «play» a esa app si no arranca sola.
     * Devuelve «no confirmado» si no sonó nada, para no decir «listo» en falso.
     */
    private suspend fun waitForMusic(label: String?, before: Map<String, String?>, seconds: Int = 10, pressPlayPkg: String? = null): MediaActionResult {
        fun isNew(c: MediaController) = c.isPlaying() &&
            (c.packageName !in before || before[c.packageName] != c.metadata?.description?.title?.toString())
        repeat(seconds * 5) { i ->
            delay(200)
            withContext(Dispatchers.Main) { activeControllers()?.firstOrNull(::isNew) }?.let {
                logger.d(TAG, "Sonando en ${appName(it)}: ${it.metadata?.description?.title ?: "?"}")
                return MediaActionResult.Done(appName(it) ?: label)
            }
            if (pressPlayPkg != null && i == 15) {
                withContext(Dispatchers.Main) {
                    activeControllers()?.firstOrNull { it.packageName == pressPlayPkg }?.transportControls?.play() ?: dispatchKey(KeyEvent.KEYCODE_MEDIA_PLAY)
                }
            }
        }
        if (before.isEmpty() && audioManager.isMusicActive) return MediaActionResult.Done(label).also { logger.d(TAG, "Suena algo (sin sesión para confirmar qué)") }
        logger.d(TAG, "${label ?: "La app"} no empezó a sonar lo pedido")
        return MediaActionResult.NotConfirmed(label)
    }

    private suspend fun performOnSessions(action: MediaAction): MediaActionResult = withContext(Dispatchers.Main) {
        val controllers = activeControllers()
        if (controllers == null) {
            return@withContext performWithoutAccess(action)
        }
        // Si la app se pausó sola cuando Sara empezó a escuchar, sigue contando como «la que suena».
        val playing = controllers.firstOrNull { it.isPlaying() }
            ?: usage.recentlyPlaying()?.let { pkg -> controllers.firstOrNull { it.packageName == pkg } }
        val target = playing ?: controllers.firstOrNull()

        when (action) {
            MediaAction.PLAY, MediaAction.RESUME -> {
                if (target == null) return@withContext startFromNothing()
                val app = appName(target)
                if (target.isPlaying()) return@withContext MediaActionResult.Done(app)
                if (!target.supports(PlaybackState.ACTION_PLAY) && !target.supports(PlaybackState.ACTION_PLAY_PAUSE)) {
                    return@withContext MediaActionResult.Unsupported(app)
                }
                target.transportControls.play()
                confirm(target, app) { it.isPlaying() }
            }
            MediaAction.PAUSE -> {
                val session = playing ?: return@withContext MediaActionResult.NothingPlaying
                val app = appName(session)
                if (!session.supports(PlaybackState.ACTION_PAUSE) && !session.supports(PlaybackState.ACTION_PLAY_PAUSE)) {
                    return@withContext MediaActionResult.Unsupported(app)
                }
                session.transportControls.pause()
                confirm(session, app) { !it.isPlaying() }
            }
            MediaAction.STOP -> {
                val session = playing ?: return@withContext MediaActionResult.NothingPlaying
                val app = appName(session)
                when {
                    session.supports(PlaybackState.ACTION_STOP) -> {
                        session.transportControls.stop()
                        confirm(session, app) { !it.isPlaying() }
                    }
                    session.supports(PlaybackState.ACTION_PAUSE) -> {
                        session.transportControls.pause()
                        if (confirm(session, app) { !it.isPlaying() } is MediaActionResult.Done) MediaActionResult.PausedInstead(app)
                        else MediaActionResult.NotConfirmed(app)
                    }
                    else -> MediaActionResult.Unsupported(app)
                }
            }
            MediaAction.NEXT, MediaAction.PREVIOUS -> {
                val session = target ?: return@withContext MediaActionResult.NothingPlaying
                val app = appName(session)
                val flag = if (action == MediaAction.NEXT) PlaybackState.ACTION_SKIP_TO_NEXT else PlaybackState.ACTION_SKIP_TO_PREVIOUS
                if (!session.supports(flag)) return@withContext MediaActionResult.Unsupported(app)
                val before = session.metadata?.description?.mediaId ?: session.metadata?.description?.title
                if (action == MediaAction.NEXT) session.transportControls.skipToNext() else session.transportControls.skipToPrevious()
                confirm(session, app) {
                    val now = it.metadata?.description?.mediaId ?: it.metadata?.description?.title
                    now != before || it.playbackState?.state in SKIPPING_STATES
                }
            }
        }
    }

    override suspend fun nowPlaying(): com.lucyremota.nucleo.execution.NowPlayingInfo? {
        val controllers = activeControllers() ?: return null
        val withSong = controllers.filter { it.packageName != context.packageName && !it.metadata?.getString(android.media.MediaMetadata.METADATA_KEY_TITLE).isNullOrBlank() }
        // Al hablarle a Sara la música se pausa sola: cuenta como sonando lo que sonaba hace un momento.
        val recent = usage.recentlyPlaying()
        fun playing(x: MediaController) = x.playbackState?.state in PLAYING_STATES || x.packageName == recent
        val c = withSong.firstOrNull { playing(it) } ?: withSong.firstOrNull()
            ?: return com.lucyremota.nucleo.execution.NowPlayingInfo(null, null, null, false)
        val m = c.metadata!!
        val artist = m.getString(android.media.MediaMetadata.METADATA_KEY_ARTIST)
            ?: m.getString(android.media.MediaMetadata.METADATA_KEY_ALBUM_ARTIST)
            ?: m.getString(android.media.MediaMetadata.METADATA_KEY_AUTHOR)
        return com.lucyremota.nucleo.execution.NowPlayingInfo(
            m.getString(android.media.MediaMetadata.METADATA_KEY_TITLE), artist, appName(c), playing(c),
        )
    }

    private fun activeControllers(): List<MediaController>? {
        if (!hasNotificationAccess()) return null
        return try {
            sessionManager.getActiveSessions(ComponentName(context, SaraNotificationListener::class.java))
        } catch (e: SecurityException) {
            logger.w(TAG, "Sin acceso a sesiones multimedia", e)
            null
        }
    }

    /**
     * No hay ningún reproductor abierto: le pide a la app habitual que ponga música (o la abre).
     * Como último recurso, la tecla «play» al último reproductor.
     */
    private suspend fun startFromNothing(): MediaActionResult {
        // Con la pantalla bloqueada no se puede abrir una app: «play» al último reproductor (lo hace
        // el sistema, funciona bloqueado) y sólo si no arranca se abre la app.
        val locked = context.getSystemService(android.app.KeyguardManager::class.java)?.isKeyguardLocked == true
        if (locked) {
            dispatchKey(KeyEvent.KEYCODE_MEDIA_PLAY)
            repeat(14) {
                delay(150)
                activeControllers()?.firstOrNull { it.isPlaying() }?.let { return MediaActionResult.Done(appName(it)) }
            }
            logger.d(TAG, "Bloqueado: «play» no arrancó la música; abro la app")
        }
        val preferred = preferredMusicApp()
        if (preferred != null) {
            val pm = context.packageManager
            val intent = Intent(MediaStore.INTENT_ACTION_MEDIA_PLAY_FROM_SEARCH)
                .putExtra(SearchManager.QUERY, "").setPackage(preferred.id)
                .takeIf { it.resolveActivity(pm) != null }
                ?: pm.getLaunchIntentForPackage(preferred.id)
            if (intent != null) {
                val before = playingSnapshot()
                when (starter.start(intent, preferred.label)) {
                    is StartOutcome.Started -> {
                        val r = waitForMusic(preferred.label, before, pressPlayPkg = preferred.id)
                        if (r is MediaActionResult.Done) return r
                        // La app se abrió pero no puso nada: lo que más escuchás, en la MISMA app.
                        val artist = usage.topArtist() ?: return r
                        logger.d(TAG, "${preferred.label} no arrancó sola; busco «$artist» adentro")
                        return searchInsideApp(preferred, artist, before)
                    }
                    StartOutcome.NeedsTap -> return MediaActionResult.NeedsTap(preferred.label)
                    is StartOutcome.Failed -> return MediaActionResult.Failed("No pude abrir ${preferred.label}.")
                }
            }
        }
        dispatchKey(KeyEvent.KEYCODE_MEDIA_PLAY)
        repeat(10) {
            delay(150)
            activeControllers()?.firstOrNull { it.isPlaying() }?.let { return MediaActionResult.Done(appName(it)) }
        }
        if (openMusicApp()) return MediaActionResult.Done(null)
        return MediaActionResult.NoMediaApp
    }

    private fun performWithoutAccess(action: MediaAction): MediaActionResult {
                val key = when (action) {
            MediaAction.PLAY, MediaAction.RESUME -> KeyEvent.KEYCODE_MEDIA_PLAY
            MediaAction.PAUSE -> KeyEvent.KEYCODE_MEDIA_PAUSE
            MediaAction.STOP -> KeyEvent.KEYCODE_MEDIA_STOP
            MediaAction.NEXT -> KeyEvent.KEYCODE_MEDIA_NEXT
            MediaAction.PREVIOUS -> KeyEvent.KEYCODE_MEDIA_PREVIOUS
        }
        if (action != MediaAction.PLAY && action != MediaAction.RESUME && !audioManager.isMusicActive) {
            return MediaActionResult.NothingPlaying
        }
        dispatchKey(key)
        return MediaActionResult.SentWithoutVerification
    }

    private fun dispatchKey(code: Int) {
        val time = SystemClock.uptimeMillis()
        audioManager.dispatchMediaKeyEvent(KeyEvent(time, time, KeyEvent.ACTION_DOWN, code, 0))
        audioManager.dispatchMediaKeyEvent(KeyEvent(time, time, KeyEvent.ACTION_UP, code, 0))
    }

    /** Abre la app de música predeterminada si Android lo permite en este momento. */
    private fun openMusicApp(): Boolean {
        if (!starter.canStartDirectly()) return false
        val intent = Intent.makeMainSelectorActivity(Intent.ACTION_MAIN, Intent.CATEGORY_APP_MUSIC)
        return starter.start(intent, "la música") is StartOutcome.Started
    }

    private suspend fun confirm(controller: MediaController, app: String?, tries: Int = 12, condition: (MediaController) -> Boolean): MediaActionResult {
        repeat(tries) {
            delay(125)
            if (condition(controller)) return MediaActionResult.Done(app)
        }
        return MediaActionResult.NotConfirmed(app)
    }

    private fun MediaController.isPlaying() = playbackState?.state in PLAYING_STATES

    /** Si la app no informa acciones (estado nulo) se intenta igual. */
    private fun MediaController.supports(flag: Long): Boolean {
        val state = playbackState ?: return true
        return state.actions and flag != 0L
    }

    private fun appName(controller: MediaController): String? = runCatching {
        val info = context.packageManager.getApplicationInfo(controller.packageName, 0)
        context.packageManager.getApplicationLabel(info).toString()
    }.getOrNull()

    private companion object {
        const val TAG = "Media"
        val PLAYING_STATES = setOf(PlaybackState.STATE_PLAYING, PlaybackState.STATE_BUFFERING, PlaybackState.STATE_CONNECTING)
        val SKIPPING_STATES = setOf(PlaybackState.STATE_SKIPPING_TO_NEXT, PlaybackState.STATE_SKIPPING_TO_PREVIOUS, PlaybackState.STATE_BUFFERING)
    }
}
