package com.game.sts2launcher;

import org.junit.Test;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public final class NativeImageGuardTest {
	@Test
	public void imageFromThisInstallIsKept() throws Exception {
		File files = filesWithImage("/data/app/~~abc==/com.example/lib/arm64");
		assertEquals("current", NativeImageGuard.removeIfFromOtherInstall(files, "/data/app/~~abc==/com.example/lib/arm64"));
		assertTrue(new File(files, "aot/sts2.dll.so").isFile());
	}

	@Test
	public void imageFromAnotherInstallIsRemoved() throws Exception {
		File files = filesWithImage("/data/app/~~old==/com.example/lib/arm64");
		String result = NativeImageGuard.removeIfFromOtherInstall(files, "/data/app/~~new==/com.example/lib/arm64");
		assertTrue(result, result.startsWith("removed"));
		assertFalse(new File(files, "aot").exists());
	}

	@Test
	public void imageWithoutStampIsRemoved() throws Exception {
		File files = filesWithImage(null);
		assertTrue(NativeImageGuard.removeIfFromOtherInstall(files, "/data/app/x/lib/arm64").startsWith("removed"));
		assertFalse(new File(files, "aot/sts2.dll").exists());
	}

	@Test
	public void removalLeavesNothingBehindAndClearsOldSetAsideFolders() throws Exception {
		File files = filesWithImage("/data/app/~~old==/lib/arm64");
		File leftover = new File(files, NativeImageGuard.SET_ASIDE_PREFIX + "1");
		assertTrue(leftover.mkdirs());
		write(new File(leftover, "sts2.dll.so"), "old code");
		NativeImageGuard.removeIfFromOtherInstall(files, "/data/app/~~new==/lib/arm64");
		String[] names = files.list();
		assertEquals(0, names == null ? 0 : names.length);
	}

	@Test
	public void noImageIsNothingToDo() throws Exception {
		File files = Files.createTempDirectory("guard").toFile();
		assertEquals("none", NativeImageGuard.removeIfFromOtherInstall(files, "/data/app/x/lib/arm64"));
	}

	@Test
	public void twoSpellingsOfTheSameFolderMatch() throws Exception {
		File libs = Files.createTempDirectory("libs").toFile();
		File files = filesWithImage(libs.getPath() + File.separator + "." + File.separator);
		assertEquals("current", NativeImageGuard.removeIfFromOtherInstall(files, libs.getPath()));
	}

	private static final String LIBS = "/data/app/~~abc==/com.example/lib/arm64";

	@Test
	public void sameBranchLeavesTheImageAlone() throws Exception {
		File files = filesWithBranchImage(LIBS, "public", "public code");
		assertEquals("no change", NativeImageGuard.switchBranch(files, "public", LIBS));
		assertEquals("public code", read(new File(files, "aot/sts2.dll.so")));
	}

	@Test
	public void switchingBranchesSetsTheImageAsideAndBringsItBack() throws Exception {
		File files = filesWithBranchImage(LIBS, "public", "public code");
		// To the beta: the public image is shelved, the beta has none yet.
		NativeImageGuard.switchBranch(files, "public-beta", LIBS);
		assertFalse(new File(files, "aot").exists());
		// The beta's own image gets built...
		writeImage(new File(files, "aot"), LIBS, "public-beta", "beta code");
		// ...and switching back swaps the two, so both builds are kept.
		String note = NativeImageGuard.switchBranch(files, "public", LIBS);
		assertTrue(note, note.contains("restored the public image"));
		assertEquals("public code", read(new File(files, "aot/sts2.dll.so")));
		NativeImageGuard.switchBranch(files, "public-beta", LIBS);
		assertEquals("beta code", read(new File(files, "aot/sts2.dll.so")));
	}

	@Test
	public void aNewImageForABranchReplacesItsOldShelvedOne() throws Exception {
		File files = filesWithBranchImage(LIBS, "public", "old public code");
		NativeImageGuard.switchBranch(files, "public-beta", LIBS);
		NativeImageGuard.switchBranch(files, "public", LIBS); // restores the old one
		writeImage(new File(files, "aot"), LIBS, "public", "new public code"); // rebuilt after a game update
		NativeImageGuard.switchBranch(files, "public-beta", LIBS);
		NativeImageGuard.switchBranch(files, "public", LIBS);
		assertEquals("new public code", read(new File(files, "aot/sts2.dll.so")));
	}

	@Test
	public void shelvedImagesFromAnotherAppInstallAreRemoved() throws Exception {
		File files = filesWithBranchImage("/data/app/~~old==/lib/arm64", "public", "public code");
		NativeImageGuard.switchBranch(files, "public-beta", "/data/app/~~old==/lib/arm64");
		// After an app update, switching back finds the saved image unusable and frees its space.
		NativeImageGuard.switchBranch(files, "public", LIBS);
		assertFalse(new File(files, "aot").exists());
		String[] shelved = new File(files, NativeImageGuard.SHELF_DIRECTORY).list();
		assertEquals(0, shelved == null ? 0 : shelved.length);
	}

	private static File filesWithBranchImage(String libs, String branch, String code) throws Exception {
		File files = Files.createTempDirectory("guard").toFile();
		writeImage(new File(files, "aot"), libs, branch, code);
		return files;
	}

	// Writes (or overwrites, like a rebuild) an image in aot/.
	private static void writeImage(File aot, String libs, String branch, String code) throws Exception {
		aot.mkdirs();
		write(new File(aot, "sts2.dll"), "baked");
		write(new File(aot, "sts2.dll.so"), code);
		write(new File(aot, NativeImageGuard.STAMP_FILE), libs);
		write(new File(aot, NativeImageGuard.BRANCH_STAMP_FILE), branch);
	}

	private static String read(File file) throws Exception {
		return new String(Files.readAllBytes(file.toPath()), StandardCharsets.UTF_8);
	}

	// A files folder holding aot/ with a baked assembly, its code, and (optionally) a stamp.
	private static File filesWithImage(String stamp) throws Exception {
		File files = Files.createTempDirectory("guard").toFile();
		File aot = new File(files, "aot");
		assertTrue(aot.mkdirs());
		write(new File(aot, "sts2.dll"), "baked");
		write(new File(aot, "sts2.dll.so"), "code");
		if (stamp != null) {
			write(new File(aot, NativeImageGuard.STAMP_FILE), stamp + "\n");
		}
		return files;
	}

	private static void write(File file, String text) throws Exception {
		Files.write(file.toPath(), text.getBytes(StandardCharsets.UTF_8));
	}
}
