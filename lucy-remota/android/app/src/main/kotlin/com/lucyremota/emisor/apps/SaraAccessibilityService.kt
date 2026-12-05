package com.lucyremota.emisor.apps

import android.accessibilityservice.AccessibilityService
import android.app.KeyguardManager
import android.content.Context
import android.provider.Settings
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import com.lucyremota.emisor.SaraApp
import com.lucyremota.nucleo.execution.CloseAppsResult
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import kotlin.coroutines.resume

/** Lectura de un chat: mensajes de arriba a abajo; [fromMe] = lo mandó el usuario. */
data class ChatLine(val fromMe: Boolean, val sender: String?, val text: String)

sealed interface ChatReadResult {
    data class Read(val chat: String, val lines: List<ChatLine>) : ChatReadResult
    data object ChatNotFound : ChatReadResult
    data class Failed(val message: String) : ChatReadResult
}

sealed interface ChatSendResult {
    data object Sent : ChatSendResult
    data object ChatNotFound : ChatSendResult
    data class Failed(val message: String) : ChatSendResult
}

/**
 * Android no deja que una app cierre a otras. La única forma es la misma que haría el usuario:
 * abrir «Recientes» y tocar «Cerrar todo». Este servicio de accesibilidad sólo hace eso cuando se
 * lo piden por voz; no lee ni guarda lo que hay en pantalla.
 */
class SaraAccessibilityService : AccessibilityService() {

    override fun onServiceConnected() {
        instance = this
        log("Accesibilidad conectada")
    }

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    override fun onUnbind(intent: android.content.Intent?): Boolean {
        if (instance === this) instance = null
        return super.onUnbind(intent)
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit
    override fun onInterrupt() = Unit

    private suspend fun clearRecents(): CloseAppsResult = withContext(Dispatchers.Main) {
        if (getSystemService(KeyguardManager::class.java)?.isKeyguardLocked == true) return@withContext CloseAppsResult.DeviceLocked
        if (!performGlobalAction(GLOBAL_ACTION_RECENTS)) return@withContext CloseAppsResult.Failed("no se abrió Recientes")
        // Recientes tarda en dibujarse; se busca el botón varias veces.
        repeat(12) { attempt ->
            delay(if (attempt == 0) 600 else 250)
            val button = findClearAll()
            if (button != null) {
                val clicked = button.clickableSelfOrParent()?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true
                if (clicked) {
                    delay(400)
                    // Algunos teléfonos se quedan en Recientes vacío: volver al inicio.
                    performGlobalAction(GLOBAL_ACTION_HOME)
                    return@withContext CloseAppsResult.Closed
                }
            }
        }
        log("No encontré «Cerrar todo». En pantalla: ${visibleLabels().take(40)}")
        performGlobalAction(GLOBAL_ACTION_HOME)
        CloseAppsResult.Failed("no encontré el botón para cerrar todo")
    }

    // ---------------------------------------------------------------- WhatsApp
    // Se usan búsquedas puntuales (por id o texto): recorrer toda la pantalla nodo por nodo es lento.

    private fun appRoots(pkg: String): List<AccessibilityNodeInfo> =
        (windows.mapNotNull { it.root } + listOfNotNull(rootInActiveWindow))
            .filter { it.packageName == pkg }.distinctBy { it.windowId }

    private fun byId(pkg: String, id: String): List<AccessibilityNodeInfo> =
        appRoots(pkg).flatMap { it.findAccessibilityNodeInfosByViewId("$pkg:id/$id").orEmpty() }

    private fun byText(pkg: String, text: String): List<AccessibilityNodeInfo> =
        appRoots(pkg).flatMap { it.findAccessibilityNodeInfosByText(text).orEmpty() }

    /** Sólo para el diagnóstico cuando algo falla. */
    private fun pkgNodes(pkg: String): List<AccessibilityNodeInfo> = appRoots(pkg).flatMap { it.descendants() }

    /** Espera el chat de WhatsApp y toca «Enviar». */
    private suspend fun tapSend(pkg: String): Boolean = withContext(Dispatchers.Main) {
        repeat(25) { attempt ->
            delay(if (attempt == 0) 600 else 250)
            val send = byId(pkg, "send").firstOrNull() ?: byText(pkg, "Enviar").firstOrNull { it.isVisibleToUser }
            if (send != null && tap(send)) {
                log("Mensaje enviado")
                return@withContext true
            }
        }
        log("No encontré el botón «Enviar» de WhatsApp")
        false
    }

    private fun AccessibilityNodeInfo.click(): Boolean =
        clickableSelfOrParent()?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true

    private fun AccessibilityNodeInfo.type(text: String): Boolean {
        val args = android.os.Bundle().apply {
            putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, text)
        }
        performAction(AccessibilityNodeInfo.ACTION_FOCUS)
        return performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
    }

