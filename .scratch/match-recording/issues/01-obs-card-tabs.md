# 01: OBS card in tabs

**What to build:** the OBS card restructured into tabs, from `../spec.md` (OBS card). No new settings; the Match Recording tab is an empty placeholder filled by ticket 04.

**Status:** resolved

- [x] Tabs Connection, Match Recording, Highlight video, Rules in the OBS card of `app.js`; the existing blocks move into their tab unchanged; the chosen tab survives a re-render
- [x] Warning dot on a tab when something there needs attention: Connection (error state), Highlight video (no `save_replay` rule, ffmpeg missing); keyboard accessible; de and en
- [x] Checked in the browser demo (`bridge.js` mock): every tab, light and dark theme

## Comments
