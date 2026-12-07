# Dalamud Updater (KR portable)

Portable Korean build of [ottercorp/Dalamud.Updater](https://github.com/ottercorp/Dalamud.Updater).

- All data lives next to the executable (`data\`), not `%APPDATA%`.
- The launcher injects the build in `data\addon\Hooks\<version>\`.
- On startup it checks [`pulip/dalamud-distrib`](https://github.com/pulip/dalamud-distrib)
  (`kr/version` + `kr/latest.7z`), verifies the package MD5 and installs it into
  `addon/Hooks/<version>` before falling back to the local build. Disable with
  `"AutoUpdate": false` in `DalamudUpdaterConfig.json`.

The launcher itself is not self-updating; ship a new portable folder for that.
