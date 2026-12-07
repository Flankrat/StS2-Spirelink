# Credits

StS2 Spirelink is an unofficial community project. It is built on other people's work, all of it MIT licensed unless noted.

## Projects this is based on

- **[StS2 Launcher Overhaul](https://github.com/SocialHummingbird/StS2-Launcher-Overhaul)** by SocialHummingbird. StS2 Spirelink started from its v0.2.439 source: multi-version installs, Steam branch selection, chunk-reuse downloads, Steam Cloud save sync, Workshop mods, the in-app updater, the bug-report flow and the test suite all come from there. The documents under `docs/history`, `docs/release-notes` and the dated investigation notes are that project's records and are kept unchanged.
- **[StS2 Launcher](https://github.com/Ekyso/StS2-Launcher)** by Ekyso. The original Android launcher that the Overhaul builds on: the custom Godot/Mono runtime, the Harmony patch approach, Steam sign-in and download, and the first mobile patches.

- **[StS2 Mobile](https://github.com/JesseChagas/StS2-Mobile)** by JesseChagas (Eky), MIT. Steam friends multiplayer comes from its work: the native P2P wrapper (`native/steam-p2p/source`, used as is), the Android network-interface fix for GameNetworkingSockets, and the C# join flow (Steam signaling, lobby lookup, network certificate, the game transport and the compatibility explanations), which Spirelink adapted to its own Steam connection and join screen.

## Third-party libraries

See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md).

## The game

Slay the Spire 2 is developed and published by Mega Crit Games. StS2 Spirelink contains no game files and is not affiliated with or endorsed by Mega Crit, Valve or Steam. See the [unofficial project notice](docs/unofficial-project-notice.md).

When code or ideas from another project are brought in, add the project, its author, its licence and what was taken to this file in the same change.
