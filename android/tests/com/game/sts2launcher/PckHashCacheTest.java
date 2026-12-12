package com.game.sts2launcher;

import org.junit.Before;
import org.junit.Test;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.concurrent.atomic.AtomicInteger;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public final class PckHashCacheTest {
	private final AtomicInteger pckReads = new AtomicInteger();

	@Before
	public void forgetMemo() {
		PckHashCache.clearMemoForTesting();
	}

	// Counts how often the PCK itself is read, so the tests can see cache hits.
	private String countingHash(File file) {
		if (file.getName().endsWith(".pck")) {
			pckReads.incrementAndGet();
		}
		return AndroidPreparedGameFiles.sha256OrEmpty(file);
	}

	@Test
	public void unchangedInstallIsHashedOnceEvenAcrossProcesses() throws Exception {
		File pck = fixture();
		String first = PckHashCache.sha256(pck, this::countingHash);
		assertTrue(PckHashCache.isSha256(first));
		assertEquals(first, PckHashCache.sha256(pck, this::countingHash));
		// A new process has no memo; the on-disk cache still answers.
		PckHashCache.clearMemoForTesting();
		assertEquals(first, PckHashCache.sha256(pck, this::countingHash));
		assertEquals(1, pckReads.get());
		assertTrue(PckHashCache.cacheFile(pck.getParentFile()).isFile());
	}

	@Test
	public void newInstallMarkerForcesRehash() throws Exception {
		File pck = fixture();
		PckHashCache.sha256(pck, this::countingHash);
		write(new File(pck.getParentFile(), LauncherArtifactLayout.BRANCH_MARKER_FILE), "generation 2");
		PckHashCache.sha256(pck, this::countingHash);
		assertEquals(2, pckReads.get());
	}

	@Test
	public void changedPckForcesRehash() throws Exception {
		File pck = fixture();
		String first = PckHashCache.sha256(pck, this::countingHash);
		// A different length on purpose: the rewrite can land in the same millisecond, and the
		// cache key is path + size + modified time (+ install marker), like the C# cache's.
		write(pck, "different contents and a different length than before");
		String second = PckHashCache.sha256(pck, this::countingHash);
		assertFalse(first.equals(second));
		assertEquals(2, pckReads.get());
	}

	@Test
	public void failedHashIsNotRemembered() throws Exception {
		File pck = fixture();
		PckHashCache.sha256(pck, file -> file.getName().endsWith(".pck") ? "" : AndroidPreparedGameFiles.sha256OrEmpty(file));
		assertEquals(PckHashCache.isSha256(PckHashCache.sha256(pck, this::countingHash)), true);
		assertEquals(1, pckReads.get());
	}

	@Test
	public void withoutInstallMarkerNothingIsCached() throws Exception {
		File pck = fixture();
		new File(pck.getParentFile(), LauncherArtifactLayout.BRANCH_MARKER_FILE).delete();
		PckHashCache.sha256(pck, this::countingHash);
		PckHashCache.sha256(pck, this::countingHash);
		assertEquals(2, pckReads.get());
		assertFalse(PckHashCache.cacheFile(pck.getParentFile()).exists());
	}

	@Test
	public void damagedCacheFileIsIgnored() throws Exception {
		File pck = fixture();
		write(PckHashCache.cacheFile(pck.getParentFile()), "v1\tnot\ta\tvalid\tline\n");
		assertTrue(PckHashCache.isSha256(PckHashCache.sha256(pck, this::countingHash)));
		assertEquals(1, pckReads.get());
	}

	// slot/game/SlayTheSpire2.pck plus the completed-install marker, like a real branch folder.
	private static File fixture() throws Exception {
		File slot = Files.createTempDirectory("pck-cache").toFile();
		File game = new File(slot, "game");
		assertTrue(game.mkdirs());
		write(new File(game, LauncherArtifactLayout.BRANCH_MARKER_FILE), "generation 1");
		File pck = new File(game, "SlayTheSpire2.pck");
		write(pck, "pretend this is a large game archive");
		return pck;
	}

	private static void write(File file, String text) throws Exception {
		Files.write(file.toPath(), text.getBytes(StandardCharsets.UTF_8));
	}
}
