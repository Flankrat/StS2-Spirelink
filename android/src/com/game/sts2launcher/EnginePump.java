package com.game.sts2launcher;

import android.util.Log;

/**
 * Lets work queued for the engine's main loop continue while the app is off screen.
 *
 * The native side is a small Spirelink addition to the engine
 * (patches/godot/spirelink-engine-pump.patch, in platform/android/java_godot_lib_jni.cpp). It
 * empties the RenderingServer command queue and the main MessageQueue, which a frame would
 * normally do, without drawing. It must run on the engine's render thread.
 */
final class EnginePump {
	private static final String TAG = "STS2Mobile";
	// False once the native function turned out to be missing (an engine built without the patch).
	private static volatile boolean nativeAvailable = true;

	private EnginePump() {
	}

	/**
	 * Empties the engine's pending work queues. Returns false if the engine has no such function,
	 * so the caller can fall back to a rendering-only flush.
	 */
	static boolean flushPendingWork() {
		if (!nativeAvailable) {
			return false;
		}
		try {
			nativeFlushPendingWork();
			return true;
		} catch (UnsatisfiedLinkError e) {
			nativeAvailable = false;
			Log.w(TAG, "Engine pump native function missing; using the rendering-only flush", e);
			return false;
		}
	}

	private static native void nativeFlushPendingWork();
}
