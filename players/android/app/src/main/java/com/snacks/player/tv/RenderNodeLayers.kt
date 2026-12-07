package com.snacks.player.tv

import android.os.Build
import android.util.Log
import android.view.View
import android.view.ViewGroup

/**
 * Timing builds' `rnlayer` (Android 9 only): Compose's graphics layers drawn by RenderNode instead of a View each.
 * Compose 1.7 tries RenderNode layers first on Android 6 to 9, but Android 9 refuses the hidden RenderNode API to apps,
 * so there every graphics layer becomes a View of its own (ViewLayer), its drawing and its moves going through the View
 * system. Before the first layer is made, [unlock] asks the runtime to exempt this process from the hidden-API checks.
 * With `rnlayer` or `layerlog`, [logLayers] says once which layers Compose made.
 */
internal object RenderNodeLayers {
    fun unlock() {
        if (!PerfSwitches.rnLayer) return
        if (Build.VERSION.SDK_INT != Build.VERSION_CODES.P) {
            Log.i(FrameLog.TAG, "rnlayer: not Android 9 (API ${Build.VERSION.SDK_INT}), nothing done")
            return
        }
        // (Android 9 checks the caller of a reflective lookup; a lookup made through reflection itself is the runtime's own.)
        val result = runCatching {
            val forName = Class::class.java.getDeclaredMethod("forName", String::class.java)
            val declaredMethod = Class::class.java.getDeclaredMethod("getDeclaredMethod", String::class.java, arrayOf<Class<*>>().javaClass)
            val runtimeClass = forName.invoke(null, "dalvik.system.VMRuntime") as Class<*>
            val getRuntime = declaredMethod.invoke(runtimeClass, "getRuntime", null) as java.lang.reflect.Method
            val setExemptions = declaredMethod.invoke(runtimeClass, "setHiddenApiExemptions", arrayOf<Class<*>>(Array<String>::class.java)) as java.lang.reflect.Method
            setExemptions.invoke(getRuntime.invoke(null), arrayOf("L"))
        }
        val failure = result.exceptionOrNull()?.let { (it as? java.lang.reflect.InvocationTargetException)?.targetException ?: it }
        Log.i(FrameLog.TAG, "rnlayer: hidden-API exemption " + (failure?.let { "failed (${it.javaClass.name}: ${it.message})" } ?: "set"))
    }

    /** Once, 3 s after Home is set up: how many Views the Compose host holds (a ViewLayer each, or none with RenderNode). */
    fun logLayers(activity: android.app.Activity) {
        if (!PerfSwitches.rnLayer && !PerfSwitches.layerLog) return
        activity.window.decorView.postDelayed({
            val content = activity.findViewById<ViewGroup>(android.R.id.content)
            val host = ((content?.getChildAt(0) as? ViewGroup)?.getChildAt(0)) as? ViewGroup
            if (host == null) {
                Log.i(FrameLog.TAG, "layers: no Compose host found")
                return@postDelayed
            }
            fun count(view: View): Int = 1 + ((view as? ViewGroup)?.let { group -> (0 until group.childCount).sumOf { count(group.getChildAt(it)) } } ?: 0)
            val held = count(host) - 1
            val shape = (0 until host.childCount).joinToString(" ") { index ->
                val child = host.getChildAt(index)
                "${child.javaClass.name}(${(child as? ViewGroup)?.childCount ?: 0})"
            }
            val kind = if (held > 2) "a View per graphics layer (ViewLayer)" else "no layer Views (RenderNode layers)"
            Log.i(FrameLog.TAG, "layers: the Compose host ${host.javaClass.name} holds $held Views [$shape]: $kind")
        }, 3000)
    }
}
