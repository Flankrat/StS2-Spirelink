package com.game.sts2launcher;

import android.Manifest;
import android.annotation.SuppressLint;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.net.Uri;
import android.os.Build;
import android.os.PowerManager;
import android.provider.Settings;
import android.util.Log;

/**
 * The first time the player joins a multiplayer game, offers the two phone settings that the
 * background keep-alive (MultiplayerKeepAliveService) depends on. Each is offered once, ever:
 *
 * 1. Battery optimization. Some phones (OnePlus/Oppo, Xiaomi, Samsung) close background apps to
 *    save battery even while they run a foreground service. An app on the "not optimized" list is
 *    left alone, so the connection survives a long break. Asked first, in our own dialog, because
 *    Android's prompt alone does not say why.
 * 2. Notification permission (Android 13+). Without it the keep-alive still works, but its
 *    notification (with the Leave button) and the "your friend made a move" alerts are hidden.
 */
final class MultiplayerBackgroundSetup {
	private static final String TAG = "STS2Mobile";
	private static final String PREFS = "spirelink_multiplayer";
	private static final String BATTERY_OFFERED = "battery_offered";
	private static final String NOTIFICATIONS_ASKED = "notifications_asked";
	private static final int NOTIFICATION_REQUEST_CODE = 0x5715;

	private MultiplayerBackgroundSetup() {
	}

	/** Safe from any thread; does nothing once both offers were made. */
	static void offerOnce(Activity activity) {
		activity.runOnUiThread(() -> {
			try {
				SharedPreferences prefs = activity.getSharedPreferences(PREFS, Context.MODE_PRIVATE);
				if (!prefs.getBoolean(BATTERY_OFFERED, false) && !isBatteryExempt(activity)) {
					prefs.edit().putBoolean(BATTERY_OFFERED, true).apply();
					showBatteryDialog(activity, () -> askNotificationsOnce(activity, prefs));
				} else {
					askNotificationsOnce(activity, prefs);
				}
			} catch (RuntimeException e) {
				// A settings offer must never get in the way of the game.
				Log.w(TAG, "Multiplayer background setup offer failed", e);
			}
		});
	}

	static boolean isBatteryExempt(Context context) {
		PowerManager power = (PowerManager) context.getSystemService(Context.POWER_SERVICE);
		return power != null && power.isIgnoringBatteryOptimizations(context.getPackageName());
	}

	private static void showBatteryDialog(Activity activity, Runnable then) {
		new AlertDialog.Builder(activity, android.R.style.Theme_DeviceDefault_Dialog_Alert)
			.setTitle("Stay connected in the background?")
			.setMessage("Some phones close apps in the background to save battery, even while you are in a "
				+ "friend's game. Let Spirelink run in the background so a break doesn't drop you from the game.\n\n"
				+ "You can change this later in Android's battery settings for Spirelink.")
			.setPositiveButton("Allow", (dialog, which) -> openBatterySetting(activity))
			.setNegativeButton("Not now", null)
			.setOnDismissListener(dialog -> then.run())
			.show();
		Log.i(TAG, "Offered battery optimization exemption for multiplayer");
	}

	// Asks Android directly for this app ("Allow"/"Deny" prompt); falls back to the settings list
	// on phones that do not offer that prompt.
	@SuppressLint("BatteryLife") // sideloaded app; the exemption is the point of this offer
	private static void openBatterySetting(Activity activity) {
		try {
			Intent direct = new Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS)
				.setData(Uri.parse("package:" + activity.getPackageName()));
			activity.startActivity(direct);
		} catch (RuntimeException e) {
			try {
				activity.startActivity(new Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS));
			} catch (RuntimeException e2) {
				Log.w(TAG, "Battery optimization settings could not be opened", e2);
			}
		}
	}

	private static void askNotificationsOnce(Activity activity, SharedPreferences prefs) {
		if (Build.VERSION.SDK_INT < 33 || prefs.getBoolean(NOTIFICATIONS_ASKED, false)) {
			return;
		}
		prefs.edit().putBoolean(NOTIFICATIONS_ASKED, true).apply();
		if (activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) {
			return;
		}
		activity.requestPermissions(new String[] { Manifest.permission.POST_NOTIFICATIONS }, NOTIFICATION_REQUEST_CODE);
		Log.i(TAG, "Asked for notification permission for multiplayer");
	}
}
