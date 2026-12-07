package org.fmod;

import java.lang.reflect.Constructor;
import java.lang.reflect.Method;
import java.lang.reflect.Modifier;
import org.junit.Test;

import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

// libfmod.so calls these Java members by name and JNI signature (strings taken from
// libfmod.so). If one is missing, FMOD aborts the whole app with "no static method ..." /
// "no method ..." the first time it needs it (Dec 7 2026: getDevices(I)[I on game start).
// Classes are loaded without running their static initializers, so no native library loads.
public final class FmodJniContractTest {
	private static final String[][] FMOD_STATIC = {
		{"checkInit", "()Z"},
		{"getAssetManager", "()Landroid/content/res/AssetManager;"},
		{"supportsLowLatency", "()Z"},
		{"supportsAAudio", "()Z"},
		{"supportsSpatial", "()Z"},
		{"getOutputSampleRate", "()I"},
		{"getOutputBlockSize", "()I"},
		{"fileDescriptorFromUri", "(Ljava/lang/String;)I"},
		{"getDevices", "(I)[I"},
		{"getDeviceName", "(I)Ljava/lang/String;"},
		{"getDeviceType", "(I)I"},
		// Natives registered by JNI_OnLoad.
		{"OutputAAudioHeadphonesChanged", "()V"},
		{"SetInputEnumerationChanged", "()V"},
		{"SetOutputEnumerationChanged", "()V"},
	};

	private static final String[][] MEDIA_CODEC_INSTANCE = {
		{"init", "(J)Z"},
		{"getSampleRate", "()I"},
		{"getChannelCount", "()I"},
		{"getLength", "()J"},
		{"read", "([BI)I"},
		{"seek", "(I)V"},
		{"release", "()V"},
	};

	private static final String[][] MEDIA_CODEC_STATIC = {
		{"fmodGetSize", "(J)J"},
		{"fmodReadAt", "(JJ[BII)I"},
	};

	private static final String[][] AUDIO_DEVICE_INSTANCE = {
		{"init", "(IIII)Z"},
		{"write", "([SI)V"},
		{"close", "()V"},
	};

	@Test
	public void fmodHasEveryStaticMethodLibfmodLooksUp() throws Exception {
		assertMethods("org.fmod.FMOD", FMOD_STATIC, true);
	}

	@Test
	public void mediaCodecMatchesLibfmod() throws Exception {
		assertMethods("org.fmod.MediaCodec", MEDIA_CODEC_INSTANCE, false);
		assertMethods("org.fmod.MediaCodec", MEDIA_CODEC_STATIC, true);
		assertPublicNoArgConstructor("org.fmod.MediaCodec");
	}

	@Test
	public void audioDeviceMatchesLibfmod() throws Exception {
		assertMethods("org.fmod.AudioDevice", AUDIO_DEVICE_INSTANCE, false);
		assertPublicNoArgConstructor("org.fmod.AudioDevice");
	}

	private static Class<?> load(String name) throws ClassNotFoundException {
		return Class.forName(name, false, FmodJniContractTest.class.getClassLoader());
	}

	private static void assertMethods(String className, String[][] expected, boolean isStatic) throws Exception {
		Class<?> type = load(className);
		for (String[] entry : expected) {
			Method found = null;
			for (Method method : type.getDeclaredMethods()) {
				if (method.getName().equals(entry[0]) && descriptor(method).equals(entry[1])) {
					found = method;
				}
			}
			if (found == null) {
				fail(className + " has no " + entry[0] + entry[1]);
			}
			assertTrue(className + "." + entry[0] + " static mismatch", Modifier.isStatic(found.getModifiers()) == isStatic);
		}
	}

	private static void assertPublicNoArgConstructor(String className) throws Exception {
		Constructor<?> constructor = load(className).getDeclaredConstructor();
		assertTrue(className + "() must be public for FMOD's NewObject", Modifier.isPublic(constructor.getModifiers()));
	}

	// JNI descriptor of a method, e.g. "(JJ[BII)I".
	private static String descriptor(Method method) {
		StringBuilder builder = new StringBuilder("(");
		for (Class<?> parameter : method.getParameterTypes()) {
			builder.append(typeDescriptor(parameter));
		}
		return builder.append(')').append(typeDescriptor(method.getReturnType())).toString();
	}

	private static String typeDescriptor(Class<?> type) {
		if (type.isArray()) return "[" + typeDescriptor(type.getComponentType());
		if (type == void.class) return "V";
		if (type == boolean.class) return "Z";
		if (type == byte.class) return "B";
		if (type == short.class) return "S";
		if (type == int.class) return "I";
		if (type == long.class) return "J";
		if (type == float.class) return "F";
		if (type == double.class) return "D";
		if (type == char.class) return "C";
		return "L" + type.getName().replace('.', '/') + ";";
	}
}
