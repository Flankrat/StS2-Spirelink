package com.game.sts2launcher;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.IBinder;
import android.os.PowerManager;
import android.util.Log;

/**
 * Keeps a Steam multiplayer connection alive while the app is in the background or the phone is
 * locked. Runs only while connected to another player (started and stopped from C#,
 * SteamMultiplayerSession).
 *
 * Why each part is needed:
 * - Foreground service: without one Android treats the app as a cached background app and may
 *   freeze it (all threads stop) a few seconds after the player leaves it. A frozen app sends no
 *   keep-alives, and the host drops it after the connection timeout (20 s, sts2_gns.cpp).
 * - Partial wake lock: with the screen off the CPU may sleep even for a foreground service; the
 *   connection's own thread and our background pump must keep running.
 * - Wi-Fi lock: stops Wi-Fi from dropping into its deepest power saving while the screen is off,
 *   which would delay or lose the small keep-alive packets.
 * The game itself still pauses (no frames while off screen); its packets wait in the connection
 * until the player returns, which is fine for a turn-based game.
 */
public final class MultiplayerKeepAliveService extends Service {
	private static final String TAG = "STS2Mobile";
	private static final String CHANNEL_ID = "spirelink_multiplayer";
	private static final int NOTIFICATION_ID = 0x5713;
	// Safety net: never hold the CPU awake longer than this, even if a stop is missed.
	private static final long MAX_WAKE_MS = 6L * 60 * 60 * 1000;
	private static volatile boolean running;
	private static volatile String pendingText = "";

	private PowerManager.WakeLock wakeLock;
	private WifiManager.WifiLock wifiLock;

	static boolean isRunning() {
		return running;
	}

	/** Starts the service (or updates its text). Returns false when Android refused. */
	static boolean start(Context context, String text) {
		pendingText = text == null ? "" : text;
		try {
			Intent intent = new Intent(context, MultiplayerKeepAliveService.class);
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
				context.startForegroundService(intent);
			} else {
				context.startService(intent);
			}
			return true;
		} catch (RuntimeException e) {
			// For example Android refuses a foreground-service start made from the background.
			Log.w(TAG, "Multiplayer keep-alive service could not start", e);
			return false;
		}
	}

	static void stop(Context context) {
		if (!running) {
			return;
		}
		try {
			context.stopService(new Intent(context, MultiplayerKeepAliveService.class));
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive service could not be stopped cleanly", e);
		}
	}

	@Override
	public int onStartCommand(Intent intent, int flags, int startId) {
		Notification notification = build(this, pendingText);
		try {
			if (Build.VERSION.SDK_INT >= 34) {
				startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
			} else {
				// Before Android 14 the type comes from the manifest.
				startForeground(NOTIFICATION_ID, notification);
			}
			running = true;
			acquireLocks();
			Log.i(TAG, "Multiplayer keep-alive service started (wake lock + Wi-Fi lock held)");
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive service could not enter the foreground", e);
			stopSelf();
		}
		// If Android kills the app, the connection is gone anyway: do not restart on its own.
		return START_NOT_STICKY;
	}

	private void acquireLocks() {
		try {
			if (wakeLock == null) {
				PowerManager power = (PowerManager) getSystemService(Context.POWER_SERVICE);
				if (power != null) {
					wakeLock = power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Spirelink:multiplayer");
					wakeLock.setReferenceCounted(false);
					wakeLock.acquire(MAX_WAKE_MS);
				}
			}
			if (wifiLock == null) {
				WifiManager wifi = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
				if (wifi != null) {
					// HIGH_PERF keeps Wi-Fi out of power saving with the screen off where the
					// system honours it (LOW_LATENCY only applies while the app is on screen).
					@SuppressWarnings("deprecation")
					int mode = WifiManager.WIFI_MODE_FULL_HIGH_PERF;
					wifiLock = wifi.createWifiLock(mode, "Spirelink:multiplayer");
					wifiLock.setReferenceCounted(false);
					wifiLock.acquire();
				}
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive locks not acquired", e);
		}
	}

	private void releaseLocks() {
		try {
			if (wakeLock != null && wakeLock.isHeld()) {
				wakeLock.release();
			}
			if (wifiLock != null && wifiLock.isHeld()) {
				wifiLock.release();
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive locks not released cleanly", e);
		}
		wakeLock = null;
		wifiLock = null;
	}

	@Override
	public void onDestroy() {
		running = false;
		releaseLocks();
		Log.i(TAG, "Multiplayer keep-alive service stopped (locks released)");
		super.onDestroy();
	}

	@Override
	public IBinder onBind(Intent intent) {
		return null;
	}

	/** Ongoing, silent notification; tapping it brings the game back. */
	private static Notification build(Context context, String text) {
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
				&& manager.getNotificationChannel(CHANNEL_ID) == null) {
			NotificationChannel channel = new NotificationChannel(
				CHANNEL_ID, "Multiplayer connection", NotificationManager.IMPORTANCE_LOW);
			channel.setDescription("Shown while you are connected to another player");
			manager.createNotificationChannel(channel);
		}
		Notification.Builder builder = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
			? new Notification.Builder(context, CHANNEL_ID)
			: new Notification.Builder(context);
		builder.setSmallIcon(android.R.drawable.stat_notify_sync)
			.setContentTitle("Connected to a Steam game")
			.setContentText(text == null || text.isEmpty() ? "Stays connected while the app is in the background" : text)
			.setOngoing(true)
			.setOnlyAlertOnce(true);
		Intent open = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
		if (open != null) {
			builder.setContentIntent(PendingIntent.getActivity(
				context, 1, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
		}
		return builder.build();
	}
}
