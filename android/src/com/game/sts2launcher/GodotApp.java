package com.game.sts2launcher;

import org.godotengine.godot.GodotActivity;

import android.app.ActivityManager;
import android.app.ApplicationExitInfo;
import android.content.Intent;
import android.os.Bundle;
import android.util.Log;

import androidx.activity.EdgeToEdge;
import androidx.core.content.FileProvider;
import androidx.core.splashscreen.SplashScreen;

import android.content.SharedPreferences;
import android.os.SystemClock;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.io.ByteArrayOutputStream;
import java.io.BufferedReader;
import java.io.FileReader;
import java.security.KeyStore;
import java.security.KeyFactory;
import java.security.MessageDigest;
import java.security.PublicKey;
import java.security.SecureRandom;
import java.math.BigInteger;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.nio.charset.StandardCharsets;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.Mac;
import javax.crypto.SecretKey;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;
import javax.crypto.spec.GCMParameterSpec;
import java.security.spec.X509EncodedKeySpec;
import java.security.spec.RSAPublicKeySpec;

import android.content.Context;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageManager;
import android.content.res.Configuration;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.net.Uri;
import android.os.Build;
import android.net.wifi.WifiManager;
import android.text.InputType;
import android.util.Base64;
import android.view.Gravity;
import android.view.KeyEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewStructure;
import android.view.Window;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputMethodManager;
import android.view.autofill.AutofillManager;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import org.json.JSONArray;
import org.json.JSONObject;

import java.net.HttpURLConnection;
import java.net.URL;

// Main activity for the mobile launcher. Handles .NET assembly setup, PCK loading,
// LAN multicast, and Android Keystore encryption for credentials.
public class GodotApp extends GodotActivity {
	private static final String TAG = "STS2Mobile";
	static {
		if (BuildConfig.FLAVOR.equals("mono")) {
			// Java loading runs JNI_OnLoad. Native dlopen alone leaves .NET crypto's JVM unset.
			System.loadLibrary("System.Security.Cryptography.Native.Android");
		}
	}
	private static GodotApp instance;
	private AndroidLauncherUpdater launcherUpdater;
	private static final SecureRandom SECURE_RANDOM = new SecureRandom();
	private WifiManager.MulticastLock multicastLock;
	private AndroidBootTransitionController bootTransitionController;
	private AndroidLauncherImeController launcherImeController;
	private String gameDir;
	private AndroidPreparedGameFiles preparedGameFiles;
	private static final String KEYSTORE_ALIAS = "sts2mobile_credentials";
	private static final String PCK_FILE = "SlayTheSpire2.pck";
	private static final String PREFS_NAME = "sts2mobile";
	private static final String KEY_LAUNCH_GAME_ON_NEXT_START = "launch_game_on_next_start";
	private static final String KEY_SAFE_LAUNCH_ON_NEXT_START = "safe_launch_on_next_start";
	private static final String ENV_LAUNCHER_BOOTSTRAP = "STS2_LAUNCHER_BOOTSTRAP";
	private static final String ENV_AUTO_LAUNCH_GAME = "STS2_AUTO_LAUNCH_GAME";
	private static final String ENV_AUTO_SAFE_LAUNCH = "STS2_AUTO_SAFE_LAUNCH";
	private static final String ENV_ANDROID_FILES_DIR = "STS2_ANDROID_FILES_DIR";
	private static final String ENV_STEAMKIT_DEBUG_LOGS = "STS2_STEAMKIT_DEBUG_LOGS";
	private static final String DEFERRED_PRELOAD_EXPERIMENT_SETTING = "sts2_deferred_preload_experiment";
	private static final String EXTRA_LAUNCH_GAME_ON_START = "sts2_launch_game";
	private static final String EXTRA_SAFE_LAUNCH_ON_START = "sts2_safe_launch";
	private static final String LAST_ANDROID_EXCEPTION_FILE = "last_android_uncaught_exception.txt";
	private static final String LAST_APP_LIFECYCLE_EVENT_FILE = "last_app_lifecycle_event.txt";
	private static final String LAST_PROCESS_EXIT_INFO_FILE = "last_process_exit_info.txt";
	private static final String LAST_RENDERER_ATTEMPT_FILE = "last_renderer_attempt.txt";
	private static final String LAST_STARTUP_CONTEXT_FILE = "last_startup_context.txt";
	private static final String LAST_STARTUP_TIMELINE_FILE = "last_startup_timeline.txt";
	private static final String GRAPHICS_DEVICE_FILE = "graphics_device.txt";
	private static final String RENDERER_MODE_FILE = "renderer_mode";
	private static final int MAX_HISTORICAL_PROCESS_EXITS = 5;
	private static final int MAX_PROCESS_EXIT_TRACE_BYTES = 64 * 1024;
	private static final long STREAM_HTTP_RESPONSE_THRESHOLD_BYTES = 256L * 1024L;
	private static final int MAX_BUFFERED_HTTP_RESPONSE_BYTES = 1024 * 1024;
	private static final String MANAGED_PCK_RECOVERY_MESSAGE =
		"Returning to the launcher. Use Update selected version to rerun managed Android PCK preparation.";
	private static boolean exceptionHandlerInstalled;
	private long lastHttpResponseCleanupAt;
	private final Object steamLoginCredentialLock = new Object();
	private String pendingSteamLoginCredentialUsername = "";
	private String pendingSteamLoginCredentialPassword = "";
	private long pendingSteamLoginCredentialExpiresAtMs = 0L;
	private FrameLayout steamLoginCredentialOverlay;
	private ScrollView steamLoginCredentialScrollView;
	private EditText steamLoginCredentialUsernameField;
	private EditText steamLoginCredentialPasswordField;
	private TextView steamLoginCredentialStatusText;
	private Button steamLoginCredentialSubmitButton;
	private Button steamLoginCredentialCancelButton;
	private Button steamLoginCredentialNextPasswordButton;
	private Button steamLoginCredentialPasswordVisibilityButton;
	private boolean steamLoginCredentialPasswordVisible;
	private boolean steamLoginCredentialWideLayout;
	private boolean steamLoginCredentialShortHeightLayout;
	private boolean fmodAndroidInitialized;
	private boolean deferredPreloadExperimentEnabled;
	private volatile String handoffActivityLifecycle = "initializing";
	private static final String STEAM_CREDENTIAL_WEB_DOMAIN_STORE = "store.steampowered.com";
	private static final long STEAM_LOGIN_CREDENTIAL_RESULT_TTL_MS = 60L * 1000L;
	private static final String RUNTIME_PACK_ANDROID_ASSEMBLY = "sts2.dll";

	@Override
	public void onCreate(Bundle savedInstanceState) {
		instance = this;
		preparedGameFiles = LauncherActivity.takePreparedGameFiles();
		deferredPreloadExperimentEnabled = readDeferredPreloadExperimentSetting();
		Log.i(TAG, "Deferred preload experiment arm: " + (deferredPreloadExperimentEnabled ? "suppress-first" : "normal"));
		installAndroidExceptionHandler();
		captureHistoricalProcessExitInfo();
		// Native (C/C++) crashes: remember this process's version, and turn earlier native
		// crashes into reports the launcher offers to send.
		NativeCrashCollector.recordVersionForThisProcess(this);
		NativeCrashCollector.collectInBackground(this);
		recordStartupPhase("native godot activity onCreate", "GodotApp.onCreate entered");
		gameDir = resolveGameDir().getAbsolutePath();
		String selectedBranch = readSelectedBranch();
		boolean pendingGameLaunch = hasPendingGameLaunchRequest();
		handoffActivityLifecycle = "creating";
		boolean pendingSafeLaunch = hasPendingSafeGameLaunchRequest();
		boolean explicitBootTransitionSkip = consumeBootTransitionSkipExtra();
		launcherImeController = new AndroidLauncherImeController(
			this,
			!pendingGameLaunch,
			this::recordStartupPhase
		);
		launcherImeController.onLauncherStartup();
		configureRequestedOrientation(pendingGameLaunch);
		recordStartupPhase("native game directory resolved", "branch=" + selectedBranch + "; pendingGameLaunch=" + pendingGameLaunch);
		File branchMarker = new File(gameDir, LauncherArtifactLayout.BRANCH_MARKER_FILE);
		Log.i(TAG, "Selected Steam branch: " + selectedBranch);
		Log.i(TAG, "Selected Steam branch note: " + SteamBranchInfo.selectorHelpText(selectedBranch));
		Log.i(TAG, "Selected game version slot kind: " + SteamBranchInfo.installSlotKind(selectedBranch));
		Log.i(TAG, "Selected game version slot directory: " + SteamBranchInfo.installSlotDirectory(getFilesDir(), selectedBranch).getAbsolutePath());
		Log.i(TAG, "Resolved game directory: " + gameDir);
		Log.i(TAG, "Selected game PCK before Godot init: " + describeGamePck(new File(gameDir, PCK_FILE), false));
		Log.i(TAG, "Steam branch marker install slot kind: " + readMarkerValue(branchMarker, "Install slot kind:"));
		Log.i(TAG, "Steam branch marker expected install slot kind: " + SteamBranchInfo.installSlotKind(selectedBranch));
		Log.i(TAG, "Steam branch marker install slot directory: " + readMarkerValue(branchMarker, "Install slot directory:"));
		Log.i(TAG, "Steam branch marker expected install slot directory: " + SteamBranchInfo.installSlotDirectory(getFilesDir(), selectedBranch).getAbsolutePath());
		Log.i(TAG, "Steam branch marker has matching install slot provenance: " + hasInstallSlotProvenance(branchMarker, selectedBranch));
		Log.i(TAG, "Steam branch marker has depot manifests: " + hasDepotManifestProvenance(branchMarker));
		Log.i(TAG, "Steam branch marker has branch integrity provenance: " + hasBranchIntegrityProvenance(branchMarker));
		Log.i(TAG, "Steam branch marker depot manifest entries: " + depotManifestCount(branchMarker));
		Log.i(TAG, "Steam branch marker ready: " + isBranchMarkerReady(selectedBranch));
		configureTempDirectory();
		configureMonoForEmulator();
		cleanupStaleHttpResponseFiles();
		// Native mode: Godot loads GodotSharp's native image while it boots, before any C# check,
		// so an image left by an older install of the app is removed here, before that. First,
		// each Steam branch keeps its own image: switch to the selected branch's one.
		Log.i(TAG, "Native image branch: " + NativeImageGuard.switchBranch(
			getFilesDir(),
			selectedBranch,
			getApplicationInfo().nativeLibraryDir
		));
		Log.i(TAG, "Native image check: " + NativeImageGuard.removeIfFromOtherInstall(
			getFilesDir(),
			getApplicationInfo().nativeLibraryDir
		));

		recordStartupPhase("native splash setup", "Installing splash screen and edge-to-edge");
		SplashScreen splashScreen = SplashScreen.installSplashScreen(this);
		bootTransitionController = AndroidBootTransitionController.install(
			this,
			splashScreen,
			pendingGameLaunch && !pendingSafeLaunch,
			pendingSafeLaunch,
			explicitBootTransitionSkip,
			this::onBootTransitionPresentationRemoved,
			this::recordStartupPhase
		);
		EdgeToEdge.enable(this);

		initializeFmodAndroid();
		recordStartupPhase("native godot super onCreate", "Starting Godot runtime");
		super.onCreate(savedInstanceState);
		handoffActivityLifecycle = "created";
		recordStartupPhase("native godot super onCreate complete", "Godot runtime returned from onCreate");
		if (pendingGameLaunch) {
			recordHandoffEvent(
				AndroidHandoffEvent.GODOT_SURFACE_CREATED,
				"",
				"unknown",
				"surface_created"
			);
		}

		// Android WiFi power saving drops broadcast packets without a MulticastLock.
		try {
			WifiManager wifiMgr = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
			multicastLock = wifiMgr.createMulticastLock("sts2_lan_discovery");
			multicastLock.setReferenceCounted(false);
			multicastLock.acquire();
			recordStartupPhase("native multicast lock acquired");
			Log.i(TAG, "WiFi MulticastLock acquired for LAN discovery");
		} catch (Exception e) {
			recordStartupPhase("native multicast lock failed", e.getMessage());
			Log.w(TAG, "Failed to acquire MulticastLock", e);
		}
	}

	private void configureRequestedOrientation(boolean pendingGameLaunch) {
		int orientation = pendingGameLaunch
			? ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
			: ActivityInfo.SCREEN_ORIENTATION_FULL_SENSOR;
		setRequestedOrientation(orientation);
		Log.i(
			TAG,
			"Android orientation policy: "
				+ (pendingGameLaunch ? "sensor-landscape for game startup" : "full-sensor for launcher")
		);
	}

	private void initializeFmodAndroid() {
		try {
			Class<?> audioDeviceClass = Class.forName("org.fmod.AudioDevice");
			audioDeviceClass.getMethod("setContext", Context.class).invoke(null, getApplicationContext());
			Class<?> fmodClass = Class.forName("org.fmod.FMOD");
			fmodClass.getMethod("init", Context.class).invoke(null, this);
			fmodAndroidInitialized = true;
			recordStartupPhase("native fmod android init complete");
			Log.i(TAG, "FMOD Android Java bridge initialized");
		} catch (Throwable e) {
			fmodAndroidInitialized = false;
			recordStartupPhase("native fmod android init unavailable", e.getClass().getSimpleName());
			Log.w(TAG, "FMOD Android Java bridge initialization failed; FMOD audio may be unavailable", e);
		}
	}

	private void closeFmodAndroid() {
		if (!fmodAndroidInitialized) {
			return;
		}

		try {
			Class<?> fmodClass = Class.forName("org.fmod.FMOD");
			fmodClass.getMethod("close").invoke(null);
			Class<?> audioDeviceClass = Class.forName("org.fmod.AudioDevice");
			audioDeviceClass.getMethod("setContext", Context.class).invoke(null, new Object[] { null });
			Log.i(TAG, "FMOD Android Java bridge closed");
		} catch (Throwable e) {
			Log.w(TAG, "FMOD Android Java bridge close failed", e);
		} finally {
			fmodAndroidInitialized = false;
		}
	}

	private void installAndroidExceptionHandler() {
		if (exceptionHandlerInstalled) {
			return;
		}
		exceptionHandlerInstalled = true;

		final Thread.UncaughtExceptionHandler previous = Thread.getDefaultUncaughtExceptionHandler();
		Thread.setDefaultUncaughtExceptionHandler((thread, throwable) -> {
			String text =
				"UTC millis: " + System.currentTimeMillis() + "\n" +
				"Startup context: " + readInternalTextFile(LAST_STARTUP_CONTEXT_FILE) + "\n" +
				"Thread: " + (thread != null ? thread.getName() : "<unknown>") + "\n" +
				"Package: " + getPackageName() + "\n" +
				"Version: " + BuildConfig.VERSION_NAME + " (" + BuildConfig.VERSION_CODE + ")\n\n" +
				Log.getStackTraceString(throwable);
			writeInternalTextFile(LAST_ANDROID_EXCEPTION_FILE, text);
			Log.e(TAG, "Uncaught Android exception persisted", throwable);

			if (previous != null) {
				previous.uncaughtException(thread, throwable);
			} else {
				Runtime.getRuntime().exit(2);
			}
		});
		Log.i(TAG, "Android uncaught exception handler installed");
	}

	private void recordStartupPhase(String phase) {
		recordStartupPhase(phase, "");
	}

	private void recordStartupPhase(String phase, String detail) {
		String safePhase = sanitizeStartupMarkerValue(phase);
		String safeDetail = sanitizeStartupMarkerValue(detail);
		long elapsedMs = SystemClock.elapsedRealtime();
		long utcMillis = System.currentTimeMillis();
		String context =
			"StS2 Spirelink native startup context\n" +
			"UTC millis: " + utcMillis + "\n" +
			"Elapsed realtime ms: " + elapsedMs + "\n" +
			"Phase: " + safePhase + "\n" +
			"Detail: " + safeDetail + "\n" +
			"Package: " + getPackageName() + "\n" +
			"Version: " + BuildConfig.VERSION_NAME + " (" + BuildConfig.VERSION_CODE + ")\n" +
			"Selected branch: " + readSelectedBranchSafely() + "\n";
		writeInternalTextFile(LAST_STARTUP_CONTEXT_FILE, context);
		appendInternalTextFile(
			LAST_STARTUP_TIMELINE_FILE,
			utcMillis + "\telapsedRealtimeMs=" + elapsedMs + "\tphase=" + safePhase + "\tdetail=" + safeDetail + "\n"
		);
		Log.i(TAG, "Native startup phase: elapsedRealtimeMs=" + elapsedMs + " phase=" + safePhase + " detail=" + safeDetail);
	}

	private void recordAppLifecycleEvent(String event) {
		String safeEvent = sanitizeStartupMarkerValue(event);
		long elapsedMs = SystemClock.elapsedRealtime();
		long utcMillis = System.currentTimeMillis();
		String text =
			"StS2 Android app lifecycle event\n" +
			"UTC millis: " + utcMillis + "\n" +
			"Elapsed realtime ms: " + elapsedMs + "\n" +
			"Event: " + safeEvent + "\n" +
			"Package: " + getPackageName() + "\n" +
			"Version: " + BuildConfig.VERSION_NAME + " (" + BuildConfig.VERSION_CODE + ")\n" +
			"Selected branch: " + readSelectedBranchSafely() + "\n" +
			"Pending game launch request: " + hasPendingGameLaunchRequest() + "\n" +
			"Activity finishing: " + isFinishing() + "\n" +
			"Changing configurations: " + isChangingConfigurations() + "\n" +
			"Has window focus: " + hasWindowFocus() + "\n\n" +
			getDeviceDiagnostics();
		writeInternalTextFile(LAST_APP_LIFECYCLE_EVENT_FILE, text);
		appendInternalTextFile(
			LAST_STARTUP_TIMELINE_FILE,
			utcMillis + "\telapsedRealtimeMs=" + elapsedMs + "\tnativeLifecycle=" + safeEvent + "\n"
		);
		Log.i(TAG, "Native lifecycle event: elapsedRealtimeMs=" + elapsedMs + " event=" + safeEvent);
	}

	public boolean recordHandoffEvent(
		String eventName,
		String attemptId,
		String overlayVisible,
		String godotReadiness
	) {
		AndroidHandoffDiagnostics.record(
			getFilesDir(),
			eventName,
			attemptId,
			handoffActivityLifecycle,
			Boolean.toString(hasWindowFocus()),
			overlayVisible,
			godotReadiness
		);
		return true;
	}

	public String getHandoffVisibilityConfirmation() {
		return handoffActivityLifecycle
			+ "\n"
			+ Boolean.toString(hasWindowFocus());
	}

	private void captureHistoricalProcessExitInfo() {
		if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
			writeInternalTextFile(
				LAST_PROCESS_EXIT_INFO_FILE,
				"StS2 Android historical process exit info\n"
					+ "Capture supported: false\n"
					+ "Android SDK: " + Build.VERSION.SDK_INT + "\n"
			);
			return;
		}

