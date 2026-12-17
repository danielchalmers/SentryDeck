# 📷 Sentry Deck

[![Release](https://img.shields.io/github/release/danielchalmers/SentryDeck?include_prereleases&style=flat-square)](https://github.com/danielchalmers/SentryDeck/releases)
[![License](https://img.shields.io/github/license/danielchalmers/SentryDeck?style=flat-square)](LICENSE)

Sentry Deck is a free, open-source TeslaCam viewer for Windows. Plug in the car's USB drive and review dashcam and Sentry Mode clips from every camera on one timeline, then trim and export the part you need.

![Sentry Deck](https://github.com/user-attachments/assets/270b6923-7f15-4337-b1d4-99a4c3f362b5)

## Features

- Auto-detects `TeslaCam` on a connected USB drive, or opens any local folder.
- Groups clips by day with thumbnails, event reason, and location, with search across clips, places, and events.
- Opens clips a few seconds before the triggered event (Sentry, honk, braking) instead of the start of the buffer, with a marker on the seek bar (`E` jumps back to it).
- Keeps four views in the 2×2 grid. Select a camera preview to see a single angle, including either pillar camera when recorded.
- Supports 0.25× to 16× playback speed, timeline scrubbing, and previous/next clip navigation.
- Re-encodes trimmed MP4s so cuts can start between keyframes. Choose a range or right-click a clip to save ±30 seconds around the event.

## Install

1. Download the latest `SentryDeck-x64.zip` (or `-arm64`) from the [Releases](https://github.com/danielchalmers/SentryDeck/releases) page. An `.msi` installer is also available.
2. Extract and run `SentryDeck.exe`.
3. On first launch it offers to download FFmpeg (~80 MB) if it isn't already present.

Requires Windows 10 or 11.

Sentry Deck is an independent project and is not affiliated with Tesla.
