# 02: Record every Match and apply its Outcome

**What to build:** the backend of `../spec.md`: recording, Applies to, Outcomes with handler MatchPulse (keep, move, delete), Match without end. Handler OBS and the shortcut are ticket 03.

**Status:** resolved

- [x] `ObsSettings`: `RecordMatches = false`, `RecordGames` (`redsec`/`multiplayer`/`both`, default both), `KillThreshold = 5`, three Outcomes (`Victory`, `Kills`, `Otherwise`) each with handler (`matchpulse`/`obs`), file action (`keep`/`move`/`delete`), folder, shortcut; `DeleteTooBig = false`; validated in `Config.Validate`; sent to and read from the UI in `UiHub`
- [x] `ObsSink`: start at `match_started`, stop at `match_ended` with the `outputPath` of `StopRecord`, only for the selected games
- [x] Outcome choice as a pure function (Victory REDSEC only, then ≥ N Kills, then Otherwise)
- [x] File actions: move (template, relative/absolute, empty → `Victory` / `{N}+ Kills` / `Other`, name clash suffix), delete to the Recycle Bin, too big → keep and log or delete for good per `DeleteTooBig`
- [x] Match without end: stop at the next `match_started` or when the game closes, log, no Outcome
- [x] `GLOSSARY.md`: Match Recording, Outcome
- [x] Tests: Outcome choice (REDSEC victory with 0 Kills, MP won round, threshold edge), game filter, file actions (injected recycle as in `HighlightReel`), Match without end, config defaults and validation, `UiHubTests` contract

## Comments
