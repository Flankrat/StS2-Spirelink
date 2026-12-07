package com.game.sts2launcher;

import android.app.Notification;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.os.Build;
import android.os.IBinder;
import android.util.Log;

/**
 * Foreground service that exists only while a game download is running.
 *
 * It does no work itself: the download runs in the launcher's own code. Holding a foreground
 * service (with its required notification) is how an app tells Android to keep it running in
 * the background instead of freezing it when the player switches to another app.
 */
public final class DownloadKeepAliveService extends Service {
	private static final String TAG = "STS2Mobile";
	// The notification to show when the service starts; set by start() just before starting.
	private static volatile Notification pendingNotification;
	private static volatile boolean running;
	// Set by stop() until onDestroy: "running" is still true then, but the service is going away,
	// so a start() in that gap must really start it again instead of trusting "running".
	private static volatile boolean stopping;

	static boolean isRunning() {
		return running && !stopping;
	}

	/** Starts the service if needed. Returns false when Android refused, so the caller can fall back. */
	static boolean start(Context context, Notification notification) {
		pendingNotification = notification;
		if (running && !stopping) {
			return true;
		}
		try {
			Intent intent = new Intent(context, DownloadKeepAliveService.class);
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
				context.startForegroundService(intent);
			} else {
				context.startService(intent);
			}
			return true;
		} catch (RuntimeException e) {
			// For example Android refuses a foreground-service start made from the background.
			Log.w(TAG, "Download keep-alive service could not start; download continues without it", e);
			return false;
		}
	}

	static void stop(Context context) {
		pendingNotification = null;
		if (!running) {
			return;
		}
		stopping = true;
		try {
			context.stopService(new Intent(context, DownloadKeepAliveService.class));
		} catch (RuntimeException e) {
			Log.w(TAG, "Download keep-alive service could not be stopped cleanly", e);
		}
	}

	@Override
	public int onStartCommand(Intent intent, int flags, int startId) {
		Notification notification = pendingNotification;
		// No download asked for this start (for example the service was started by a test or by
		// Android itself). Android requires every foreground-service start to be followed by
		// startForeground, or it crashes the app, so show a placeholder first and then leave.
		boolean nothingToDo = notification == null;
		if (nothingToDo) {
			notification = DownloadNotifier.placeholder(this);
		}
		try {
			if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
				startForeground(DownloadNotifier.PROGRESS_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
			} else {
				startForeground(DownloadNotifier.PROGRESS_ID, notification);
			}
			running = true;
			stopping = false;
			Log.i(TAG, "Download keep-alive service started");
			if (nothingToDo) {
				// Marked as stopping like stop() does, so a start() in the gap before onDestroy
				// really starts the service again. With startId: a start already queued after
				// this one keeps the service alive.
				stopping = true;
				stopSelf(startId);
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Download keep-alive service could not enter the foreground", e);
			stopping = true;
			stopSelf(startId);
		}
		// If Android kills the app, do not restart this service on its own.
		return START_NOT_STICKY;
	}

	/** Android 15+ limits this service type to a few hours a day and calls this when time is up. */
	@Override
	public void onTimeout(int startId, int fgsType) {
		Log.w(TAG, "Download keep-alive service reached Android's time limit; stopping it");
		stopSelf();
	}

	@Override
	public void onDestroy() {
		running = false;
		stopping = false;
		Log.i(TAG, "Download keep-alive service stopped");
		super.onDestroy();
	}

	@Override
	public IBinder onBind(Intent intent) {
		return null;
	}
}
