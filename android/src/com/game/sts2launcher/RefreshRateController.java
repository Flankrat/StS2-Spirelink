package com.game.sts2launcher;

import android.app.Activity;
import android.util.Log;
import android.view.Display;
import android.view.Window;
import android.view.WindowManager;

// Picks the screen refresh rate that fits the game's FPS limit.
//
// Many phones run apps at 60 Hz unless the app asks for more, so a 90 or 120 FPS limit would do
// nothing. The reverse also matters: a 40 FPS limit on a 60 Hz screen cannot be paced evenly
// (frames would alternate between one and two refreshes), but on a 120 Hz screen every frame is
// shown for exactly three refreshes. So the rule is: the lowest refresh rate that is a whole
// multiple of the limit, which also saves battery compared with always running at the maximum.
//
// The choice is a window attribute (preferredDisplayModeId); Android switches the mode while the
// app is in front and drops it when the app leaves.
final class RefreshRateController {
	private static final String TAG = "STS2Mobile";

	private RefreshRateController() {
	}

	// Applies the best display mode for fpsLimit to the activity's window (UI thread).
	static void apply(Activity activity, int fpsLimit) {
		if (activity == null || fpsLimit <= 0) {
			return;
		}
		activity.runOnUiThread(() -> {
			try {
				Display display = activity.getWindowManager().getDefaultDisplay();
				Display.Mode current = display.getMode();
				Display.Mode[] modes = display.getSupportedModes();
				// Only modes with the current resolution: changing resolution here would resize
				// the game's surface.
				java.util.ArrayList<Display.Mode> sameSize = new java.util.ArrayList<>();
				for (Display.Mode mode : modes) {
					if (mode.getPhysicalWidth() == current.getPhysicalWidth()
							&& mode.getPhysicalHeight() == current.getPhysicalHeight()) {
						sameSize.add(mode);
					}
				}
				float[] rates = new float[sameSize.size()];
				for (int i = 0; i < rates.length; i++) {
					rates[i] = sameSize.get(i).getRefreshRate();
				}
				int pick = choose(rates, fpsLimit);
				if (pick < 0) {
					return;
				}
				Display.Mode chosen = sameSize.get(pick);
				Window window = activity.getWindow();
				WindowManager.LayoutParams params = window.getAttributes();
				if (params.preferredDisplayModeId != chosen.getModeId()) {
					params.preferredDisplayModeId = chosen.getModeId();
					window.setAttributes(params);
				}
				Log.i(TAG, "Refresh rate: " + chosen.getRefreshRate() + " Hz for an FPS limit of " + fpsLimit
						+ " (screen supports " + java.util.Arrays.toString(rates) + ")");
			} catch (RuntimeException e) {
				Log.w(TAG, "Refresh rate not changed: " + e);
			}
		});
	}

	// Index of the refresh rate to use for fpsLimit, or -1 with no rates. Pure, unit-tested.
	static int choose(float[] rates, int fpsLimit) {
		if (rates == null || rates.length == 0) {
			return -1;
		}
		int best = -1;
		// 1. Lowest rate that is a whole multiple of the limit (59 counts for 60 Hz screens).
		for (int i = 0; i < rates.length; i++) {
			float multiple = rates[i] / fpsLimit;
			boolean whole = Math.round(multiple) >= 1 && Math.abs(multiple - Math.round(multiple)) < 0.03f;
			if (whole && (best < 0 || rates[i] < rates[best])) {
				best = i;
			}
		}
		if (best >= 0) {
			return best;
		}
		// 2. Otherwise the lowest rate that is at least the limit.
		for (int i = 0; i < rates.length; i++) {
			if (rates[i] >= fpsLimit && (best < 0 || rates[i] < rates[best])) {
				best = i;
			}
		}
		if (best >= 0) {
			return best;
		}
		// 3. Otherwise the fastest the screen can go.
		best = 0;
		for (int i = 1; i < rates.length; i++) {
			if (rates[i] > rates[best]) {
				best = i;
			}
		}
		return best;
	}
}
