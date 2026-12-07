package org.fmod;

import android.content.Context;
import android.content.pm.PackageManager;
import android.content.res.AssetManager;
import android.media.AudioDeviceInfo;
import android.os.Build;

public final class FMOD {
	private static boolean initialized;
	// The application context (set in init), which lives as long as the process: no leak.
	@android.annotation.SuppressLint("StaticFieldLeak")
	private static Context context;

	static {
		System.loadLibrary("fmod");
		System.loadLibrary("sts2fmodbridge");
	}

	private FMOD() {
	}

	public static void init(Context context) {
		FMOD.context = context == null ? null : context.getApplicationContext();
		nativeInit(context);
		initialized = true;
	}

	public static void close() {
		try {
			nativeClose();
		} finally {
			initialized = false;
			context = null;
		}
	}

	public static boolean checkInit() {
		return initialized;
	}

	public static AssetManager getAssetManager() {
		Context activeContext = context;
		return activeContext == null ? null : activeContext.getAssets();
	}

	public static boolean supportsLowLatency() {
		Context activeContext = context;
		return activeContext != null
			&& activeContext.getPackageManager().hasSystemFeature(PackageManager.FEATURE_AUDIO_LOW_LATENCY);
	}

	public static boolean supportsAAudio() {
		return Build.VERSION.SDK_INT >= Build.VERSION_CODES.O;
	}

	public static AudioDeviceInfo[] getAudioDevices(int flags) {
		return AudioDevice.getAudioDevices(flags);
	}

	private static native void nativeInit(Context context);

	private static native void nativeClose();

	// libfmod.so's JNI_OnLoad registers these three natives on this class. If any is missing,
	// RegisterNatives fails, JNI_OnLoad returns an error, and loading libfmod.so throws
	// UnsatisfiedLinkError ("Bad JNI version returned from JNI_OnLoad"), so FMOD's Android audio
	// setup never ran. Names and signatures come from libfmod.so itself (Java_org_fmod_FMOD_*
	// symbols, "()V"). FMOD calls into them; nothing in Java calls them.
	static native void OutputAAudioHeadphonesChanged();

	static native void SetInputEnumerationChanged();

	static native void SetOutputEnumerationChanged();
}