    /**
     * Chats que no están en contactos (grupos, «Notas»…): igual que lo haría el usuario, abre el chat
     * (de la lista, de «Archivados» o buscándolo), escribe el mensaje y toca «Enviar».
     */
    private suspend fun sendBySearch(pkg: String, chat: String, message: String): ChatSendResult = withContext(Dispatchers.Main) {
        if (!reachChatList(pkg)) {
            log("WhatsApp no mostró la lista de chats. En pantalla: ${screenSummary(pkg)}")
            return@withContext ChatSendResult.Failed("WhatsApp no respondió")
        }
        val opened = openFromList(pkg, chat) || openFromArchived(pkg, chat) || openFromSearch(pkg, chat)
        if (!opened) {
            log("No encontré «$chat». En pantalla: ${screenSummary(pkg)}")
            rememberSimilar(pkg, chat)
            performGlobalAction(GLOBAL_ACTION_BACK)
            return@withContext ChatSendResult.ChatNotFound
        }
        repeat(15) {
            delay(300)
            val entry = byId(pkg, "entry").firstOrNull() ?: return@repeat
            if (!entry.type(message)) return@repeat
            delay(250)
            val send = byId(pkg, "send").firstOrNull() ?: byText(pkg, "Enviar").firstOrNull { it.isVisibleToUser } ?: return@repeat
            if (tap(send)) {
                log("Mensaje enviado a «$chat»")
                return@withContext ChatSendResult.Sent
            }
        }
        ChatSendResult.Failed("No pude escribir en el chat").also { log("${it.message}. En pantalla: ${screenSummary(pkg)}") }
    }

    /** Abre [chat] (lista, archivados o búsqueda) y junta los últimos mensajes visibles. */
    private suspend fun readChatNow(pkg: String, chat: String): ChatReadResult = withContext(Dispatchers.Main) {
        if (!reachChatList(pkg)) {
            log("WhatsApp no mostró la lista de chats. En pantalla: ${screenSummary(pkg)}")
            return@withContext ChatReadResult.Failed("WhatsApp no respondió")
        }
        val opened = openFromList(pkg, chat) || openFromArchived(pkg, chat) || openFromSearch(pkg, chat)
        if (!opened) {
            log("No encontré «$chat». En pantalla: ${screenSummary(pkg)}")
            rememberSimilar(pkg, chat)
            performGlobalAction(GLOBAL_ACTION_BACK)
            return@withContext ChatReadResult.ChatNotFound
        }
        val title = byId(pkg, "conversation_contact_name").firstOrNull()?.text?.toString() ?: chat
        val width = resources.displayMetrics.widthPixels
        repeat(12) {
            delay(300)
            val nodes = byId(pkg, "message_text").filter { !it.text.isNullOrBlank() && it.isVisibleToUser }
            if (nodes.isEmpty()) return@repeat
            val lines = nodes.map { n ->
                val b = android.graphics.Rect().also(n::getBoundsInScreen)
                // Los mensajes propios van a la derecha (globo verde): les sobra lugar a la izquierda.
                val mine = b.left > width - b.right
                ChatLine(mine, senderOf(pkg, n), n.text.toString().trim())
            }
            log("Leí ${lines.size} mensajes de «$title»")
            return@withContext ChatReadResult.Read(title, lines)
        }
        log("El chat «$title» no mostró mensajes. En pantalla: ${screenSummary(pkg)}")
        ChatReadResult.Read(title, emptyList())
    }

    /** En grupos, el nombre de quien escribió (está en el mismo globo que el texto). */
    private fun senderOf(pkg: String, message: AccessibilityNodeInfo): String? {
        var node: AccessibilityNodeInfo? = message.parent
        repeat(4) {
            val n = node ?: return null
            n.findAccessibilityNodeInfosByViewId("$pkg:id/name_in_group_tv").orEmpty().firstOrNull()?.text?.let { return it.toString() }
            n.findAccessibilityNodeInfosByViewId("$pkg:id/name_in_group").orEmpty().firstOrNull()?.text?.let { return it.toString() }
            node = n.parent
        }
        return null
    }

    // ---------------------------------------------------------------- Ajustes del sistema
    // Android no deja que una app prenda el Bluetooth/Wi-Fi ni elija a qué conectarse; Sara lo hace
    // como el usuario: en la pantalla de Ajustes toca el interruptor o el nombre del dispositivo.

