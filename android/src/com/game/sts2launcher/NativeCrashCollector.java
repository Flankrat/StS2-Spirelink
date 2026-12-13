package com.game.sts2launcher;

import android.app.ActivityManager;
import android.app.ApplicationExitInfo;
import android.content.Context;
import android.content.SharedPreferences;
import android.os.Build;
import android.util.Log;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.List;

/**
 * Turns native crashes (engine, .NET runtime, audio and other C/C++ code) into pending crash
 * reports. Nothing is sent from here: the launcher asks the player on its next start, exactly as
 * for C# and Java crashes (CrashReportStore on the C# side).
 *
 * A native crash kills the process before any of our code can run, so it is picked up afterwards:
 * Android records every process exit (ApplicationExitInfo, Android 11+), and for a native crash
 * on Android 12+ it keeps the tombstone (signal, crashing thread's stack, recent log lines). The
 * app version is stored in the process state summary at start, because ApplicationExitInfo itself
 * does not say which version crashed; a crash from another version is not offered.
 *
 * Every entry point checks the Android version first (recordVersionForThisProcess: 11,
 * collectInBackground: 12), so the helpers below only ever run where the APIs exist.
 */
@android.annotation.TargetApi(Build.VERSION_CODES.R)
final class NativeCrashCollector {
	private static final String TAG = "STS2Mobile";
	private static final String PREFS = "sts2mobile";
	private static final String KEY_LAST_NATIVE_CRASH = "native_crash_last_timestamp";
	private static final String FOLDER = "crash-reports";
	private static final int MAX_EXITS = 8;
	private static final int MAX_FRAMES = 128;
	private static final int MAX_LOG_LINES = 300;
	private static final int MAX_PENDING_NATIVE = 3;

	private NativeCrashCollector() {
	}

