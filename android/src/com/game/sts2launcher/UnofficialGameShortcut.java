package com.game.sts2launcher;

import android.content.Context;
import android.content.Intent;
import android.content.pm.ShortcutInfo;
import android.content.pm.ShortcutManager;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.drawable.Icon;
import android.os.Build;
import android.util.Log;
import java.io.File;
import java.util.Collections;
import java.util.List;

/**
 * The "Slay the Spire 2 (Unofficial)" home-screen shortcut, with the game's own icon.
 *
 * <p>The icon is not part of Spirelink: C# (UnofficialGameIcon) copies it from the player's own
 * downloaded game files (the game project's icon inside its .pck) into app-private storage,
 * {@code <files>/unofficial-game-icon.png}. App-drawer icons can only come from the APK, so the
 * game's icon can only appear on a pinned shortcut, which Android lets an app create with a
 * bitmap made at runtime. Android asks the player to confirm adding it.
 *
 * <p>The shortcut opens UnofficialGameActivity. The app-drawer entry (UnofficialGameLauncher,
 * with Spirelink's generic icon) is only turned on where the shortcut can't be made.
 */
final class UnofficialGameShortcut {
	private static final String TAG = "STS2Mobile";
	static final String ID = "unofficial-game";
	static final String ICON_FILE = "unofficial-game-icon.png";
	// Adaptive icons are 108 dp, shown through a mask that keeps the middle 72 dp; at 4x.
	private static final int ADAPTIVE_SIZE = 432;
	private static final int ICON_SIZE = 256;
	private static final int BACKGROUND = Color.rgb(0x1B, 0x22, 0x28);

	private UnofficialGameShortcut() {
	}

	/**
	 * The setting was turned on: re-enable an existing shortcut (and refresh its icon), or ask
	 * the launcher to pin a new one. False when there is no game icon yet or the launcher can't
	 * pin shortcuts; the app-drawer entry works either way.
	 */
	static boolean requestOrEnable(Context context) {
		ShortcutManager manager = manager(context);
		if (manager == null) {
			return false;
		}
		ShortcutInfo info = build(context);
		if (info == null) {
			Log.i(TAG, "Unofficial shortcut: no game icon yet (it is copied when the game starts)");
			return false;
		}
		try {
			if (isPinned(manager)) {
				manager.enableShortcuts(Collections.singletonList(ID));
				manager.updateShortcuts(Collections.singletonList(info));
				return true;
			}
			if (!manager.isRequestPinShortcutSupported()) {
				Log.i(TAG, "Unofficial shortcut: this launcher can't pin shortcuts");
				return false;
			}
			return manager.requestPinShortcut(info, null);
		} catch (RuntimeException e) {
			Log.w(TAG, "Unofficial shortcut could not be added", e);
			return false;
		}
	}

	/** The setting was turned off: a pinned shortcut is greyed out (only the player can remove it). */
	static void disable(Context context) {
		ShortcutManager manager = manager(context);
		if (manager == null) {
			return;
		}
		try {
			if (isPinned(manager)) {
				manager.disableShortcuts(Collections.singletonList(ID),
					"Turned off in StS2 Spirelink (Settings > Graphics)");
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Unofficial shortcut could not be disabled", e);
		}
	}

	/** The game icon file changed (a game update): give a pinned shortcut the new icon. */
	static void refresh(Context context) {
		ShortcutManager manager = manager(context);
		if (manager == null) {
			return;
		}
		try {
			if (!isPinned(manager)) {
				return;
			}
			ShortcutInfo info = build(context);
			if (info != null) {
				manager.updateShortcuts(Collections.singletonList(info));
			}
		} catch (RuntimeException e) {
			Log.w(TAG, "Unofficial shortcut icon could not be updated", e);
		}
	}

	/** The launcher can pin shortcuts and the game's icon has been copied. */
	static boolean canPin(Context context) {
		ShortcutManager manager = manager(context);
		return manager != null && manager.isRequestPinShortcutSupported()
			&& new File(context.getFilesDir(), ICON_FILE).isFile();
	}

	static boolean isPinned(Context context) {
		ShortcutManager manager = manager(context);
		return manager != null && isPinned(manager);
	}

	private static ShortcutManager manager(Context context) {
		// Pinned shortcuts need Android 8.
		return Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
			? context.getSystemService(ShortcutManager.class)
			: null;
	}

	private static boolean isPinned(ShortcutManager manager) {
		List<ShortcutInfo> pinned = manager.getPinnedShortcuts();
		for (ShortcutInfo info : pinned) {
			if (ID.equals(info.getId())) {
				return true;
			}
		}
		return false;
	}

	private static ShortcutInfo build(Context context) {
		Bitmap icon = adaptiveIcon(new File(context.getFilesDir(), ICON_FILE));
		if (icon == null) {
			return null;
		}
		Intent intent = new Intent(Intent.ACTION_MAIN)
			.setClass(context, UnofficialGameActivity.class)
			.addCategory(Intent.CATEGORY_LAUNCHER);
		return new ShortcutInfo.Builder(context, ID)
			.setShortLabel("StS2 (Unofficial)")
			.setLongLabel("Slay the Spire 2 (Unofficial)")
			.setIcon(Icon.createWithAdaptiveBitmap(icon))
			.setIntent(intent)
			.build();
	}

	/**
	 * The game's icon (pixel art) on a plain dark square, sized for Android's adaptive icon mask:
	 * 256 of 432 px, inside the 288 px middle the mask always shows. Scaled without smoothing so
	 * the pixel art stays sharp (1024 -> 256 is an exact quarter).
	 */
	static Bitmap adaptiveIcon(File file) {
		if (!file.isFile() || file.length() <= 0 || file.length() > 8 * 1024 * 1024) {
			return null;
		}
		Bitmap source = BitmapFactory.decodeFile(file.getPath());
		if (source == null) {
			return null;
		}
		// Keeps the picture's shape if a future game icon isn't square.
		float scale = (float) ICON_SIZE / Math.max(source.getWidth(), source.getHeight());
		int width = Math.max(1, Math.round(source.getWidth() * scale));
		int height = Math.max(1, Math.round(source.getHeight() * scale));
		Bitmap scaled = Bitmap.createScaledBitmap(source, width, height, false);
		Bitmap result = Bitmap.createBitmap(ADAPTIVE_SIZE, ADAPTIVE_SIZE, Bitmap.Config.ARGB_8888);
		Canvas canvas = new Canvas(result);
		canvas.drawColor(BACKGROUND);
		canvas.drawBitmap(scaled, (ADAPTIVE_SIZE - width) / 2f, (ADAPTIVE_SIZE - height) / 2f, new Paint());
		if (scaled != source) {
			scaled.recycle();
		}
		source.recycle();
		return result;
	}
}
