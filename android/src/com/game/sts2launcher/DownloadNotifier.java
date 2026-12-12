package com.game.sts2launcher;

import android.Manifest;
import android.app.Activity;
import android.app.Application;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;

/**
 * Shows the game download in Android's notification area.
 *
 * While a download is running it also starts {@link DownloadKeepAliveService}, a foreground
 * service whose only job is to tell Android "this app is busy": without it Android freezes
 * the app a few seconds after the player switches away, and the download stops until they
 * come back.
 *
 * States (sent from C# through GodotApp.updateDownloadNotification):
 * progress = running, paused / done / failed = finished one way or another, clear = remove.
 * shaders / shaders-clear = the separate shader-compiling notification on first game start.
 */
final class DownloadNotifier {
	private static final String TAG = "STS2Mobile";
	private static final String CHANNEL_ID = "spirelink_downloads";
	/** Notification shown while downloading; it belongs to the keep-alive service. */
	static final int PROGRESS_ID = 4201;
	/** Separate id for the end result, so stopping the service cannot remove it. */
	private static final int RESULT_ID = 4202;
	private static final int PERMISSION_REQUEST_CODE = 4203;
	private static boolean permissionAsked;
	// Shader warmup state, for the pause watcher. The warmup notification itself uses
	// PROGRESS_ID, because it is the keep-alive service's notification while it runs.
	private static volatile boolean shaderActive;
	private static volatile int shaderPercent;
	private static boolean pauseWatcherRegistered;

	private DownloadNotifier() {
	}

	static void update(Activity activity, String state, int percent, String text) {
		Context context = activity.getApplicationContext();
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager == null) {
			return;
		}
		ensureChannel(manager);

		// Shader warmup. It runs in the game process after Play, so it never overlaps a download,
		// and it borrows the download's keep-alive service: without a foreground service Android
		// freezes the app seconds after it leaves the screen, and the scan could not continue.
		if ("shaders".equals(state)) {
			askForPermissionOnce(activity);
			watchForAppPause(activity);
			shaderPercent = percent;
			shaderActive = true;
			Notification notification = build(context, state, percent, text);
			if (!DownloadKeepAliveService.start(context, notification) || DownloadKeepAliveService.isRunning()) {
				manager.notify(PROGRESS_ID, notification);
			}
			return;
		}
		if ("shaders-clear".equals(state)) {
			shaderActive = false;
			DownloadKeepAliveService.stop(context);
			manager.cancel(PROGRESS_ID);
			return;
		}

		if ("progress".equals(state)) {
			// Android 13+ only shows notifications after the player allows them; ask once.
			askForPermissionOnce(activity);
			Notification notification = build(context, state, percent, text);
			manager.cancel(RESULT_ID);
			if (!DownloadKeepAliveService.start(context, notification)) {
				// Service could not start (rare); still show plain progress.
				manager.notify(PROGRESS_ID, notification);
			} else if (DownloadKeepAliveService.isRunning()) {
				manager.notify(PROGRESS_ID, notification);
			}
			return;
		}