	/** Records this process's app version, so a later crash can be matched to it. */
	static void recordVersionForThisProcess(Context context) {
		if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
			return;
		}
		try {
			ActivityManager am = (ActivityManager)context.getSystemService(Context.ACTIVITY_SERVICE);
			if (am != null) {
				// At most 128 bytes; "code|name" is well under that.
				String summary = BuildConfig.VERSION_CODE + "|" + BuildConfig.VERSION_NAME;
				am.setProcessStateSummary(summary.getBytes(StandardCharsets.UTF_8));
			}
		} catch (Throwable e) {
			Log.w(TAG, "Could not record the process state summary for crash reports", e);
		}
	}

	private static final Object COLLECT_LOCK = new Object();

	/** Looks for native crashes since the last check; runs on a background thread. */
	static void collectInBackground(Context context) {
		if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
			return; // tombstones are only handed out from Android 12
		}
		Context app = context.getApplicationContext();
		Thread thread = new Thread(() -> {
			// One collection at a time: two at once read the same "last seen" time and wrote
			// every new crash twice.
			synchronized (COLLECT_LOCK) {
				try {
					collect(app);
				} catch (Throwable e) {
					Log.w(TAG, "Native crash collection failed", e);
				}
			}
		}, "SpirelinkNativeCrashes");
		thread.setDaemon(true);
		thread.start();
	}

	// Only reached from collectInBackground, which returns early below Android 12.
	@android.annotation.TargetApi(Build.VERSION_CODES.S)
	private static void collect(Context context) throws Exception {
		ActivityManager am = (ActivityManager)context.getSystemService(Context.ACTIVITY_SERVICE);
		if (am == null) {
			return;
		}
		SharedPreferences prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
		long lastSeen = prefs.getLong(KEY_LAST_NATIVE_CRASH, 0L);
		List<ApplicationExitInfo> exits = am.getHistoricalProcessExitReasons(context.getPackageName(), 0, MAX_EXITS);
		long newest = lastSeen;
		int written = 0;
		for (ApplicationExitInfo exit : exits) {
			if (exit.getTimestamp() <= lastSeen) {
				continue;
			}
			newest = Math.max(newest, exit.getTimestamp());
			if (exit.getReason() != ApplicationExitInfo.REASON_CRASH_NATIVE || written >= MAX_PENDING_NATIVE) {
				continue;
			}
			if (writePending(context, exit)) {
				written++;
			}
		}
		// Every exit is looked at once, whether it became a report or not.
		prefs.edit().putLong(KEY_LAST_NATIVE_CRASH, newest).apply();
		if (written > 0) {
			Log.i(TAG, "Native crash reports waiting for the player's choice: " + written);
		}
	}

	private static boolean writePending(Context context, ApplicationExitInfo exit) {
		try {
			String versionCode = "";
			String versionName = "";
			byte[] summary = exit.getProcessStateSummary();
			if (summary != null) {
				String text = new String(summary, StandardCharsets.UTF_8);
				int split = text.indexOf('|');
				if (split > 0) {
					versionCode = text.substring(0, split);
					versionName = text.substring(split + 1);
				}
			}

			TombstoneParser.Result tombstone = null;
			try (InputStream trace = exit.getTraceInputStream()) {
				if (trace != null) {
					tombstone = TombstoneParser.parse(trace);
				}
			} catch (Throwable e) {
				Log.w(TAG, "Native crash tombstone could not be read", e);
			}

			JSONObject json = new JSONObject();
			json.put("source", "native");
			json.put("versionCode", versionCode);
			json.put("versionName", versionName);
			json.put("utcMillis", exit.getTimestamp());
			json.put("description", exit.getDescription() == null ? "" : exit.getDescription());
			if (tombstone != null) {
				json.put("signal", tombstone.signalName);
				json.put("signalNumber", tombstone.signalNumber);
				json.put("signalCode", tombstone.signalCodeName);
				if (tombstone.hasFaultAddress) {
					json.put("faultAddress", hex(tombstone.faultAddress));
				}
				json.put("abortMessage", tombstone.abortMessage);
				json.put("threadName", tombstone.threadName);
				JSONArray frames = new JSONArray();
				for (int i = 0; i < tombstone.frames.size() && i < MAX_FRAMES; i++) {
					TombstoneParser.Frame f = tombstone.frames.get(i);
					JSONObject frame = new JSONObject();
					frame.put("pc", hex(f.pc));
					frame.put("relPc", hex(f.relPc));
					frame.put("function", f.functionName);
					frame.put("functionOffset", f.functionOffset);
					// Only the library's file name: the full path holds the app's install folder.
					// Frames without one (anonymous memory) are common; a null here used to throw
					// and lose the whole report.
					frame.put("file", f.fileName == null ? "" : new File(f.fileName).getName());
					frame.put("buildId", f.buildId);
					frames.put(frame);
				}
				json.put("frames", frames);
				// The same frames in the log, for debugging over adb (library file names only).
				Log.i(TAG, "Native crash " + exit.getTimestamp() + ": " + tombstone.signalName + " in "
					+ tombstone.threadName + ", abort: " + tombstone.abortMessage);
				for (int i = 0; i < tombstone.frames.size() && i < 24; i++) {
					TombstoneParser.Frame f = tombstone.frames.get(i);
					Log.i(TAG, "Native crash frame #" + i + " "
						+ (f.fileName == null ? "?" : new File(f.fileName).getName()) + "+" + hex(f.relPc)
						+ " " + (f.functionName == null ? "" : f.functionName + "+" + f.functionOffset));
				}
				JSONArray logs = new JSONArray();
				int start = 0;
				List<TombstoneParser.LogLine> lines = tombstone.logs;
				// Only this process's lines, newest last.
				java.util.ArrayList<TombstoneParser.LogLine> own = new java.util.ArrayList<>();
				for (TombstoneParser.LogLine line : lines) {
					if (line.pid == tombstone.pid) {
						own.add(line);
					}
				}
				start = Math.max(0, own.size() - MAX_LOG_LINES);
				for (int i = start; i < own.size(); i++) {
					TombstoneParser.LogLine line = own.get(i);
					logs.put(line.timestamp + " " + priorityLetter(line.priority) + " " + line.tag + ": " + line.message);
				}
				json.put("logcat", logs);
			}

			File folder = new File(context.getFilesDir(), FOLDER);
			if (!folder.isDirectory() && !folder.mkdirs()) {
				return false;
			}
			File file = new File(folder, "pending-native-" + exit.getTimestamp() + ".json");
			// Written under another name, then renamed: this runs on a background thread at startup
			// while the launcher may already be offering pending reports, and it must never read
			// a half-written one. The temp name doesn't match the launcher's "pending-native-*.json".
			File temp = new File(folder, "writing-native-" + exit.getTimestamp() + ".json.tmp");
			try (FileOutputStream out = new FileOutputStream(temp)) {
				out.write(json.toString().getBytes(StandardCharsets.UTF_8));
				out.getFD().sync();
			}
			if (!temp.renameTo(file)) {
				temp.delete();
				return false;
			}
			return true;
		} catch (Throwable e) {
			Log.w(TAG, "Native crash report could not be written", e);
			return false;
		}
	}

	private static String hex(long value) {
		return "0x" + Long.toHexString(value);
	}

	// Android log priorities 2..7 = V D I W E F.
	private static String priorityLetter(int priority) {
		String letters = "??VDIWEF";
		return priority >= 0 && priority < letters.length() ? letters.substring(priority, priority + 1) : "?";
	}
}
