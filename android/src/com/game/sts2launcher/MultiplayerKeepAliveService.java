package com.game.sts2launcher;

import android.app.ActivityManager;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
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
 * - Partial wake lock, held only while the screen is off: then the CPU may sleep even for a
 *   foreground service, and the connection's own thread and our background pump must keep
 *   running. With the screen on the CPU is awake anyway, so holding it would only cost battery.
 * - Wi-Fi lock: stops Wi-Fi from dropping into its deepest power saving while the screen is off,
 *   which would delay or lose the small keep-alive packets.
 * The game itself still pauses (no frames while off screen); its packets wait in the connection
 * until the player returns, which is fine for a turn-based game.
 *
 * The notification has a Leave button (ACTION_LEAVE): C# polls consumeLeaveRequest() and closes
 * the connection, so the friend sees the player leave instead of waiting for a timeout. A second,
 * audible notification (ALERT_*) says when the friend did something or the connection was lost
 * while the player was away.
 */
public final class MultiplayerKeepAliveService extends Service {
	private static final String TAG = "STS2Mobile";
	private static final String CHANNEL_ID = "spirelink_multiplayer";
	private static final int NOTIFICATION_ID = 0x5713;
	// Separate channel with normal importance, so these make a sound (the ongoing one is silent).
	private static final String ALERT_CHANNEL_ID = "spirelink_multiplayer_alerts";
	private static final int ALERT_NOTIFICATION_ID = 0x5714;
	private static final String ACTION_LEAVE = "com.flankrat.sts2spirelink.MULTIPLAYER_LEAVE";
	// Safety net: never hold the CPU awake longer than this, even if a stop is missed.
	private static final long MAX_WAKE_MS = 6L * 60 * 60 * 1000;
	private static volatile boolean running;
	// What C# last asked for. A stop() can come before onStartCommand (start, then the connection
	// drops at once); "running" is still false then, so this is what tells onStartCommand to leave
	// again instead of holding the locks with nobody to stop it.
	private static volatile boolean wanted;
	private static volatile boolean leaveRequested;
	private static volatile String friendName = "";
	// True while this phone is the host rather than a joined player (texts differ).
	private static volatile boolean hosting;

	private PowerManager.WakeLock wakeLock;
	private WifiManager.WifiLock wifiLock;
	private BroadcastReceiver screenReceiver;

	static boolean isRunning() {
		return running;
	}

	/** Starts the service while this phone hosts (notification says so; End game instead of Leave). */
	static boolean startHosting(Context context) {
		return start(context, "", true);
	}

	/** Starts the service (or updates the friend's name). Returns false when Android refused. */
	static boolean start(Context context, String friend) {
		return start(context, friend, false);
	}

	private static boolean start(Context context, String friend, boolean host) {
		hosting = host;
		friendName = friend == null ? "" : friend;
		leaveRequested = false;
		wanted = true;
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
		wanted = false;
		if (!running) {
			return; // not started yet: onStartCommand sees wanted == false and stops itself
		}
		try {
			context.stopService(new Intent(context, MultiplayerKeepAliveService.class));
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive service could not be stopped cleanly", e);
		}
	}

	/** True once after the player tapped Leave; C# then closes the connection. */
	static boolean consumeLeaveRequest() {
		if (!leaveRequested) {
			return false;
		}
		leaveRequested = false;
		return true;
	}

	/** Audible alert: the friend did something while the player was away. Shown once per absence. */
	static void notifyFriendActivity(Context context) {
		String where = hosting ? "your game" : friendName.isEmpty() ? "your friend's game" : friendName + "'s game";
		postAlert(context, "New activity in " + where, "Open Spirelink to catch up.");
	}

	/** The connection ended while the player was away: stop keeping the phone awake and say so. */
	static void notifyLost(Context context, String reason) {
		stop(context);
		String who = friendName.isEmpty() ? "your friend's" : friendName + "'s";
		postAlert(context, hosting ? "Your Steam game ended" : "Disconnected from " + who + " game",
			reason == null || reason.isEmpty() ? "Open Spirelink to see what happened." : reason);
	}

