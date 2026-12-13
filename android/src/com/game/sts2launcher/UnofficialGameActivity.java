package com.game.sts2launcher;

import android.app.Activity;
import android.content.Intent;
import android.content.SharedPreferences;
import android.os.Bundle;
import android.util.Log;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.UUID;
import org.json.JSONObject;

// The "Slay the Spire 2 (Unofficial)" home-screen icon (off until the player turns it on in
// Settings > Graphics). It opens the game the way the launcher's Play button does, but without
// showing the launcher first.
//
// Fast path: the Play button normally runs the launcher in one process, which checks everything,
// writes a "restart request" and restarts the app into a second process that runs the game, and
// that second process checks everything again before starting it. When the last successful
// launch left authorization evidence that still matches the installed runtime pack, this icon
// writes that restart request itself and starts the app straight in the game-process mode. That
// skips the whole first process (about 6 s). Nothing is trusted that the game process doesn't
// verify itself: it checks the request against the same evidence and the runtime pack, and then
// runs the launcher's full launch checks before starting the game. If any of that fails, the
// app shows the normal launcher.
//
// Otherwise (no usable evidence, or another launch already pending): it opens the launcher with
// a marker that makes the launcher press Play by itself once it can (C# DirectGameLaunch).
public final class UnofficialGameActivity extends Activity {
	private static final String TAG = "STS2Mobile";
	// Read and removed by DirectGameLaunch.cs (same folder: the app's files directory).
	static final String DIRECT_LAUNCH_MARKER = "direct-launch.request";
	// What the game shows for this start (DirectGameLaunch.TakeGameSession).
	static final String DIRECT_LAUNCH_SESSION = "direct-launch.session";
	// Shared preferences GodotApp keeps the restart request in.
	private static final String PREFS_NAME = "sts2mobile";

	@Override
	protected void onCreate(Bundle savedInstanceState) {
		super.onCreate(savedInstanceState);
		if (bringRunningGameToFront()) {
			finish();
			return;
		}
		if (!tryStartGameDirectly()) {
			writeFile(DIRECT_LAUNCH_MARKER, Long.toString(System.currentTimeMillis()));
			Intent launcher = new Intent(this, LauncherActivity.class);
			launcher.setAction(Intent.ACTION_MAIN);
			launcher.addCategory(Intent.CATEGORY_LAUNCHER);
			launcher.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
			startActivity(launcher);
		}
		finish();
	}

	// The game (or launcher) is already open in the background: just show it again, like
	// tapping an app's icon does, instead of starting another launch.
	private boolean bringRunningGameToFront() {
		try {
			android.app.ActivityManager activities = getSystemService(android.app.ActivityManager.class);
			for (android.app.ActivityManager.AppTask task : activities.getAppTasks()) {
				android.app.ActivityManager.RecentTaskInfo info = task.getTaskInfo();
				android.content.ComponentName top = info.topActivity;
				// Only a live task: recents keep tasks whose process has already ended.
				// Not this activity's own task, whether started directly or through the
				// UnofficialGameLauncher alias (its tasks name the alias).
				if (info.isRunning && top != null && !top.getClassName().contains("UnofficialGame")) {
					task.moveToFront();
					return true;
				}
			}
		} catch (Exception error) {
			Log.w(TAG, "Unofficial game icon: could not check for a running game", error);
		}
		return false;
	}

	// The fast path. False when it doesn't apply (the launcher is used instead).
	private boolean tryStartGameDirectly() {
		String attemptId = writeLaunchRequest(this);
		if (attemptId == null) {
			return false;
		}
		writeFile(DIRECT_LAUNCH_SESSION, "ok");
		Intent intent = getPackageManager().getLaunchIntentForPackage(getPackageName());
		if (intent == null) {
			return false;
		}
		// As GodotApp.startRestartTarget: a fresh task, without the launcher's boot animation.
		intent.putExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA, true);
		intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TASK);
		startActivity(intent);
		Log.i(TAG, "Unofficial game icon: starting the game directly (attempt " + attemptId + ")");
		return true;
	}

	// Writes the same request the launcher's Play button writes (LauncherRestartRequest.cs), so
	// the next app start goes straight into the game. Also used by GodotApp.restartIntoGame
	// after the native build. Returns the attempt id, or null when it doesn't apply.
	static String writeLaunchRequest(android.content.Context context) {
		try {
			SharedPreferences prefs = context.getSharedPreferences(PREFS_NAME, MODE_PRIVATE);
			long now = System.currentTimeMillis();
			// A launch is already on its way: don't start a second one.
			if (AndroidLaunchRestartStore.isUnconsumed(prefs.getString(AndroidLaunchRestartStore.KEY, ""), now)) {
				return null;
			}

			// What the last successful launch authorized, and the runtime pack installed now.
			File filesDir = context.getFilesDir();
			String branch = readSelectedBranch(filesDir);
			JSONObject evidence = new JSONObject(readText(new File(filesDir,
				LauncherArtifactLayout.CURRENT_RUNTIME_SLOT_EVIDENCE)));
			JSONObject manifest = new JSONObject(readText(new File(
				LauncherArtifactLayout.runtimePackDirectory(filesDir, branch),
				LauncherArtifactLayout.RUNTIME_PACK_COMPATIBILITY_MANIFEST)));
			String gameIdentityId = evidence.optString("gameIdentityId", "");
			String generation = evidence.optString("installGeneration", "");
			String packId = manifest.optString("packId", "");
			if (gameIdentityId.isEmpty() || generation.isEmpty() || packId.isEmpty()
				|| !gameIdentityId.equals(manifest.optString("gameIdentityId", ""))) {
				return null;
			}

			// The same request the launcher's Play button writes (LauncherRestartRequest.cs).
			JSONObject request = new JSONObject()
				.put("version", 1)
				.put("attemptId", UUID.randomUUID().toString())
				.put("branch", branch)
				.put("safe", false)
				.put("gameIdentityId", gameIdentityId)
				.put("runtimePackId", packId)
				.put("generation", generation)
				.put("createdAtUnixMs", now)
				.put("legacy", false)
				.put("state", "pending");
			AndroidLaunchRestartStore.validate(request.toString(), now);
			if (!prefs.edit().putString(AndroidLaunchRestartStore.KEY, request.toString()).commit()) {
				return null;
			}
			return request.getString("attemptId");
		} catch (Exception error) {
			// Missing or unreadable evidence: the caller falls back to the launcher.
			Log.i(TAG, "Direct game start not possible, using the launcher: " + error.getMessage());
			return null;
		}
	}

	private static String readSelectedBranch(File filesDir) {
		try {
			String branch = readText(LauncherArtifactLayout.selectedBranchFile(filesDir)).trim();
			return branch.isEmpty() ? "public" : branch;
		} catch (Exception error) {
			return "public";
		}
	}

	private static String readText(File file) throws Exception {
		try (FileInputStream in = new FileInputStream(file);
				ByteArrayOutputStream out = new ByteArrayOutputStream()) {
			byte[] buffer = new byte[8192];
			int read;
			while ((read = in.read(buffer)) > 0) {
				out.write(buffer, 0, read);
				if (out.size() > 64 * 1024) {
					throw new IllegalStateException(file.getName() + " is unexpectedly large");
				}
			}
			return out.toString("UTF-8");
		}
	}

	private void writeFile(String name, String text) {
		try (FileOutputStream out = new FileOutputStream(new File(getFilesDir(), name))) {
			out.write(text.getBytes(StandardCharsets.UTF_8));
		} catch (Exception error) {
			Log.w(TAG, "Could not write " + name, error);
		}
	}
}