    private fun activeNodes(): List<AccessibilityNodeInfo> =
        (listOfNotNull(rootInActiveWindow) + windows.mapNotNull { it.root }).distinctBy { it.windowId }
            .filter { it.packageName != packageName }.flatMap { it.descendants() }

    private suspend fun toggleSwitch(on: Boolean): Boolean = withContext(Dispatchers.Main) {
        repeat(15) { attempt ->
            delay(if (attempt == 0) 900 else 300)
            val sw = activeNodes().firstOrNull { n ->
                n.isCheckable && n.isVisibleToUser && n.className?.toString()?.let { "Switch" in it || "Toggle" in it || "CheckBox" in it } == true
            } ?: return@repeat
            if (sw.isChecked == on) return@withContext true
            // Mientras cambia de estado el interruptor queda deshabilitado: no tocarlo (lo revertiría).
            if (!sw.isEnabled) return@repeat
            if (tap(sw)) {
                delay(700)
                return@withContext true
            }
        }
        log("No encontré el interruptor. En pantalla: ${activeNodes().flatMap { it.labels() }.distinct().take(40)}")
        false
    }

    /** Toca el elemento cuyo texto más se parece a [name] (baja la lista si no está a la vista). */
    private suspend fun tapLabel(name: String): String? = withContext(Dispatchers.Main) {
        var expanded = false
        repeat(10) { round ->
            delay(if (round == 0) 700 else 450)
            // Primero la búsqueda del sistema por texto (no se corta en pantallas con muchos elementos,
            // como el Bluetooth de Xiaomi/HyperOS).
            val wanted = name.trim()
            val direct = (listOfNotNull(rootInActiveWindow) + windows.mapNotNull { it.root })
                .filter { it.packageName != packageName }
                .flatMap { runCatching { it.findAccessibilityNodeInfosByText(wanted) }.getOrDefault(emptyList()) }
                .filter { it.isVisibleToUser && !it.isCheckable && it.text?.toString()?.trim()?.equals(wanted, ignoreCase = true) == true }
            direct.firstOrNull()?.let { node ->
                if (tap(node.clickableSelfOrParent() ?: node)) return@withContext node.text.toString()
            }
            // Sólo nombres de dispositivos: nunca el interruptor ni las filas fijas de la pantalla.
            val texts = activeNodes().filter { n ->
                !n.text.isNullOrBlank() && n.isVisibleToUser && !n.isCheckable &&
                    n.text.toString().trim().lowercase() !in FIXED_LABELS
            }
            val candidates = texts.mapIndexed { i, n -> com.lucyremota.nucleo.apps.InstalledApp(n.text.toString(), i.toString()) }
            val best = com.lucyremota.nucleo.apps.AppMatcher.best(name, candidates, threshold = 0.7)
            if (best != null && tap(texts[best.id.toInt()])) return@withContext best.label
            // Android 13+ esconde los vinculados detrás de «Ver todo» / «Dispositivos conectados
            // previamente» (Pixel, Motorola, Samsung): se abre esa lista una vez.
            if (!expanded && round >= 1) {
                activeNodes().firstOrNull { n -> n.isVisibleToUser && n.labels().any { SEE_ALL.matches(it) } }?.let { node ->
                    if (tap(node.clickableSelfOrParent() ?: node)) { expanded = true; return@repeat }
                }
            }
            activeNodes().firstOrNull { it.isScrollable }?.performAction(AccessibilityNodeInfo.ACTION_SCROLL_FORWARD)
        }
        log("No encontré «$name». En pantalla: ${activeNodes().mapNotNull { it.text?.toString() }.distinct().take(40)}")
        null
    }

    /**
     * Acepta el cartel del sistema que pide permiso para algo que pediste vos («¿Permitir que se
     * active el Bluetooth?»): toca «Permitir» / «Activar» / «Allow». Sólo en ventanas del sistema.
     */
    private suspend fun allowPrompt(timeoutMs: Long): Boolean = withContext(Dispatchers.Main) {
        val end = System.currentTimeMillis() + timeoutMs
        while (System.currentTimeMillis() < end) {
            delay(300)
            val roots = (listOfNotNull(rootInActiveWindow) + windows.mapNotNull { it.root }).filter { it.packageName?.toString() != packageName }
            // Ventanas del sistema, o (capas de cada marca: HyperOS, One UI…) el cartel que nombra a esta app y al Bluetooth.
            val button = roots
                .filter { r ->
                    r.packageName?.toString()?.let { p -> SYSTEM_PROMPT_PKGS.any { p.startsWith(it) } } == true ||
                        r.descendants().any { n -> n.labels().any { PROMPT_TEXT.containsMatchIn(it) } }
                }
                .flatMap { it.descendants() }
                .firstOrNull { n -> n.isVisibleToUser && n.isEnabled && n.labels().any { ALLOW.matches(it) } }
            if (button != null && tap(button.clickableSelfOrParent() ?: button)) return@withContext true
        }
        // Para el registro: qué ventanas había (así se ve en qué app estaba el cartel).
        val seen = (listOfNotNull(rootInActiveWindow) + windows.mapNotNull { it.root })
            .joinToString { r -> "${r.packageName}: ${r.descendants().flatMap { it.labels() }.distinct().take(8)}" }
        log("No encontré «Permitir». Ventanas: $seen")
        false
    }

