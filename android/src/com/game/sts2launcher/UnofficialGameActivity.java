package com.game.sts2launcher;

import android.app.Activity;
import android.content.Intent;
import android.os.Bundle;
import android.util.Log;
import java.io.File;
import java.io.FileOutputStream;
import java.nio.charset.StandardCharsets;

// The "Slay the Spire 2 (Unofficial)" home-screen icon (off until the player turns it on in
// Settings > Graphics). It opens the same launcher, but first leaves a marker that asks it to
// start the game by itself as soon as it can (see the C# DirectGameLaunch), so the icon feels
// like opening the game. The launcher still does every check it does for the Play button, and
// shows itself whenever it needs the player (first download, repair, no ownership marker).
public final class UnofficialGameActivity extends Activity {
	// Read and removed by DirectGameLaunch.cs (same folder: the app's files directory).
	static final String DIRECT_LAUNCH_MARKER = "direct-launch.request";

	@Override
	protected void onCreate(Bundle savedInstanceState) {
		super.onCreate(savedInstanceState);
		try (FileOutputStream out = new FileOutputStream(new File(getFilesDir(), DIRECT_LAUNCH_MARKER))) {
			out.write(Long.toString(System.currentTimeMillis()).getBytes(StandardCharsets.UTF_8));
		} catch (Exception error) {
			// Without the marker the launcher just opens normally.
			Log.w("STS2Mobile", "Could not write the direct-launch marker", error);
		}
		Intent launcher = new Intent(this, LauncherActivity.class);
		launcher.setAction(Intent.ACTION_MAIN);
		launcher.addCategory(Intent.CATEGORY_LAUNCHER);
		launcher.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
		startActivity(launcher);
		finish();
	}
}
