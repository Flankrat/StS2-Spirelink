package com.game.sts2launcher;

import java.io.File;
import java.io.FileInputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

/**
 * Removes a native-mode image made by another install of the app, before Godot can load it.
 *
 * <p>The engine loads {@code <files>/aot/<assembly>} plus its {@code .so} for every assembly that
 * has one, as soon as it loads that assembly, and Godot loads GodotSharp while it boots, before
 * any Spirelink C# code runs. So the C# checks of the image come too late for GodotSharp: after
 * an app update the old image was still used for one start, and that start could not capture
 * the patches for a new image (the patches were compiled in, not applied), which cost one more
 * start before native mode came back.
 *
 * <p>When the image is built, C# writes {@code aot/app.stamp}: the folder Android extracted the
 * app's native libraries to. Android picks a new random folder ({@code /data/app/~~...==/}) for
 * every install or update, so a stamp that isn't this process's folder means the image belongs
 * to another install. An image without a stamp (built before this check existed) is treated the
 * same way: removed once, then rebuilt with a stamp.
 */
final class NativeImageGuard {
	static final String IMAGE_DIRECTORY = "aot";
	static final String STAMP_FILE = "app.stamp";

	private NativeImageGuard() {
	}

	/**
	 * Checks the image in {@code filesDir}; returns a short description of what happened, for the
	 * log ("none", "current", or "removed: ...").
	 */
	static String removeIfFromOtherInstall(File filesDir, String nativeLibraryDir) {
		deleteSetAsideFolders(filesDir);
		File image = new File(filesDir, IMAGE_DIRECTORY);
		File[] contents = image.listFiles();
		if (contents == null || contents.length == 0) {
			return "none";
		}
		String stamp = readStamp(new File(image, STAMP_FILE));
		if (stamp != null && samePath(stamp, nativeLibraryDir)) {
			return "current";
		}
		String reason = "made by another install of the app (stamp "
			+ (stamp == null ? "missing" : stamp) + ", now " + nativeLibraryDir + ")";
		// Renamed away first, in one step: if a delete below fails, no assembly/code pair is left
		// under aot/ for the engine to load (deleting file by file could remove the stamp but
		// leave an old pair behind). Nothing has loaded these files yet; Godot hasn't started.
		File setAside = new File(filesDir, SET_ASIDE_PREFIX + System.currentTimeMillis());
		if (image.renameTo(setAside)) {
			deleteRecursively(setAside);
			return "removed: " + reason;
		}
		deleteRecursively(image);
		return image.exists()
			? "COULD NOT REMOVE (" + reason + ")"
			: "removed: " + reason;
	}

	static final String SET_ASIDE_PREFIX = IMAGE_DIRECTORY + ".removed-";

	// A set-aside image whose delete failed last time (or was interrupted) is retried here.
	private static void deleteSetAsideFolders(File filesDir) {
		File[] leftovers = filesDir.listFiles((dir, name) -> name.startsWith(SET_ASIDE_PREFIX));
		if (leftovers != null) {
			for (File leftover : leftovers) {
				deleteRecursively(leftover);
			}
		}
	}

	private static String readStamp(File stamp) {
		if (!stamp.isFile() || stamp.length() > 4096) {
			return null;
		}
		try (FileInputStream input = new FileInputStream(stamp)) {
			byte[] bytes = new byte[(int) stamp.length()];
			int read = 0;
			while (read < bytes.length) {
				int count = input.read(bytes, read, bytes.length - read);
				if (count < 0) {
					break;
				}
				read += count;
			}
			String text = new String(bytes, 0, read, StandardCharsets.UTF_8).trim();
			return text.isEmpty() ? null : text;
		} catch (IOException error) {
			return null;
		}
	}

	// C# reads the folder from /proc/self/maps and Java from ApplicationInfo; compare them with
	// links resolved so two spellings of one folder still match.
	private static boolean samePath(String left, String right) {
		if (left.equals(right)) {
			return true;
		}
		try {
			return new File(left).getCanonicalPath().equals(new File(right).getCanonicalPath());
		} catch (IOException error) {
			return false;
		}
	}

	private static void deleteRecursively(File file) {
		File[] children = file.isDirectory() ? file.listFiles() : null;
		if (children != null) {
			for (File child : children) {
				deleteRecursively(child);
			}
		}
		file.delete();
	}
}