    /**
     * En Ajustes › Bluetooth: busca la fila del dispositivo, toca su engranaje (o la fila) y después
     * «Desconectar» (o «Aceptar» si pregunta). No toca el interruptor del Bluetooth.
     */
    private suspend fun disconnectLabel(name: String): Boolean = withContext(Dispatchers.Main) {
        delay(900)
        val direct = (listOfNotNull(rootInActiveWindow) + windows.mapNotNull { it.root }).filter { it.packageName != packageName }
            .flatMap { runCatching { it.findAccessibilityNodeInfosByText(name.trim()) }.getOrDefault(emptyList()) }
            .filter { it.isVisibleToUser && !it.isCheckable }
        val texts = direct.ifEmpty { activeNodes().filter { n -> !n.text.isNullOrBlank() && n.isVisibleToUser && !n.isCheckable && n.text.toString().trim().lowercase() !in FIXED_LABELS } }
        val candidates = texts.mapIndexed { i, n -> com.lucyremota.nucleo.apps.InstalledApp(n.text.toString(), i.toString()) }
        val best = com.lucyremota.nucleo.apps.AppMatcher.best(name, candidates, threshold = 0.7) ?: run {
            log("Desconectar: no encontré «$name»"); return@withContext false
        }
        val label = texts[best.id.toInt()]
        val row = label.clickableSelfOrParent()
        // Engranaje de la fila (detalles del dispositivo).
        val gear = row?.parent?.let { listOf(it) + it.descendants() }.orEmpty().firstOrNull { n ->
            n != row && n.isClickable && n.isVisibleToUser &&
                (n.contentDescription?.toString()?.lowercase()?.let { d -> GEAR.containsMatchIn(d) } == true || n.className?.toString()?.contains("Image") == true)
        }
        if (!(gear?.let { tap(it) } ?: tap(row ?: label))) return@withContext false
        repeat(8) {
            delay(400)
            // Xiaomi muestra directamente «¿Desconectar dispositivo?» con «Aceptar».
            val visible = activeNodes().filter { it.isVisibleToUser }
            if (visible.any { n -> n.labels().any { it.contains("?") && (it.contains("desconect") || it.contains("disconnect")) } }) {
                visible.firstOrNull { n -> n.labels().any { CONFIRM.matches(it) } }?.let { ok ->
                    val tapped = tap(ok.clickableSelfOrParent() ?: ok)
                    log("Desconectar: confirmé «${ok.labels().firstOrNull()}» ($tapped)")
                    if (tapped) return@withContext true
                }
            }
            visible.firstOrNull { n -> n.labels().any { DISCONNECT.matches(it) } }?.let { button ->
                val target = button.clickableSelfOrParent() ?: button
                if (tap(target)) {
                    // Algunos teléfonos (Xiaomi) preguntan «¿Desconectar dispositivo?»: se toca «Aceptar».
                    repeat(8) {
                        delay(350)
                        val nodes = activeNodes().filter { it.isVisibleToUser }
                        val asking = nodes.any { n -> n.labels().any { it.contains("?") } }
                        val ok = nodes.firstOrNull { n -> n.labels().any { CONFIRM.matches(it) } }
                            ?: if (asking) nodes.lastOrNull { n -> n.labels().any { DISCONNECT.matches(it) } } else null
                        if (ok != null) {
                            val tapped = tap(ok.clickableSelfOrParent() ?: ok)
                            log("Desconectar: confirmé «${ok.labels().firstOrNull()}» ($tapped)")
                            return@withContext true
                        }
                    }
                    return@withContext true
                }
            }
        }
        log("Desconectar: no encontré el botón. En pantalla: ${activeNodes().flatMap { it.labels() }.distinct().take(40)}")
        false
    }

    private fun screenSummary(pkg: String) =
        pkgNodes(pkg).flatMap { it.labels() + listOfNotNull(it.viewIdResourceName?.substringAfter(":id/")) }.distinct().take(50)

