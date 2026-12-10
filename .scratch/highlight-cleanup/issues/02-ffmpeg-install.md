# 02: Offer to install ffmpeg when the highlight video is on

**What to build:** the ffmpeg check and install from `../spec.md`.

**Status:** ready-for-agent

- [ ] ffmpeg lookup that reads PATH fresh from the registry (machine + user); `HighlightReel` starts ffmpeg through it, so no restart after install
- [ ] UiHub: the ffmpeg state goes to the UI when highlight is turned on and when the plugins page loads with highlight on; a message to install starts `winget install Gyan.FFmpeg` in a visible console, waits for it to exit, checks again and sends the new state (or an error text)
- [ ] UI: warn notice in the highlight block when ffmpeg is missing, with button "Install ffmpeg", or the download link when winget is missing; a busy state while installing; de and en; `mock-data.js` / `bridge.js` as needed
- [ ] Tests: PATH lookup (fresh PATH from the registry values), `UiHubTests` for the message contract

## Comments
