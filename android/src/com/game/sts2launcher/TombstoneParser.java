package com.game.sts2launcher;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/**
 * Reads the parts of an Android tombstone that a crash report needs.
 *
 * Android 12+ keeps a native crash's tombstone in protobuf form and hands it out through
 * ApplicationExitInfo.getTraceInputStream(). The schema is AOSP's
 * system/core/debuggerd/proto/tombstone.proto; only the fields read below are decoded, the rest
 * (registers, memory dumps, open files...) are skipped. A tiny wire-format reader is used instead
 * of a protobuf library, which the app does not otherwise need.
 */
final class TombstoneParser {
	static final class Frame {
		long relPc;
		long pc;
		String functionName = "";
		long functionOffset;
		String fileName = "";
		String buildId = "";
	}

	static final class LogLine {
		String timestamp = "";
		int pid;
		int priority;
		String tag = "";
		String message = "";
	}

	static final class Result {
		int pid;
		int tid;
		int signalNumber;
		String signalName = "";
		String signalCodeName = "";
		boolean hasFaultAddress;
		long faultAddress;
		String abortMessage = "";
		String threadName = "";
		final List<Frame> frames = new ArrayList<>();
		final List<LogLine> logs = new ArrayList<>();
	}

	// Tombstones can carry memory dumps; anything bigger than this is not read.
	static final int MAX_BYTES = 8 * 1024 * 1024;

	private TombstoneParser() {
	}

	static Result parse(InputStream input) throws IOException {
		ByteArrayOutputStream out = new ByteArrayOutputStream();
		byte[] buffer = new byte[16384];
		int read;
		while ((read = input.read(buffer)) != -1) {
			if (out.size() + read > MAX_BYTES) {
				throw new IOException("tombstone larger than " + MAX_BYTES + " bytes");
			}
			out.write(buffer, 0, read);
		}
		return parse(out.toByteArray());
	}

	static Result parse(byte[] bytes) throws IOException {
		Result result = new Result();
		// Threads come as a map (thread id -> Thread); the crashed one is chosen by tid at the end.
		List<byte[]> threads = new ArrayList<>();
		Reader reader = new Reader(bytes, 0, bytes.length);
		while (reader.more()) {
			int tag = (int)reader.varint();
			int field = tag >>> 3;
			int wire = tag & 7;
			switch (field) {
				case 5: result.pid = (int)reader.varint(); break;
				case 6: result.tid = (int)reader.varint(); break;
				case 10: parseSignal(reader.bytes(), result); break;
				case 14: result.abortMessage = reader.string(); break;
				case 16: threads.add(reader.bytes()); break; // map entry {1: key, 2: Thread}
				case 18: parseLogBuffer(reader.bytes(), result); break;
				default: reader.skip(wire); break;
			}
		}
		for (byte[] entry : threads) {
			parseThreadEntry(entry, result);
		}
		return result;
	}

	private static void parseSignal(byte[] bytes, Result result) throws IOException {
		Reader reader = new Reader(bytes, 0, bytes.length);
		while (reader.more()) {
			int tag = (int)reader.varint();
			switch (tag >>> 3) {
				case 1: result.signalNumber = (int)reader.varint(); break;
				case 2: result.signalName = reader.string(); break;
				case 4: result.signalCodeName = reader.string(); break;
				case 8: result.hasFaultAddress = reader.varint() != 0; break;
				case 9: result.faultAddress = reader.varint(); break;
				default: reader.skip(tag & 7); break;
			}
		}
	}

	private static void parseThreadEntry(byte[] entry, Result result) throws IOException {
		Reader reader = new Reader(entry, 0, entry.length);
		long key = -1;
		byte[] thread = null;
		while (reader.more()) {
			int tag = (int)reader.varint();
			switch (tag >>> 3) {
				case 1: key = reader.varint(); break;
				case 2: thread = reader.bytes(); break;
				default: reader.skip(tag & 7); break;
			}
		}
		if (thread == null || key != result.tid) {
			return; // only the thread that crashed
		}
		Reader threadReader = new Reader(thread, 0, thread.length);
		while (threadReader.more()) {
			int tag = (int)threadReader.varint();
			switch (tag >>> 3) {
				case 2: result.threadName = threadReader.string(); break;
				case 4: result.frames.add(parseFrame(threadReader.bytes())); break;
				default: threadReader.skip(tag & 7); break;
			}
		}
	}

