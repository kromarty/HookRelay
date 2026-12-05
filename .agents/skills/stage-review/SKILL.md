---
name: stage-review
description: Use when the owner asks for an independent code review of the current HookRelay changes ("проведи ревью", "review the branch", "review stage N"). Strict read-only review against docs/TZ.md, docs/ARCHITECTURE.md and docs/API.md. Never edits files.
---

# Independent review

Act as a strict senior reviewer. **Do not edit files.** Review the current branch against `main`, or the range the owner names.

Read `AGENTS.md`, `docs/TZ.md`, `docs/ARCHITECTURE.md` and `docs/API.md` first. Then check:

1. **Requirements:** is every requirement of the current stage implemented? Is anything implemented that is not in the ТЗ?
2. **Correctness:** race conditions, lost updates, transaction boundaries, idempotency, lease handling, cancellation and shutdown.
3. **Security:** tenant isolation, SSRF, secrets in logs, constant-time comparisons, input limits.
4. **Tests:** do they prove the behavior or only the happy path? Any skipped or weakened tests? Missing failure and concurrency cases?
5. **Architecture:** dependency rules, unnecessary abstractions, new packages and their licenses.

If the evidence is not in the code or tests, say so; do not assume it works.

Output in Russian, grouped by severity (Blocker / Major / Minor / Nit). For each finding: file and line, what is wrong, why it matters, a concrete fix. End with a verdict: ready / ready after fixes / not ready.
