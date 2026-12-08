# StS2 Spirelink

<p align="center">
  <img src="docs/assets/sts2-mobile-icon.svg" alt="StS2 Spirelink icon" width="128" height="128">
</p>

Play your Steam copy of **Slay the Spire 2 on Android**. StS2 Spirelink handles the game download, version selection, mods, and Steam Cloud saves in one app.

> **Status:** early development. StS2 Spirelink has no release of its own yet. It is based on [StS2 Launcher Overhaul](https://github.com/SocialHummingbird/StS2-Launcher-Overhaul) v0.2.439 by SocialHummingbird, which builds on [StS2 Launcher](https://github.com/Ekyso/StS2-Launcher) by Ekyso. See [CREDITS](CREDITS.md). The feature list below describes what that base provides; it has not been re-tested under the Spirelink name.

**[Releases](https://github.com/Flankrat/StS2-Spirelink/releases)** · **[Getting started](docs/getting-started.md)** · **[Report a problem](https://github.com/Flankrat/StS2-Spirelink/issues)**

You need a Steam account that owns the game and an ARM64 device running Android 10 or later. The app does not include game files. This is an unofficial project, unaffiliated with Mega Crit, Valve, or Steam.

StS2 Spirelink installs as its own app (`com.flankrat.sts2spirelink`) and keeps its files in its own folders, so it can sit next to another StS2 launcher without touching that launcher's data.

## What you can do

- **Download and launch the game.** Sign in to Steam, download your copy, and play from the Home page.
- **Keep different game versions installed.** Switch between available Steam branches, including public betas, without replacing every other version.
- **Sync saves with Steam.** The app checks for saves before loading and queues uploads after saving. The Saves page also lets you sync, download, or upload manually. Conflicting changes ask you which copy to keep.
- **Choose Vanilla or Modded play.** Sync your Workshop subscriptions, enable the mods you want, and see their loading results. The game manages mod loading and normally keeps vanilla and modded saves separate. See the [mod guide](docs/android-workshop-mods.md) for first-time save copying and loading errors.
- **Try graphics and startup options.** Choose Auto, Vulkan, or OpenGL. Safe Start skips shader warmup and automatic save synchronization for that run, using local saves. Check the Saves page before continuing on another device.
- **Connect over LAN.** Local-network multiplayer supports discovery and manual address entry. On PC, add `--fastmp` to the game's Steam launch options. This feature is experimental.
- **Update the launcher in the app.** It checks for new releases and offers an update. You can also check from Help; Android asks you to confirm installation.
- **Report bugs and crashes from the app.** Help → **Send a bug report** sends a report to the developer, and after a crash the launcher offers to send a crash report. It always asks first; nothing is sent automatically. See [what a report contains](#bug-and-crash-reports).

## Get started

1. Download the ARM64 APK from [Releases](https://github.com/Flankrat/StS2-Spirelink/releases/latest) and install it.
2. Open the launcher and sign in to the Steam account that owns Slay the Spire 2.
3. Choose a game version and download it. For your first install, use the regular public branch.
4. Start with Vanilla mode and press Play.

Already installed? Update over your existing app. **Do not uninstall or clear app data to update:** that removes local saves. See [installation and updates](docs/getting-started.md) if Android refuses the APK.

## Before you play

Android support is still experimental. Performance, audio, graphics, and mod compatibility depend on your device and game version.

The base this project started from is StS2 Launcher Overhaul **v0.2.439**. In that release: Workshop update controls appear before the mod list, launcher update prompts compare Android build numbers, and changed saves upload through a bounded batch. Live Cloud acceptance remains incomplete, with confirmed transport/lifecycle issues documented in the [release notes](docs/release-notes/v0.2.439.md). Game chunk reuse and Pause/Resume remain as introduced in v0.2.438.

## Help and documentation

- [Getting started and updates](docs/getting-started.md)
- [Fixing common problems](docs/android-troubleshooting.md)
- [Saves, versions, mods, and developer guides](docs/README.md)
- [Current testing status](docs/current-android-status.md)
- [Build from source](docs/development.md) · [Contribute](CONTRIBUTING.md) · [Changelog](CHANGELOG.md)

Found a bug? Use **Help → Send a bug report** in the app, or [open an issue](https://github.com/Flankrat/StS2-Spirelink/issues/new/choose). Include your device, app version, and what you did before it happened.

## Bug and crash reports

Reports go to the project's [Sentry](https://sentry.io) crash-reporting account, and only when you press **Send report**. A report contains:

- what you typed in "What went wrong?" (bug reports), or the error and stack trace (crash reports). For a crash in the engine's own native code, that is the signal, the crashing thread's code addresses and library names, and the app's log lines Android kept from just before the crash (with the same details removed as below);
- the launcher log, with account names, Steam IDs, email addresses, login lines and file paths removed;
- technical details: app version, selected game version branch, Android version, phone make and model, and CPU type.

A report never contains your Steam password, login tokens, Steam Guard codes or saves. Crash reports from an older version of the app are deleted without being offered, because the problem may already be fixed. Like any upload, Sentry sees your connection's IP address when a report arrives; the project is set not to store it.

## License

StS2 Spirelink is [MIT licensed](LICENSE); credits are in [CREDITS](CREDITS.md). Its dependencies have [separate terms](THIRD_PARTY_LICENSES.md), including FMOD and Spine. See the [unofficial project notice](docs/unofficial-project-notice.md).