	/** Removes the alert once the player is back in the game. */
	static void clearAlert(Context context) {
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager != null) {
			manager.cancel(ALERT_NOTIFICATION_ID);
		}
	}

	// True while Spirelink is on a lit screen. C#'s "away" also covers long loading hitches (no
	// frame for 250 ms); the player is looking at the game then and needs no alert.
	private static boolean playerIsLooking(Context context) {
		ActivityManager.RunningAppProcessInfo info = new ActivityManager.RunningAppProcessInfo();
		ActivityManager.getMyMemoryState(info);
		PowerManager power = (PowerManager) context.getSystemService(Context.POWER_SERVICE);
		// With our foreground service running, a background app reports FOREGROUND_SERVICE (125),
		// not FOREGROUND (100).
		return info.importance == ActivityManager.RunningAppProcessInfo.IMPORTANCE_FOREGROUND
			&& (power == null || power.isInteractive());
	}

	private static void postAlert(Context context, String title, String text) {
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager == null) {
			return;
		}
		if (playerIsLooking(context)) {
			Log.i(TAG, "Multiplayer alert skipped (game is on screen): " + title);
			return;
		}
		if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && manager.getNotificationChannel(ALERT_CHANNEL_ID) == null) {
			NotificationChannel channel = new NotificationChannel(
				ALERT_CHANNEL_ID, "Multiplayer alerts", NotificationManager.IMPORTANCE_DEFAULT);
			channel.setDescription("When something happens in your friend's game or the connection drops while you are away");
			manager.createNotificationChannel(channel);
		}
		Notification.Builder builder = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
			? new Notification.Builder(context, ALERT_CHANNEL_ID)
			: new Notification.Builder(context);
		builder.setSmallIcon(android.R.drawable.stat_notify_sync)
			.setContentTitle(title)
			.setContentText(text)
			.setAutoCancel(true);
		PendingIntent open = openGameIntent(context);
		if (open != null) {
			builder.setContentIntent(open);
		}
		try {
			manager.notify(ALERT_NOTIFICATION_ID, builder.build());
		} catch (RuntimeException e) {
			// No notification permission (Android 13+): nothing to show, nothing to break.
			Log.w(TAG, "Multiplayer alert not shown", e);
		}
	}

	@Override
	public int onStartCommand(Intent intent, int flags, int startId) {
		if (intent != null && ACTION_LEAVE.equals(intent.getAction())) {
			// From the notification's Leave button. Only meaningful while connected.
			if (running) {
				leaveRequested = true;
				Log.i(TAG, "Multiplayer leave requested from the notification");
			} else {
				// A stale tap created this instance; don't leave it behind as a started service.
				stopSelf(startId);
			}
			return START_NOT_STICKY;
		}
		Notification notification = build(this, friendName);
		try {
			if (Build.VERSION.SDK_INT >= 34) {
				startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE);
			} else {
				// Before Android 14 the type comes from the manifest.
				startForeground(NOTIFICATION_ID, notification);
			}
			running = true;
			if (!wanted) {
				// Stopped before it got here. startForeground had to be called anyway (Android
				// requires it after startForegroundService); now leave without taking any lock.
				Log.i(TAG, "Multiplayer keep-alive service: stop arrived before start; stopping");
				// With startId: if a newer start is already queued, the service stays for it.
				stopSelf(startId);
				return START_NOT_STICKY;
			}
			acquireLocks();
			Log.i(TAG, "Multiplayer keep-alive service started (Wi-Fi lock held; wake lock while the screen is off)");
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive service could not enter the foreground", e);
			stopSelf(startId);
		}
		// If Android kills the app, the connection is gone anyway: do not restart on its own.
		return START_NOT_STICKY;
	}

	private void acquireLocks() {
		try {
			PowerManager power = (PowerManager) getSystemService(Context.POWER_SERVICE);
			if (wakeLock == null && power != null) {
				wakeLock = power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Spirelink:multiplayer");
				wakeLock.setReferenceCounted(false);
			}
			// The wake lock follows the screen: taken when it turns off, dropped when it turns on.
			if (screenReceiver == null) {
				screenReceiver = new BroadcastReceiver() {
					@Override
					public void onReceive(Context context, Intent intent) {
						setCpuAwake(Intent.ACTION_SCREEN_OFF.equals(intent.getAction()));
					}
				};
				IntentFilter filter = new IntentFilter(Intent.ACTION_SCREEN_OFF);
				filter.addAction(Intent.ACTION_SCREEN_ON);
				// Screen broadcasts come from the system; this receiver needs no export either way.
				if (Build.VERSION.SDK_INT >= 33) {
					registerReceiver(screenReceiver, filter, Context.RECEIVER_NOT_EXPORTED);
				} else {
					registerReceiver(screenReceiver, filter);
				}
			}
			setCpuAwake(power != null && !power.isInteractive());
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

	private void setCpuAwake(boolean awake) {
		try {
			if (wakeLock == null) {
				return;
			}
			if (awake && !wakeLock.isHeld()) {
				wakeLock.acquire(MAX_WAKE_MS);
				Log.i(TAG, "Multiplayer keep-alive: screen off, CPU wake lock taken");
			} else if (!awake && wakeLock.isHeld()) {
				wakeLock.release();
				Log.i(TAG, "Multiplayer keep-alive: screen on, CPU wake lock released");
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Multiplayer keep-alive wake lock change failed", e);
		}
	}

	private void releaseLocks() {
		if (screenReceiver != null) {
			try {
				unregisterReceiver(screenReceiver);
			} catch (RuntimeException e) {
				Log.w(TAG, "Multiplayer keep-alive screen receiver not removed", e);
			}
			screenReceiver = null;
		}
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

	private static PendingIntent openGameIntent(Context context) {
		Intent open = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
		return open == null ? null : PendingIntent.getActivity(
			context, 1, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
	}

	/** Ongoing, silent notification; tapping it brings the game back, Leave ends the session. */
	private static Notification build(Context context, String friend) {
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
			.setContentTitle(hosting ? "Hosting a Steam game"
				: friend == null || friend.isEmpty() ? "Connected to a Steam game" : "In " + friend + "'s game")
			.setContentText(hosting ? "Friends stay connected while the app is in the background"
				: "Stays connected while the app is in the background")
			.setOngoing(true)
			.setOnlyAlertOnce(true);
		PendingIntent open = openGameIntent(context);
		if (open != null) {
			builder.setContentIntent(open);
		}
		// Leave: handled in onStartCommand, then by C# (consumeLeaveRequest).
		Intent leave = new Intent(context, MultiplayerKeepAliveService.class).setAction(ACTION_LEAVE);
		PendingIntent leaveIntent = PendingIntent.getService(
			context, 2, leave, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
		builder.addAction(new Notification.Action.Builder(null, hosting ? "End game" : "Leave game", leaveIntent).build());
		return builder.build();
	}
}
