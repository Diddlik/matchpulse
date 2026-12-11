# 03: Download ffmpeg when winget cannot install it

**What to build:** a fallback for `02-ffmpeg-install.md`. On a PC with a broken winget source (`0x8a15000f: Data required by the source is missing`), "Install ffmpeg" failed.

**Status:** resolved

- [x] `FfmpegDownload`: downloads the Gyan essentials zip (`ffmpeg-release-essentials.zip`) and its `.sha256`, checks the hash, extracts `bin/ffmpeg.exe` into `%LOCALAPPDATA%\MatchPulse\ffmpeg`; leaves nothing behind on failure
- [x] `HighlightReel.FindFfmpeg`: PATH first, then the downloaded copy
- [x] UiHub `installFfmpeg`: winget when it is there; download when winget is missing or ffmpeg is still not found after it; the error names both causes
- [x] UI: "Install ffmpeg" always shown; the download page link only after a failed install; de and en
- [x] Tests: `FfmpegDownloadTests`, fallback cases in `UiHubTests`

## Comments
