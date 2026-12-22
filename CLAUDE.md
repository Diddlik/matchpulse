## Agent skills

### Issue tracker

Issues are local markdown files under `.scratch/<feature>/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five canonical labels (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`), recorded as a `Status:` line. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `GLOSSARY.md` + `docs/adr/` at the repo root. See `docs/agents/domain.md`.

### Releases

Every change users can notice adds a release note in the same change: `docs/releases/next/<issue id>.md` (for work without a ticket, a short descriptive name), one bullet per line, in English. Say what the user notices, not how it was built, and never copy the ticket text. A change users do not notice (tests, refactoring, CI) gets no file.

The release workflow publishes the notes added since the previous tag as the GitHub release body, which the update dialog shows. Leave released files in place. `docs/releases/v<version>.md` is optional and replaces the collected notes of that version.
