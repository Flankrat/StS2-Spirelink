package org.fmod;

public final class MediaCodec {
	private MediaCodec() {
	}

	// Registered by libfmod.so's JNI_OnLoad with the signatures "(J)J" and "(JJ[BII)I" (taken
	// from libfmod.so): the old (J)I / (J[BII)I declarations did not match, which also made
	// RegisterNatives fail.
	public static native long fmodGetSize(long handle);

	public static native int fmodReadAt(long handle, long position, byte[] buffer, int offset, int size);
}
