package com.game.sts2launcher;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.os.Build;
import android.os.IBinder;
import android.os.PowerManager;
import android.util.Log;

/**
 * Keeps native mode's image build going when the player leaves the app (the build takes about two
 * minutes, once per game or app update), the way RecompArch's BuildService keeps its game builds
 * going: a foreground service with a progress notification.
 *
 * <p>The build itself runs in the game process (C# NativeImageBuilder) and starts the compiler,
 * assembler and linker as child processes. Without a foreground service Android freezes or kills
 * the app soon after it leaves the screen, and the build stops with it (seen on the test phone).
 * A partial wake lock, limited to MAX_WAKE_MS, also keeps the CPU running if the screen turns off.
 *
 * <p>Separate from DownloadKeepAliveService on purpose: shader warmup borrows that one, and it can
 * run at the same time as this build; if they shared a service, the first to finish would stop it
 * for the other.
 *
 * <p>Driven from C# through GodotApp.startNativeBuild / updateNativeBuild / finishNativeBuild.
 */
public final class NativeBuildService extends Service {
	private static final String TAG = "STS2Mobile";
	private static final String CHANNEL_ID = "spirelink_native_build";
	/** The notification shown while building; it belongs to the service. */
	private static final int PROGRESS_ID = 4301;
	/** Separate id for the result, so stopping the service cannot remove it. */
	private static final int RESULT_ID = 4302;
	/** A build takes about two minutes; the wake lock ends on its own after this in any case. */
	private static final long MAX_WAKE_MS = 15 * 60 * 1000L;

	// What the notification shows; set from C# before and during the build.
	private static volatile String text = "";
	private static volatile int done;
	private static volatile int total;
	// What C# last asked for. A finish() can come before onStartCommand (a build that fails at
	// once); "wanted" then tells onStartCommand to leave instead of showing a stale notification.
	private static volatile boolean wanted;
	private static volatile boolean running;

	private PowerManager.WakeLock wakeLock;

	/** Starts the service for a build that is about to begin. False when Android refused. */
	static boolean start(Context context, String message, int steps) {
		text = message == null ? "" : message;
		done = 0;
		total = Math.max(0, steps);
		wanted = true;
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager != null) {
			ensureChannel(manager);
			manager.cancel(RESULT_ID);
		}
		try {
			Intent intent = new Intent(context, NativeBuildService.class);
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
				context.startForegroundService(intent);
			} else {
				context.startService(intent);
			}
			return true;
		} catch (RuntimeException e) {
			// For example a start from the background, which Android refuses; the build still
			// runs, it just isn't protected when the player leaves.
			Log.w(TAG, "Native build service could not start; the build continues without it", e);
			wanted = false;
			return false;
		}
	}

	/** Updates the progress notification (steps finished of all steps, and a line of text). */
	static void update(Context context, String message, int stepsDone, int steps) {
		text = message == null ? text : message;
		done = Math.max(0, stepsDone);
		total = Math.max(0, steps);
		if (!running) {
			return;
		}
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager != null) {
			manager.notify(PROGRESS_ID, progress(context));
		}
	}

	/** The build ended: stops the service and leaves a short result notification. */
	static void finish(Context context, boolean ok, String message) {
		wanted = false;
		try {
			context.stopService(new Intent(context, NativeBuildService.class));
		} catch (RuntimeException e) {
			Log.w(TAG, "Native build service could not be stopped cleanly", e);
		}
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager == null) {
			return;
		}
		ensureChannel(manager);
		manager.cancel(PROGRESS_ID);
		Notification.Builder builder = builder(context)
			.setSmallIcon(ok ? android.R.drawable.stat_sys_download_done : android.R.drawable.stat_notify_error)
			.setContentTitle(ok ? "Native game code ready" : "Native game code build failed")
			.setContentText(ok
				? "Used from the next game start."
				: (message == null || message.isEmpty() ? "The game still runs normally." : message))
			.setAutoCancel(true);
		manager.notify(RESULT_ID, builder.build());
	}

	@Override
	public int onStartCommand(Intent intent, int flags, int startId) {
		// Android requires startForeground after every foreground-service start, even one that
		// is no longer wanted, or it crashes the app; so it always comes first.
		try {
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
				startForeground(PROGRESS_ID, progress(this), ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
			} else {
				startForeground(PROGRESS_ID, progress(this));
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Native build service could not enter the foreground", e);
			stopSelf(startId);
			return START_NOT_STICKY;
		}
		if (!wanted) {
			// The build already finished (or failed) before the service got here.
			stopSelf(startId);
			return START_NOT_STICKY;
		}
		running = true;
		holdWakeLock();
		Log.i(TAG, "Native build service started");
		// If Android kills the app, the build is retried from its capture on the next start.
		return START_NOT_STICKY;
	}

	private void holdWakeLock() {
		if (wakeLock != null) {
			return;
		}
		PowerManager power = (PowerManager) getSystemService(Context.POWER_SERVICE);
		if (power == null) {
			return;
		}
		wakeLock = power.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Spirelink:native-build");
		wakeLock.setReferenceCounted(false);
		wakeLock.acquire(MAX_WAKE_MS);
	}

	/** Android 15+ limits this service type to a few hours a day; the build goes on regardless. */
	@Override
	public void onTimeout(int startId, int fgsType) {
		Log.w(TAG, "Native build service reached Android's time limit");
		stopForeground(STOP_FOREGROUND_DETACH);
		stopSelf(startId);
	}

	@Override
	public void onDestroy() {
		running = false;
		if (wakeLock != null && wakeLock.isHeld()) {
			wakeLock.release();
		}
		wakeLock = null;
		Log.i(TAG, "Native build service stopped");
		super.onDestroy();
	}

	@Override
	public IBinder onBind(Intent intent) {
		return null;
	}

	private static Notification progress(Context context) {
		int steps = total;
		int finished = Math.min(done, steps);
		return builder(context)
			.setSmallIcon(android.R.drawable.stat_notify_sync)
			.setContentTitle("Building native game code")
			.setContentText(text)
			.setStyle(new Notification.BigTextStyle().bigText(
				text + "\nAbout 2 minutes, once per game or app update. You can switch apps; it keeps going."))
			.setProgress(steps > 0 ? steps : 0, finished, steps <= 0)
			.setOngoing(true)
			.build();
	}

	/** Common parts: channel, no sound on updates, tapping opens Spirelink. */
	private static Notification.Builder builder(Context context) {
		Notification.Builder builder = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
			? new Notification.Builder(context, CHANNEL_ID)
			: new Notification.Builder(context);
		builder.setOnlyAlertOnce(true);
		Intent open = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
		if (open != null) {
			builder.setContentIntent(PendingIntent.getActivity(
				context, 0, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
		}
		return builder;
	}

	/** Low-importance channel: visible, but no sound or pop-up for every progress change. */
	private static void ensureChannel(NotificationManager manager) {
		if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O || manager.getNotificationChannel(CHANNEL_ID) != null) {
			return;
		}
		NotificationChannel channel = new NotificationChannel(
			CHANNEL_ID, "Native game code", NotificationManager.IMPORTANCE_LOW);
		channel.setDescription("Progress of native mode's one-time build after a game or app update");
		manager.createNotificationChannel(channel);
	}
}
