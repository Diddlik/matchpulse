# 01: Delete the replays after the highlight video

**What to build:** the "Delete replays" option from `../spec.md`.

**Status:** ready-for-agent

- [ ] `ObsSettings.DeleteReplays = false` in `Config.cs`; sent to and read from the UI like `highlightReel` (`UiHub.cs`)
- [ ] After a successful build (output exists, length > 0), the replays used (all existing on this PC) go to the Recycle Bin; failure reported via `later`, video still reported via `reelSaved`
- [ ] UI checkbox in the highlight block of the OBS card, disabled while highlight is off; de and en
- [ ] Tests: which files are deleted (existing only, overlapping included), nothing deleted when the build fails, option off deletes nothing; `UiHubTests` for the config field

## Comments
