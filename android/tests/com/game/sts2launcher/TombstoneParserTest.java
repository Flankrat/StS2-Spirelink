package com.game.sts2launcher;

import org.junit.Test;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

// Builds a small tombstone by hand in protobuf wire format (field numbers from AOSP's
// tombstone.proto) and checks the parser picks the crashed thread, signal, frames and logs.
public final class TombstoneParserTest {
	@Test
	public void readsSignalCrashedThreadFramesAndLogs() throws Exception {
		byte[] signal = message(
			varintField(1, 11),
			stringField(2, "SIGSEGV"),
			stringField(4, "SEGV_MAPERR"),
			varintField(8, 1),
			varintField(9, 0x10)
		);
		byte[] frame0 = message(
			varintField(1, 0x1234),
			varintField(2, 0x7000001234L),
			stringField(4, "Node::add_child"),
			varintField(5, 16),
			stringField(6, "/data/app/~~x/lib/arm64/libgodot_android.so"),
			stringField(8, "abcdef0123456789abcdef0123456789abcdef01")
		);
		byte[] frame1 = message(varintField(1, 0x10), varintField(2, 0x6000000010L), stringField(6, "/apex/libc.so"));
		byte[] crashed = message(varintField(1, 42), stringField(2, "VkThread"), bytesField(4, frame0), bytesField(4, frame1));
		byte[] other = message(varintField(1, 7), stringField(2, "other"), bytesField(4, frame1));
		byte[] log = message(stringField(1, "12-07 04:00:00.000"), varintField(2, 99), varintField(4, 6), stringField(5, "godot"), stringField(6, "boom"));
		byte[] logBuffer = message(stringField(1, "main"), bytesField(2, log));

		byte[] tombstone = message(
			varintField(5, 99),
			varintField(6, 42),
			bytesField(10, signal),
			stringField(14, "abort here"),
			bytesField(16, message(varintField(1, 7), bytesField(2, other))),
			bytesField(16, message(varintField(1, 42), bytesField(2, crashed))),
			bytesField(17, message(varintField(1, 1), varintField(2, 2))), // memory mapping, skipped
			bytesField(18, logBuffer)
		);

		TombstoneParser.Result result = TombstoneParser.parse(tombstone);
		assertEquals(99, result.pid);
		assertEquals(42, result.tid);
		assertEquals("SIGSEGV", result.signalName);
		assertEquals(11, result.signalNumber);
		assertEquals("SEGV_MAPERR", result.signalCodeName);
		assertTrue(result.hasFaultAddress);
		assertEquals(0x10, result.faultAddress);
		assertEquals("abort here", result.abortMessage);
		assertEquals("VkThread", result.threadName);
		assertEquals(2, result.frames.size());
		assertEquals("Node::add_child", result.frames.get(0).functionName);
		assertEquals(0x7000001234L, result.frames.get(0).pc);
		assertEquals(0x1234, result.frames.get(0).relPc);
		assertEquals("abcdef0123456789abcdef0123456789abcdef01", result.frames.get(0).buildId);
		assertEquals(1, result.logs.size());
		assertEquals("boom", result.logs.get(0).message);
		assertEquals(6, result.logs.get(0).priority);
	}

	@Test(expected = java.io.IOException.class)
	public void truncatedInputIsRejected() throws Exception {
		TombstoneParser.parse(new byte[] {(byte)0x52, (byte)0x10, 1, 2});
	}

	// An unknown field whose length doesn't fit in an int: cutting it to int made 2^32 + 5 into a
	// valid-looking 5-byte skip. It must be rejected as a bad length instead.
	@Test(expected = java.io.IOException.class)
	public void oversizedSkippedFieldLengthIsRejected() throws Exception {
		ByteArrayOutputStream out = new ByteArrayOutputStream();
		writeVarint(out, (1000L << 3) | 2); // unknown field 1000, length-delimited
		writeVarint(out, (1L << 32) + 5);
		out.write(new byte[] {1, 2, 3, 4, 5});
		TombstoneParser.parse(out.toByteArray());
	}

	private static byte[] message(byte[]... fields) throws Exception {
		ByteArrayOutputStream out = new ByteArrayOutputStream();
		for (byte[] field : fields) {
			out.write(field);
		}
		return out.toByteArray();
	}

	private static byte[] varintField(int field, long value) throws Exception {
		ByteArrayOutputStream out = new ByteArrayOutputStream();
		writeVarint(out, ((long)field << 3));
		writeVarint(out, value);
		return out.toByteArray();
	}

	private static byte[] stringField(int field, String value) throws Exception {
		return bytesField(field, value.getBytes(StandardCharsets.UTF_8));
	}

	private static byte[] bytesField(int field, byte[] value) throws Exception {
		ByteArrayOutputStream out = new ByteArrayOutputStream();
		writeVarint(out, ((long)field << 3) | 2);
		writeVarint(out, value.length);
		out.write(value);
		return out.toByteArray();
	}

	private static void writeVarint(ByteArrayOutputStream out, long value) {
		while ((value & ~0x7FL) != 0) {
			out.write((int)((value & 0x7F) | 0x80));
			value >>>= 7;
		}
		out.write((int)value);
	}
}
