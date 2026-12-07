package org.fmod;

import android.content.Context;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTrack;

// Two roles:
// - static helpers the launcher and FMOD.java use to list audio devices;
// - FMOD's AudioTrack output: libfmod.so creates an instance (<init>()V) and calls
//   init(IIII)Z, write([SI)V and close()V when it falls back to AudioTrack output.
//   Names/signatures come from libfmod.so; FmodJniContractTest checks them.
public final class AudioDevice {
	// Always the application context (GodotApp.initializeFmodAndroid): no leak.
	@android.annotation.SuppressLint("StaticFieldLeak")
	private static Context context;

	private AudioTrack track;

	// FMOD constructs this class from native code.
	public AudioDevice() {
	}

	public static void setContext(Context value) {
		context = value;
	}

	public static AudioDeviceInfo[] getAudioDevices(int flags) {
		Context activeContext = context;
		if (activeContext == null) {
			return new AudioDeviceInfo[0];
		}

		AudioManager audioManager = (AudioManager) activeContext.getSystemService(Context.AUDIO_SERVICE);
		if (audioManager == null) {
			return new AudioDeviceInfo[0];
		}

		return audioManager.getDevices(flags);
	}

	// Opens a 16-bit PCM stream: channels, rate, frames per FMOD block, number of blocks.
	// The buffer holds all of FMOD's blocks but never less than Android's minimum.
	public boolean init(int channelCount, int sampleRate, int framesPerBlock, int blockCount) {
		close();
		int channelMask = channelCount == 1 ? AudioFormat.CHANNEL_OUT_MONO : AudioFormat.CHANNEL_OUT_STEREO;
		if (channelCount > 2) {
			// FMOD down-mixes for this output; more than stereo is not opened here.
			return false;
		}
		int minBytes = AudioTrack.getMinBufferSize(sampleRate, channelMask, AudioFormat.ENCODING_PCM_16BIT);
		if (minBytes <= 0) {
			return false;
		}
		int wantedBytes = Math.max(minBytes, framesPerBlock * blockCount * channelCount * 2);
		try {
			AudioTrack created = new AudioTrack.Builder()
				.setAudioFormat(new AudioFormat.Builder()
					.setEncoding(AudioFormat.ENCODING_PCM_16BIT)
					.setSampleRate(sampleRate)
					.setChannelMask(channelMask)
					.build())
				.setBufferSizeInBytes(wantedBytes)
				.setTransferMode(AudioTrack.MODE_STREAM)
				.build();
			created.play();
			track = created;
			return true;
		} catch (Exception e) {
			return false;
		}
	}

	// Blocking write of interleaved samples (FMOD's mixer thread paces itself on this).
	public void write(short[] samples, int count) {
		AudioTrack active = track;
		if (active != null) {
			active.write(samples, 0, count);
		}
	}

	public void close() {
		AudioTrack active = track;
		track = null;
		if (active != null) {
			try {
				active.stop();
			} catch (IllegalStateException ignored) {
				// Never started: release below is still needed.
			}
			active.release();
		}
	}
}
