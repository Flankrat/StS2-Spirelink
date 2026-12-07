package org.fmod;

import android.content.Context;
import android.content.pm.PackageManager;
import android.content.res.AssetManager;
import android.media.AudioDeviceInfo;
import android.media.AudioManager;
import android.net.Uri;
import android.os.Build;
import android.os.ParcelFileDescriptor;

public final class FMOD {
	// volatile: set on the main thread, read by FMOD's own threads (checkInit, file and audio
	// device lookups).
	private static volatile boolean initialized;
	// The application context (set in init), which lives as long as the process: no leak.
	@android.annotation.SuppressLint("StaticFieldLeak")
	private static volatile Context context;

	static {
		System.loadLibrary("fmod");
		System.loadLibrary("sts2fmodbridge");
	}

	private FMOD() {
	}

	public static void init(Context context) {
		FMOD.context = context == null ? null : context.getApplicationContext();
		// The native side keeps what it gets: the application context, never an Activity that
		// could be destroyed and recreated while FMOD still holds it.
		nativeInit(FMOD.context);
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

	// The methods below are looked up by libfmod.so (GetStaticMethodID) once its JNI_OnLoad
	// succeeds. A missing one aborts the app inside FMOD::System::init ("no static method ..."),
	// so every name/signature here comes from libfmod.so and FmodJniContractTest checks them.

	// Ids of the audio devices for AudioManager.GET_DEVICES_* flags; FMOD lists drivers from them.
	public static int[] getDevices(int flags) {
		AudioDeviceInfo[] devices = AudioDevice.getAudioDevices(flags);
		int[] ids = new int[devices.length];
		for (int i = 0; i < devices.length; i++) {
			ids[i] = devices[i].getId();
		}
		return ids;
	}

	// Name FMOD shows for a device id ("" when the device is gone).
	public static String getDeviceName(int id) {
		AudioDeviceInfo device = findDevice(id);
		CharSequence name = device == null ? null : device.getProductName();
		return name == null ? "" : name.toString();
	}

	// AudioDeviceInfo.TYPE_* of a device id (0, TYPE_UNKNOWN, when the device is gone).
	public static int getDeviceType(int id) {
		AudioDeviceInfo device = findDevice(id);
		return device == null ? 0 : device.getType();
	}

	// Spatial (head-tracked) output is reported as unsupported, so FMOD keeps its normal
	// stereo/surround output, the same output the game uses on every other platform.
	public static boolean supportsSpatial() {
		return false;
	}

	// The device's native output rate and burst size, which FMOD uses to avoid resampling and
	// to size its mix buffer; 0 means "unknown, use FMOD's default".
	public static int getOutputSampleRate() {
		return audioProperty(AudioManager.PROPERTY_OUTPUT_SAMPLE_RATE);
	}

	public static int getOutputBlockSize() {
		return audioProperty(AudioManager.PROPERTY_OUTPUT_FRAMES_PER_BUFFER);
	}

	// Opens a content:// URI for FMOD's file system; returns a file descriptor FMOD then owns,
	// or -1 when it can't be opened.
	public static int fileDescriptorFromUri(String uri) {
		Context activeContext = context;
		if (activeContext == null || uri == null) {
			return -1;
		}
		try {
			ParcelFileDescriptor descriptor = activeContext.getContentResolver().openFileDescriptor(Uri.parse(uri), "r");
			return descriptor == null ? -1 : descriptor.detachFd();
		} catch (Exception e) {
			return -1;
		}
	}

	private static AudioDeviceInfo findDevice(int id) {
		for (AudioDeviceInfo device : AudioDevice.getAudioDevices(AudioManager.GET_DEVICES_ALL)) {
			if (device.getId() == id) {
				return device;
			}
		}
		return null;
	}

	private static int audioProperty(String property) {
		Context activeContext = context;
		AudioManager audioManager = activeContext == null ? null : (AudioManager) activeContext.getSystemService(Context.AUDIO_SERVICE);
		String value = audioManager == null ? null : audioManager.getProperty(property);
		try {
			return value == null ? 0 : Integer.parseInt(value);
		} catch (NumberFormatException e) {
			return 0;
		}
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