    /** WhatsApp en la lista de chats (si quedó dentro de un chat o de la búsqueda, vuelve atrás). */
    private suspend fun reachChatList(pkg: String): Boolean {
        repeat(12) { attempt ->
            delay(if (attempt == 0) 700 else 350)
            if (appRoots(pkg).isEmpty()) return@repeat
            if (byId(pkg, "entry").isNotEmpty() || byId(pkg, "search_input").isNotEmpty() || byId(pkg, "search_src_text").isNotEmpty()) {
                performGlobalAction(GLOBAL_ACTION_BACK)
                return@repeat
            }
            return true
        }
        return false
    }

    /** Los chats a la vista que más se parecen a [chat] (para ofrecerlos: «encontré Miamol, PLP…»). */
    private fun rememberSimilar(pkg: String, chat: String) {
        val names = chatRows(pkg).map { it.text.toString().trim() }.filter { it.isNotEmpty() }.distinct()
        lastChatNames = names.sortedByDescending { com.lucyremota.nucleo.apps.AppMatcher.score(chat, it) }.take(4)
    }

    private fun chatRows(pkg: String): List<AccessibilityNodeInfo> =
        CHAT_NAME_IDS.flatMap { byId(pkg, it) }.filter { !it.text.isNullOrBlank() }

    /** Abre [chat] si está entre los nombres visibles; baja la lista unas veces si no aparece. */
    private suspend fun openFromList(pkg: String, chat: String, scrolls: Int = 2): Boolean {
        repeat(scrolls + 1) { round ->
            val rows = chatRows(pkg)
            val best = com.lucyremota.nucleo.apps.AppMatcher.best(chat, rows.mapIndexed { i, n -> com.lucyremota.nucleo.apps.InstalledApp(n.text.toString(), i.toString()) })
            if (best != null && tap(rows[best.id.toInt()])) {
                log("Abrí el chat «${best.label}»")
                return true
            }
            if (round < scrolls) {
                val list = rows.firstOrNull()?.scrollableAncestor() ?: return false
                list.performAction(AccessibilityNodeInfo.ACTION_SCROLL_FORWARD)
                delay(450)
            }
        }
        return false
    }

    private fun AccessibilityNodeInfo.scrollableAncestor(): AccessibilityNodeInfo? {
        var node: AccessibilityNodeInfo? = parent
        repeat(8) {
            if (node == null || node!!.isScrollable) return node
            node = node!!.parent
        }
        return null
    }

    private suspend fun openFromArchived(pkg: String, chat: String): Boolean {
        fun archivedRow() = ARCHIVED_WORDS.flatMap { byText(pkg, it) }.firstOrNull { n ->
            n.labels().any { ARCHIVED.matches(it) }
        }
        var archived = archivedRow()
        if (archived == null) {
            // «Archivados» está arriba de todo: subir la lista.
            chatRows(pkg).firstOrNull()?.scrollableAncestor()?.performAction(AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD)
            delay(400)
            archived = archivedRow()
        }
        if (archived == null || !tap(archived)) return false
        delay(700)
        if (openFromList(pkg, chat, scrolls = 4)) return true
        performGlobalAction(GLOBAL_ACTION_BACK)
        delay(400)
        return false
    }

    private suspend fun openFromSearch(pkg: String, chat: String): Boolean {
        val button = SEARCH_IDS.flatMap { byId(pkg, it) }.firstOrNull()
            ?: listOf("buscar", "Search").flatMap { byText(pkg, it) }.firstOrNull()
            ?: return false
        if (!tap(button)) return false
        repeat(6) {
            delay(400)
            val field = SEARCH_IDS.flatMap { byId(pkg, it) }.firstOrNull { it.isEditable }
                ?: appRoots(pkg).firstNotNullOfOrNull { it.findFocus(AccessibilityNodeInfo.FOCUS_INPUT) }
                ?: return@repeat
            if (field.type(chat)) {
                repeat(5) {
                    delay(500)
                    if (openFromList(pkg, chat, scrolls = 0)) return true
                }
                return false
            }
        }
        return false
    }

