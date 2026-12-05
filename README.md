# WoW Addon Updater

A small Windows tray app that keeps World of Warcraft addons up to date from CurseForge.

- **No account, no API key, no ads.** It reads the CurseForge website the same way your browser does.
- **Finds your addons by itself.** Any addon whose `.toc` names its CurseForge project is tracked. Folders that ship with an addon (QuestieDB with Questie, DaylightUI_Bags with DaylightUI) are listed under it. Anything else can be linked by pasting its CurseForge link or Project ID.
- **Every game version.** Retail, Classic, Classic Era, Forever: whichever `_folder_` is in your WoW folder. It prefers the file made for your game's version.
- **Pause what you like.** Untick one addon to leave it alone, or pause everything from the tray.
- **Lives in the tray.** It checks every 12 hours by default, counted from the last check, even across restarts.
- **Safe swaps.** A new version replaces the addon's folders in one go. If anything fails, the old folders go back.

## Install

Download the latest `WoWAddonUpdater-x.y.z-win-x64.zip` from [Releases](../../releases), unzip it anywhere, and run `WoWAddonUpdater.exe`. Nothing else is needed. It updates itself from then on (Settings → General → Updates to this app).

## Build

Needs the .NET 10 SDK.

```
dotnet build src/WoWAddonUpdater
dotnet test tests/WoWAddonUpdater.Tests
```

Local builds are version `0.0.0-dev` and never update themselves.

## Release

Push a tag such as `v1.2.3`. The Build workflow tests, publishes, zips and creates the GitHub release, and installed copies pick it up within 24 hours (Settings → General sets how often they look). A tag with a dash, such as `v1.2.3-test`, makes a pre-release, which the app never installs.

## Where things are kept

`%LOCALAPPDATA%\WoWAddonUpdater`: settings, the tracked addon list, `themes.json` and `activity.log`.
