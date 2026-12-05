@AGENTS.md

## Claude Code specifics

This file is optional: it matters only if you run Claude Code (for example as an independent reviewer). Antigravity reads `AGENTS.md` and `GEMINI.md` instead.

- Start each stage in plan mode (Shift+Tab cycles permission modes) and show the plan before editing files.
- At session start run `/context` and confirm `CLAUDE.md` and `AGENTS.md` are listed under Memory files. Use `/clear` between stages; the state lives in `docs/PROGRESS.md`.
- For an independent review, open a fresh session and give it only `docs/TZ.md`, `docs/ARCHITECTURE.md` and the diff, not the implementation chat.
- Personal preferences go to `CLAUDE.local.md` (it is git-ignored).
