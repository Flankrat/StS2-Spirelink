package com.game.sts2launcher;

import org.junit.Test;

import static org.junit.Assert.assertEquals;

// The refresh rate rule: lowest rate that is a whole multiple of the FPS limit, else the lowest
// rate at or above it, else the fastest.
public final class RefreshRateControllerTest {
	private static final float[] PHONE = {60f, 90f, 120f};

	@Test
	public void sixtyStaysAtSixtyHz() {
		assertEquals(0, RefreshRateController.choose(PHONE, 60));
		assertEquals(0, RefreshRateController.choose(PHONE, 30));
		// The game's "59" option is for 59.94 Hz screens: still 60 Hz.
		assertEquals(0, RefreshRateController.choose(PHONE, 59));
	}

	@Test
	public void fortyNeedsOneTwentyAndFortyFiveNeedsNinety() {
		assertEquals(2, RefreshRateController.choose(PHONE, 40));
		assertEquals(1, RefreshRateController.choose(PHONE, 45));
	}

	@Test
	public void highLimitsUseTheMatchingFastRate() {
		assertEquals(1, RefreshRateController.choose(PHONE, 90));
		assertEquals(2, RefreshRateController.choose(PHONE, 120));
		// No multiple and nothing faster: the fastest the screen has.
		assertEquals(2, RefreshRateController.choose(PHONE, 144));
		assertEquals(2, RefreshRateController.choose(PHONE, 500));
	}

	@Test
	public void noMultipleFallsBackToTheLowestRateAboveTheLimit() {
		assertEquals(1, RefreshRateController.choose(new float[] {60f, 144f, 165f}, 75));
	}

	@Test
	public void noModes() {
		assertEquals(-1, RefreshRateController.choose(new float[0], 60));
	}
}