	private static Frame parseFrame(byte[] bytes) throws IOException {
		Frame frame = new Frame();
		Reader reader = new Reader(bytes, 0, bytes.length);
		while (reader.more()) {
			int tag = (int)reader.varint();
			switch (tag >>> 3) {
				case 1: frame.relPc = reader.varint(); break;
				case 2: frame.pc = reader.varint(); break;
				case 4: frame.functionName = reader.string(); break;
				case 5: frame.functionOffset = reader.varint(); break;
				case 6: frame.fileName = reader.string(); break;
				case 8: frame.buildId = reader.string(); break;
				default: reader.skip(tag & 7); break;
			}
		}
		return frame;
	}

	private static void parseLogBuffer(byte[] bytes, Result result) throws IOException {
		Reader reader = new Reader(bytes, 0, bytes.length);
		while (reader.more()) {
			int tag = (int)reader.varint();
			if ((tag >>> 3) == 2) {
				result.logs.add(parseLogLine(reader.bytes()));
			} else {
				reader.skip(tag & 7);
			}
		}
	}

	private static LogLine parseLogLine(byte[] bytes) throws IOException {
		LogLine line = new LogLine();
		Reader reader = new Reader(bytes, 0, bytes.length);
		while (reader.more()) {
			int tag = (int)reader.varint();
			switch (tag >>> 3) {
				case 1: line.timestamp = reader.string(); break;
				case 2: line.pid = (int)reader.varint(); break;
				case 4: line.priority = (int)reader.varint(); break;
				case 5: line.tag = reader.string(); break;
				case 6: line.message = reader.string(); break;
				default: reader.skip(tag & 7); break;
			}
		}
		return line;
	}

	// Protobuf wire format: varints, length-delimited bytes, fixed 32/64-bit values.
	static final class Reader {
		private final byte[] data;
		private int position;
		private final int end;

		Reader(byte[] data, int offset, int length) {
			this.data = data;
			this.position = offset;
			this.end = offset + length;
		}

		boolean more() {
			return position < end;
		}

		long varint() throws IOException {
			long value = 0;
			for (int shift = 0; shift < 64; shift += 7) {
				if (position >= end) {
					throw new IOException("truncated varint");
				}
				byte b = data[position++];
				value |= (long)(b & 0x7F) << shift;
				if ((b & 0x80) == 0) {
					return value;
				}
			}
			throw new IOException("varint too long");
		}

		byte[] bytes() throws IOException {
			long length = varint();
			if (length < 0 || length > end - position) {
				throw new IOException("bad length " + length);
			}
			byte[] result = new byte[(int)length];
			System.arraycopy(data, position, result, 0, (int)length);
			position += (int)length;
			return result;
		}

		String string() throws IOException {
			return new String(bytes(), StandardCharsets.UTF_8);
		}

		void skip(int wireType) throws IOException {
			switch (wireType) {
				case 0: varint(); break;
				case 1: advance(8); break;
				case 2: {
					// Checked as a long first: casting a corrupt 64-bit length to int could turn it
					// into a small valid-looking skip (2^32 + 5 became 5) instead of an error.
					long length = varint();
					if (length < 0 || length > end - position) {
						throw new IOException("bad length " + length);
					}
					advance((int)length);
					break;
				}
				case 5: advance(4); break;
				default: throw new IOException("unsupported wire type " + wireType);
			}
		}

		private void advance(int count) throws IOException {
			if (count < 0 || count > end - position) {
				throw new IOException("bad skip " + count);
			}
			position += count;
		}
	}
}
