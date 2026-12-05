---
name: stage-finish
description: Use when the owner asks to finish, close or accept the current HookRelay stage ("завершаем этап N", "закрой этап", "finish stage N"). Verifies acceptance criteria with evidence, runs build, tests and the vulnerability check, and updates docs/PROGRESS.md.
---

# Finish the current stage

1. Walk through the acceptance criteria of the stage in `docs/STAGES.md` one by one. For each: met / not met, with evidence (command output, test name, file).
2. Run `dotnet build -c Release` (must have 0 warnings), `dotnet test -c Release` and `dotnet list package --vulnerable --include-transitive`. Report real results.
3. Check that no test was skipped, disabled or weakened (`git diff` on `tests/`), and that no secrets are in the changes.
4. Update `docs/PROGRESS.md` as described in `AGENTS.md` ("Handoff"). Include new packages with licenses and the exact next step.
5. Report in Russian: what is done, what is not, risks, what the owner should review manually. Do not push.