    /**
     * Busca y pone una canción DENTRO de una app de música, como lo haría una persona: toca la lupa,
     * escribe, confirma y toca el resultado que más se parece; si abre una página (artista, álbum),
     * toca «Reproducir». Sirve para apps que no aceptan búsquedas desde afuera (p. ej. BitChord).
     */
    private suspend fun searchAndPlayIn(pkg: String, query: String): Boolean = withContext(Dispatchers.Main) {
        val words = com.lucyremota.nucleo.interpreter.TextNormalizer.tokens(com.lucyremota.nucleo.interpreter.TextNormalizer.normalize(query)).filter { it.length >= 3 }
        fun visible() = pkgNodes(pkg).filter { it.isVisibleToUser }
        // 1) La app en pantalla y el campo de búsqueda (tocando la lupa si hace falta).
        var field: AccessibilityNodeInfo? = null
        for (attempt in 0 until 16) {
            delay(if (attempt == 0) 700 else 400)
            val nodes = visible()
            if (nodes.isEmpty()) continue
            field = nodes.firstOrNull { it.isEditable }
            if (field != null) break
            nodes.firstOrNull { n ->
                n.labels().any { SEARCH_LABEL.matches(it) } || n.viewIdResourceName?.substringAfter(":id/")?.contains("search", ignoreCase = true) == true
            }?.let { tap(it.clickableSelfOrParent() ?: it) }
        }
        val input = field ?: run {
            log("Música: no encontré dónde buscar en $pkg. En pantalla: ${screenSummary(pkg)}")
            return@withContext false
        }
        if (!input.type(query)) {
            log("Música: no pude escribir en el buscador de $pkg")
            return@withContext false
        }
        delay(350)
        val fieldBottom = android.graphics.Rect().also(input::getBoundsInScreen).bottom
        // 2) Confirmar la búsqueda (tecla «Buscar» del teclado). Si no se puede, sirve tocar una sugerencia.
        val entered = android.os.Build.VERSION.SDK_INT >= 30 &&
            input.performAction(AccessibilityNodeInfo.AccessibilityAction.ACTION_IME_ENTER.id)
        log("Música: escribí «$query» en $pkg${if (entered) " y busqué" else ""}")
        // 3) Tocar el resultado que más coincide (debajo del buscador).
        for (attempt in 0 until 15) {
            delay(450)
            val candidates = visible().filter { n ->
                !n.isEditable && !n.text.isNullOrBlank() &&
                    android.graphics.Rect().also(n::getBoundsInScreen).top >= fieldBottom
            }
            val scored = candidates.map { n ->
                val t = com.lucyremota.nucleo.interpreter.TextNormalizer.normalize(n.text.toString())
                n to words.count { it in t }
            }.filter { it.second > 0 }
            val best = scored.maxWithOrNull(compareBy<Pair<AccessibilityNodeInfo, Int>> { it.second }
                .thenByDescending { -android.graphics.Rect().also(it.first::getBoundsInScreen).top }) ?: continue
            val target = best.first.clickableSelfOrParent() ?: best.first
            if (!tap(target)) continue
            log("Música: toqué «${best.first.text}»")
            // 4) Si abrió una página en vez de sonar, «Reproducir» / «Aleatorio».
            val audio = getSystemService(android.media.AudioManager::class.java)
            repeat(8) {
                delay(400)
                if (audio.isMusicActive) return@withContext true
            }
            visible().firstOrNull { n -> n.labels().any { PLAY_LABEL.matches(it) } }?.let {
                tap(it.clickableSelfOrParent() ?: it)
                log("Música: toqué «${it.labels().first()}»")
            }
            return@withContext true
        }
        log("Música: no apareció «$query» en los resultados de $pkg. En pantalla: ${screenSummary(pkg)}")
        false
    }

    /** Toca el elemento: con la acción de accesibilidad o, si no es tocable, con un gesto en su centro. */
    private suspend fun tap(node: AccessibilityNodeInfo): Boolean {
        if (node.click()) return true
        val bounds = android.graphics.Rect().also(node::getBoundsInScreen)
        if (bounds.isEmpty) return false
        val path = android.graphics.Path().apply { moveTo(bounds.exactCenterX(), bounds.exactCenterY()) }
        val gesture = android.accessibilityservice.GestureDescription.Builder()
            .addStroke(android.accessibilityservice.GestureDescription.StrokeDescription(path, 0, 60))
            .build()
        return kotlinx.coroutines.withTimeoutOrNull(1_500) {
            kotlinx.coroutines.suspendCancellableCoroutine { cont ->
                val sent = dispatchGesture(gesture, object : GestureResultCallback() {
                    override fun onCompleted(gestureDescription: android.accessibilityservice.GestureDescription?) {
                        if (cont.isActive) cont.resume(true)
                    }
                    override fun onCancelled(gestureDescription: android.accessibilityservice.GestureDescription?) {
                        if (cont.isActive) cont.resume(false)
                    }
                }, null)
                if (!sent && cont.isActive) cont.resume(false)
            }
        } ?: false
    }

    private fun roots(): List<AccessibilityNodeInfo> =
        windows.mapNotNull { it.root }.ifEmpty { listOfNotNull(rootInActiveWindow) }