		// Every other state means the download is no longer running.
		DownloadKeepAliveService.stop(context);
		manager.cancel(PROGRESS_ID);
		if ("clear".equals(state)) {
			manager.cancel(RESULT_ID);
			return;
		}
		manager.notify(RESULT_ID, build(context, state, percent, text));
	}

	/**
	 * The scan half of the warmup (0-50%) keeps going off screen. The second half finishes
	 * shaders by drawing them, which Android does not allow off screen. So when the player
	 * leaves during that half, say that it is waiting for them instead of showing a bar that
	 * looks stuck. The next progress update replaces this text again.
	 */
	private static void watchForAppPause(Activity activity) {
		if (pauseWatcherRegistered) {
			return;
		}
		pauseWatcherRegistered = true;
		final Context context = activity.getApplicationContext();
		activity.getApplication().registerActivityLifecycleCallbacks(new Application.ActivityLifecycleCallbacks() {
			@Override
			public void onActivityPaused(Activity paused) {
				if (!shaderActive || shaderPercent < 50 || !(paused instanceof GodotApp)) {
					return;
				}
				NotificationManager manager =
					(NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
				if (manager != null) {
					manager.notify(PROGRESS_ID, build(
						context, "shaders", shaderPercent, "Paused. Open StS2 Spirelink to continue."));
				}
			}

			// The interface has seven methods; only the pause one is needed.
			@Override public void onActivityCreated(Activity a, Bundle b) { }
			@Override public void onActivityStarted(Activity a) { }
			@Override public void onActivityResumed(Activity a) { }
			@Override public void onActivityStopped(Activity a) { }
			@Override public void onActivitySaveInstanceState(Activity a, Bundle b) { }
			@Override public void onActivityDestroyed(Activity a) { }
		});
	}

	/** A generic "downloading" notification for the keep-alive service when it has none of its own. */
	static Notification placeholder(Context context) {
		NotificationManager manager = (NotificationManager) context.getSystemService(Context.NOTIFICATION_SERVICE);
		if (manager != null) {
			ensureChannel(manager);
		}
		return build(context, "progress", 0, "");
	}

	/** Low-importance channel: visible, but no sound or pop-up for every progress change. */
	private static void ensureChannel(NotificationManager manager) {
		if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O || manager.getNotificationChannel(CHANNEL_ID) != null) {
			return;
		}
		NotificationChannel channel = new NotificationChannel(
			CHANNEL_ID, "Game downloads", NotificationManager.IMPORTANCE_LOW);
		channel.setDescription("Progress of game file downloads");
		manager.createNotificationChannel(channel);
	}

	// Also used by GodotApp.startNativeBuild for the native build's notification.
	static void askForPermissionOnce(Activity activity) {
		if (Build.VERSION.SDK_INT < 33 || permissionAsked) {
			return;
		}
		permissionAsked = true;
		if (activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) {
			return;
		}
		activity.runOnUiThread(() -> {
			try {
				activity.requestPermissions(
					new String[] { Manifest.permission.POST_NOTIFICATIONS }, PERMISSION_REQUEST_CODE);
			} catch (RuntimeException e) {
				Log.w(TAG, "Could not ask for notification permission", e);
			}
		});
	}

	private static Notification build(Context context, String state, int percent, String text) {
		Notification.Builder builder = Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
			? new Notification.Builder(context, CHANNEL_ID)
			: new Notification.Builder(context);

		String title;
		int icon;
		boolean running = "progress".equals(state);
		if ("shaders".equals(state)) {
			title = "Compiling shaders";
			icon = android.R.drawable.stat_notify_sync;
			builder.setProgress(100, Math.max(0, Math.min(100, percent)), percent <= 0);
			// The keep-alive service owns this notification while it runs, and Android removes
			// a service's notification when the process dies, so it cannot get stuck.
		} else if (running) {
			title = "Downloading game files";
			icon = android.R.drawable.stat_sys_download;
			// A bar with a real percentage when known; a moving bar while checking/preparing.
			builder.setProgress(100, Math.max(0, Math.min(100, percent)), percent <= 0);
		} else if ("done".equals(state)) {
			title = "Game download finished";
			icon = android.R.drawable.stat_sys_download_done;
		} else if ("paused".equals(state)) {
			title = "Game download paused";
			icon = android.R.drawable.ic_media_pause;
		} else {
			title = "Game download failed";
			icon = android.R.drawable.stat_notify_error;
		}

		builder.setSmallIcon(icon)
			.setContentTitle(title)
			.setContentText(text == null ? "" : text)
			.setOngoing(running)
			.setOnlyAlertOnce(true)
			.setAutoCancel(!running);

		// Tapping the notification brings the launcher back to the front.
		Intent open = context.getPackageManager().getLaunchIntentForPackage(context.getPackageName());
		if (open != null) {
			builder.setContentIntent(PendingIntent.getActivity(
				context, 0, open, PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE));
		}
		return builder.build();
	}
}
