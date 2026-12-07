package com.game.sts2launcher;

import android.content.Intent;
import android.os.Bundle;

/**
 * LauncherActivity is exported (it is the app's launcher icon), so any app on the phone can start
 * it with any extras. Godot's activity turns some extras into engine arguments (for example
 * "command_line_params"), and older launch-request extras could start the game. So the launcher
 * keeps only the few true/false flags that Spirelink itself sends, and passes on to the game only
 * the one the game reads.
 *
 * Kept:
 * - AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA: skip the boot animation after a self-restart
 *   (GodotApp.startRestartTarget, NativeFallbackActivity). Forwarded to the game.
 * - AndroidPendingLaunchState.NATIVE_RECOVERY_INTENT_EXTRA: from NativeFallbackActivity; it only
 *   clears a pending launch, so a fake one can do no harm.
 * - "spirelink_force_engine": emulator test hook, only read on x86 devices.
 * Dropped: everything else, including the old GAME/SAFE launch extras, which no current code
 * sends (launch requests go through AndroidLaunchRestartStore in private storage).
 */
final class LauncherIntentExtras {
	static final String FORCE_ENGINE_EXTRA = "spirelink_force_engine";
	private static final String[] ACCEPTED_FLAGS = {
		AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA,
		AndroidPendingLaunchState.NATIVE_RECOVERY_INTENT_EXTRA,
		FORCE_ENGINE_EXTRA,
	};

	private LauncherIntentExtras() {
	}

	/** Replaces the intent's extras with only the accepted true/false flags. */
	static void sanitize(Intent intent) {
		if (intent == null) {
			return;
		}
		Bundle kept = new Bundle();
		try {
			if (intent.getExtras() == null) {
				return;
			}
			for (String key : ACCEPTED_FLAGS) {
				// getBooleanExtra returns false for a missing key or a value of another type.
				if (intent.getBooleanExtra(key, false)) {
					kept.putBoolean(key, true);
				}
			}
		} catch (RuntimeException e) {
			// Reading the extras unpacks all of them; a value of a class this app doesn't have
			// (sent by another app) throws there (BadParcelableException and similar, Android 12
			// and older). Such a launch keeps no extras instead of crashing the launcher.
			android.util.Log.w("STS2Mobile", "Ignored unreadable launch extras", e);
		}
		intent.replaceExtras(kept);
	}

	/** Copies to the game only what the game reads from its starting intent. */
	static void forwardToGame(Intent source, Intent target) {
		if (source != null && source.getBooleanExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA, false)) {
			target.putExtra(AndroidBootTransitionPolicy.SKIP_INTENT_EXTRA, true);
		}
	}
}
