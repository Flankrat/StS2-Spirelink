package com.game.sts2launcher;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.OutputStreamWriter;
import java.io.Writer;
import java.nio.charset.StandardCharsets;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.Map;

/**
 * Remembers the SHA-256 of a selected game PCK so a start does not re-read the whole archive.
 *
 * <p>The PCK is over a gigabyte. Without this, one start hashed it three times on the Java side
 * (launch preparation, then the assembly bootstrapper at boot and again in the launch readiness
 * check), about 2 s each. A remembered digest is reused only while the PCK keeps the same path,
 * size and modified time AND the branch's completed-install marker keeps the same contents.
 * Every Steam install or repair rewrites that marker, so a new install always re-hashes. This is
 * the same trust rule the C# launcher already uses for its own pck_identity_cache.json.
 *
 * <p>The file lives next to the C# cache, in the branch's version-slot folder (the parent of the
 * game folder), as one tab-separated line per PCK path. It is plain text, so the JVM unit tests
 * can use it without Android's org.json.
 */
final class PckHashCache {
	static final String FILE_NAME = "pck_hash_cache_android.txt";
	private static final String VERSION = "v1";
	private static final Object LOCK = new Object();
	// Same-process memo: avoids even reading the cache file for the repeated asks in one start.
	private static final Map<String, Entry> MEMO = new HashMap<>();

	/** Hashes a whole file; returns a 64-character lowercase hex SHA-256, or anything else on failure. */
	interface Hasher {
		String sha256(File file);
	}

	private PckHashCache() {
	}

	/**
	 * Returns the PCK's SHA-256, from the cache when the PCK and its install marker are unchanged,
	 * otherwise by hashing it (and remembering the result when hashing succeeded).
	 */
	static String sha256(File pck, Hasher hasher) {
		File file = pck.getAbsoluteFile();
		File gameDirectory = file.getParentFile();
		File marker = gameDirectory == null
			? null
			: new File(gameDirectory, LauncherArtifactLayout.BRANCH_MARKER_FILE);
		// No completed-install marker means nothing to bind a cached digest to: always hash.
		if (marker == null || !marker.isFile() || !file.isFile()) {
			return hasher.sha256(file);
		}
		// The marker is tiny; hashing it every time is what ties the cache to one install.
		String generation = hasher.sha256(marker);
		if (!isSha256(generation)) {
			return hasher.sha256(file);
		}

		long length = file.length();
		long modified = file.lastModified();
		String path = file.getPath();
		File cacheFile = cacheFile(gameDirectory);
		synchronized (LOCK) {
			Entry memo = MEMO.get(path);
			if (memo != null && memo.matches(length, modified, generation)) {
				return memo.sha256;
			}
			Entry stored = cacheFile == null ? null : readEntries(cacheFile).get(path);
			if (stored != null && stored.matches(length, modified, generation)) {
				MEMO.put(path, stored);
				return stored.sha256;
			}
		}

		String sha256 = hasher.sha256(file);
		// Only remember a real digest of a file that did not change while it was being read.
		if (isSha256(sha256) && file.length() == length && file.lastModified() == modified) {
			Entry entry = new Entry(length, modified, generation, sha256.toLowerCase());
			synchronized (LOCK) {
				MEMO.put(path, entry);
				if (cacheFile != null) {
					Map<String, Entry> entries = readEntries(cacheFile);
					entries.put(path, entry);
					writeEntries(cacheFile, entries);
				}
			}
		}
		return sha256;
	}

	/** Forgets the in-process memo (tests use this to check the on-disk cache alone). */
	static void clearMemoForTesting() {
		synchronized (LOCK) {
			MEMO.clear();
		}
	}

	static File cacheFile(File gameDirectory) {
		File slot = gameDirectory.getParentFile();
		return slot == null ? null : new File(slot, FILE_NAME);
	}

	static boolean isSha256(String value) {
		if (value == null || value.length() != 64) {
			return false;
		}
		for (int i = 0; i < value.length(); i++) {
			if (Character.digit(value.charAt(i), 16) < 0) {
				return false;
			}
		}
		return true;
	}

	// Reads "v1<TAB>path<TAB>length<TAB>modified<TAB>generation<TAB>sha256" lines; bad lines are skipped.
	private static Map<String, Entry> readEntries(File cacheFile) {
		Map<String, Entry> entries = new LinkedHashMap<>();
		if (!cacheFile.isFile() || cacheFile.length() > 64 * 1024) {
			return entries;
		}
		try (BufferedReader reader = new BufferedReader(
			new InputStreamReader(new FileInputStream(cacheFile), StandardCharsets.UTF_8))) {
			String line;
			while ((line = reader.readLine()) != null) {
				String[] parts = line.split("\t", -1);
				if (parts.length != 6 || !VERSION.equals(parts[0])) {
					continue;
				}
				try {
					Entry entry = new Entry(
						Long.parseLong(parts[2]),
						Long.parseLong(parts[3]),
						parts[4],
						parts[5]
					);
					if (isSha256(entry.generation) && isSha256(entry.sha256)) {
						entries.put(parts[1], entry);
					}
				} catch (NumberFormatException ignored) {
					// A damaged line just means that PCK gets hashed again.
				}
			}
		} catch (Exception ignored) {
			// An unreadable cache is the same as no cache.
		}
		return entries;
	}

	// Writes to a temp file and renames it, so a crash never leaves half a cache behind.
	private static void writeEntries(File cacheFile, Map<String, Entry> entries) {
		// A unique temp name, so two processes writing at once can't write into the same temp file.
		File temp = new File(cacheFile.getPath() + "." + System.nanoTime() + ".tmp");
		try (Writer writer = new OutputStreamWriter(new FileOutputStream(temp), StandardCharsets.UTF_8)) {
			for (Map.Entry<String, Entry> item : entries.entrySet()) {
				Entry entry = item.getValue();
				writer.write(VERSION + "\t" + item.getKey() + "\t" + entry.length + "\t"
					+ entry.modified + "\t" + entry.generation + "\t" + entry.sha256 + "\n");
			}
		} catch (Exception error) {
			temp.delete();
			return;
		}
		if (!temp.renameTo(cacheFile)) {
			temp.delete();
		}
	}

	private static final class Entry {
		final long length;
		final long modified;
		final String generation;
		final String sha256;

		Entry(long length, long modified, String generation, String sha256) {
			this.length = length;
			this.modified = modified;
			this.generation = generation;
			this.sha256 = sha256;
		}

		boolean matches(long length, long modified, String generation) {
			return this.length == length
				&& this.modified == modified
				&& this.generation.equalsIgnoreCase(generation);
		}
	}
}
