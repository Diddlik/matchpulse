## Agent skills

### Issue tracker

Issues are local markdown files under `.scratch/<feature>/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five canonical labels (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`), recorded as a `Status:` line. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `GLOSSARY.md` + `docs/adr/` at the repo root. See `docs/agents/domain.md`.

### Releases

Release notes are written in `docs/releases/v<version>.md`: before pushing a `v<version>` tag, commit a file with that name holding short user-facing bullets in English, what the user notices, not how it was built. The release workflow uses it as the GitHub release body. Without the file, `scripts/release-notes.ps1` builds the notes from the first-parent commits since the previous tag, so raw ticket titles reach users instead; write the file.
