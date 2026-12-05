---
name: stage-start
description: Use when the owner asks to start or begin a HookRelay development stage ("начни этап N", "приступай к этапу N", "start stage N"). Reads the docs, checks the build baseline and proposes a plan. Does not edit files until the owner approves the plan.
---

# Start a development stage

The owner names the stage. If the stage is not named, ask which one.

1. Read `AGENTS.md`, `docs/PROGRESS.md`, the stage in `docs/STAGES.md`, the related requirements in `docs/TZ.md`, and the relevant parts of `docs/ARCHITECTURE.md` and `docs/API.md`.
2. Check the baseline before changing anything: `dotnet build -c Release` and `dotnet test -c Release`. Report the real result. At stage 0 there is no solution yet: say so instead of running the commands.
3. Post a short plan in Russian: tasks in order, files to create or change, risks, questions for the owner.
4. **Wait for the owner's approval before editing any file.** Work only inside this stage; add nothing that is not in `docs/TZ.md`.
