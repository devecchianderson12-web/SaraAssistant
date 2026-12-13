package com.lucyremota.emisor.ui

import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.view.WindowManager
import android.view.animation.DecelerateInterpolator
import android.widget.FrameLayout
import androidx.activity.ComponentActivity
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.lucyremota.emisor.container
import com.lucyremota.nucleo.model.AssistantState
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/**
 * Capa que aparece al llamar a Sara fuera de la app (inicio, otra app, pantalla bloqueada o
 * apagada): fondo negro al 70 % y la esfera en el centro, que reacciona a la voz. Entra y sale en
 * ~120 ms y se cierra sola cuando Sara termina; tocar fuera de la esfera la cancela.
 */
class SphereActivity : ComponentActivity() {
    private lateinit var sphere: View
    private var web: LucyVisualView? = null
    private lateinit var root: FrameLayout
    private var closing = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (Build.VERSION.SDK_INT >= 27) {
            setShowWhenLocked(true)
            setTurnScreenOn(true)
        } else {
            @Suppress("DEPRECATION")
            window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED or WindowManager.LayoutParams.FLAG_TURN_SCREEN_ON)
        }
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        // El visual elegido en Ajustes (mapa mental, anillo…); sin WebView, la esfera de siempre.
        web = LucyVisualView.create(this, container.settings.settings.value.visual)
        sphere = web ?: SphereView(this)
        val suggestions = android.widget.TextView(this).apply {
            setTextColor(Color.WHITE); textSize = 17f; gravity = android.view.Gravity.CENTER
            setPadding(48, 0, 48, (resources.displayMetrics.density * 72).toInt())
        }
        root = FrameLayout(this).apply {
            setBackgroundColor(Color.argb((255 * 0.7f).toInt(), 0, 0, 0))
            alpha = 0f
            addView(sphere, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT))
            addView(suggestions, FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.WRAP_CONTENT, android.view.Gravity.BOTTOM))
            setOnClickListener {
                container.orchestrator.cancelInteraction()
                close()
            }
        }
        setContentView(root)
        @Suppress("DEPRECATION")
        overridePendingTransition(0, 0)
        // Entrada ultra rápida: aparece y crece desde el centro.
        sphere.scaleX = 0.6f
        sphere.scaleY = 0.6f
        root.animate().alpha(1f).setDuration(90).start()
        sphere.animate().scaleX(1f).scaleY(1f).setDuration(140).setInterpolator(DecelerateInterpolator()).start()

        val c = container
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                launch { c.levels.level.collect { setLevel(it) } }
                // «Abrí …»: lo que coincide en la PC mientras lo decís (como el buscador de Windows).
                launch { c.programSuggestions.collect { suggestions.text = if (it.isEmpty()) "" else "En la PC:\n" + it.joinToString("\n") } }
                launch {
                    c.orchestrator.state.collect { state ->
                        web?.state(state)
                        val ring = sphere as? SphereView ?: return@collect
                        ring.energy = when (state) {
                            is AssistantState.Listening -> 1f
                            is AssistantState.Speaking -> 0.85f
                            is AssistantState.Processing, is AssistantState.Executing -> 0.7f
                            else -> 0.4f
                        }
                        if (state is AssistantState.Speaking) ring.level = maxOf(ring.level, 0.35f)
                    }
                }
                // Se cierra cuando Sara termina (con un margen para no parpadear entre pasos).
                launch {
                    while (true) {
                        delay(250)
                        if (!c.orchestrator.isInteractionActive) {
                            delay(350)
                            if (!c.orchestrator.isInteractionActive) {
                                close()
                                break
                            }
                        }
                    }
                }
            }
        }
    }

    private fun setLevel(v: Float) {
        web?.level(v)
        (sphere as? SphereView)?.level = v
    }

    override fun onDestroy() {
        runCatching { web?.destroy() }
        super.onDestroy()
    }

    private fun close() {
        if (closing) return
        closing = true
        root.animate().alpha(0f).setDuration(110).withEndAction {
            finish()
            @Suppress("DEPRECATION")
            overridePendingTransition(0, 0)
        }.start()
        sphere.animate().scaleX(0.7f).scaleY(0.7f).setDuration(110).start()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        closing = false
        root.animate().cancel()
        root.alpha = 1f
    }

    companion object {
        /**
         * Muestra la esfera si se puede: hace falta «Mostrar sobre otras apps» para abrirla desde
         * segundo plano. Si la app de Sara está a la vista, no hace falta (ya está la nebulosa).
         */
        fun show(context: Context, appVisible: Boolean) {
            if (appVisible || !Settings.canDrawOverlays(context)) return
            runCatching {
                context.startActivity(
                    Intent(context, SphereActivity::class.java)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION or Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS),
                )
            }
        }
    }
}