		try {
			ActivityManager activityManager = (ActivityManager)getSystemService(Context.ACTIVITY_SERVICE);
			List<ApplicationExitInfo> exits = activityManager == null
				? new ArrayList<>()
				: activityManager.getHistoricalProcessExitReasons(
					getPackageName(),
					0,
					MAX_HISTORICAL_PROCESS_EXITS
				);
			if (exits == null) {
				exits = new ArrayList<>();
			}
			StringBuilder text = new StringBuilder();
			text.append("StS2 Android historical process exit info\n");
			text.append("Captured UTC millis: ").append(System.currentTimeMillis()).append('\n');
			text.append("Package: ").append(getPackageName()).append('\n');
			text.append("Version: ").append(BuildConfig.VERSION_NAME).append(" (").append(BuildConfig.VERSION_CODE).append(")\n");
			text.append("Selected branch: ").append(readSelectedBranchSafely()).append('\n');
			text.append("Previous startup phase: ").append(readPreviousStartupPhase()).append('\n');
			text.append("Previous renderer attempt:\n").append(readInternalTextFile(LAST_RENDERER_ATTEMPT_FILE)).append('\n');
			text.append("Historical exit count: ").append(exits.size()).append('\n');

			for (int index = 0; index < exits.size(); index++) {
				ApplicationExitInfo exit = exits.get(index);
				text.append("\nExit #").append(index + 1).append('\n');
				text.append("Timestamp UTC millis: ").append(exit.getTimestamp()).append('\n');
				text.append("Process: ").append(exit.getProcessName()).append('\n');
				text.append("PID: ").append(exit.getPid()).append('\n');
				text.append("Real UID: ").append(exit.getRealUid()).append('\n');
				text.append("Package UID: ").append(exit.getPackageUid()).append('\n');
				text.append("Defining UID: ").append(exit.getDefiningUid()).append('\n');
				text.append("Reason: ").append(processExitReasonName(exit.getReason())).append(" (").append(exit.getReason()).append(")\n");
				text.append("Status: ").append(exit.getStatus()).append('\n');
				text.append("Importance: ").append(exit.getImportance()).append('\n');
				text.append("PSS KiB: ").append(exit.getPss()).append('\n');
				text.append("RSS KiB: ").append(exit.getRss()).append('\n');
				text.append("Description: ").append(sanitizeStartupMarkerValue(exit.getDescription())).append('\n');
				String trace = readProcessExitTrace(exit);
				if (!trace.isEmpty()) {
					text.append("Trace:\n").append(trace).append('\n');
				}
			}

			writeInternalTextFile(LAST_PROCESS_EXIT_INFO_FILE, text.toString());
			Log.i(TAG, "Historical process exit evidence captured: count=" + exits.size());
		} catch (Throwable e) {
			String failure =
				"StS2 Android historical process exit info\n"
					+ "Capture failed: " + e.getClass().getSimpleName() + ": " + sanitizeStartupMarkerValue(e.getMessage()) + "\n";
			writeInternalTextFile(LAST_PROCESS_EXIT_INFO_FILE, failure);
			Log.w(TAG, "Historical process exit evidence capture failed", e);
		}
	}

	// Only called after the Android 11 check in the exit-info capture above.
	@android.annotation.TargetApi(Build.VERSION_CODES.R)
	private String readProcessExitTrace(ApplicationExitInfo exit) {
		try (InputStream trace = exit.getTraceInputStream()) {
			if (trace == null) {
				return "";
			}

			ByteArrayOutputStream out = new ByteArrayOutputStream();
			byte[] buffer = new byte[4096];
			int read;
			while ((read = trace.read(buffer)) != -1 && out.size() < MAX_PROCESS_EXIT_TRACE_BYTES) {
				int remaining = MAX_PROCESS_EXIT_TRACE_BYTES - out.size();
				out.write(buffer, 0, Math.min(read, remaining));
			}
			return out.toString(StandardCharsets.UTF_8.name());
		} catch (Throwable e) {
			return "<trace unavailable:" + e.getClass().getSimpleName() + ">";
		}
	}

	private String processExitReasonName(int reason) {
		switch (reason) {
			case ApplicationExitInfo.REASON_EXIT_SELF:
				return "exit self";
			case ApplicationExitInfo.REASON_SIGNALED:
				return "signaled";
			case ApplicationExitInfo.REASON_LOW_MEMORY:
				return "low memory";
			case ApplicationExitInfo.REASON_CRASH:
				return "Java crash";
			case ApplicationExitInfo.REASON_CRASH_NATIVE:
				return "native crash";
			case ApplicationExitInfo.REASON_ANR:
				return "ANR";
			case ApplicationExitInfo.REASON_INITIALIZATION_FAILURE:
				return "initialization failure";
			case ApplicationExitInfo.REASON_PERMISSION_CHANGE:
				return "permission change";
			case ApplicationExitInfo.REASON_EXCESSIVE_RESOURCE_USAGE:
				return "excessive resource usage";
			case ApplicationExitInfo.REASON_USER_REQUESTED:
				return "user requested";
			case ApplicationExitInfo.REASON_USER_STOPPED:
				return "user stopped";
			case ApplicationExitInfo.REASON_DEPENDENCY_DIED:
				return "dependency died";
			case ApplicationExitInfo.REASON_OTHER:
				return "other";
			case ApplicationExitInfo.REASON_FREEZER:
				return "freezer";
			case ApplicationExitInfo.REASON_PACKAGE_STATE_CHANGE:
				return "package state change";
			case ApplicationExitInfo.REASON_PACKAGE_UPDATED:
				return "package updated";
			default:
				return "unknown";
		}
	}

	private String sanitizeStartupMarkerValue(String value) {
		if (value == null || value.trim().isEmpty()) {
			return "<none>";
		}
		return value.replace('\r', ' ').replace('\n', ' ').trim();
	}

	private String readSelectedBranchSafely() {
		try {
			return readSelectedBranch();
		} catch (Exception e) {
			return "<unavailable:" + e.getClass().getSimpleName() + ">";
		}
	}

	private void writeInternalTextFile(String name, String text) {
		try (FileOutputStream out = new FileOutputStream(new File(getFilesDir(), name))) {
			out.write(text.getBytes("UTF-8"));
		} catch (Exception e) {
			Log.w(TAG, "Failed to write " + name, e);
		}
	}

	private void appendInternalTextFile(String name, String text) {
		try (FileOutputStream out = new FileOutputStream(new File(getFilesDir(), name), true)) {
			out.write(text.getBytes("UTF-8"));
		} catch (Exception e) {
			Log.w(TAG, "Failed to append " + name, e);
		}
	}

	private String readInternalTextFile(String name) {
		File file = new File(getFilesDir(), name);
		if (!file.exists() || !file.isFile()) {
			return "<missing>";
		}
		try (FileInputStream in = new FileInputStream(file)) {
			ByteArrayOutputStream out = new ByteArrayOutputStream();
			byte[] buffer = new byte[4096];
			int read;
			while ((read = in.read(buffer)) != -1 && out.size() < 64 * 1024) {
				out.write(buffer, 0, read);
			}
			return out.toString("UTF-8");
		} catch (Exception e) {
			return "<failed:" + e.getClass().getSimpleName() + ">";
		}
	}

	private File resolveGameDir() {
		String branch = readSelectedBranch();
		return SteamBranchInfo.gameDirectory(getFilesDir(), branch);
	}

	private String readSelectedBranch() {
		File branchFile = LauncherArtifactLayout.selectedBranchFile(getFilesDir());
		if (!branchFile.exists() || !branchFile.isFile()) {
			return "public";
		}
		try (FileInputStream in = new FileInputStream(branchFile);
				ByteArrayOutputStream out = new ByteArrayOutputStream()) {
			byte[] buffer = new byte[128];
			int read;
			while ((read = in.read(buffer)) > 0) {
				out.write(buffer, 0, read);
			}
			String branch = out.toString("UTF-8").trim();
			return branch.isEmpty() ? "public" : branch;
		} catch (Exception e) {
			Log.w(TAG, "Could not read selected game branch", e);
			return "public";
		}
	}

	// First line of the override file this app writes, so it never replaces someone else's.
	private static final String BOOT_SPLASH_OVERRIDE_MARKER = "; Written by StS2 Spirelink";

	/**
	 * Hides the engine's boot image when the game starts.
	 *
	 * Pressing Play restarts the app into the game, and for a moment the engine drew its
	 * default boot image (the Godot logo) between two of the launcher's own "preparing"
	 * screens. The engine reads an optional "override.cfg" from the folder of the main pack and
	 * lets it replace project settings, so this writes one that turns the image off and uses
	 * the launcher's background colour instead. The launcher's own pack already does the same.
	 */
	private void writeBootSplashOverride(File pckFile) {
		try {
			File override = new File(pckFile.getParentFile(), "override.cfg");
			if (override.isFile()) {
				String existing = readSmallTextFile(override, 4096);
				if (existing == null || !existing.startsWith(BOOT_SPLASH_OVERRIDE_MARKER)) {
					Log.i(TAG, "Leaving existing override.cfg untouched");
					return;
				}
			}
			String content = BOOT_SPLASH_OVERRIDE_MARKER + "\n\n[application]\n\n"
				+ "boot_splash/show_image=false\n"
				+ "boot_splash/bg_color=Color(0.039, 0.055, 0.094, 1)\n";
			try (java.io.FileOutputStream out = new java.io.FileOutputStream(override)) {
				out.write(content.getBytes(StandardCharsets.UTF_8));
			}
		} catch (Exception e) {
			// Cosmetic only; the game starts the same without it.
			Log.w(TAG, "Could not write boot splash override", e);
		}
	}

	private void configureMonoForEmulator() {
		// Native x86_64 emulator builds should use the normal Mono execution mode.
		// Forcing interpreter options here can destabilize Godot's Mono startup.
	}

	private String getRuntimeGodotArchDir() {
		String nativeLibraryDir = getApplicationInfo().nativeLibraryDir;
		if (nativeLibraryDir != null) {
			if (nativeLibraryDir.contains("x86_64")) {
				return "x86_64";
			}
			if (nativeLibraryDir.contains("arm64")) {
				return "arm64";
			}
		}

		for (String abi : android.os.Build.SUPPORTED_ABIS) {
			if ("x86_64".equals(abi)) {
				return "x86_64";
			}
			if ("arm64-v8a".equals(abi)) {
				return "arm64";
			}
		}

		return "arm64";
	}

	private boolean isX86Runtime() {
		String nativeLibraryDir = getApplicationInfo().nativeLibraryDir;
		if (nativeLibraryDir != null) {
			return nativeLibraryDir.contains("x86_64");
		}

		for (String abi : android.os.Build.SUPPORTED_ABIS) {
			if (abi != null && abi.contains("x86")) {
				return true;
			}
		}

		return false;
	}

	private void configureTempDirectory() {
		File tempDir = new File(getFilesDir(), "tmp");
		if (!tempDir.exists() && !tempDir.mkdirs()) {
			Log.w(TAG, "Failed to create temp directory: " + tempDir.getAbsolutePath());
			return;
		}

		String tempPath = tempDir.getAbsolutePath();
		System.setProperty("java.io.tmpdir", tempPath);
		try {
			android.system.Os.setenv("TMPDIR", tempPath, true);
			android.system.Os.setenv("TMP", tempPath, true);
			android.system.Os.setenv("TEMP", tempPath, true);
			Log.i(TAG, "Configured native temp directory: " + tempPath);
		} catch (Exception e) {
			Log.w(TAG, "Failed to configure native temp directory", e);
		}
	}

	private File findAssembliesDir() {
		if (!isGamePckReady()) {
			return null;
		}

		File gameDirFile = new File(gameDir);
		if (gameDirFile.exists() && gameDirFile.isDirectory()) {
			File[] children = gameDirFile.listFiles();
			if (children != null) {
				File fallback = null;
				for (File child : children) {
					if (child.isDirectory() && child.getName().startsWith("data_")) {
						String dirName = child.getName();
						Log.i(TAG, "Found assemblies dir candidate: " + dirName);
						if (dirName.contains("android")) {
							if (containsAssemblies(child)) {
								return child;
							}
						}
						if (fallback == null) {
							fallback = child;
						}
					}
				}
				if (fallback != null && containsAssemblies(fallback)) {
					return fallback;
				}
			}
		}
		return null;
	}

	private boolean containsAssemblies(File dir) {
		if (dir == null || !dir.exists() || !dir.isDirectory()) {
			return false;
		}
		File[] files = dir.listFiles((file, name) -> name.endsWith(".dll"));
		return files != null && files.length > 0;
	}

	private boolean isGamePckReady() {
		String branch = readSelectedBranch();
		if (preparedGameFiles == null || !preparedGameFiles.matches(new File(gameDir), branch)) {
			Log.w(TAG, "Selected game launch has no matching worker preparation; returning to launcher");
			return false;
		}
		BranchInstallationState.Result installationState =
			BranchInstallationState.inspect(getFilesDir(), branch);
		if (!installationState.isReady()) {
			Log.w(
				TAG,
				"Selected branch is not launchable: "
					+ installationState.summary()
			);
			return false;
		}
		File pck = new File(gameDir, PCK_FILE);
		if (!pck.exists() || !pck.isFile() || pck.length() < 96) {
			return false;
		}
		if (!isBranchMarkerReady(branch)) {
			return false;
		}

		String actualPckSha256 = preparedGameFiles.sha256(pck);
		if (!installationState.matchesPckSha256(actualPckSha256)) {
			Log.w(
				TAG,
				"Selected game PCK no longer matches its authoritative managed preparation evidence. "
					+ MANAGED_PCK_RECOVERY_MESSAGE
			);
			return false;
		}

		ManagedPckPreparationValidator.Result preparation =
			preparedGameFiles.pckPreparation();
		if (!preparation.isValid()) {
			Log.w(
				TAG,
				"Selected game PCK failed read-only managed preparation validation: "
					+ preparation.problem() + ". " + MANAGED_PCK_RECOVERY_MESSAGE
			);
			return false;
		}
		return true;
	}

	private boolean isRuntimeSlotEvidenceReadyForLaunch(String selectedBranch) {
		File marker = new File(
			getFilesDir(),
			LauncherArtifactLayout.CURRENT_RUNTIME_SLOT_EVIDENCE
		);
		if (!marker.exists() || !marker.isFile()) {
			Log.w(TAG, "Blocking selected game startup because runtime slot evidence is missing: " + marker.getAbsolutePath());
			return false;
		}

		try {
			JSONObject json = new JSONObject(readSmallTextFile(marker, 64 * 1024));
			String markerBranch = json.optString("branch", "");
			boolean branchMatches = markerBranch.equalsIgnoreCase(selectedBranch);
			boolean filesReady = json.optBoolean("filesReady", false);
			boolean playable = json.optBoolean("playable", false);
			boolean runtimeCompatible = json.optBoolean("runtimeCompatible", false);
			boolean patchCompatible = json.optBoolean("patchCompatible", false);
			String markerInstallGeneration = json.optString("installGeneration", "");
			String markerPckSha256 = json.optString("pckSha256", "");
			String markerSourceAssemblySha256 = json.optString("sourceAssemblySha256", "");
			String markerGameIdentityId = json.optString("gameIdentityId", "");
			File installMarker = new File(gameDir, LauncherArtifactLayout.BRANCH_MARKER_FILE);
			String currentInstallGeneration = installMarker.isFile()
				? preparedGameFiles.sha256(installMarker)
				: "";
			File selectedPck = new File(gameDir, PCK_FILE);
			String selectedPckSha256 = selectedPck.isFile()
				? preparedGameFiles.sha256(selectedPck)
				: "";
			File srcDir = findAssembliesDir();
			File selectedSourceAssembly = srcDir == null ? null : new File(srcDir, RUNTIME_PACK_ANDROID_ASSEMBLY);
			String selectedSourceAssemblySha256 = selectedSourceAssembly != null && selectedSourceAssembly.exists() && selectedSourceAssembly.isFile()
				? preparedGameFiles.sha256(selectedSourceAssembly)
				: "";
			boolean pckMatches = !markerPckSha256.trim().isEmpty()
				&& markerPckSha256.equalsIgnoreCase(selectedPckSha256);
			boolean sourceAssemblyMatches = !markerSourceAssemblySha256.trim().isEmpty() && markerSourceAssemblySha256.equalsIgnoreCase(selectedSourceAssemblySha256);
			boolean installGenerationMatches = !markerInstallGeneration.trim().isEmpty()
				&& markerInstallGeneration.equalsIgnoreCase(currentInstallGeneration);
			String currentGameIdentityId = canonicalGameIdentityId(
				selectedBranch,
				currentInstallGeneration,
				selectedPckSha256,
				selectedSourceAssemblySha256
			);
			boolean gameIdentityMatches = !markerGameIdentityId.trim().isEmpty()
				&& markerGameIdentityId.equalsIgnoreCase(currentGameIdentityId);
			if (branchMatches && filesReady && playable && runtimeCompatible && patchCompatible && installGenerationMatches && pckMatches && sourceAssemblyMatches && gameIdentityMatches) {
				Log.i(TAG, "Runtime slot evidence ready for selected game startup: gameIdentity=" + json.optString("gameIdentityId", "") + " branch=" + markerBranch);
				return true;
			}
			Log.w(
				TAG,
				"Blocking selected game startup because runtime slot evidence is not playable: "
					+ "selectedBranch=" + selectedBranch
					+ " markerBranch=" + markerBranch
					+ " filesReady=" + filesReady
					+ " playable=" + playable
					+ " runtimeCompatible=" + runtimeCompatible
					+ " patchCompatible=" + patchCompatible
					+ " installGenerationMatches=" + installGenerationMatches
					+ " pckMatches=" + pckMatches
					+ " sourceAssemblyMatches=" + sourceAssemblyMatches
					+ " gameIdentityMatches=" + gameIdentityMatches
					+ " readinessProblem=" + json.optString("readinessProblem", "")
					+ " runtimePackStatus=" + json.optString("runtimePackUsabilityStatus", "")
					+ " patchStatus=" + json.optString("patchCompatibilityStatus", "")
			);
			return false;
		} catch (Exception e) {
			Log.w(TAG, "Blocking selected game startup because runtime slot evidence is unreadable: " + marker.getAbsolutePath(), e);
			return false;
		}
	}

	private boolean isBranchMarkerReady(String branch) {
		File marker = new File(gameDir, LauncherArtifactLayout.BRANCH_MARKER_FILE);
		if (!marker.exists() || !marker.isFile()) {
			return "public".equalsIgnoreCase(branch);
		}

		try (BufferedReader reader = new BufferedReader(new FileReader(marker))) {
			String line;
			while ((line = reader.readLine()) != null) {
				if (!line.regionMatches(true, 0, "Branch:", 0, "Branch:".length())) {
					continue;
				}
				String markerBranch = line.substring("Branch:".length()).trim();
				boolean ready = markerBranch.equalsIgnoreCase(branch);
				if (!ready) {
					Log.w(TAG, "Steam branch marker mismatch: selected=" + branch + " marker=" + markerBranch);
				}
				return ready && ("public".equalsIgnoreCase(branch) || (hasInstallSlotProvenance(marker, branch) && hasDepotManifestProvenance(marker) && hasBranchIntegrityProvenance(marker)));
			}
			Log.w(TAG, "Steam branch marker has no Branch line: " + marker.getAbsolutePath());
		} catch (IOException e) {
			Log.w(TAG, "Failed to read Steam branch marker: " + marker.getAbsolutePath(), e);
		}

		return false;
	}

	private boolean hasDepotManifestProvenance(File marker) {
		return depotManifestCount(marker) > 0;
	}

	private boolean hasBranchIntegrityProvenance(File marker) {
		return markerHasValue(marker, "Depot manifests matching public count:")
			&& markerHasValue(marker, "Depot manifests differing from public count:")
			&& markerHasValue(marker, "Depot manifests without public comparison count:")
			&& markerHasValue(marker, "Depot manifests inherited from public count:")
			&& markerHasValue(marker, "Depot manifests missing selected branch manifest count:");
	}

	private boolean markerHasValue(File marker, String prefix) {
		return !readMarkerValue(marker, prefix).isEmpty();
	}

	private boolean hasInstallSlotProvenance(File marker, String branch) {
		return SteamBranchInfo.installSlotKind(branch).equalsIgnoreCase(readMarkerValue(marker, "Install slot kind:"))
			&& normalizeMarkerPath(SteamBranchInfo.installSlotDirectory(getFilesDir(), branch).getAbsolutePath()).equalsIgnoreCase(
				normalizeMarkerPath(readMarkerValue(marker, "Install slot directory:"))
			);
	}

	private String readMarkerValue(File marker, String prefix) {
		if (marker == null || !marker.exists() || !marker.isFile()) {
			return "";
		}

		try (BufferedReader reader = new BufferedReader(new FileReader(marker))) {
			String line;
			while ((line = reader.readLine()) != null) {
				if (line.regionMatches(true, 0, prefix, 0, prefix.length())) {
					return line.substring(prefix.length()).trim();
				}
			}
		} catch (IOException e) {
			Log.w(TAG, "Failed to inspect Steam branch marker install slot provenance: " + marker.getAbsolutePath(), e);
		}

		return "";
	}

	private String normalizeMarkerPath(String path) {
		if (path == null || path.trim().isEmpty() || path.startsWith("<")) {
			return "";
		}

		String normalized = path.trim().replace('\\', '/');
		while (normalized.endsWith("/") && normalized.length() > 1) {
			normalized = normalized.substring(0, normalized.length() - 1);
		}

		String packageName = getPackageName();
		String dataDataRoot = "/data/data/" + packageName;
		String dataUserRoot = "/data/user/0/" + packageName;
		if (normalized.equals(dataDataRoot) || normalized.startsWith(dataDataRoot + "/")) {
			normalized = dataUserRoot + normalized.substring(dataDataRoot.length());
		}
		return normalized;
	}

	private int depotManifestCount(File marker) {
		if (marker == null || !marker.exists() || !marker.isFile()) {
			return 0;
		}

		try (BufferedReader reader = new BufferedReader(new FileReader(marker))) {
			int count = 0;
			String line;
			while ((line = reader.readLine()) != null) {
				if (line.regionMatches(true, 0, "Depot manifest:", 0, "Depot manifest:".length())) {
					count++;
				}
			}
			return count;
		} catch (IOException e) {
			Log.w(TAG, "Failed to inspect Steam branch marker depot provenance: " + marker.getAbsolutePath(), e);
		}
		return 0;
	}

	// Extracts a single file from APK assets to the files directory.
	private void extractAssetFile(String assetPath, String destName) {
		File dest = new File(getFilesDir(), destName);
		if (dest.exists())
			return;
		try (InputStream in = getAssets().open(assetPath);
				OutputStream out = new FileOutputStream(dest)) {
			byte[] buf = new byte[4096];
			int len;
			while ((len = in.read(buf)) > 0) {
				out.write(buf, 0, len);
			}
		} catch (IOException e) {
			Log.w(TAG, "Failed to extract " + assetPath, e);
		}
	}

	@Override
	public List<String> getCommandLine() {
		List<String> commands = new ArrayList<>(super.getCommandLine());
		setAndroidFilesDirMode();
		File pckFile = new File(gameDir, PCK_FILE);
		String selectedBranch = readSelectedBranch();
		boolean pendingGameLaunch = hasPendingGameLaunchRequest();
		File branchMarker = new File(gameDir, LauncherArtifactLayout.BRANCH_MARKER_FILE);
		Log.i(TAG, "Selected Steam branch for startup: " + selectedBranch);
		Log.i(TAG, "Selected Steam branch note for startup: " + SteamBranchInfo.selectorHelpText(selectedBranch));
		Log.i(TAG, "Selected game version slot kind for startup: " + SteamBranchInfo.installSlotKind(selectedBranch));
		Log.i(TAG, "Selected game version slot directory for startup: " + SteamBranchInfo.installSlotDirectory(getFilesDir(), selectedBranch).getAbsolutePath());
		Log.i(TAG, "Resolved startup game directory: " + gameDir);
		Log.i(TAG, "Selected game PCK for startup: " + describeGamePck(pckFile, false));
		Log.i(TAG, "Steam branch marker install slot kind for startup: " + readMarkerValue(branchMarker, "Install slot kind:"));
		Log.i(TAG, "Steam branch marker expected install slot kind for startup: " + SteamBranchInfo.installSlotKind(selectedBranch));
		Log.i(TAG, "Steam branch marker install slot directory for startup: " + readMarkerValue(branchMarker, "Install slot directory:"));
		Log.i(TAG, "Steam branch marker expected install slot directory for startup: " + SteamBranchInfo.installSlotDirectory(getFilesDir(), selectedBranch).getAbsolutePath());
		Log.i(TAG, "Steam branch marker has matching install slot provenance for startup: " + hasInstallSlotProvenance(branchMarker, selectedBranch));
		Log.i(TAG, "Steam branch marker has depot manifests for startup: " + hasDepotManifestProvenance(branchMarker));
		Log.i(TAG, "Steam branch marker has branch integrity provenance for startup: " + hasBranchIntegrityProvenance(branchMarker));
		Log.i(TAG, "Steam branch marker depot manifest entries for startup: " + depotManifestCount(branchMarker));
		boolean branchMarkerReady = isBranchMarkerReady(selectedBranch);
		boolean gamePckReady = pendingGameLaunch && isGamePckReady();
		Log.i(TAG, "Steam branch marker ready for startup: " + branchMarkerReady);
		boolean gameLaunchRequested = branchMarkerReady && gamePckReady && consumeGameLaunchRequest();
		boolean runtimeSlotReady = gameLaunchRequested && isRuntimeSlotEvidenceReadyForLaunch(selectedBranch);
		Log.i(TAG, "Runtime slot evidence ready for startup: " + runtimeSlotReady);
		boolean launchRequested = gameLaunchRequested && runtimeSlotReady;
		if (launcherImeController != null) {
			launcherImeController.setLauncherUiActive(
				!launchRequested,
				"native-command-line-route"
			);
		}
		if (gamePckReady && !branchMarkerReady) {
			Log.w(TAG, "Blocking selected game version startup because branch marker provenance is missing or mismatched; returning to launcher instead of falling back to another branch.");
		}
		if (gameLaunchRequested && !runtimeSlotReady) {
			Log.w(TAG, "Blocking selected game version startup because runtime slot evidence is missing, stale, or not playable; returning to launcher instead of mounting the selected PCK.");
		}
		setAutoLaunchGameMode(launchRequested);
		setSteamKitDebugLogMode();
		if (launchRequested) {
			setLauncherBootstrapMode(false);
			boolean safeLaunch = consumeSafeGameLaunchRequest();
			setAutoSafeLaunchMode(safeLaunch);
			AndroidRendererPolicy.Plan rendererPlan = AndroidRendererPolicy.resolve(
				readInternalTextFile(RENDERER_MODE_FILE),
				safeLaunch,
				readInternalTextFile(GRAPHICS_DEVICE_FILE)
			);
			rendererPlan.appendCommandLine(commands);
			recordRendererAttempt(rendererPlan, safeLaunch);
			Log.i(TAG, "Android renderer policy: " + rendererPlan.description());
			// Verbose engine logging costs time on every frame that logs (every resource load,
			// every shader). Only Safe Start, the troubleshooting launch, keeps it.
			if (safeLaunch) {
				commands.add("--verbose");
				Log.i(TAG, "Enabled verbose Godot logging for Safe Start");
			}
			if (isX86Runtime()) {
				commands.add("--audio-driver");
				commands.add("Dummy");
				Log.i(TAG, "Using dummy audio driver for x86 emulator");
			}
			writeBootSplashOverride(pckFile);
			commands.add("--main-pack");
			commands.add(pckFile.getAbsolutePath());
			Log.i(TAG, "Loading PCK from: " + pckFile.getAbsolutePath());
		} else {
			setAutoSafeLaunchMode(false);
			// Start in the launcher unless a one-shot game launch was requested; use bootstrap PCK so Godot can initialize for the
			// launcher.
			setLauncherBootstrapMode(true);
			String bootstrapPck = extractBootstrapPck();
			if (bootstrapPck != null) {
				commands.add("--main-pack");
				commands.add(bootstrapPck);
				Log.i(TAG, "Using bootstrap PCK for launcher-only mode");
			}
		}
		return commands;
	}

	private void setLauncherBootstrapMode(boolean enabled) {
		try {
			android.system.Os.setenv(ENV_LAUNCHER_BOOTSTRAP, enabled ? "1" : "0", true);
			Log.i(TAG, "Launcher bootstrap mode: " + enabled);
		} catch (Exception e) {
			Log.w(TAG, "Failed to set launcher bootstrap mode", e);
		}
	}

	private void setAndroidFilesDirMode() {
		try {
			String filesDir = getFilesDir().getAbsolutePath();
			android.system.Os.setenv(ENV_ANDROID_FILES_DIR, filesDir, true);
			Log.i(TAG, "Android files dir env: " + filesDir);
		} catch (Exception e) {
			Log.w(TAG, "Failed to set Android files dir env", e);
		}
	}

	private void setAutoLaunchGameMode(boolean enabled) {
		try {
			android.system.Os.setenv(ENV_AUTO_LAUNCH_GAME, enabled ? "1" : "0", true);
			Log.i(TAG, "Auto-launch game mode: " + enabled);
		} catch (Exception e) {
			Log.w(TAG, "Failed to set auto-launch game mode", e);
		}
	}

	private void setAutoSafeLaunchMode(boolean enabled) {
		try {
			android.system.Os.setenv(ENV_AUTO_SAFE_LAUNCH, enabled ? "1" : "0", true);
			Log.i(TAG, "Auto-safe-launch mode: " + enabled);
		} catch (Exception e) {
			Log.w(TAG, "Failed to set auto-safe-launch mode", e);
		}
	}

	private String readPreviousStartupPhase() {
		File marker = new File(getFilesDir(), "last_game_start_incomplete");
		if (!marker.exists()) {
			return "<none>";
		}

		try (BufferedReader reader = new BufferedReader(new FileReader(marker))) {
			reader.readLine();
			String phase = reader.readLine();
			return sanitizeStartupMarkerValue(phase);
		} catch (IOException e) {
			Log.w(TAG, "Failed to read previous startup marker", e);
			return "<unavailable:" + e.getClass().getSimpleName() + ">";
		}
	}

	private void recordRendererAttempt(
		AndroidRendererPolicy.Plan rendererPlan,
		boolean safeLaunch
	) {
		String text =
			"StS2 Android renderer attempt\n"
				+ "UTC millis: " + System.currentTimeMillis() + "\n"
				+ "Package: " + getPackageName() + "\n"
				+ "Version: " + BuildConfig.VERSION_NAME + " (" + BuildConfig.VERSION_CODE + ")\n"
				+ "Selected branch: " + readSelectedBranchSafely() + "\n"
				+ "Saved preference: " + rendererPlan.preference() + "\n"
				+ "Effective mode: " + rendererPlan.effectiveMode() + "\n"
				+ "Safe Start requested: " + safeLaunch + "\n"
				+ "Safe Start renderer override: " + rendererPlan.safeLaunchOverride() + "\n"
				+ "PowerVR compatibility active: " + rendererPlan.powerVrCompatibility() + "\n"
				+ "Policy: " + rendererPlan.description() + "\n"
				+ "Previous startup phase: " + readPreviousStartupPhase() + "\n";
		writeInternalTextFile(LAST_RENDERER_ATTEMPT_FILE, text);
	}

    private static AndroidLaunchRestartStore launchRestartStore;
    private String bootRestartRequest = "";

    // The store is static, so the lock is the class: an instance lock would let two activity
    // instances (overlapping during a restart) each create one.
    private AndroidLaunchRestartStore restartStore() {
        synchronized (GodotApp.class) {
            return restartStoreLocked();
        }
    }

    private AndroidLaunchRestartStore restartStoreLocked() {
        if (launchRestartStore == null) {
            SharedPreferences prefs = getSharedPreferences(PREFS_NAME, MODE_PRIVATE);
            launchRestartStore = new AndroidLaunchRestartStore(new AndroidLaunchRestartStore.Storage() {
                public String read() { return prefs.getString(AndroidLaunchRestartStore.KEY, ""); }
                public boolean write(String value) {
                    return prefs.edit().putString(AndroidLaunchRestartStore.KEY, value)
                        .remove(KEY_LAUNCH_GAME_ON_NEXT_START).remove(KEY_SAFE_LAUNCH_ON_NEXT_START).commit();
                }
            });
        }
        return launchRestartStore;
    }

    private boolean consumeGameLaunchRequest() {
        migrateLegacyRestartRequest();
        bootRestartRequest = restartStore().claim(readSelectedBranch(), System.currentTimeMillis());
        if (bootRestartRequest.isEmpty()) return false;
        try {
            JSONObject request = new JSONObject(bootRestartRequest);
            if (request.optBoolean("legacy", false)) return true;
            JSONObject evidence = new JSONObject(readSmallTextFile(new File(getFilesDir(),
                LauncherArtifactLayout.CURRENT_RUNTIME_SLOT_EVIDENCE), 64 * 1024));
            return request.getString("gameIdentityId").equals(evidence.optString("gameIdentityId"))
                && request.getString("generation").equals(evidence.optString("installGeneration"))
                && runtimePackIdentityProblem(LauncherArtifactLayout.runtimePackDirectory(getFilesDir(), readSelectedBranch()),
                    request.getString("gameIdentityId"), request.getString("runtimePackId")).isEmpty();
        } catch (Exception error) { return false; }
    }

    private void migrateLegacyRestartRequest() {
        SharedPreferences prefs = getSharedPreferences(PREFS_NAME, MODE_PRIVATE);
        if (!prefs.getString(AndroidLaunchRestartStore.KEY, "").isEmpty()) return;
        Intent intent = getIntent();
        boolean game = prefs.getBoolean(KEY_LAUNCH_GAME_ON_NEXT_START, false)
            || (intent != null && intent.getBooleanExtra(EXTRA_LAUNCH_GAME_ON_START, false));
        if (!game) return;
        try {
            boolean safe = hasPendingSafeGameLaunchRequest();
            JSONObject request = new JSONObject().put("version", 1).put("legacy", true)
                .put("attemptId", java.util.UUID.randomUUID().toString()).put("branch", readSelectedBranch())
                .put("safe", safe).put("createdAtUnixMs", System.currentTimeMillis()).put("state", "pending");
            String problem = restartStore().accept(request.toString(), true, System.currentTimeMillis());
            if (problem.isEmpty() && intent != null) {
                intent.removeExtra(EXTRA_LAUNCH_GAME_ON_START);
                intent.removeExtra(EXTRA_SAFE_LAUNCH_ON_START);
            }
        } catch (Exception error) { Log.w(TAG, "Legacy restart migration failed", error); }
    }

    private boolean hasPendingGameLaunchRequest() {
        String request = getSharedPreferences(PREFS_NAME, MODE_PRIVATE).getString(AndroidLaunchRestartStore.KEY, "");
        if (!request.isEmpty()) {
            return AndroidLaunchRestartStore.isPending(request, System.currentTimeMillis());
        }
        Intent intent = getIntent();
        return (intent != null && intent.getBooleanExtra(EXTRA_LAUNCH_GAME_ON_START, false))
            || getSharedPreferences(PREFS_NAME, MODE_PRIVATE).getBoolean(KEY_LAUNCH_GAME_ON_NEXT_START, false);
    }

    private boolean hasPendingSafeGameLaunchRequest() {
        String durable = getSharedPreferences(PREFS_NAME, MODE_PRIVATE).getString(AndroidLaunchRestartStore.KEY, "");
        if (!durable.isEmpty()) {
            return AndroidLaunchRestartStore.isPendingSafe(durable, System.currentTimeMillis());
        }
        Intent intent = getIntent();
        return (intent != null && intent.getBooleanExtra(EXTRA_SAFE_LAUNCH_ON_START, false))
            || getSharedPreferences(PREFS_NAME, MODE_PRIVATE).getBoolean(KEY_SAFE_LAUNCH_ON_NEXT_START, false);
    }

	private boolean consumeBootTransitionSkipExtra() {
		Intent intent = getIntent();
		if (intent == null
			|| !intent.getBooleanExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA, false)) {
			return false;
		}

		intent.removeExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA);
		return true;
	}

    private boolean consumeSafeGameLaunchRequest() {
        try { return new JSONObject(bootRestartRequest).getBoolean("safe"); }
        catch (Exception error) { return false; }
    }

    public String consumeLaunchRestartRequest() { return restartStore().consume(); }

	private String extractBootstrapPck() {
		File dest = new File(getFilesDir(), "bootstrap.pck");
		try (InputStream in = getAssets().open("bootstrap.pck");
				OutputStream out = new FileOutputStream(dest)) {
			byte[] buf = new byte[4096];
			int len;
			while ((len = in.read(buf)) > 0) {
				out.write(buf, 0, len);
			}
			return dest.getAbsolutePath();
		} catch (IOException e) {
			Log.e(TAG, "Failed to extract bootstrap PCK", e);
			return null;
		}
	}

	@Override
	protected void onStart() {
		super.onStart();
		handoffActivityLifecycle = "started";
		recordAppLifecycleEvent("activity onStart");
	}

	@Override
	protected void onResume() {
		// Set before super.onResume(): that queues the engine's focus-in, which makes the launcher
		// read this state (LauncherOperationLifecycleMonitor), and it must already say resumed.
		handoffActivityLifecycle = "resumed";
		super.onResume();
		if (launcherUpdater != null) launcherUpdater.resume();
		if (launcherImeController != null) {
			launcherImeController.onResume();
		}
		recordAppLifecycleEvent("activity onResume");
		// On screen again: the engine's own frames flush the shader queue from here on. The queued
		// tick is removed too, so a quick pause/resume can't leave two tick loops running.
		backgroundPumpActive = false;
		backgroundPumpHandler.removeCallbacks(backgroundPumpTick);
		// Android may reset the display mode while the app was away.
		if (targetFrameRate > 0) RefreshRateController.apply(this, targetFrameRate);
	}

	@Override
	protected void onPause() {
		if (launcherUpdater != null) launcherUpdater.pause();
		handoffActivityLifecycle = "paused";
		recordAppLifecycleEvent("activity onPause");
		if (launcherImeController != null) {
			launcherImeController.onPause();
		}
		super.onPause();
		startBackgroundPumpIfRequested();
	}

	// ---- Background shader pump -------------------------------------------------------------
	//
	// Why: the engine only runs while the app is on screen. Off screen its render thread stops
	// drawing frames, and with it stops working through the queue of rendering commands that
	// resource loads add. Shader compiles sit in that queue, so the shader warmup stalled the
	// moment the player switched away.
	//
	// How: the render thread still runs "events" queued on it while paused (see the engine's
	// VkThread.run). While a warmup asks for it and the app is paused, this queues one event at a
	// time that empties the engine's two work queues (EnginePump): rendering commands, which
	// start the queued shader compiles, and deferred calls, which resource loads finished on
	// another thread wait for. Nothing is drawn (no screen exists while paused, so drawing is
	// exactly what must not happen).

	// Pause between two pump events, so the render thread is not kept busy for nothing.
	private static final long BACKGROUND_PUMP_INTERVAL_MS = 50L;
	// Instance id of the RenderingServer object, set by C#; 0 = no warmup wants the pump.
	private volatile long backgroundPumpTargetId;
	private volatile boolean backgroundPumpActive;
	private volatile boolean backgroundPumpEventInFlight;
	// Count of completed flushes, for the log (proves the pump runs while off screen).
	private volatile int backgroundPumpFlushes;
	private final android.os.Handler backgroundPumpHandler = new android.os.Handler(android.os.Looper.getMainLooper());
	private final Runnable backgroundPumpTick = this::backgroundPumpTick;

	/** Called from C# when a shader warmup starts (target id) and ends (0). */
	public void setBackgroundEnginePump(long renderingServerId) {
		backgroundPumpTargetId = renderingServerId;
		if (renderingServerId == 0L) {
			backgroundPumpActive = false;
		} else if ("paused".equals(handoffActivityLifecycle) || "stopped".equals(handoffActivityLifecycle)) {
			// Requested while already off screen.
			runOnUiThread(this::startBackgroundPumpIfRequested);
		}
	}

	private void startBackgroundPumpIfRequested() {
		// A start queued just before onDestroy would otherwise keep ticking a torn-down engine.
		if (isDestroyed() || "destroyed".equals(handoffActivityLifecycle)) {
			return;
		}
		if (backgroundPumpTargetId == 0L || backgroundPumpActive) {
			return;
		}
		backgroundPumpActive = true;
		Log.i(TAG, "Background shader pump started");
		backgroundPumpHandler.removeCallbacks(backgroundPumpTick); // one loop only
		backgroundPumpHandler.post(backgroundPumpTick);
	}

	private void backgroundPumpTick() {
		long target = backgroundPumpTargetId;
		if (!backgroundPumpActive || target == 0L) {
			backgroundPumpActive = false;
			Log.i(TAG, "Background shader pump stopped");
			return;
		}
		org.godotengine.godot.Godot godot = getGodot();
		// One event in flight at a time: a flush can take a second when it compiles shaders,
		// and piling up events behind it would only make the render thread busier on return.
		if (godot != null && !backgroundPumpEventInFlight) {
			backgroundPumpEventInFlight = true;
			godot.runOnRenderThread(() -> {
				try {
					if (backgroundPumpActive) {
						// Both queues (rendering commands and deferred calls); an engine without
						// the Spirelink patch only offers the rendering one.
						if (!EnginePump.flushPendingWork()) {
							org.godotengine.godot.variant.Callable.call(target, "force_sync");
						}
						backgroundPumpFlushes++;
						if (backgroundPumpFlushes == 1 || backgroundPumpFlushes % 200 == 0) {
							Log.i(TAG, "Background shader pump flushes: " + backgroundPumpFlushes);
						}
					}
				} catch (Throwable t) {
					// Never let the pump take the app down; stop it instead.
					Log.w(TAG, "Background shader pump call failed; stopping the pump", t);
					backgroundPumpActive = false;
				} finally {
					backgroundPumpEventInFlight = false;
				}
			});
		}
		backgroundPumpHandler.postDelayed(backgroundPumpTick, BACKGROUND_PUMP_INTERVAL_MS);
	}

	@Override
	protected void onStop() {
		handoffActivityLifecycle = "stopped";
		recordAppLifecycleEvent("activity onStop");
		super.onStop();
	}

	@Override
	public void onWindowFocusChanged(boolean hasFocus) {
		super.onWindowFocusChanged(hasFocus);
		if (launcherImeController != null) {
			launcherImeController.onWindowFocusChanged(hasFocus);
		}
		recordAppLifecycleEvent(hasFocus ? "window focus gained" : "window focus lost");
	}

	@Override
	protected void onDestroy() {
		if (launcherUpdater != null) launcherUpdater.destroy();
		handoffActivityLifecycle = "destroyed";
		recordAppLifecycleEvent("activity onDestroy");
		// Leaving for good: the game and its connection end with the activity.
		if (isFinishing()) stopMultiplayerKeepAlive();
		if (bootTransitionController != null) {
			bootTransitionController.destroy();
			bootTransitionController = null;
		}
		clearSteamLoginCredentialPanel();
		if (launcherImeController != null) {
			launcherImeController.destroy();
			launcherImeController = null;
		}
		if (multicastLock != null && multicastLock.isHeld()) {
			multicastLock.release();
			Log.i(TAG, "WiFi MulticastLock released");
		}
		closeFmodAndroid();
		// The pump's ticks and the static instance would otherwise keep this destroyed activity
		// (and its whole view tree) in memory.
		backgroundPumpActive = false;
		backgroundPumpHandler.removeCallbacksAndMessages(null);
		if (instance == this) instance = null;
		super.onDestroy();
	}

	public static GodotApp getInstance() {
		return instance;
	}

	public void notifyLauncherFirstFrameReady() {
		runOnUiThread(() -> {
			// Created here too: when this callback came before notifyLauncherUiActive, the
			// updater didn't exist yet and the automatic update check was skipped for that start.
			// A result that arrives before the launcher is active waits for it (updater.deliver).
			if (launcherUpdater == null) launcherUpdater = new AndroidLauncherUpdater(this);
			launcherUpdater.check(false);
		});
		if (bootTransitionController != null) {
			bootTransitionController.notifyLauncherReady();
		} else {
			recordStartupPhase("boot transition launcher-ready", "controller unavailable");
		}
	}

	public void notifyLauncherUiActive(boolean active) {
		runOnUiThread(() -> {
			if (launcherUpdater == null) launcherUpdater = new AndroidLauncherUpdater(this);
			launcherUpdater.setLauncherActive(active);
		});
		if (launcherImeController != null) {
			launcherImeController.setLauncherUiActive(active, "managed-launcher-ui");
		}
	}

	public void notifyLauncherTextEditingRequested(boolean requested) {
		if (launcherImeController != null) {
			launcherImeController.onTextEditingRequested(
				requested,
				"managed-line-edit"
			);
		}
	}

	private void onBootTransitionPresentationRemoved() {
		if (launcherImeController != null) {
			launcherImeController.onBootTransitionCleanup();
		}
	}

	public String getGameDir() {
		return gameDir;
	}

    public void checkLauncherAppUpdates(boolean manual) {
        runOnUiThread(() -> {
            if (launcherUpdater == null) launcherUpdater = new AndroidLauncherUpdater(this);
            launcherUpdater.check(manual);
        });
    }

	public String getVersionName() {
		return BuildConfig.VERSION_NAME;
	}

	// Absolute path of a native library packaged in the APK, for code that loads it from .NET
	// (the Steam P2P transport). Android unpacks them into this app's native library folder.
	public String getNativeLibraryPath(String fileName) {
		String dir = getApplicationInfo().nativeLibraryDir;
		return dir == null ? "" : new File(dir, fileName).getAbsolutePath();
	}

	// The game's FPS limit, so the screen runs at a refresh rate that paces it evenly
	// (RefreshRateController). 0 = never set: Android's default mode.
	private volatile int targetFrameRate;

	public void setTargetFrameRate(int fps) {
		targetFrameRate = fps;
		RefreshRateController.apply(this, fps);
	}

	// The "Slay the Spire 2 (Unofficial)" icon, switched on and off from Settings > Graphics.
	// It is a home-screen shortcut with the game's own icon (copied from the player's game
	// files, see UnofficialGameShortcut); the app-drawer entry with Spirelink's generic icon
	// (the UnofficialGameLauncher alias) is only the fallback for launchers that can't pin.
	private static final String UNOFFICIAL_ICON_PREF = "unofficial_game_icon_enabled";
	// v2: the first version marked it offered after one try, which an app restart could cut short.
	private static final String UNOFFICIAL_SHORTCUT_OFFERED_PREF = "unofficial_game_shortcut_offered_v2";
	private static final String UNOFFICIAL_SHORTCUT_OFFERS_PREF = "unofficial_game_shortcut_offers";

	public boolean isUnofficialGameIconEnabled() {
		android.content.SharedPreferences prefs = getSharedPreferences("sts2mobile", MODE_PRIVATE);
		if (prefs.contains(UNOFFICIAL_ICON_PREF)) {
			return prefs.getBoolean(UNOFFICIAL_ICON_PREF, false);
		}
		// Before the setting was stored: it switched UnofficialGameActivity itself on and off.
		int state = getPackageManager().getComponentEnabledSetting(
			new android.content.ComponentName(this, UnofficialGameActivity.class));
		return state == android.content.pm.PackageManager.COMPONENT_ENABLED_STATE_ENABLED;
	}

	public void setUnofficialGameIconEnabled(boolean enabled) {
		getSharedPreferences("sts2mobile", MODE_PRIVATE).edit().putBoolean(UNOFFICIAL_ICON_PREF, enabled).apply();
		// Android asks the player to confirm adding the shortcut.
		boolean shortcut = false;
		try {
			if (enabled) {
				shortcut = UnofficialGameShortcut.requestOrEnable(this);
			} else {
				UnofficialGameShortcut.disable(this);
			}
		} catch (Throwable t) {
			Log.w(TAG, "Unofficial shortcut update failed", t);
		}
		// DONT_KILL_APP: toggling it must not end the game.
		getPackageManager().setComponentEnabledSetting(
			// The alias is named after the code's package (com.game.sts2launcher), which is not
			// the app's ID (getPackageName()).
			new android.content.ComponentName(this, UnofficialGameActivity.class.getPackage().getName() + ".UnofficialGameLauncher"),
			enabled && !shortcut
				? android.content.pm.PackageManager.COMPONENT_ENABLED_STATE_ENABLED
				: android.content.pm.PackageManager.COMPONENT_ENABLED_STATE_DEFAULT,
			android.content.pm.PackageManager.DONT_KILL_APP);
	}

	// Called from C# at the main menu: offers the shortcut once, by itself, so players don't
	// have to find the setting (Android shows its own "Add to home screen?" box).
	public void offerUnofficialGameShortcutOnce() {
		try {
			android.content.SharedPreferences prefs = getSharedPreferences("sts2mobile", MODE_PRIVATE);
			if (prefs.getBoolean(UNOFFICIAL_SHORTCUT_OFFERED_PREF, false)) {
				return;
			}
			// Turned on with an older version (the drawer entry, which is now off by default):
			// carry it over, as the shortcut or, where that can't be made, the drawer entry.
			if (!prefs.contains(UNOFFICIAL_ICON_PREF) && isUnofficialGameIconEnabled()) {
				prefs.edit().putBoolean(UNOFFICIAL_SHORTCUT_OFFERED_PREF, true).apply();
				Log.i(TAG, "Unofficial shortcut: carrying over the icon setting from an older version");
				setUnofficialGameIconEnabled(true);
				return;
			}
			if (!UnofficialGameShortcut.canPin(this)) {
				return;
			}
			// Offered at most twice, and never again once it's on the home screen: Android doesn't
			// say whether the player saw the box (it closes if the app restarts underneath it).
			if (UnofficialGameShortcut.isPinned(this)) {
				prefs.edit().putBoolean(UNOFFICIAL_SHORTCUT_OFFERED_PREF, true).apply();
				return;
			}
			int offers = prefs.getInt(UNOFFICIAL_SHORTCUT_OFFERS_PREF, 0) + 1;
			prefs.edit()
				.putInt(UNOFFICIAL_SHORTCUT_OFFERS_PREF, offers)
				.putBoolean(UNOFFICIAL_SHORTCUT_OFFERED_PREF, offers >= 2)
				.apply();
			Log.i(TAG, "Unofficial shortcut: offering it (" + offers + " of 2)");
			setUnofficialGameIconEnabled(true);
		} catch (Throwable t) {
			Log.w(TAG, "Unofficial shortcut offer failed", t);
		}
	}

	// Called from C# when the game icon file changed (a game update changed the icon).
	public void refreshUnofficialGameShortcut() {
		try {
			UnofficialGameShortcut.refresh(this);
		} catch (Throwable t) {
			Log.w(TAG, "Unofficial shortcut refresh failed", t);
		}
	}

	// For crash reports: a report is only offered for the build that wrote it.
	public int getVersionCode() {
		return BuildConfig.VERSION_CODE;
	}

	public boolean isDeferredPreloadExperimentEnabled() {
		return deferredPreloadExperimentEnabled;
	}

	private boolean readDeferredPreloadExperimentSetting() {
		try {
			return android.provider.Settings.Global.getInt(
				getContentResolver(),
				DEFERRED_PRELOAD_EXPERIMENT_SETTING,
				0
			) == 1;
		} catch (Exception e) {
			Log.w(TAG, "Deferred preload experiment setting unavailable; using normal loading", e);
			return false;
		}
	}

	public String getDeviceDiagnostics() {
		StringBuilder text = new StringBuilder();
		text.append("Android device diagnostics\n");
		text.append("manufacturer=").append(safeDeviceValue(Build.MANUFACTURER)).append('\n');
		text.append("brand=").append(safeDeviceValue(Build.BRAND)).append('\n');
		text.append("model=").append(safeDeviceValue(Build.MODEL)).append('\n');
		text.append("device=").append(safeDeviceValue(Build.DEVICE)).append('\n');
		text.append("product=").append(safeDeviceValue(Build.PRODUCT)).append('\n');
		text.append("sdk=").append(Build.VERSION.SDK_INT).append('\n');
		text.append("release=").append(safeDeviceValue(Build.VERSION.RELEASE)).append('\n');
		text.append("supportedAbis=").append(String.join(",", Build.SUPPORTED_ABIS)).append('\n');
		text.append("availableProcessors=").append(Runtime.getRuntime().availableProcessors()).append('\n');
		try {
			android.app.ActivityManager activityManager =
				(android.app.ActivityManager)getSystemService(Context.ACTIVITY_SERVICE);
			if (activityManager != null) {
				android.app.ActivityManager.MemoryInfo memoryInfo =
					new android.app.ActivityManager.MemoryInfo();
				activityManager.getMemoryInfo(memoryInfo);
				text.append("memoryClassMb=").append(activityManager.getMemoryClass()).append('\n');
				text.append("largeMemoryClassMb=").append(activityManager.getLargeMemoryClass()).append('\n');
				text.append("lowRamDevice=").append(activityManager.isLowRamDevice()).append('\n');
				text.append("totalMemBytes=").append(memoryInfo.totalMem).append('\n');
				text.append("availMemBytes=").append(memoryInfo.availMem).append('\n');
				text.append("memoryLow=").append(memoryInfo.lowMemory).append('\n');
			}
		} catch (Exception e) {
			text.append("memoryDiagnostics=<unavailable:")
				.append(e.getClass().getSimpleName())
				.append(">\n");
		}
		PackageManager packageManager = getPackageManager();
		if (packageManager != null) {
			text.append("featureVulkanHardwareLevel=")
				.append(packageManager.hasSystemFeature(PackageManager.FEATURE_VULKAN_HARDWARE_LEVEL))
				.append('\n');
			text.append("featureVulkanHardwareVersion=")
				.append(packageManager.hasSystemFeature(PackageManager.FEATURE_VULKAN_HARDWARE_VERSION))
				.append('\n');
			text.append("featureVulkanDeqpLevel=")
				.append(packageManager.hasSystemFeature(PackageManager.FEATURE_VULKAN_DEQP_LEVEL))
				.append('\n');
		}
		return text.toString();
	}

	private String safeDeviceValue(String value) {
		if (value == null || value.trim().isEmpty()) {
			return "<none>";
		}
		return value.replace('\r', ' ').replace('\n', ' ').trim();
	}

    public String requestLaunchRestart(String requestJson) {
        String attemptId = "";
        try {
            JSONObject request = AndroidLaunchRestartStore.validate(requestJson, System.currentTimeMillis());
            attemptId = request.getString("attemptId");
            if (request.optBoolean("legacy", false)) return restartAcknowledgement(false, attemptId, "Legacy requests may only be migrated at boot.");
            if (!readSelectedBranch().equals(request.getString("branch")))
                return restartAcknowledgement(false, attemptId, "Selected branch changed before restart.");
            Intent intent = getPackageManager().getLaunchIntentForPackage(getPackageName());
            String problem = restartStore().acceptAndStart(requestJson, intent != null,
                System.currentTimeMillis(), () -> startRestartTarget(intent));
            return restartAcknowledgement(problem.isEmpty(), attemptId, problem);
        } catch (Exception error) {
            return restartAcknowledgement(false, attemptId, "Android restart request failed: " + error.getMessage());
        }
    }

    public String finishLaunchRestart(String attemptId) {
        // Managed code has received acceptance and recorded it before this second JNI call.
        return restartStore().finish(attemptId, () -> Runtime.getRuntime().exit(0));
    }

    private String restartAcknowledgement(boolean accepted, String attemptId, String error) {
        try { return new JSONObject().put("accepted", accepted).put("attemptId", attemptId).put("error", error).toString(); }
        catch (Exception ignored) { return ""; }
    }

	public String prepareRuntimePackForLaunch(
		String expectedBranch,
		String expectedGameIdentityId,
		String expectedRuntimePackId
	) {
		String selectedBranch = readSelectedBranch();
		if (
			expectedBranch == null
				|| !selectedBranch.trim().equalsIgnoreCase(expectedBranch.trim())
		) {
			return "Selected Steam branch changed before active assembly-cache preparation: expected="
				+ expectedBranch + "; actual=" + selectedBranch + ".";
		}
		if (
			expectedGameIdentityId == null
				|| expectedGameIdentityId.trim().isEmpty()
				|| expectedRuntimePackId == null
				|| expectedRuntimePackId.trim().isEmpty()
		) {
			return "Active assembly-cache preparation requires exact game and runtime-pack identities.";
		}

		File runtimePackDirectory = LauncherArtifactLayout.runtimePackDirectory(
			getFilesDir(),
			selectedBranch
		);
		String identityProblem = runtimePackIdentityProblem(
			runtimePackDirectory,
			expectedGameIdentityId,
			expectedRuntimePackId
		);
		if (!identityProblem.isEmpty()) {
			return identityProblem;
		}

		AndroidAssemblyBootstrapper bootstrapper =
			new AndroidAssemblyBootstrapper(
				this,
				resolveGameDir(),
				selectedBranch,
				true,
				this::recordStartupPhase
			);
		AndroidAssemblyBootstrapper.Result result = bootstrapper.prepare();
		if (!result.isSuccess()) {
			return result.message() + "\n\n" + result.diagnostics();
		}

		String finalBranch = readSelectedBranch();
		if (!finalBranch.trim().equalsIgnoreCase(expectedBranch.trim())) {
			return "Selected Steam branch changed while the active assembly cache was prepared.";
		}
		return runtimePackIdentityProblem(
			runtimePackDirectory,
			expectedGameIdentityId,
			expectedRuntimePackId
		);
	}

	private String runtimePackIdentityProblem(
		File runtimePackDirectory,
		String expectedGameIdentityId,
		String expectedRuntimePackId
	) {
		try {
			File manifestFile = new File(
				runtimePackDirectory,
				LauncherArtifactLayout.RUNTIME_PACK_COMPATIBILITY_MANIFEST
			);
			if (!manifestFile.isFile()) {
				return "Validated runtime-pack manifest is missing before active assembly-cache preparation: "
					+ manifestFile.getAbsolutePath() + ".";
			}
			JSONObject manifest = new JSONObject(
				readSmallTextFile(manifestFile, 64 * 1024)
			);
			String gameIdentityId = manifest.optString("gameIdentityId", "");
			String runtimePackId = manifest.optString("packId", "");
			if (
				!expectedGameIdentityId.equals(gameIdentityId)
					|| !expectedRuntimePackId.equals(runtimePackId)
			) {
				return "Runtime pack changed before active assembly-cache preparation: expectedGameIdentity="
					+ expectedGameIdentityId + "; actualGameIdentity=" + gameIdentityId
					+ "; expectedPack=" + expectedRuntimePackId
					+ "; actualPack=" + runtimePackId + ".";
			}
			return "";
		} catch (Exception error) {
			return "Runtime-pack identity could not be reconfirmed for active assembly-cache preparation: "
				+ error.getMessage();
		}
	}

    // Called from C# (AndroidGodotAppBridge.UpdateDownloadNotification) to show, update or
    // remove the download notification. state: progress, paused, done, failed or clear.
    public void updateDownloadNotification(String state, int percent, String text) {
        try {
            DownloadNotifier.update(this, state, percent, text);
        } catch (Throwable t) {
            // A notification problem must never break the download itself.
            Log.w(TAG, "Download notification update failed", t);
        }
    }

    // Called from C# (AndroidGodotAppBridge.NativeBuild*) around native mode's image build, so it
    // keeps going with a notification when the player leaves the app. See NativeBuildService.
    public boolean startNativeBuild(String text, int steps) {
        try {
            DownloadNotifier.askForPermissionOnce(this);
            return NativeBuildService.start(this, text, steps);
        } catch (Throwable t) {
            // A notification problem must never stop the build itself.
            Log.w(TAG, "Native build service start failed", t);
            return false;
        }
    }

    public void updateNativeBuild(String text, int done, int steps) {
        try {
            NativeBuildService.update(this, text, done, steps);
        } catch (Throwable t) {
            Log.w(TAG, "Native build notification update failed", t);
        }
    }

    public void finishNativeBuild(boolean ok, String message) {
        try {
            NativeBuildService.finish(this, ok, message);
        } catch (Throwable t) {
            Log.w(TAG, "Native build service stop failed", t);
        }
    }

    // Called from C# (AndroidGodotAppBridge.SetMultiplayerKeepAlive) when a Steam multiplayer
    // connection opens / closes. See MultiplayerKeepAliveService.
    // friend: the host's Steam name, shown in the notification. Also makes the one-time battery /
    // notification offer (MultiplayerBackgroundSetup).
    public boolean startMultiplayerKeepAlive(String friend) {
        try {
            MultiplayerBackgroundSetup.offerOnce(this);
            return MultiplayerKeepAliveService.start(this, friend);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer keep-alive start failed", t);
            return false;
        }
    }

    // Same service while this phone hosts a Steam game (C#: SetMultiplayerHostKeepAlive).
    public boolean startMultiplayerHostKeepAlive() {
        try {
            MultiplayerBackgroundSetup.offerOnce(this);
            return MultiplayerKeepAliveService.startHosting(this);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer host keep-alive start failed", t);
            return false;
        }
    }

    public void stopMultiplayerKeepAlive() {
        try {
            MultiplayerKeepAliveService.stop(this);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer keep-alive stop failed", t);
        }
    }

    // The keep-alive notification's Leave button was tapped (true once per tap).
    public boolean consumeMultiplayerLeaveRequest() {
        return MultiplayerKeepAliveService.consumeLeaveRequest();
    }

    // While the player is away: the friend did something / the connection was lost.
    public void notifyMultiplayerFriendActivity() {
        try {
            MultiplayerKeepAliveService.notifyFriendActivity(this);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer activity alert failed", t);
        }
    }

    public void notifyMultiplayerLost(String reason) {
        try {
            MultiplayerKeepAliveService.notifyLost(this, reason);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer lost alert failed", t);
        }
    }

    // The player is back in the game: the away alert has done its job.
    public void clearMultiplayerAlert() {
        try {
            MultiplayerKeepAliveService.clearAlert(this);
        } catch (Throwable t) {
            Log.w(TAG, "Multiplayer alert clear failed", t);
        }
    }

    public void restartApp() {
        Intent intent = getPackageManager().getLaunchIntentForPackage(getPackageName());
        if (intent == null) {
            Log.e(TAG, "Restart target unavailable; keeping launcher alive");
            return;
        }
        restartWithIntent(intent);
    }

    // After the native build: restart straight into the game (now on the native image), the
    // way the Unofficial icon starts it. Falls back to the launcher if that can't be done.
    public void restartIntoGame() {
        String attemptId = UnofficialGameActivity.writeLaunchRequest(this);
        Log.i(TAG, "Restarting into the game after the native build" + (attemptId == null ? " (via the launcher)" : " (attempt " + attemptId + ")"));
        restartApp();
    }

    private void restartWithIntent(Intent intent) {
        startRestartTarget(intent);
        Runtime.getRuntime().exit(0);
    }

    private void startRestartTarget(Intent intent) {
        intent.putExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA, true);
        intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
        startActivity(intent);
    }

	// AES-256-GCM encryption via Android Keystore (hardware-backed TEE).
	// Static lock: the check-then-create below must happen once, or two threads on first use
	// could each create a key and the second would replace the one the first just encrypted with.
	private static final Object KEYSTORE_LOCK = new Object();

	private SecretKey getOrCreateKeystoreKey() throws Exception {
		synchronized (KEYSTORE_LOCK) {
			return getOrCreateKeystoreKeyLocked();
		}
	}

	private SecretKey getOrCreateKeystoreKeyLocked() throws Exception {
		KeyStore keyStore = KeyStore.getInstance("AndroidKeyStore");
		keyStore.load(null);

		if (keyStore.containsAlias(KEYSTORE_ALIAS)) {
			return ((KeyStore.SecretKeyEntry) keyStore.getEntry(KEYSTORE_ALIAS, null)).getSecretKey();
		}

		KeyGenerator keyGen = KeyGenerator.getInstance(
				android.security.keystore.KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore");
		keyGen.init(new android.security.keystore.KeyGenParameterSpec.Builder(
				KEYSTORE_ALIAS,
				android.security.keystore.KeyProperties.PURPOSE_ENCRYPT
						| android.security.keystore.KeyProperties.PURPOSE_DECRYPT)
				.setBlockModes(android.security.keystore.KeyProperties.BLOCK_MODE_GCM)
				.setEncryptionPaddings(android.security.keystore.KeyProperties.ENCRYPTION_PADDING_NONE)
				.setKeySize(256)
				.build());
		return keyGen.generateKey();
	}

	public String encryptString(String plaintext) {
		try {
			SecretKey key = getOrCreateKeystoreKey();
			Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
			cipher.init(Cipher.ENCRYPT_MODE, key);
			byte[] iv = cipher.getIV();
			byte[] ciphertext = cipher.doFinal(plaintext.getBytes("UTF-8"));

			// Format: [iv_length (1 byte)] [iv] [ciphertext]
			byte[] result = new byte[1 + iv.length + ciphertext.length];
			result[0] = (byte) iv.length;
			System.arraycopy(iv, 0, result, 1, iv.length);
			System.arraycopy(ciphertext, 0, result, 1 + iv.length, ciphertext.length);
			return Base64.encodeToString(result, Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "Encryption failed", e);
			return null;
		}
	}

	public String decryptString(String encrypted) {
		try {
			byte[] blob = Base64.decode(encrypted, Base64.NO_WRAP);
			int ivLength = blob[0] & 0xFF;
			byte[] iv = new byte[ivLength];
			System.arraycopy(blob, 1, iv, 0, ivLength);
			byte[] ciphertext = new byte[blob.length - 1 - ivLength];
			System.arraycopy(blob, 1 + ivLength, ciphertext, 0, ciphertext.length);

			SecretKey key = getOrCreateKeystoreKey();
			Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
			cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, iv));
			byte[] plaintext = cipher.doFinal(ciphertext);
			return new String(plaintext, "UTF-8");
		} catch (javax.crypto.BadPaddingException // includes AEADBadTagException (wrong tag)
				// A wrong IV length (InvalidAlgorithmParameter) or a cut-off file
				// (IllegalBlockSize) can never decrypt either; as "temporary" the broken
				// login file was kept and failed again on every launch.
				| java.security.InvalidAlgorithmParameterException
				| javax.crypto.IllegalBlockSizeException
				| android.security.keystore.KeyPermanentlyInvalidatedException
				| java.security.UnrecoverableKeyException
				| IllegalArgumentException
				| IndexOutOfBoundsException
				| NegativeArraySizeException e) {
			// The data or its key is gone for good (wrong tag, mangled bytes, key invalidated).
			Log.e(TAG, "Decryption failed: the stored data can't be read any more", e);
			return DECRYPT_CORRUPT;
		} catch (Exception e) {
			// Anything else (the keystore busy or not ready yet) may work next time: plain null,
			// so the caller keeps the file instead of signing the player out.
			Log.e(TAG, "Decryption failed (may be temporary)", e);
			return null;
		}
	}

	// Returned by decryptString for data that can never be decrypted (C#: AndroidEncryptedJsonFile).
	// Plain text on purpose (a NUL may not survive Godot's string bridge); real plaintext is JSON
	// and starts with "{", so it can't look like this.
	static final String DECRYPT_CORRUPT = "spirelink:decrypt-corrupt";

	public String getExternalFilesDirPath() {
		File dir = getExternalFilesDir(null);
		return dir != null ? dir.getAbsolutePath() : null;
	}

	public String getInternalFilesDirPath() {
		File dir = getFilesDir();
		return dir != null ? dir.getAbsolutePath() : null;
	}

	public boolean shareTextFile(String path) {
		try {
			if (path == null || path.isEmpty()) {
				return false;
			}

			File file = new File(path);
			if (!file.exists() || !file.isFile()) {
				Log.w(TAG, "Diagnostics file does not exist for sharing: " + path);
				return false;
			}
			// Only diagnostics reports (.txt in the external "diagnostics" folder), never another
			// app file, even if a bug passed a different path in.
			File external = getExternalFilesDir(null);
			File diagnostics = external == null ? null : new File(external, "diagnostics").getCanonicalFile();
			File parent = file.getCanonicalFile().getParentFile();
			if (diagnostics == null || !diagnostics.equals(parent) || !file.getName().endsWith(".txt")) {
				Log.w(TAG, "Refused to share a file outside the diagnostics folder");
				return false;
			}

			Uri uri = FileProvider.getUriForFile(this, getPackageName() + ".fileprovider", file);
			Intent intent = new Intent(Intent.ACTION_SEND);
			intent.setType("text/plain");
			intent.putExtra(Intent.EXTRA_STREAM, uri);
			intent.putExtra(Intent.EXTRA_SUBJECT, "StS2 Spirelink diagnostics");
			intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
			startActivity(Intent.createChooser(intent, "Share diagnostics"));
			return true;
		} catch (Exception e) {
			Log.e(TAG, "Failed to share diagnostics file", e);
			return false;
		}
	}

	public String getLogcatTail(int lineCount) {
		int boundedLineCount = Math.max(50, Math.min(lineCount, 800));
		Process process = null;
		try {
			StringBuilder output = new StringBuilder();
			File lastAndroidException = new File(getFilesDir(), LAST_ANDROID_EXCEPTION_FILE);
			if (lastAndroidException.exists() && lastAndroidException.isFile()) {
				output.append("Last persisted Android uncaught exception:\n");
				output.append(readSmallTextFile(lastAndroidException, 32 * 1024));
				output.append("\n\n");
			}

			String[] command = new String[] {
				"logcat",
				"-d",
				"-t",
				String.valueOf(boundedLineCount),
				"-v",
				"time",
				"STS2Mobile:I",
				"Godot:I",
				"godot:I",
				"Mono:I",
				"mono-rt:E",
				"AndroidRuntime:E",
				"crash_dump64:E",
				"libc:F",
				"DEBUG:E",
				"*:S"
			};
			// stderr merged into stdout: reading the two pipes one after the other could block for
			// good if logcat filled the unread one. A watchdog ends a logcat that never finishes.
			process = new ProcessBuilder(command).redirectErrorStream(true).start();
			final Process running = process;
			Thread watchdog = new Thread(() -> {
				try {
					Thread.sleep(10_000L);
					running.destroy();
				} catch (InterruptedException ignored) {
					// finished in time
				}
			}, "STS2-logcat-watchdog");
			watchdog.setDaemon(true);
			watchdog.start();

			try (BufferedReader reader = new BufferedReader(new java.io.InputStreamReader(process.getInputStream()))) {
				String line;
				while ((line = reader.readLine()) != null) {
					output.append(line).append('\n');
				}
			} finally {
				watchdog.interrupt();
			}

			int exitCode = process.waitFor();
			if (exitCode != 0) {
				output.append("[logcat exited ").append(exitCode).append("]\n");
			}

			return output.length() == 0 ? "<empty>" : output.toString();
		} catch (Exception e) {
			Log.w(TAG, "Failed to collect logcat tail", e);
			return "Failed to collect logcat tail: " + e;
		} finally {
			if (process != null) {
			process.destroy();
			}
		}
	}

	private String readSmallTextFile(File file, int maxBytes) {
		try (FileInputStream in = new FileInputStream(file)) {
			ByteArrayOutputStream out = new ByteArrayOutputStream();
			byte[] buffer = new byte[4096];
			int remaining = maxBytes;
			while (remaining > 0) {
				int read = in.read(buffer, 0, Math.min(buffer.length, remaining));
				if (read <= 0) {
					break;
				}
				out.write(buffer, 0, read);
				remaining -= read;
			}
			if (in.read() >= 0) {
				out.write("\n[truncated]\n".getBytes("UTF-8"));
			}
			return out.toString("UTF-8");
		} catch (Exception e) {
			return "Failed to read " + file.getAbsolutePath() + ": " + e;
		}
	}

	public long getUsableSpaceBytes(String path) {
		try {
			File target = (path == null || path.isEmpty()) ? getFilesDir() : new File(path);
			File probe = target;
			while (probe != null && !probe.exists()) {
				probe = probe.getParentFile();
			}
			if (probe == null) {
				probe = getFilesDir();
			}
			return probe.getUsableSpace();
		} catch (Exception e) {
			Log.w(TAG, "Failed to query usable space for " + path, e);
			return -1L;
		}
	}

	// Returns true if the app has permission to write to shared external storage.
	public boolean hasStoragePermission() {
		if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
			return android.os.Environment.isExternalStorageManager();
		}
		return checkSelfPermission(
				android.Manifest.permission.WRITE_EXTERNAL_STORAGE) == android.content.pm.PackageManager.PERMISSION_GRANTED;
	}

	// Requests external storage permission. On Android 11+, opens the system
	// settings
	// page for "All files access". On older versions, shows the runtime permission
	// dialog.
	public void requestStoragePermission() {
		if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.R) {
			try {
				Intent intent = new Intent(android.provider.Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION);
				intent.setData(android.net.Uri.parse("package:" + getPackageName()));
				startActivity(intent);
			} catch (Exception e) {
				Log.w(TAG, "Failed to open app-specific storage settings, trying general", e);
				try {
					startActivity(new Intent(android.provider.Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION));
				} catch (RuntimeException e2) {
					// Some phones have neither settings screen; a crash would end the launcher.
					Log.w(TAG, "No storage permission settings screen on this phone", e2);
				}
			}
		} else {
			requestPermissions(new String[] { android.Manifest.permission.WRITE_EXTERNAL_STORAGE }, 1);
		}
	}

	public void showSteamLoginCredentialPanel() {
		if (launcherImeController != null) {
			launcherImeController.onTextEditingRequested(
				true,
				"native-steam-login"
			);
		}
		runOnUiThread(() -> {
			ensureSteamLoginCredentialPanel();
			reflowSteamLoginCredentialPanelForCurrentWindow();
			if (steamLoginCredentialOverlay == null) {
				if (launcherImeController != null) {
					launcherImeController.onTextEditingRequested(
						false,
						"native-steam-login-unavailable"
					);
				}
				Log.w(TAG, "Native Steam login panel unavailable");
				return;
			}
			steamLoginCredentialOverlay.setVisibility(View.VISIBLE);
			updateSteamLoginCredentialKeyboardInsets();
			setSteamLoginCredentialPanelEnabled(true);
			setSteamLoginCredentialStatus(steamLoginCredentialShownStatusText());
			steamLoginCredentialUsernameField.requestFocus();
			scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialUsernameField);
			InputMethodManager inputMethodManager = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
			if (inputMethodManager != null) {
				inputMethodManager.showSoftInput(steamLoginCredentialUsernameField, InputMethodManager.SHOW_IMPLICIT);
			}
			requestSteamLoginCredentialAutofill();
			Log.i(TAG, "Native Steam login credential panel shown");
		});
	}

	public void hideSteamLoginCredentialPanel() {
		runOnUiThread(() -> {
			if (steamLoginCredentialOverlay != null) {
				hideKeyboardForSteamLoginCredentialPanel();
				clearSteamLoginCredentialPanelSensitiveFields();
				steamLoginCredentialOverlay.setVisibility(View.GONE);
			}
			if (launcherImeController != null) {
				launcherImeController.onTextEditingRequested(
					false,
					"native-steam-login"
				);
			}
		});
	}

	// "Press back again to close": the engine quits the whole app on a single back press,
	// which lost a running game (or a shader warm-up) to one accidental tap or swipe.
	private static final long BACK_CONFIRM_WINDOW_MS = 3000L;
	// A confirmed press can reach both handlers below; count it once.
	private static final long BACK_SAME_PRESS_MS = 500L;
	private long backHintShownAtMs;
	private long backAllowedAtMs;
	private boolean swallowBackKeyUp;

	/** True when this back press should only show the hint and not reach the engine. */
	private boolean shouldHoldBackPress() {
		long now = SystemClock.elapsedRealtime();
		if (now - backAllowedAtMs < BACK_SAME_PRESS_MS) {
			return false;
		}
		if (backHintShownAtMs != 0L && now - backHintShownAtMs <= BACK_CONFIRM_WINDOW_MS) {
			// Second press in time: let it through.
			backHintShownAtMs = 0L;
			backAllowedAtMs = now;
			return false;
		}
		backHintShownAtMs = now;
		android.widget.Toast.makeText(
			this, "Press back again to close StS2 Spirelink", android.widget.Toast.LENGTH_SHORT).show();
		return true;
	}

	// Set from C# while a card is selected in combat (TouchInputPatches); Back then cancels the
	// card instead of closing the app. backCancelRequested is taken by C# once per frame.
	private volatile boolean cardSelectionActive;
	private volatile boolean backCancelRequested;

	public void setCardSelectionActive(boolean active) {
		cardSelectionActive = active;
		if (!active) {
			backCancelRequested = false;
		}
	}

	public boolean consumeBackCancelRequest() {
		boolean requested = backCancelRequested;
		backCancelRequested = false;
		return requested;
	}

	@Override
	public void onBackPressed() {
		if (isSteamLoginCredentialPanelVisible()) {
			dismissSteamLoginCredentialPanelFromBack();
			return;
		}
		if (cardSelectionActive) {
			backCancelRequested = true;
			return;
		}
		if (shouldHoldBackPress()) {
			return;
		}

		super.onBackPressed();
	}

	// Lint flags androidx's ComponentActivity.dispatchKeyEvent as restricted, but overriding the
	// framework's Activity.dispatchKeyEvent and calling super is the normal, public pattern.
	@android.annotation.SuppressLint("RestrictedApi")
	@Override
	public boolean dispatchKeyEvent(KeyEvent event) {
		if (event.getKeyCode() == KeyEvent.KEYCODE_BACK
				&& event.getAction() == KeyEvent.ACTION_UP
				&& isSteamLoginCredentialPanelVisible()) {
			dismissSteamLoginCredentialPanelFromBack();
			return true;
		}

		// A card is selected in combat: Back puts it back in the hand (C# polls the request)
		// instead of starting "press back again to close". Down and up are both consumed.
		if (event.getKeyCode() == KeyEvent.KEYCODE_BACK && cardSelectionActive
				&& !isSteamLoginCredentialPanelVisible()) {
			if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
				backCancelRequested = true;
			}
			return true;
		}

		// The engine's view acts on the back key's "down" event directly, without going
		// through onBackPressed, so the confirmation has to be applied here as well.
		if (event.getKeyCode() == KeyEvent.KEYCODE_BACK && !isSteamLoginCredentialPanelVisible()) {
			if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
				swallowBackKeyUp = shouldHoldBackPress();
				if (swallowBackKeyUp) {
					return true;
				}
			} else if (event.getAction() == KeyEvent.ACTION_UP && swallowBackKeyUp) {
				// The matching "up" of a press whose "down" was held back.
				swallowBackKeyUp = false;
				return true;
			} else if (event.getAction() == KeyEvent.ACTION_DOWN && swallowBackKeyUp) {
				// Key repeat while the button is held: still the same held-back press.
				return true;
			}
		}

		return super.dispatchKeyEvent(event);
	}

	@Override
	public void onConfigurationChanged(Configuration newConfig) {
		super.onConfigurationChanged(newConfig);
		reflowSteamLoginCredentialPanelForCurrentWindow();
	}

	public String consumeSteamLoginCredentialResult() {
		synchronized (steamLoginCredentialLock) {
			if (pendingSteamLoginCredentialExpiresAtMs > 0L && System.currentTimeMillis() > pendingSteamLoginCredentialExpiresAtMs) {
				clearPendingSteamLoginCredentialsLocked();
				return "";
			}

			if (pendingSteamLoginCredentialUsername.isEmpty() && pendingSteamLoginCredentialPassword.isEmpty()) {
				return "";
			}

			String result = base64Utf8(pendingSteamLoginCredentialUsername) + "\n" + base64Utf8(pendingSteamLoginCredentialPassword);
			clearPendingSteamLoginCredentialsLocked();
			return result;
		}
	}

	private String base64Utf8(String value) {
		String safeValue = value == null ? "" : value;
		return Base64.encodeToString(safeValue.getBytes(StandardCharsets.UTF_8), Base64.NO_WRAP);
	}

	public boolean isSteamLoginCredentialPanelVisible() {
		return steamLoginCredentialOverlay != null && steamLoginCredentialOverlay.getVisibility() == View.VISIBLE;
	}

	private void hideKeyboardForSteamLoginCredentialPanel() {
		View focusedView = getCurrentFocus();
		if (focusedView == null && steamLoginCredentialOverlay != null) {
			focusedView = steamLoginCredentialOverlay;
		}
		if (focusedView == null) {
			return;
		}

		InputMethodManager inputMethodManager = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
		if (inputMethodManager != null) {
			inputMethodManager.hideSoftInputFromWindow(focusedView.getWindowToken(), 0);
		}
		focusedView.clearFocus();
	}

	private void dismissSteamLoginCredentialPanelFromBack() {
		hideKeyboardForSteamLoginCredentialPanel();
		cancelSteamLoginCredentialAutofillSession();
		setSteamLoginCredentialStatus("Steam login cancelled. No password was stored.");
		hideSteamLoginCredentialPanel();
	}

	private void ensureSteamLoginCredentialPanel() {
		if (steamLoginCredentialOverlay != null) {
			return;
		}

		steamLoginCredentialWideLayout = useSteamLoginCredentialWideLayout();
		boolean wideCredentialLayout = steamLoginCredentialWideLayout;
		steamLoginCredentialShortHeightLayout = wideCredentialLayout && useSteamLoginCredentialShortHeightLayout();
		boolean shortHeightCredentialLayout = steamLoginCredentialShortHeightLayout;
		int horizontalPadding = wideCredentialLayout ? (shortHeightCredentialLayout ? 20 : 24) : 22;
		int verticalPadding = wideCredentialLayout ? (shortHeightCredentialLayout ? 12 : 16) : 14;
		int fieldGroupMarginDp = shortHeightCredentialLayout ? 6 : 8;

		FrameLayout overlay = new FrameLayout(this);
		overlay.setVisibility(View.GONE);
		overlay.setClickable(true);
		overlay.setBackgroundColor(Color.argb(172, 5, 8, 14));
		overlay.getViewTreeObserver().addOnGlobalLayoutListener(this::updateSteamLoginCredentialKeyboardInsets);

		LinearLayout card = new LinearLayout(this);
		card.setOrientation(LinearLayout.VERTICAL);
		card.setPadding(
			dp(horizontalPadding),
			dp(verticalPadding),
			dp(horizontalPadding),
			dp(verticalPadding)
		);
		GradientDrawable cardBackground = new GradientDrawable(
			GradientDrawable.Orientation.TL_BR,
			new int[] { Color.rgb(17, 24, 35), Color.rgb(8, 11, 17) }
		);
		cardBackground.setCornerRadius(dp(22));
		cardBackground.setStroke(dp(1), Color.rgb(35, 225, 240));
		card.setBackground(cardBackground);

		TextView title = new TextView(this);
		title.setText("Steam login");
		title.setTextColor(Color.WHITE);
		title.setTextSize(shortHeightCredentialLayout ? 20 : 22);
		title.setTypeface(Typeface.DEFAULT_BOLD);
		card.addView(title);

		TextView subtitle = new TextView(this);
		subtitle.setText(shortHeightCredentialLayout
			? "Use Android password suggestions here. Credentials clear after one Steam handoff."
			: "Choose a saved Steam credential if Android, Samsung, or Google offers it here. Credentials are handed to SteamKit once, then cleared.");
		subtitle.setTextColor(Color.rgb(188, 201, 213));
		subtitle.setTextSize(shortHeightCredentialLayout ? 11 : 12);
		subtitle.setPadding(0, dp(shortHeightCredentialLayout ? 2 : 4), 0, dp(shortHeightCredentialLayout ? 4 : 8));
		card.addView(subtitle);

		TextView trust = new TextView(this);
		trust.setText(shortHeightCredentialLayout ? "Not stored by StS2 Spirelink." : "Steam password is never stored by StS2 Spirelink.");
		trust.setTextColor(Color.rgb(35, 225, 240));
		trust.setTextSize(12);
		trust.setTypeface(Typeface.DEFAULT_BOLD);
		trust.setPadding(0, 0, 0, dp(shortHeightCredentialLayout ? 3 : 6));
		card.addView(trust);

		steamLoginCredentialStatusText = new TextView(this);
		steamLoginCredentialStatusText.setText(steamLoginCredentialDefaultStatusText());
		steamLoginCredentialStatusText.setTextColor(Color.rgb(155, 178, 188));
		steamLoginCredentialStatusText.setTextSize(shortHeightCredentialLayout ? 11 : 12);
		steamLoginCredentialStatusText.setPadding(0, 0, 0, dp(shortHeightCredentialLayout ? 4 : 6));
		card.addView(steamLoginCredentialStatusText);

		steamLoginCredentialUsernameField = new SteamLoginCredentialEditText(this, STEAM_CREDENTIAL_WEB_DOMAIN_STORE);
		steamLoginCredentialUsernameField.setContentDescription("Steam username");
		steamLoginCredentialUsernameField.setHint("Steam username or email");
		steamLoginCredentialUsernameField.setSingleLine(true);
		steamLoginCredentialUsernameField.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_EMAIL_ADDRESS);
		steamLoginCredentialUsernameField.setImeOptions(EditorInfo.IME_ACTION_NEXT);
		steamLoginCredentialUsernameField.setOnEditorActionListener((v, actionId, event) -> {
			if (actionId == EditorInfo.IME_ACTION_NEXT) {
				steamLoginCredentialPasswordField.requestFocus();
				scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialPasswordField);
				requestSteamLoginCredentialAutofillField(steamLoginCredentialPasswordField);
				return true;
			}
			return false;
		});
		steamLoginCredentialUsernameField.setOnFocusChangeListener((v, hasFocus) -> {
			if (hasFocus) {
				scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialUsernameField);
				requestSteamLoginCredentialAutofillField(steamLoginCredentialUsernameField);
			}
		});
		configureCredentialField(steamLoginCredentialUsernameField, View.AUTOFILL_HINT_USERNAME);

		steamLoginCredentialNextPasswordButton = new Button(this);
		steamLoginCredentialNextPasswordButton.setText("Next");
		steamLoginCredentialNextPasswordButton.setContentDescription("Move to Steam password field");
		styleSteamLoginCredentialButton(steamLoginCredentialNextPasswordButton, false);
		steamLoginCredentialNextPasswordButton.setOnClickListener(v -> focusSteamLoginPasswordField());

		LinearLayout usernameRow = createSteamLoginCredentialInputRow(wideCredentialLayout);
		usernameRow.addView(steamLoginCredentialUsernameField, credentialFieldLayoutParams(wideCredentialLayout));
		usernameRow.addView(steamLoginCredentialNextPasswordButton, credentialInlineActionLayoutParams(wideCredentialLayout, 4));
		card.addView(usernameRow, credentialGroupLayoutParams(fieldGroupMarginDp));

		steamLoginCredentialPasswordField = new SteamLoginCredentialEditText(this, STEAM_CREDENTIAL_WEB_DOMAIN_STORE);
		steamLoginCredentialPasswordField.setContentDescription("Steam password");
		steamLoginCredentialPasswordField.setHint("Steam password");
		steamLoginCredentialPasswordField.setSingleLine(true);
		steamLoginCredentialPasswordField.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
		steamLoginCredentialPasswordField.setImeOptions(EditorInfo.IME_ACTION_DONE);
		steamLoginCredentialPasswordField.setOnEditorActionListener((v, actionId, event) -> {
			if (actionId == EditorInfo.IME_ACTION_DONE) {
				submitSteamLoginCredentials();
				return true;
			}
			return false;
		});
		steamLoginCredentialPasswordField.setOnFocusChangeListener((v, hasFocus) -> {
			if (hasFocus) {
				scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialPasswordField);
				requestSteamLoginCredentialAutofillField(steamLoginCredentialPasswordField);
			}
		});
		configureCredentialField(steamLoginCredentialPasswordField, View.AUTOFILL_HINT_PASSWORD);

		steamLoginCredentialPasswordVisibilityButton = new Button(this);
		steamLoginCredentialPasswordVisibilityButton.setText("Show password");
		steamLoginCredentialPasswordVisibilityButton.setContentDescription("Show or hide Steam password while typing");
		styleSteamLoginCredentialButton(steamLoginCredentialPasswordVisibilityButton, false);
		steamLoginCredentialPasswordVisibilityButton.setOnClickListener(v -> toggleSteamLoginCredentialPasswordVisibility());

		LinearLayout passwordRow = createSteamLoginCredentialInputRow(wideCredentialLayout);
		passwordRow.addView(steamLoginCredentialPasswordField, credentialFieldLayoutParams(wideCredentialLayout));
		passwordRow.addView(steamLoginCredentialPasswordVisibilityButton, credentialInlineActionLayoutParams(wideCredentialLayout, 6));
		card.addView(passwordRow, credentialGroupLayoutParams(fieldGroupMarginDp));

		LinearLayout buttons = new LinearLayout(this);
		buttons.setOrientation(wideCredentialLayout ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
		buttons.setGravity(wideCredentialLayout ? Gravity.CENTER_VERTICAL : Gravity.CENTER_HORIZONTAL);
		buttons.setPadding(0, dp(shortHeightCredentialLayout ? 8 : (wideCredentialLayout ? 10 : 8)), 0, 0);

		steamLoginCredentialSubmitButton = new Button(this);
		steamLoginCredentialSubmitButton.setText("Sign in with Steam");
		steamLoginCredentialSubmitButton.setContentDescription("Sign in with Steam");
		styleSteamLoginCredentialButton(steamLoginCredentialSubmitButton, true);
		steamLoginCredentialSubmitButton.setOnClickListener(v -> submitSteamLoginCredentials());
		buttons.addView(steamLoginCredentialSubmitButton, credentialSubmitButtonLayoutParams(wideCredentialLayout));

		steamLoginCredentialCancelButton = new Button(this);
		steamLoginCredentialCancelButton.setText("Cancel");
		steamLoginCredentialCancelButton.setContentDescription("Cancel Steam login");
		styleSteamLoginCredentialButton(steamLoginCredentialCancelButton, false);
		steamLoginCredentialCancelButton.setOnClickListener(v -> {
			cancelSteamLoginCredentialAutofillSession();
			setSteamLoginCredentialStatus("Steam login cancelled. No password was stored.");
			hideSteamLoginCredentialPanel();
		});
		buttons.addView(steamLoginCredentialCancelButton, credentialCancelButtonLayoutParams(wideCredentialLayout));
		card.addView(buttons);

		ScrollView scroll = new ScrollView(this);
		scroll.setFillViewport(false);
		scroll.setClipToPadding(false);
		scroll.setPadding(0, dp(shortHeightCredentialLayout ? 4 : 8), 0, dp(shortHeightCredentialLayout ? 12 : 18));
		steamLoginCredentialScrollView = scroll;

		FrameLayout.LayoutParams cardParams = new FrameLayout.LayoutParams(
			steamLoginCredentialPanelWidth(wideCredentialLayout),
			FrameLayout.LayoutParams.WRAP_CONTENT,
			Gravity.TOP | Gravity.CENTER_HORIZONTAL
		);
		cardParams.topMargin = dp(shortHeightCredentialLayout ? 4 : (wideCredentialLayout ? 8 : 10));
		cardParams.bottomMargin = dp(shortHeightCredentialLayout ? 12 : 18);
		scroll.addView(card, cardParams);

		overlay.addView(
			scroll,
			new FrameLayout.LayoutParams(
				FrameLayout.LayoutParams.MATCH_PARENT,
				FrameLayout.LayoutParams.MATCH_PARENT
			)
		);

		addContentView(
			overlay,
			new FrameLayout.LayoutParams(
				FrameLayout.LayoutParams.MATCH_PARENT,
				FrameLayout.LayoutParams.MATCH_PARENT
			)
		);
		steamLoginCredentialOverlay = overlay;
	}

	private void reflowSteamLoginCredentialPanelForCurrentWindow() {
		if (steamLoginCredentialOverlay == null) {
			return;
		}

		boolean wideCredentialLayout = useSteamLoginCredentialWideLayout();
		boolean shortHeightCredentialLayout = wideCredentialLayout && useSteamLoginCredentialShortHeightLayout();
		if (wideCredentialLayout == steamLoginCredentialWideLayout
				&& shortHeightCredentialLayout == steamLoginCredentialShortHeightLayout) {
			updateSteamLoginCredentialKeyboardInsets();
			return;
		}

		boolean wasVisible = isSteamLoginCredentialPanelVisible();
		boolean wasEnabled = steamLoginCredentialSubmitButton == null || steamLoginCredentialSubmitButton.isEnabled();
		boolean usernameFocused = steamLoginCredentialUsernameField != null && steamLoginCredentialUsernameField.hasFocus();
		boolean passwordFocused = steamLoginCredentialPasswordField != null && steamLoginCredentialPasswordField.hasFocus();
		boolean passwordVisible = steamLoginCredentialPasswordVisible;
		String status = steamLoginCredentialStatusText == null ? "" : steamLoginCredentialStatusText.getText().toString();
		status = translateSteamLoginCredentialStatusForLayout(status, shortHeightCredentialLayout);
		String username = steamLoginCredentialUsernameField == null ? "" : steamLoginCredentialUsernameField.getText().toString();
		String password = steamLoginCredentialPasswordField == null ? "" : steamLoginCredentialPasswordField.getText().toString();

		clearSteamLoginCredentialVisibleFieldText();
		ViewGroup parent = (ViewGroup)steamLoginCredentialOverlay.getParent();
		if (parent != null) {
			parent.removeView(steamLoginCredentialOverlay);
		}
		clearSteamLoginCredentialViewReferences();

		ensureSteamLoginCredentialPanel();
		if (steamLoginCredentialOverlay == null) {
			return;
		}

		if (steamLoginCredentialUsernameField != null) {
			steamLoginCredentialUsernameField.setText(username);
		}
		if (steamLoginCredentialPasswordField != null) {
			steamLoginCredentialPasswordField.setText(password);
			setSteamLoginCredentialPasswordVisibilityState(passwordVisible);
			steamLoginCredentialPasswordField.setSelection(steamLoginCredentialPasswordField.length());
		}

		setSteamLoginCredentialPanelEnabled(wasEnabled);
		setSteamLoginCredentialStatus(status);
		steamLoginCredentialOverlay.setVisibility(wasVisible ? View.VISIBLE : View.GONE);
		updateSteamLoginCredentialKeyboardInsets();

		if (wasVisible) {
			View focusTarget = passwordFocused ? steamLoginCredentialPasswordField : (usernameFocused ? steamLoginCredentialUsernameField : null);
			if (focusTarget != null) {
				focusTarget.requestFocus();
				scheduleSteamLoginCredentialFocusScroll(focusTarget);
				if (focusTarget instanceof EditText) {
					requestSteamLoginCredentialAutofillField((EditText)focusTarget);
				}
			}
		}
	}

	private boolean useSteamLoginCredentialWideLayout() {
		int width = getResources().getDisplayMetrics().widthPixels;
		int height = getResources().getDisplayMetrics().heightPixels;
		return width > height && width >= dp(640);
	}

	private boolean useSteamLoginCredentialShortHeightLayout() {
		int width = getResources().getDisplayMetrics().widthPixels;
		int height = steamLoginCredentialUsableHeightPixels();
		return width > height && height < dp(430);
	}

	private int steamLoginCredentialUsableHeightPixels() {
		int height = getResources().getDisplayMetrics().heightPixels;
		try {
			Window window = getWindow();
			View decorView = window == null ? null : window.getDecorView();
			if (decorView != null) {
				android.graphics.Rect visibleFrame = new android.graphics.Rect();
				decorView.getWindowVisibleDisplayFrame(visibleFrame);
				if (visibleFrame.height() > 0) {
					height = Math.min(height, visibleFrame.height());
				}
			}
		} catch (Exception e) {
			Log.w(TAG, "Unable to read Steam login usable height", e);
		}
		return height;
	}

	private String steamLoginCredentialDefaultStatusText() {
		return steamLoginCredentialDefaultStatusText(useSteamLoginCredentialWideLayout() && useSteamLoginCredentialShortHeightLayout());
	}

	private String steamLoginCredentialDefaultStatusText(boolean shortHeightLayout) {
		return shortHeightLayout
			? "Password-manager suggestions requested for both fields."
			: "Password-manager suggestions are requested for both fields when the provider supports Steam.";
	}

	private String steamLoginCredentialShownStatusText() {
		return steamLoginCredentialShownStatusText(useSteamLoginCredentialWideLayout() && useSteamLoginCredentialShortHeightLayout());
	}

	private String steamLoginCredentialShownStatusText(boolean shortHeightLayout) {
		return shortHeightLayout
			? "Android password suggestions may appear here."
			: "Android password suggestions may appear when your provider recognizes Steam.";
	}

	private String translateSteamLoginCredentialStatusForLayout(String status, boolean shortHeightLayout) {
		if (steamLoginCredentialDefaultStatusText(true).equals(status)
				|| steamLoginCredentialDefaultStatusText(false).equals(status)) {
			return steamLoginCredentialDefaultStatusText(shortHeightLayout);
		}
		if (steamLoginCredentialShownStatusText(true).equals(status)
				|| steamLoginCredentialShownStatusText(false).equals(status)) {
			return steamLoginCredentialShownStatusText(shortHeightLayout);
		}
		return status;
	}

	private int steamLoginCredentialPanelWidth(boolean wideLayout) {
		int screenWidth = getResources().getDisplayMetrics().widthPixels;
		int sideMargins = dp(wideLayout ? 48 : 40);
		int maxWidth = dp(wideLayout ? 720 : 540);
		int availableWidth = Math.max(dp(280), screenWidth - sideMargins);
		return Math.min(availableWidth, maxWidth);
	}

	private LinearLayout createSteamLoginCredentialInputRow(boolean wideLayout) {
		LinearLayout row = new LinearLayout(this);
		row.setOrientation(wideLayout ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
		row.setGravity(wideLayout ? Gravity.CENTER_VERTICAL : Gravity.CENTER_HORIZONTAL);
		return row;
	}

	private void configureCredentialField(EditText field, String autofillHint) {
		field.setTextColor(Color.WHITE);
		field.setHintTextColor(Color.rgb(136, 151, 166));
		field.setTextSize(17);
		field.setSaveEnabled(false);
		field.setFocusableInTouchMode(true);
		field.setSelectAllOnFocus(false);
		field.setMinHeight(dp(56));
		field.setPadding(dp(14), 0, dp(14), 0);
		GradientDrawable background = new GradientDrawable();
		background.setShape(GradientDrawable.RECTANGLE);
		background.setColor(Color.rgb(8, 15, 23));
		background.setCornerRadius(dp(8));
		background.setStroke(dp(1), Color.rgb(62, 126, 148));
		field.setBackground(background);
		if (android.os.Build.VERSION.SDK_INT >= 26) {
			field.setAutofillHints(autofillHint);
			field.setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_YES);
		}
	}

	private void styleSteamLoginCredentialButton(Button button, boolean primary) {
		if (button == null) {
			return;
		}

		GradientDrawable background = new GradientDrawable(
			GradientDrawable.Orientation.LEFT_RIGHT,
			primary
				? new int[] { Color.rgb(255, 126, 16), Color.rgb(255, 184, 42) }
				: new int[] { Color.rgb(16, 30, 42), Color.rgb(9, 16, 24) }
		);
		background.setCornerRadius(dp(14));
		background.setStroke(
			dp(1),
			primary ? Color.rgb(255, 208, 78) : Color.rgb(35, 225, 240)
		);
		button.setBackground(background);
		button.setTextColor(primary ? Color.rgb(5, 8, 14) : Color.rgb(232, 248, 250));
		button.setTextSize(14);
		button.setTypeface(Typeface.DEFAULT_BOLD);
		button.setAllCaps(false);
		button.setMinHeight(dp(primary ? 60 : 56));
		button.setPadding(dp(12), dp(6), dp(12), dp(6));
	}

	private LinearLayout.LayoutParams fieldLayoutParams() {
		LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
			LinearLayout.LayoutParams.MATCH_PARENT,
			LinearLayout.LayoutParams.WRAP_CONTENT
		);
		params.setMargins(0, dp(8), 0, 0);
		return params;
	}

	private LinearLayout.LayoutParams credentialGroupLayoutParams(int topMarginDp) {
		LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
			LinearLayout.LayoutParams.MATCH_PARENT,
			LinearLayout.LayoutParams.WRAP_CONTENT
		);
		params.setMargins(0, dp(topMarginDp), 0, 0);
		return params;
	}

	private LinearLayout.LayoutParams credentialFieldLayoutParams(boolean wideLayout) {
		if (!wideLayout) {
			return new LinearLayout.LayoutParams(
				LinearLayout.LayoutParams.MATCH_PARENT,
				LinearLayout.LayoutParams.WRAP_CONTENT
			);
		}

		return new LinearLayout.LayoutParams(
			0,
			LinearLayout.LayoutParams.WRAP_CONTENT,
			1f
		);
	}

	private LinearLayout.LayoutParams credentialInlineActionLayoutParams(boolean wideLayout, int stackedTopMarginDp) {
		LinearLayout.LayoutParams params = wideLayout
			? new LinearLayout.LayoutParams(dp(178), LinearLayout.LayoutParams.WRAP_CONTENT)
			: new LinearLayout.LayoutParams(
				LinearLayout.LayoutParams.MATCH_PARENT,
				LinearLayout.LayoutParams.WRAP_CONTENT
			);

		params.setMargins(wideLayout ? dp(10) : 0, wideLayout ? 0 : dp(stackedTopMarginDp), 0, 0);
		return params;
	}

	private LinearLayout.LayoutParams credentialSubmitButtonLayoutParams(boolean wideLayout) {
		if (!wideLayout) {
			return buttonLayoutParams(0);
		}

		return new LinearLayout.LayoutParams(
			0,
			LinearLayout.LayoutParams.WRAP_CONTENT,
			1.35f
		);
	}

	private LinearLayout.LayoutParams credentialCancelButtonLayoutParams(boolean wideLayout) {
		if (!wideLayout) {
			return buttonLayoutParams(6);
		}

		LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
			0,
			LinearLayout.LayoutParams.WRAP_CONTENT,
			0.85f
		);
		params.setMargins(dp(10), 0, 0, 0);
		return params;
	}

	private LinearLayout.LayoutParams buttonLayoutParams(int topMarginDp) {
		LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
			LinearLayout.LayoutParams.MATCH_PARENT,
			LinearLayout.LayoutParams.WRAP_CONTENT
		);
		params.setMargins(0, dp(topMarginDp), 0, 0);
		return params;
	}

	private void submitSteamLoginCredentials() {
		String username = steamLoginCredentialUsernameField == null ? "" : steamLoginCredentialUsernameField.getText().toString().trim();
		String password = steamLoginCredentialPasswordField == null ? "" : steamLoginCredentialPasswordField.getText().toString();
		if (username.isEmpty()) {
			setSteamLoginCredentialStatus("Enter your Steam username to continue.");
			steamLoginCredentialUsernameField.setError("Enter your Steam username");
			steamLoginCredentialUsernameField.requestFocus();
			scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialUsernameField);
			return;
		}
		if (password.isEmpty()) {
			setSteamLoginCredentialStatus("Enter your Steam password to continue.");
			steamLoginCredentialPasswordField.setError("Enter your Steam password");
			steamLoginCredentialPasswordField.requestFocus();
			scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialPasswordField);
			return;
		}

		setSteamLoginCredentialStatus("Submitting to Steam. StS2 Spirelink is clearing these fields now.");
		cancelSteamLoginCredentialAutofillSession();
		synchronized (steamLoginCredentialLock) {
			pendingSteamLoginCredentialUsername = username;
			pendingSteamLoginCredentialPassword = password;
			pendingSteamLoginCredentialExpiresAtMs = System.currentTimeMillis() + STEAM_LOGIN_CREDENTIAL_RESULT_TTL_MS;
		}
		clearSteamLoginCredentialPanelSensitiveFields();
		setSteamLoginCredentialPanelEnabled(false);
		if (steamLoginCredentialOverlay != null) {
			steamLoginCredentialOverlay.setVisibility(View.GONE);
		}
		Log.i(TAG, "Native Steam login credentials submitted to managed login flow");
	}

	private void cancelSteamLoginCredentialAutofillSession() {
		if (android.os.Build.VERSION.SDK_INT < 26) {
			return;
		}

		AutofillManager autofillManager = getSystemService(AutofillManager.class);
		if (autofillManager != null) {
			autofillManager.cancel();
		}
	}

	private void toggleSteamLoginCredentialPasswordVisibility() {
		if (steamLoginCredentialPasswordField == null || steamLoginCredentialPasswordVisibilityButton == null) {
			return;
		}

		int cursor = steamLoginCredentialPasswordField.getSelectionStart();
		setSteamLoginCredentialPasswordVisibilityState(!steamLoginCredentialPasswordVisible);
		steamLoginCredentialPasswordField.setSelection(Math.max(0, Math.min(cursor, steamLoginCredentialPasswordField.length())));
	}

	private void setSteamLoginCredentialPasswordVisibilityState(boolean visible) {
		steamLoginCredentialPasswordVisible = visible;
		if (steamLoginCredentialPasswordField != null) {
			steamLoginCredentialPasswordField.setInputType(
				visible
					? InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
					: InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD
			);
		}
		if (steamLoginCredentialPasswordVisibilityButton != null) {
			steamLoginCredentialPasswordVisibilityButton.setText(visible ? "Hide password" : "Show password");
			steamLoginCredentialPasswordVisibilityButton.setContentDescription(visible ? "Hide Steam password" : "Show Steam password while typing");
		}
	}

	private void requestSteamLoginCredentialAutofill() {
		if (android.os.Build.VERSION.SDK_INT < 26) {
			return;
		}

		requestSteamLoginCredentialAutofillField(steamLoginCredentialUsernameField);
		requestSteamLoginCredentialAutofillField(steamLoginCredentialPasswordField);
	}

	private void requestSteamLoginCredentialAutofillField(EditText field) {
		if (android.os.Build.VERSION.SDK_INT < 26 || field == null) {
			return;
		}

		AutofillManager autofillManager = getSystemService(AutofillManager.class);
		if (autofillManager == null) {
			return;
		}

		autofillManager.requestAutofill(field);
	}

	private void focusSteamLoginPasswordField() {
		if (steamLoginCredentialPasswordField == null) {
			return;
		}

		steamLoginCredentialPasswordField.requestFocus();
		scheduleSteamLoginCredentialFocusScroll(steamLoginCredentialPasswordField);
		InputMethodManager inputMethodManager = (InputMethodManager) getSystemService(Context.INPUT_METHOD_SERVICE);
		if (inputMethodManager != null) {
			inputMethodManager.showSoftInput(steamLoginCredentialPasswordField, InputMethodManager.SHOW_IMPLICIT);
		}
		requestSteamLoginCredentialAutofillField(steamLoginCredentialPasswordField);
		setSteamLoginCredentialStatus("Enter your Steam password. StS2 Spirelink will clear it after handoff.");
	}

	private void setSteamLoginCredentialStatus(String text) {
		if (steamLoginCredentialStatusText != null) {
			steamLoginCredentialStatusText.setText(text == null ? "" : text);
		}
	}

	private void updateSteamLoginCredentialKeyboardInsets() {
		if (steamLoginCredentialOverlay == null || steamLoginCredentialScrollView == null) {
			return;
		}

		android.graphics.Rect visibleFrame = new android.graphics.Rect();
		steamLoginCredentialOverlay.getWindowVisibleDisplayFrame(visibleFrame);
		View rootView = steamLoginCredentialOverlay.getRootView();
		int rootHeight = rootView == null ? steamLoginCredentialOverlay.getHeight() : rootView.getHeight();
		int keyboardHeight = Math.max(0, rootHeight - visibleFrame.bottom);
		boolean visibleWideLayout = useSteamLoginCredentialWideLayout();
		boolean visibleShortHeightLayout = visibleWideLayout && useSteamLoginCredentialShortHeightLayout();
		if (isSteamLoginCredentialPanelVisible()
				&& (visibleWideLayout != steamLoginCredentialWideLayout
					|| visibleShortHeightLayout != steamLoginCredentialShortHeightLayout)) {
			reflowSteamLoginCredentialPanelForCurrentWindow();
			return;
		}

		int bottomPadding = Math.max(dp(18), keyboardHeight + dp(18));
		if (steamLoginCredentialScrollView.getPaddingBottom() == bottomPadding) {
			return;
		}

		steamLoginCredentialScrollView.setPadding(
			steamLoginCredentialScrollView.getPaddingLeft(),
			steamLoginCredentialScrollView.getPaddingTop(),
			steamLoginCredentialScrollView.getPaddingRight(),
			bottomPadding
		);
	}

	private void scheduleSteamLoginCredentialFocusScroll(View target) {
		if (target == null || steamLoginCredentialScrollView == null) {
			return;
		}

		steamLoginCredentialScrollView.postDelayed(() -> {
			updateSteamLoginCredentialKeyboardInsets();
			if (steamLoginCredentialScrollView != null && target.isShown()) {
				int targetScroll = target == steamLoginCredentialUsernameField ? 0 : Math.max(0, target.getBottom() - dp(96));
				steamLoginCredentialScrollView.smoothScrollTo(0, targetScroll);
			}
		}, 180L);
	}

	private void setSteamLoginCredentialPanelEnabled(boolean enabled) {
		if (steamLoginCredentialUsernameField != null) {
			steamLoginCredentialUsernameField.setEnabled(enabled);
		}
		if (steamLoginCredentialPasswordField != null) {
			steamLoginCredentialPasswordField.setEnabled(enabled);
		}
		if (steamLoginCredentialNextPasswordButton != null) {
			steamLoginCredentialNextPasswordButton.setEnabled(enabled);
		}
		if (steamLoginCredentialSubmitButton != null) {
			steamLoginCredentialSubmitButton.setEnabled(enabled);
		}
		if (steamLoginCredentialCancelButton != null) {
			steamLoginCredentialCancelButton.setEnabled(enabled);
		}
		if (steamLoginCredentialPasswordVisibilityButton != null) {
			steamLoginCredentialPasswordVisibilityButton.setEnabled(enabled);
		}
	}

	private void clearSteamLoginCredentialPanel() {
		synchronized (steamLoginCredentialLock) {
			clearPendingSteamLoginCredentialsLocked();
		}
		clearSteamLoginCredentialPanelSensitiveFields();
	}

	private void clearPendingSteamLoginCredentialsLocked() {
		pendingSteamLoginCredentialUsername = "";
		pendingSteamLoginCredentialPassword = "";
		pendingSteamLoginCredentialExpiresAtMs = 0L;
	}

	private void clearSteamLoginCredentialPanelSensitiveFields() {
		clearSteamLoginCredentialVisibleFieldText();
		setSteamLoginCredentialPasswordVisibilityState(false);
		setSteamLoginCredentialStatus(steamLoginCredentialDefaultStatusText());
	}

	private void clearSteamLoginCredentialVisibleFieldText() {
		if (steamLoginCredentialUsernameField != null) {
			steamLoginCredentialUsernameField.setText("");
			steamLoginCredentialUsernameField.setError(null);
		}
		if (steamLoginCredentialPasswordField != null) {
			steamLoginCredentialPasswordField.setText("");
			steamLoginCredentialPasswordField.setError(null);
		}
	}

	private void clearSteamLoginCredentialViewReferences() {
		steamLoginCredentialOverlay = null;
		steamLoginCredentialScrollView = null;
		steamLoginCredentialUsernameField = null;
		steamLoginCredentialPasswordField = null;
		steamLoginCredentialStatusText = null;
		steamLoginCredentialSubmitButton = null;
		steamLoginCredentialCancelButton = null;
		steamLoginCredentialNextPasswordButton = null;
		steamLoginCredentialPasswordVisibilityButton = null;
		steamLoginCredentialPasswordVisible = false;
		steamLoginCredentialWideLayout = false;
		steamLoginCredentialShortHeightLayout = false;
	}

	private static void setSteamCredentialWebDomain(ViewStructure structure, String webDomain) {
		if (android.os.Build.VERSION.SDK_INT >= 26 && structure != null) {
			structure.setWebDomain(webDomain);
		}
	}

	private static final class SteamLoginCredentialEditText extends EditText {
		private final String webDomain;

		SteamLoginCredentialEditText(Context context, String webDomain) {
			super(context);
			this.webDomain = webDomain;
		}

		@Override
		public void onProvideAutofillStructure(ViewStructure structure, int flags) {
			super.onProvideAutofillStructure(structure, flags);
			setSteamCredentialWebDomain(structure, webDomain);
			if (android.os.Build.VERSION.SDK_INT >= 26 && structure != null) {
				CharSequence description = getContentDescription();
				if (description != null) {
					structure.setHint(description);
				}
			}
		}
	}

	private int dp(int value) {
		return (int)(value * getResources().getDisplayMetrics().density + 0.5f);
	}

	private void setSteamKitDebugLogMode() {
		boolean enabled = false;
		try {
			enabled = android.provider.Settings.Global.getInt(getContentResolver(), "sts2_steamkit_debug_logs", 0) == 1;
			android.system.Os.setenv(ENV_STEAMKIT_DEBUG_LOGS, enabled ? "1" : "0", true);
			if (enabled) {
				Log.i(TAG, "Sanitized SteamKit debug logging enabled by Android global setting");
			}
		} catch (Exception e) {
			Log.w(TAG, "Failed to set SteamKit debug log mode", e);
			try {
				android.system.Os.setenv(ENV_STEAMKIT_DEBUG_LOGS, "0", true);
			} catch (Exception ignored) {
			}
		}
	}

	public void deleteKeystoreKey() {
		try {
			KeyStore keyStore = KeyStore.getInstance("AndroidKeyStore");
			keyStore.load(null);
			keyStore.deleteEntry(KEYSTORE_ALIAS);
		} catch (Exception e) {
			Log.e(TAG, "Failed to delete keystore key", e);
		}
	}

	private final java.util.concurrent.atomic.AtomicInteger httpRequestIds =
		new java.util.concurrent.atomic.AtomicInteger();
	private static final long ASYNC_HTTP_RESPONSE_TTL_MS = 5L * 60L * 1000L;
	private final java.util.concurrent.ConcurrentHashMap<String, AsyncHttpResponse> httpRequestResponses =
		new java.util.concurrent.ConcurrentHashMap<>();
	private static final long CANCELED_HTTP_REQUEST_TTL_MS = 5L * 60L * 1000L;
	private final java.util.concurrent.ConcurrentHashMap<String, Long> canceledHttpRequests =
		new java.util.concurrent.ConcurrentHashMap<>();

	private static final class AsyncHttpResponse {
		final String body;
		final long completedAt;

		AsyncHttpResponse(String body) {
			this.body = body;
			this.completedAt = System.currentTimeMillis();
		}
	}

	// At most 32 requests at once (downloads use far fewer); more wait in the queue instead of
	// each starting a new thread. Idle threads end after 30 s.
	private static final int MAX_HTTP_BRIDGE_THREADS = 32;
	private final java.util.concurrent.ThreadPoolExecutor httpBridgeExecutor = createHttpBridgeExecutor();

	private static java.util.concurrent.ThreadPoolExecutor createHttpBridgeExecutor() {
		java.util.concurrent.atomic.AtomicInteger threadIds = new java.util.concurrent.atomic.AtomicInteger();
		java.util.concurrent.ThreadPoolExecutor executor = new java.util.concurrent.ThreadPoolExecutor(
			MAX_HTTP_BRIDGE_THREADS, MAX_HTTP_BRIDGE_THREADS, 30L, java.util.concurrent.TimeUnit.SECONDS,
			new java.util.concurrent.LinkedBlockingQueue<>(),
			runnable -> {
				Thread thread = new Thread(runnable, "STS2-http-bridge-" + threadIds.incrementAndGet());
				thread.setDaemon(true);
				return thread;
			});
		executor.allowCoreThreadTimeOut(true);
		return executor;
	}

	public String httpRequestAsyncStart(String method, String urlString, String headersJson, String bodyBase64, int timeoutMs) {
		final String requestId = Integer.toString(httpRequestIds.incrementAndGet());
		httpBridgeExecutor.execute(() -> {
			String response;
			try {
				response = performHttpRequest(method, urlString, headersJson, bodyBase64, timeoutMs);
			} catch (Throwable t) {
				Log.e(TAG, "Async HTTP bridge request failed unexpectedly: " + method + " " + sanitizeUrlForLog(urlString), t);
				response = "{\"error\":\"HTTP bridge request failed unexpectedly\"}";
			}
			cleanupAsyncHttpResponses();
			httpRequestResponses.put(requestId, new AsyncHttpResponse(response));
			// Checked after storing: a cancel that came in meanwhile then still finds and drops it
			// (cancel marks first and removes second, so one of the two always sees the other).
			if (canceledHttpRequests.remove(requestId) != null) {
				discardAsyncHttpResponse(httpRequestResponses.remove(requestId));
			}
		});
		return requestId;
	}

	public String httpRequestAsyncPoll(String requestId) {
		cleanupAsyncHttpResponses();
		AsyncHttpResponse response = httpRequestResponses.remove(requestId);
		return response == null ? "" : response.body;
	}

	public void httpRequestAsyncCancel(String requestId) {
		cleanupCanceledHttpRequests();
		canceledHttpRequests.put(requestId, System.currentTimeMillis());
		AsyncHttpResponse stored = httpRequestResponses.remove(requestId);
		if (stored != null) {
			canceledHttpRequests.remove(requestId); // already finished: nothing left to cancel
			discardAsyncHttpResponse(stored);
		}
	}

	// A response nobody will read: delete its downloaded body file, if it has one.
	private static void discardAsyncHttpResponse(AsyncHttpResponse response) {
		if (response == null || response.body == null || !response.body.contains("\"bodyFile\"")) {
			return;
		}
		try {
			String path = new JSONObject(response.body).optString("bodyFile", "");
			if (!path.isEmpty() && !new File(path).delete()) {
				Log.w(TAG, "Could not delete an unread HTTP response file");
			}
		} catch (Exception e) {
			Log.w(TAG, "Could not read an unread HTTP response to delete its file", e);
		}
	}

	private void cleanupCanceledHttpRequests() {
		long cutoff = System.currentTimeMillis() - CANCELED_HTTP_REQUEST_TTL_MS;
		for (Map.Entry<String, Long> entry : canceledHttpRequests.entrySet()) {
			Long canceledAt = entry.getValue();
			if (canceledAt == null) {
				canceledHttpRequests.remove(entry.getKey());
			} else if (canceledAt < cutoff) {
				canceledHttpRequests.remove(entry.getKey(), canceledAt);
			}
		}
	}

	private void cleanupAsyncHttpResponses() {
		long cutoff = System.currentTimeMillis() - ASYNC_HTTP_RESPONSE_TTL_MS;
		for (Map.Entry<String, AsyncHttpResponse> entry : httpRequestResponses.entrySet()) {
			AsyncHttpResponse response = entry.getValue();
			if (response == null) {
				httpRequestResponses.remove(entry.getKey());
			} else if (response.completedAt < cutoff) {
				if (httpRequestResponses.remove(entry.getKey(), response)) {
					discardAsyncHttpResponse(response);
				}
			}
		}
	}

	public String httpRequest(String method, String urlString, String headersJson, String bodyBase64, int timeoutMs) {
		if (android.os.Looper.myLooper() == android.os.Looper.getMainLooper()) {
			return httpRequestOffMainThread(method, urlString, headersJson, bodyBase64, timeoutMs);
		}

		return performHttpRequest(method, urlString, headersJson, bodyBase64, timeoutMs);
	}

	private String httpRequestOffMainThread(
			String method,
			String urlString,
			String headersJson,
			String bodyBase64,
			int timeoutMs) {
		final java.util.concurrent.atomic.AtomicReference<String> result =
			new java.util.concurrent.atomic.AtomicReference<>();
		final java.util.concurrent.CountDownLatch completed = new java.util.concurrent.CountDownLatch(1);
		// Set when the main thread stopped waiting: the response then has no reader, so the worker
		// deletes its downloaded body file itself.
		final java.util.concurrent.atomic.AtomicBoolean abandoned = new java.util.concurrent.atomic.AtomicBoolean();
		Thread worker = new Thread(() -> {
			try {
				result.set(performHttpRequest(method, urlString, headersJson, bodyBase64, timeoutMs));
			} finally {
				completed.countDown();
				if (abandoned.get()) {
					discardAsyncHttpResponse(new AsyncHttpResponse(result.get()));
				}
			}
		}, "STS2-http-bridge");
		worker.setDaemon(true);
		worker.start();

		try {
			// Bounded: this blocks the main thread, and Android shows "app not responding" after
			// 5 s of that. The request's own connect/read timeouts apply per step, so a slow body
			// could otherwise hold the main thread far longer.
			long waitMs = Math.max(1000L, Math.min(timeoutMs, 4000));
			if (!completed.await(waitMs, java.util.concurrent.TimeUnit.MILLISECONDS)) {
				abandoned.set(true);
				// Finished in the instant between the timeout and the flag: clean up here.
				if (completed.getCount() == 0) {
					discardAsyncHttpResponse(new AsyncHttpResponse(result.get()));
				}
				Log.w(TAG, "HTTP bridge request on the main thread took too long; giving up: " + method + " " + sanitizeUrlForLog(urlString));
				return "{\"error\":\"HTTP bridge request timed out on the main thread\"}";
			}
			return result.get();
		} catch (InterruptedException e) {
			Thread.currentThread().interrupt();
			return "{\"error\":\"HTTP bridge request interrupted\"}";
		}
	}

	private String performHttpRequest(String method, String urlString, String headersJson, String bodyBase64, int timeoutMs) {
		HttpURLConnection connection = null;
		try {
			URL url = new URL(urlString);
			// Web requests only: file:, jar: and other schemes have no business here.
			String protocol = url.getProtocol();
			if (!"https".equalsIgnoreCase(protocol) && !"http".equalsIgnoreCase(protocol)) {
				throw new IOException("Only http and https requests are allowed, not " + protocol);
			}
			connection = (HttpURLConnection) url.openConnection();
			connection.setRequestMethod(method);
			connection.setConnectTimeout(timeoutMs);
			connection.setReadTimeout(timeoutMs);
			connection.setInstanceFollowRedirects(false);
			connection.setUseCaches(false);
			connection.setRequestProperty("Accept-Encoding", "identity");

			if (headersJson != null && !headersJson.isEmpty()) {
				JSONObject headers = new JSONObject(headersJson);
				Iterator<String> keys = headers.keys();
				while (keys.hasNext()) {
					String name = keys.next();
					if (
						"Content-Length".equalsIgnoreCase(name)
							|| "Host".equalsIgnoreCase(name)
							|| "Accept-Encoding".equalsIgnoreCase(name)
					) {
						continue;
					}
					JSONArray values = headers.optJSONArray(name);
					if (values == null) {
						continue;
					}
					for (int i = 0; i < values.length(); i++) {
						connection.addRequestProperty(name, values.optString(i, ""));
					}
				}
			}

			byte[] body = (bodyBase64 == null || bodyBase64.isEmpty())
				? new byte[0]
				: Base64.decode(bodyBase64, Base64.NO_WRAP);
			if (body.length > 0) {
				connection.setDoOutput(true);
				try (OutputStream out = connection.getOutputStream()) {
					out.write(body);
				}
			}

			int status = connection.getResponseCode();
			InputStream stream = status >= 400 ? connection.getErrorStream() : connection.getInputStream();
			long contentLength = connection.getContentLengthLong();

			JSONObject response = new JSONObject();
			response.put("status", status);
			response.put("reason", connection.getResponseMessage());

			if (shouldStreamHttpResponseToFile(method, urlString, status, contentLength) && stream != null) {
				File bodyFile = createHttpResponseTempFile();
				try (InputStream in = stream; OutputStream out = new FileOutputStream(bodyFile)) {
					copyHttpBodyBounded(in, out, contentLength);
				} catch (IOException e) {
					if (!bodyFile.delete()) {
						Log.w(TAG, "Could not delete failed CDN response file: " + bodyFile.getAbsolutePath());
					}
					throw e;
				}
				response.put("bodyFile", bodyFile.getAbsolutePath());
			} else {
				byte[] responseBody;
				if (stream == null) {
					responseBody = new byte[0];
				} else {
					try (InputStream in = stream) {
						responseBody = readFullyLimited(in, MAX_BUFFERED_HTTP_RESPONSE_BYTES);
					}
				}
				response.put("body", Base64.encodeToString(responseBody, Base64.NO_WRAP));
			}

			JSONObject responseHeaders = new JSONObject();
			Map<String, List<String>> headerFields = connection.getHeaderFields();
			if (headerFields != null) {
				for (Map.Entry<String, List<String>> entry : headerFields.entrySet()) {
					if (entry == null || entry.getKey() == null || entry.getValue() == null) {
						continue;
					}
					JSONArray values = new JSONArray();
					for (String value : entry.getValue()) {
						if (value != null) {
							values.put(value);
						}
					}
					responseHeaders.put(entry.getKey(), values);
				}
			}
			response.put("headers", responseHeaders);

			return response.toString();
		} catch (Exception e) {
			Log.e(TAG, "HTTP bridge request failed: " + method + " " + sanitizeUrlForLog(urlString), e);
			try {
				JSONObject response = new JSONObject();
				response.put("error", sanitizeErrorForBridge(e, urlString));
				return response.toString();
			} catch (Exception ignored) {
				return "{\"error\":\"HTTP bridge request failed\"}";
			}
		} finally {
			if (connection != null) {
				connection.disconnect();
			}
		}
	}

	// Buffered bodies are small (API answers), so 5 minutes in all is generous. Without an
	// overall limit a server dripping one byte just inside the read timeout kept a worker of
	// the fixed HTTP pool busy forever; enough of them would stall every login and download.
	private static final long MAX_BUFFERED_HTTP_BODY_MS = 5L * 60L * 1000L;

	private byte[] readFullyLimited(InputStream in, int maxBytes) throws IOException {
		long deadline = SystemClock.elapsedRealtime() + MAX_BUFFERED_HTTP_BODY_MS;
		try (ByteArrayOutputStream out = new ByteArrayOutputStream()) {
			byte[] buffer = new byte[8192];
			int total = 0;
			int read;
			while ((read = in.read(buffer)) != -1) {
				if (read > maxBytes - total) {
					throw new IOException("HTTP response body exceeds buffered limit: " + maxBytes);
				}
				if (SystemClock.elapsedRealtime() > deadline) {
					throw new IOException("HTTP response took longer than 5 minutes");
				}
				total += read;
				out.write(buffer, 0, read);
			}
			return out.toByteArray();
		}
	}

	private String sanitizeUrlForLog(String urlString) {
		if (urlString == null) {
			return "<null>";
		}

		int queryIndex = urlString.indexOf('?');
		int fragmentIndex = urlString.indexOf('#');
		int cutIndex = -1;
		if (queryIndex >= 0 && fragmentIndex >= 0) {
			cutIndex = Math.min(queryIndex, fragmentIndex);
		} else if (queryIndex >= 0) {
			cutIndex = queryIndex;
		} else if (fragmentIndex >= 0) {
			cutIndex = fragmentIndex;
		}

		return cutIndex >= 0 ? urlString.substring(0, cutIndex) : urlString;
	}

	private String sanitizeErrorForBridge(Exception error, String urlString) {
		String message = error == null ? "unknown" : error.toString();
		if (urlString != null && !urlString.isEmpty()) {
			message = message.replace(urlString, sanitizeUrlForLog(urlString));
		}
		return redactUrlSuffixes(message);
	}

	private String redactUrlSuffixes(String message) {
		if (message == null || (message.indexOf('?') < 0 && message.indexOf('#') < 0)) {
			return message;
		}

		StringBuilder builder = new StringBuilder(message.length());
		int index = 0;
		while (index < message.length()) {
			char current = message.charAt(index);
			if (current != '?' && current != '#') {
				builder.append(current);
				index++;
				continue;
			}
			if (!isUrlLikeSuffixMarker(message, index)) {
				builder.append(current);
				index++;
				continue;
			}

			builder.append(current).append("<redacted>");
			index++;
			while (index < message.length()) {
				char suffix = message.charAt(index);
				if (Character.isWhitespace(suffix) || suffix == '"' || suffix == '\'' || suffix == ')') {
					break;
				}
				index++;
			}
			if (index < message.length()) {
				builder.append(message.charAt(index));
				index++;
			}
		}

		return builder.toString();
	}

	private boolean isUrlLikeSuffixMarker(String message, int markerIndex) {
		int tokenStart = markerIndex - 1;
		while (tokenStart >= 0) {
			char value = message.charAt(tokenStart);
			if (Character.isWhitespace(value) || value == '"' || value == '\'' || value == '(' || value == ')') {
				break;
			}
			tokenStart--;
		}

		String tokenPrefix = message.substring(tokenStart + 1, markerIndex);
		return tokenPrefix.startsWith("/")
			|| tokenPrefix.indexOf("://") >= 0
			|| tokenPrefix.regionMatches(true, 0, "http://", 0, 7)
			|| tokenPrefix.regionMatches(true, 0, "https://", 0, 8);
	}

	// Bodies streamed to a file (depot chunks and manifests, large GETs) arrive before any hash is
	// checked, sometimes over plain HTTP. So: never more than the server announced, at most
	// 1 GiB when it announced nothing (Steam's chunks are about 1 MB, manifests tens of MB), and
	// at most 30 minutes in all (the read timeout only covers gaps between reads, so a body
	// trickling a byte at a time would otherwise never end).
	private static final long MAX_STREAMED_HTTP_BODY_BYTES = 1L << 30;
	private static final long MAX_STREAMED_HTTP_BODY_MS = 30L * 60L * 1000L;

	private static void copyHttpBodyBounded(InputStream in, OutputStream out, long contentLength) throws IOException {
		// The announced size is the server's word: never more than the overall cap, so a fake
		// "Content-Length: 10^12" can't fill the phone's storage.
		long limit = contentLength >= 0 ? Math.min(contentLength, MAX_STREAMED_HTTP_BODY_BYTES) : MAX_STREAMED_HTTP_BODY_BYTES;
		long deadline = SystemClock.elapsedRealtime() + MAX_STREAMED_HTTP_BODY_MS;
		byte[] buffer = new byte[65536];
		long total = 0;
		int read;
		while ((read = in.read(buffer)) != -1) {
			total += read;
			if (total > limit) {
				throw new IOException("HTTP response is larger than " + limit + " bytes");
			}
			if (SystemClock.elapsedRealtime() > deadline) {
				throw new IOException("HTTP response took longer than 30 minutes");
			}
			out.write(buffer, 0, read);
		}
	}

	private boolean shouldStreamHttpResponseToFile(String method, String urlString, int status, long contentLength) {
		if (!"GET".equalsIgnoreCase(method) || urlString == null) {
			return false;
		}

		return urlString.contains("/chunk/")
			|| urlString.contains("/manifest/")
			|| contentLength >= STREAM_HTTP_RESPONSE_THRESHOLD_BYTES;
	}

	private File createHttpResponseTempFile() throws IOException {
		File cacheDir = getCacheDir();
		File dir = cacheDir != null ? cacheDir : new File(getFilesDir(), "tmp");
		if (!dir.exists() && !dir.mkdirs()) {
			throw new IOException("Could not create HTTP response temp directory: " + dir.getAbsolutePath());
		}
		cleanupStaleHttpResponseFilesDuringDownload(dir);
		return File.createTempFile("sts2_cdn_", ".bin", dir);
	}

	private void cleanupStaleHttpResponseFiles() {
		cleanupStaleHttpResponseFiles(getCacheDir(), 60L * 60L * 1000L);
		cleanupStaleHttpResponseFiles(new File(getFilesDir(), "tmp"), 60L * 60L * 1000L);
	}

	private void cleanupStaleHttpResponseFiles(File dir, long maxAgeMs) {
		try {
			File[] files = dir == null ? null : dir.listFiles();
			if (files == null) {
				return;
			}

			long cutoff = System.currentTimeMillis() - maxAgeMs;
			for (File file : files) {
				if (
					file != null
						&& file.isFile()
						&& file.getName().startsWith("sts2_cdn_")
						&& file.lastModified() < cutoff
						&& !file.delete()
				) {
					Log.w(TAG, "Could not delete stale CDN response file: " + file.getAbsolutePath());
				}
			}
		} catch (Exception e) {
			Log.w(TAG, "Failed to clean stale CDN response files", e);
		}
	}

	private void cleanupStaleHttpResponseFilesDuringDownload(File dir) {
		long now = System.currentTimeMillis();
		if (now - lastHttpResponseCleanupAt < 60L * 1000L) {
			return;
		}

		lastHttpResponseCleanupAt = now;
		cleanupStaleHttpResponseFiles(dir, 5L * 60L * 1000L);
	}

	public String randomBytesBase64(int count) {
		if (count < 0) {
			throw new IllegalArgumentException("count must be non-negative");
		}
		byte[] bytes = new byte[count];
		SECURE_RANDOM.nextBytes(bytes);
		return Base64.encodeToString(bytes, Base64.NO_WRAP);
	}

	public String rsaEncryptBase64(
			String publicKeyBase64,
			String modulusBase64,
			String exponentBase64,
			String dataBase64,
			String paddingName) {
		try {
			byte[] data = Base64.decode(dataBase64, Base64.NO_WRAP);
			KeyFactory keyFactory = KeyFactory.getInstance("RSA");

			PublicKey publicKey;
			if (publicKeyBase64 != null && !publicKeyBase64.isEmpty()) {
				byte[] publicKeyBytes = Base64.decode(publicKeyBase64, Base64.NO_WRAP);
				publicKey = keyFactory.generatePublic(new X509EncodedKeySpec(publicKeyBytes));
			} else {
				byte[] modulus = Base64.decode(modulusBase64, Base64.NO_WRAP);
				byte[] exponent = Base64.decode(exponentBase64, Base64.NO_WRAP);
				publicKey = keyFactory.generatePublic(new RSAPublicKeySpec(
					new BigInteger(1, modulus),
					new BigInteger(1, exponent)));
			}

			String transformation;
			if ("PKCS1".equals(paddingName)) {
				transformation = "RSA/ECB/PKCS1Padding";
			} else if ("OAEP-SHA1".equals(paddingName)) {
				transformation = "RSA/ECB/OAEPWithSHA-1AndMGF1Padding";
			} else {
				throw new IllegalArgumentException("Unsupported RSA padding: " + paddingName);
			}

			Cipher cipher = Cipher.getInstance(transformation);
			cipher.init(Cipher.ENCRYPT_MODE, publicKey);
			return Base64.encodeToString(cipher.doFinal(data), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "RSA bridge encryption failed", e);
			return null;
		}
	}

	public String hmacSha1Base64(String keyBase64, String dataBase64) {
		try {
			byte[] key = Base64.decode(keyBase64, Base64.NO_WRAP);
			byte[] data = Base64.decode(dataBase64, Base64.NO_WRAP);
			Mac mac = Mac.getInstance("HmacSHA1");
			mac.init(new SecretKeySpec(key, "HmacSHA1"));
			return Base64.encodeToString(mac.doFinal(data), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "HMAC-SHA1 bridge failed", e);
			return null;
		}
	}

	public String sha1Base64(String dataBase64) {
		try {
			byte[] data = Base64.decode(dataBase64, Base64.NO_WRAP);
			MessageDigest digest = MessageDigest.getInstance("SHA-1");
			return Base64.encodeToString(digest.digest(data), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "SHA-1 bridge failed", e);
			return null;
		}
	}

	public String sha256Base64(String dataBase64) {
		try {
			byte[] data = Base64.decode(dataBase64, Base64.NO_WRAP);
			MessageDigest digest = MessageDigest.getInstance("SHA-256");
			return Base64.encodeToString(digest.digest(data), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "SHA-256 bridge failed", e);
			return null;
		}
	}

	public String sha1FileBase64(String path) {
		try (InputStream in = new FileInputStream(new File(path))) {
			MessageDigest digest = MessageDigest.getInstance("SHA-1");
			byte[] buffer = new byte[65536];
			int read;
			while ((read = in.read(buffer)) != -1) {
				digest.update(buffer, 0, read);
			}
			return Base64.encodeToString(digest.digest(), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "File SHA-1 bridge failed", e);
			return null;
		}
	}

	public String sha256FileBase64(String path) {
		try (InputStream in = new FileInputStream(new File(path))) {
			MessageDigest digest = MessageDigest.getInstance("SHA-256");
			byte[] buffer = new byte[65536];
			int read;
			while ((read = in.read(buffer)) != -1) {
				digest.update(buffer, 0, read);
			}
			return Base64.encodeToString(digest.digest(), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "File SHA-256 bridge failed", e);
			return null;
		}
	}

	private static String describeGamePck(File pckFile) {
		return describeGamePck(pckFile, true);
	}

	private static String describeGamePck(File pckFile, boolean includeSha256) {
		if (pckFile == null) {
			return "<null>";
		}
		StringBuilder state = new StringBuilder();
		state.append(pckFile.getAbsolutePath());
		state.append(" exists=");
		state.append(pckFile.exists() && pckFile.isFile());
		if (pckFile.exists() && pckFile.isFile()) {
			state.append(" bytes=");
			state.append(pckFile.length());
			if (includeSha256) {
				state.append(" sha256=");
				state.append(sha256Hex(pckFile));
			} else {
				state.append(" sha256=<skipped>");
			}
		}
		return state.toString();
	}

	private static String sha256Hex(File file) {
		try (InputStream in = new FileInputStream(file)) {
			MessageDigest digest = MessageDigest.getInstance("SHA-256");
			byte[] buffer = new byte[65536];
			int read;
			while ((read = in.read(buffer)) != -1) {
				digest.update(buffer, 0, read);
			}
			return bytesToHex(digest.digest());
		} catch (Exception e) {
			Log.w(TAG, "Failed to compute game PCK SHA-256: " + file.getAbsolutePath(), e);
			return "<unavailable:" + e.getClass().getSimpleName() + ">";
		}
	}

	private static String canonicalGameIdentityId(
		String branch,
		String installGeneration,
		String pckSha256,
		String sourceAssemblySha256
	) {
		try {
			String canonical = "game-identity-v1\n"
				+ "branch=" + branch.trim().toLowerCase(java.util.Locale.ROOT) + "\n"
				+ "installGeneration=" + installGeneration.toLowerCase(java.util.Locale.ROOT) + "\n"
				+ "pckSha256=" + pckSha256.toLowerCase(java.util.Locale.ROOT) + "\n"
				+ "sourceAssemblySha256=" + sourceAssemblySha256.toLowerCase(java.util.Locale.ROOT);
			MessageDigest digest = MessageDigest.getInstance("SHA-256");
			return bytesToHex(digest.digest(canonical.getBytes(StandardCharsets.UTF_8)));
		} catch (Exception error) {
			Log.w(TAG, "Failed to calculate current game identity", error);
			return "";
		}
	}

	private static String bytesToHex(byte[] bytes) {
		char[] hex = new char[bytes.length * 2];
		final char[] alphabet = "0123456789abcdef".toCharArray();
		for (int i = 0; i < bytes.length; i++) {
			int value = bytes[i] & 0xff;
			hex[i * 2] = alphabet[value >>> 4];
			hex[i * 2 + 1] = alphabet[value & 0x0f];
		}
		return new String(hex);
	}

	public String aesCryptBase64(
			String operation,
			String mode,
			String paddingName,
			String keyBase64,
			String ivBase64,
			String dataBase64) {
		try {
			byte[] key = Base64.decode(keyBase64, Base64.NO_WRAP);
			byte[] data = Base64.decode(dataBase64, Base64.NO_WRAP);
			String padding;
			if ("None".equals(paddingName)) {
				padding = "NoPadding";
			} else if ("PKCS7".equals(paddingName)) {
				padding = "PKCS5Padding";
			} else {
				throw new IllegalArgumentException("Unsupported AES padding: " + paddingName);
			}

			String transformation = "AES/" + mode + "/" + padding;
			Cipher cipher = Cipher.getInstance(transformation);
			SecretKeySpec keySpec = new SecretKeySpec(key, "AES");
			int cipherMode;
			if ("encrypt".equals(operation)) {
				cipherMode = Cipher.ENCRYPT_MODE;
			} else if ("decrypt".equals(operation)) {
				cipherMode = Cipher.DECRYPT_MODE;
			} else {
				throw new IllegalArgumentException("Unsupported AES operation: " + operation);
			}

			if ("CBC".equals(mode)) {
				byte[] iv = Base64.decode(ivBase64, Base64.NO_WRAP);
				cipher.init(cipherMode, keySpec, new IvParameterSpec(iv));
			} else if ("ECB".equals(mode)) {
				cipher.init(cipherMode, keySpec);
			} else {
				throw new IllegalArgumentException("Unsupported AES mode: " + mode);
			}

			return Base64.encodeToString(cipher.doFinal(data), Base64.NO_WRAP);
		} catch (Exception e) {
			Log.e(TAG, "AES bridge failed", e);
			return null;
		}
	}
}