    private fun findClearAll(): AccessibilityNodeInfo? {
        val all = roots().flatMap { it.descendants() }
        return all.firstOrNull { node -> node.labels().any { label -> CLEAR_ALL.matches(label) } }
            ?: all.firstOrNull { node -> node.viewIdResourceName?.let { CLEAR_ID.containsMatchIn(it) } == true }
    }

    private fun visibleLabels(): List<String> = roots().flatMap { it.descendants() }
        .flatMap { n -> n.labels() + listOfNotNull(n.viewIdResourceName) }.distinct()

    private fun AccessibilityNodeInfo.labels(): List<String> =
        listOfNotNull(text?.toString(), contentDescription?.toString(), hintText?.toString())
            .map { it.trim().lowercase() }.filter { it.isNotEmpty() }

    private fun AccessibilityNodeInfo.descendants(): List<AccessibilityNodeInfo> {
        val out = mutableListOf<AccessibilityNodeInfo>()
        val stack = ArrayDeque(listOf(this))
        while (stack.isNotEmpty() && out.size < 3000) {
            val node = stack.removeLast()
            out += node
            for (i in 0 until node.childCount) node.getChild(i)?.let(stack::addLast)
        }
        return out
    }

    private fun AccessibilityNodeInfo.clickableSelfOrParent(): AccessibilityNodeInfo? {
        var node: AccessibilityNodeInfo? = this
        repeat(5) {
            if (node?.isClickable == true) return node
            node = node?.parent
        }
        return null
    }

    private fun log(message: String) {
        SaraApp.containerOrNull(this)?.logger?.d(TAG, message)
    }

