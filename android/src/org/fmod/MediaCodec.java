package org.fmod;

import android.media.MediaDataSource;
import android.media.MediaExtractor;
import android.media.MediaFormat;
import java.nio.ByteBuffer;

// FMOD's Android decoder for formats it doesn't decode itself (AAC/M4A and similar).
// libfmod.so creates an instance (<init>()V) and calls init(J)Z, getSampleRate()I,
// getChannelCount()I, getLength()J, read([BI)I, seek(I)V and release()V; it registers the two
// natives below to feed the file bytes. Names/signatures come from libfmod.so and are checked by
// FmodJniContractTest. The output is 16-bit interleaved PCM, which is what FMOD expects.
public final class MediaCodec {
	private static final long TIMEOUT_US = 10000;
	private static final int MAX_EMPTY_POLLS = 200;

	private MediaExtractor extractor;
	private android.media.MediaCodec decoder;
	private int sampleRate;
	private int channelCount;
	private long length;
	private boolean inputEnded;
	private boolean outputEnded;
	// True once the decoder has said what it really outputs (see applyOutputFormat).
	private boolean outputFormatKnown;
	// Decoded bytes FMOD has not read yet.
	private byte[] pending = new byte[0];
	private int pendingOffset;
	private int pendingLength;

	// FMOD constructs this class from native code.
	public MediaCodec() {
	}

	// Registered by libfmod.so's JNI_OnLoad with the signatures "(J)J" and "(JJ[BII)I" (taken
	// from libfmod.so): the old (J)I / (J[BII)I declarations did not match, which also made
	// RegisterNatives fail.
	public static native long fmodGetSize(long handle);

	public static native int fmodReadAt(long handle, long position, byte[] buffer, int offset, int size);

	public int getSampleRate() {
		return sampleRate;
	}

	public int getChannelCount() {
		return channelCount;
	}

	// Length in PCM frames (0 when the file doesn't say).
	public long getLength() {
		return length;
	}

	// Opens the first audio track of the file behind FMOD's handle; false if it can't be decoded.
	public boolean init(final long handle) {
		try {
			extractor = new MediaExtractor();
			extractor.setDataSource(new MediaDataSource() {
				@Override
				public int readAt(long position, byte[] buffer, int offset, int size) {
					return fmodReadAt(handle, position, buffer, offset, size);
				}

				@Override
				public long getSize() {
					return fmodGetSize(handle);
				}

				@Override
				public void close() {
				}
			});
			for (int i = 0; i < extractor.getTrackCount(); i++) {
				MediaFormat format = extractor.getTrackFormat(i);
				String mime = format.getString(MediaFormat.KEY_MIME);
				if (mime == null || !mime.startsWith("audio/")) {
					continue;
				}
				extractor.selectTrack(i);
				sampleRate = format.getInteger(MediaFormat.KEY_SAMPLE_RATE);
				channelCount = format.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
				length = format.containsKey(MediaFormat.KEY_DURATION)
					? format.getLong(MediaFormat.KEY_DURATION) * sampleRate / 1000000L
					: 0;
				decoder = android.media.MediaCodec.createDecoderByType(mime);
				decoder.configure(format, null, null, 0);
				decoder.start();
				primeOutputFormat();
				return true;
			}
		} catch (Exception e) {
			// Falls through: FMOD reports the sound as unsupported instead of crashing.
		}
		release();
		return false;
	}

	// Fills data with up to size bytes of PCM; returns the bytes written (0 at the end).
	public int read(byte[] data, int size) {
		int written = 0;
		int emptyPolls = 0;
		while (written < size && decoder != null) {
			if (pendingLength > 0) {
				int count = Math.min(pendingLength, size - written);
				System.arraycopy(pending, pendingOffset, data, written, count);
				pendingOffset += count;
				pendingLength -= count;
				written += count;
				continue;
			}
			if (outputEnded) {
				break;
			}
			// Stops after about 2 s without any output in a row, so a broken stream can't hang
			// FMOD's thread. Reset by every step that makes progress: a decoder that only stalls
			// now and then must not end the read early (that cut audio short).
			if (decodeStep()) {
				emptyPolls = 0;
			} else if (++emptyPolls > MAX_EMPTY_POLLS) {
				break;
			}
		}
		return written;
	}

