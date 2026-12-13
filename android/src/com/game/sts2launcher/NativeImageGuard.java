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

	// Which Steam branch's game an image was built from (written by C# with app.stamp).
	static final String BRANCH_STAMP_FILE = "branch.stamp";
	// Images of the branches not selected now, one folder per branch, kept for switching back.
	static final String SHELF_DIRECTORY = "native/branch-images";

	/**
	 * Keeps one image per Steam branch (e.g. the public release and the beta), so switching
	 * branches doesn't throw away a build that took minutes. Before Godot boots: an image from
	 * another branch is moved to the shelf (replacing that branch's older one), and the selected
	 * branch's shelved image is moved back, if it's from this install of the app. Moves are
	 * renames, so nothing is copied. C# still checks the image against the installed game, so a
	 * shelved image of an outdated game is rebuilt as usual. Shelved images from another app
	 * install can never be used again and are removed. Returns a short note for the log.
	 */
	static String switchBranch(File filesDir, String branch, String nativeLibraryDir) {
		File image = new File(filesDir, IMAGE_DIRECTORY);
		File shelf = new File(filesDir, SHELF_DIRECTORY);
		StringBuilder note = new StringBuilder();

		String imageBranch = readStamp(new File(image, BRANCH_STAMP_FILE));
		if (imageBranch != null && !shelfFor(shelf, imageBranch).equals(shelfFor(shelf, branch))) {
			File target = shelfFor(shelf, imageBranch);
			removeFolder(filesDir, target);
			shelf.mkdirs();
			if (!image.renameTo(target)) {
				// Left in place: C# finds it doesn't match this game and rebuilds.
				return "could not set aside the " + imageBranch + " image";
			}
			note.append("set aside the ").append(imageBranch).append(" image; ");
		}

		File[] current = image.listFiles();
		if (current == null || current.length == 0) {
			File saved = shelfFor(shelf, branch);
			if (saved.isDirectory()) {
				String stamp = readStamp(new File(saved, STAMP_FILE));
				image.delete(); // an empty aot/ would block the rename
				if (stamp != null && samePath(stamp, nativeLibraryDir) && saved.renameTo(image)) {
					note.append("restored the ").append(branch).append(" image; ");
				}
			}
		}

		File[] shelved = shelf.listFiles();
		if (shelved != null) {
			for (File saved : shelved) {
				String stamp = readStamp(new File(saved, STAMP_FILE));
				if (stamp == null || !samePath(stamp, nativeLibraryDir)) {
					removeFolder(filesDir, saved);
					note.append("removed a saved image from another app install; ");
				}
			}
		}
		return note.length() == 0 ? "no change" : note.toString().trim();
	}

	private static File shelfFor(File shelf, String branch) {
		return new File(shelf, SteamBranchInfo.stateDirectoryName(branch));
	}

	// Renamed out of the way first (one step), then deleted; a failed delete is retried on the
	// next start by deleteSetAsideFolders.
	private static void removeFolder(File filesDir, File folder) {
		if (!folder.exists()) {
			return;
		}
		File setAside = new File(filesDir, SET_ASIDE_PREFIX + System.nanoTime());
		deleteRecursively(folder.renameTo(setAside) ? setAside : folder);
	}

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