    companion object {
        private const val TAG = "CerrarApps"
        private val SEARCH_LABEL = Regex("^(buscar|búsqueda|busqueda|search|search youtube music|buscar en .*)$")
        private val PLAY_LABEL = Regex("^(reproducir|reproducir todo|play|play all|aleatorio|shuffle|reproducción aleatoria)$")

        /** Textos del botón en distintas marcas (Xiaomi, Samsung, Motorola, Pixel) y en inglés. */
        private val CLEAR_ALL = Regex(
            "(cerrar|borrar|limpiar|eliminar|quitar|descartar) ?(todo|todas|todas las apps|todas las aplicaciones)|" +
                "cerrar apps|limpiar memoria|limpiar|clear all|close all|clear|dismiss all|remove all",
        )
        private val CLEAR_ID = Regex("clear_?all|clearAnimView|clear_button|close_all|clear_recents|dismiss_all", RegexOption.IGNORE_CASE)

        @Volatile
        private var instance: SaraAccessibilityService? = null

        /** Activada en Ajustes › Accesibilidad (según el sistema o la lista de servicios en uso). */
        fun isEnabled(context: Context): Boolean {
            if (instance != null) return true
            if (!enabledInSettings(context)) com.lucyremota.emisor.permissions.SystemAccess.heal(context)
            return enabledInSettings(context)
        }

        private fun enabledInSettings(context: Context): Boolean {
            if (instance != null) return true
            val running = context.getSystemService(android.view.accessibility.AccessibilityManager::class.java)
                ?.getEnabledAccessibilityServiceList(android.accessibilityservice.AccessibilityServiceInfo.FEEDBACK_ALL_MASK)
                ?.any { it.resolveInfo?.serviceInfo?.packageName == context.packageName } == true
            if (running) return true
            val enabled = Settings.Secure.getString(context.contentResolver, Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES) ?: return false
            return enabled.split(':').any { it.trim().startsWith(context.packageName + "/") }
        }

        /** Activada y conectada con Sara (algunos teléfonos la dejan «activa» pero detenida). */
        fun isWorking(context: Context): Boolean = instance != null && isEnabled(context)

        /** Tras reiniciar Sara o actualizarla, el sistema tarda un momento en reconectar el servicio. */
        private suspend fun awaitInstance(context: Context): SaraAccessibilityService? {
            if (!isEnabled(context)) return null
            repeat(15) {
                instance?.let { return it }
                delay(200)
            }
            return instance
        }

        private val GEAR = Regex("config|ajust|detalle|setting|info|preferen")
        private val DISCONNECT = Regex("^(desconectar|disconnect|desvincular la conexion|desconectar dispositivo)$")
        private val CONFIRM = Regex("^(aceptar|ok|okay|confirmar|si|sí|yes)$")
        private val SEE_ALL = Regex("^(ver todo|ver todos|mostrar todo|see all|show all|dispositivos (conectados|vinculados) (previamente|anteriormente)|previously connected devices|dispositivos guardados|saved devices)$")
        private val ALLOW = Regex("^(permitir|activar|allow|turn on|sí|si|aceptar|ok)$")
        private val PROMPT_TEXT = Regex("(?i)(quiere activar|quiere usar|wants to turn on|activar (la conexión )?bluetooth|activar el bluetooth)")
        private val SYSTEM_PROMPT_PKGS = listOf("com.android.settings", "com.android.bluetooth", "com.google.android.bluetooth", "com.android.systemui", "com.samsung.android", "com.miui", "com.android.permissioncontroller", "com.google.android.permissioncontroller", "com.xiaomi", "com.oplus", "com.coloros", "com.huawei", "com.motorola")
        private val FIXED_LABELS = setOf(
            "bluetooth", "wi-fi", "wifi", "nombre del dispositivo", "configuración adicional", "configuracion adicional",
            "dispositivos disponibles", "dispositivos vinculados", "vincular nuevo dispositivo", "device name", "paired devices",
            "available devices", "pair new device", "usar bluetooth", "use bluetooth", "usar wi-fi", "use wi-fi",
        )
        private val CHAT_NAME_IDS = listOf("conversations_row_contact_name", "contact_name", "conversation_contact_name")
        private val ARCHIVED_WORDS = listOf("Archivados", "Archivadas", "Archived")
        private val ARCHIVED = Regex("archivad[oa]s?(\\s*\\(\\d+\\))?|archived(\\s*\\(\\d+\\))?|\\d+\\s+archivad[oa]s?")
        private val SEARCH_IDS = listOf("menuitem_search", "my_search_bar", "search_bar", "search_bar_inner", "search_input", "search_src_text")

        suspend fun sendToChat(context: Context, pkg: String, chat: String, message: String): ChatSendResult {
            val service = awaitInstance(context) ?: return ChatSendResult.Failed("Accesibilidad detenida")
            return service.sendBySearch(pkg, chat, message)
        }

        suspend fun readChat(context: Context, pkg: String, chat: String): ChatReadResult {
            val service = awaitInstance(context) ?: return ChatReadResult.Failed("Accesibilidad detenida")
            return service.readChatNow(pkg, chat)
        }

        /** En la pantalla de Ajustes abierta, deja el interruptor principal en [on]. null = sin accesibilidad. */
        suspend fun setScreenSwitch(context: Context, on: Boolean): Boolean? {
            val service = awaitInstance(context) ?: return null
            return service.toggleSwitch(on)
        }

        /** Toca en pantalla el texto que mejor coincide con [name]; devuelve el texto tocado. */
        /** Chats parecidos vistos la última vez que no se encontró el pedido. */
        @Volatile var lastChatNames: List<String> = emptyList()

        /** Activada en Ajustes pero sin conectar (Android la frenó): hay que apagarla y prenderla. */
        fun isStuck(context: Context): Boolean = isEnabled(context) && instance == null

        suspend fun tapOnScreen(context: Context, name: String): String? {
            val service = awaitInstance(context) ?: return null
            return service.tapLabel(name)
        }

        /** Toca «Permitir» en el cartel del sistema que acaba de aparecer. null = sin accesibilidad. */
        suspend fun allowSystemPrompt(context: Context, timeoutMs: Long = 4_000): Boolean? {
            val service = awaitInstance(context) ?: return null
            return service.allowPrompt(timeoutMs)
        }

        /** Bloquea la pantalla (apaga y deja el teléfono bloqueado). null = sin accesibilidad. */
        suspend fun lockScreen(context: Context): Boolean? {
            val service = awaitInstance(context) ?: return null
            return service.performGlobalAction(GLOBAL_ACTION_LOCK_SCREEN)
        }

        /** Desconecta un dispositivo desde la pantalla de Bluetooth (su engranaje › «Desconectar»). */
        suspend fun disconnectDevice(context: Context, name: String): Boolean? {
            val service = awaitInstance(context) ?: return null
            return service.disconnectLabel(name)
        }

        /** Busca y pone [query] dentro de la app [pkg]. null = sin accesibilidad. */
        suspend fun searchAndPlay(context: Context, pkg: String, query: String): Boolean? {
            val service = awaitInstance(context) ?: return null
            return service.searchAndPlayIn(pkg, query)
        }

        fun back(context: Context) {
            instance?.takeIf { isEnabled(context) }?.performGlobalAction(GLOBAL_ACTION_BACK)
        }

        suspend fun clickSend(context: Context, pkg: String): Boolean {
            val service = awaitInstance(context) ?: return false
            return service.tapSend(pkg)
        }

        suspend fun closeRecentApps(context: Context): CloseAppsResult {
            if (!isEnabled(context)) return CloseAppsResult.NeedsAccessibility
            val service = awaitInstance(context) ?: return CloseAppsResult.NotResponding
            return service.clearRecents()
        }
    }
}