	// Moves to a PCM frame position (the nearest earlier sync point, as Android allows).
	public void seek(int frame) {
		if (decoder == null || sampleRate <= 0) {
			return;
		}
		extractor.seekTo(frame * 1000000L / sampleRate, MediaExtractor.SEEK_TO_PREVIOUS_SYNC);
		decoder.flush();
		inputEnded = false;
		outputEnded = false;
		pendingLength = 0;
		pendingOffset = 0;
	}

	public void release() {
		if (decoder != null) {
			try {
				decoder.stop();
			} catch (IllegalStateException ignored) {
				// Not started: release below is still needed.
			}
			decoder.release();
			decoder = null;
		}
		if (extractor != null) {
			extractor.release();
			extractor = null;
		}
	}

	// Feeds one input sample and takes one output buffer; true when output was produced.
	private boolean decodeStep() {
		if (!inputEnded) {
			int inputIndex = decoder.dequeueInputBuffer(TIMEOUT_US);
			if (inputIndex >= 0) {
				ByteBuffer input = decoder.getInputBuffer(inputIndex);
				int sampleSize = input == null ? -1 : extractor.readSampleData(input, 0);
				if (sampleSize < 0) {
					decoder.queueInputBuffer(inputIndex, 0, 0, 0, android.media.MediaCodec.BUFFER_FLAG_END_OF_STREAM);
					inputEnded = true;
				} else {
					decoder.queueInputBuffer(inputIndex, 0, sampleSize, extractor.getSampleTime(), 0);
					extractor.advance();
				}
			}
		}

		android.media.MediaCodec.BufferInfo info = new android.media.MediaCodec.BufferInfo();
		int outputIndex = decoder.dequeueOutputBuffer(info, TIMEOUT_US);
		if (outputIndex == android.media.MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
			applyOutputFormat(decoder.getOutputFormat());
			return true; // progress, not an empty poll
		}
		if (outputIndex < 0) {
			return false;
		}
		if (!outputFormatKnown) {
			applyOutputFormat(decoder.getOutputFormat());
		}
		ByteBuffer output = decoder.getOutputBuffer(outputIndex);
		if (output != null && info.size > 0) {
			if (pending.length < info.size) {
				pending = new byte[info.size];
			}
			output.position(info.offset);
			output.get(pending, 0, info.size);
			pendingOffset = 0;
			pendingLength = info.size;
		}
		decoder.releaseOutputBuffer(outputIndex, false);
		if ((info.flags & android.media.MediaCodec.BUFFER_FLAG_END_OF_STREAM) != 0) {
			outputEnded = true;
		}
		return info.size > 0;
	}

	// The decoder's real output can differ from what the file says: HE-AAC doubles the sample rate
	// (the container gives the core rate), and some decoders change the channel count. FMOD plays
	// at the rate it was told, so the told rate must be the decoder's.
	private void applyOutputFormat(MediaFormat format) {
		outputFormatKnown = true;
		if (format == null) {
			return;
		}
		if (format.containsKey(MediaFormat.KEY_SAMPLE_RATE)) {
			int rate = format.getInteger(MediaFormat.KEY_SAMPLE_RATE);
			if (rate > 0 && rate != sampleRate) {
				length = sampleRate > 0 ? length * rate / sampleRate : length;
				sampleRate = rate;
			}
		}
		if (format.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) {
			int channels = format.getInteger(MediaFormat.KEY_CHANNEL_COUNT);
			if (channels > 0) {
				channelCount = channels;
			}
		}
	}

	// Decodes until the first PCM is ready, so the format is the decoder's before FMOD asks for it.
	// The PCM stays in "pending" for the first read.
	private void primeOutputFormat() {
		for (int i = 0; i < MAX_EMPTY_POLLS && !outputFormatKnown && pendingLength == 0 && !outputEnded; i++) {
			decodeStep();
		}
	}
}
