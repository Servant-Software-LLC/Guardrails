---
charter-format-version: 1
---

# Fail-first: catch checks that already pass before any work is done (#850)

A check that passes on the unfixed code proves nothing about the work. This design has Guardrails run a plan's checks against the starting code, and reject the plan when a task has no check that fails there.

## Why

- **2026-11-28:** a Qwen-written plan reported 3 of 3 tasks green while 6 of 8 tests failed. Its test checks could never fail.
- **2026-12-31:** a Qwen4 plan had five checks that pass on unchanged code. The run went 1/4 green and scored 1/17 on hidden tests.
- **With an interim version of this check outside Guardrails**, together with the task-order check (#851), a Qwen4 plan was repaired in one 67-second revision, went 6/6 green and scored 16/17. Two more Qwen4 plans later scored 17/17, each after one revision that fixed fail-first findings. That is three plans, so it is encouraging, not proof.

The plan-breakdown skill already tells the planner to do this by hand (Step 7, item 0a: run each script check and expect red). It skips checks that run `dotnet build` or `dotnet test`, and nothing verifies that the planner did it.

## The constraint

:::warn
The issue asks for this inside `validate`. The contract says no, on purpose (SSOT §12.4): `validate` is static, runs in editors and CI and mid-authoring, and "making it execute arbitrary PowerShell would be a semantic change". The same validation also runs inside about a dozen other commands, including `status`, `logs`, `graph` and `reset`. Running every check there would make them slow and give them side effects.
:::

So plain `validate` stays static whichever option you choose. The first question is where the new check lives.

:::question
{ "id": "surface", "title": "Where should the fail-first check live?",
  "mode": "single",
  "options": ["An opt-in flag: guardrails validate --fail-first", "A separate command: guardrails baseline verify", "Always on inside validate (changes the contract)"],
  "recommended": "An opt-in flag: guardrails validate --fail-first",
  "rationale": "The skill's loop is already 'run validate, fix, re-run until exit 0'. A flag keeps one command, one report and one exit code for the planner to act on, and plain validate stays static. A separate command matches samples verify, but it is a second loop a weak planner can skip. Always on reverses a recorded decision and makes status and logs run plan scripts, unless those callers are split off first.",
  "target": "human", "answer": ["An opt-in flag: guardrails validate --fail-first"] }
:::

## How it works

:::diagram
```mermaid
graph TD
  A[Static validation] -->|errors| X[Stop: report as today]
  A -->|clean| B[Throwaway worktree at the base commit, plan folder copied in]
  B --> C[Run the plan's preflights]
  C -->|one fails| I[Inconclusive: the base cannot run this plan]
  C -->|all pass| D[Run every script check]
  D --> E[Classify each: fails, passes, inconclusive]
  E --> F[Apply the rules, report, remove the worktree]
```
:::

- **Same machinery as a run.** Checks go through the harness's own script runner, with the same interpreter lookup and `GUARDRAILS_*` variables, so a check behaves here as it would in a run.
- **The base** is the commit the run would start from (`HEAD`), with the plan folder copied in as it is on disk, committed or not.
- **Script checks only.** Prompt checks are not run, because they cost tokens. A task with only prompt checks gets a note, not an error.
- **Waved plans:** only the first undelivered wave is checked. Later waves start from code that does not exist yet, so they are checked when they are authored, against the plan branch.
- **Your checkout is never touched.** The worktree is removed afterwards, including after a failure or Ctrl+C.

### The rules

| Finding | Result |
|---|---|
| A task has script checks and none of them fails on the base | **Error** |
| No whole-repo gate fails on the base | **Error** |
| A single check passes on the base, with no declared reason | Warning |
| A check declared to pass on the base **fails** there | **Error** |
| A check could not run (no interpreter, timeout, aborted script) | Inconclusive: never counted as "fails" |

Each gets its own `GR` code, allocated when it is built.

### Declaring a check that is meant to pass

Some checks should pass from the start, such as "existing tests still pass". The author says so in the check's `.json` sidecar, with a reason:

```json
{ "passesOnBase": "regression guard: the existing suite must stay green" }
```

The declaration is tested too. If the check fails on the base, either the claim is wrong or the base is broken. The sidecar is already part of the plan's hash, so changing it makes the review marker stale.

:::question
{ "id": "all-declared", "title": "What if EVERY check in a task is declared as passing on the base?",
  "mode": "single",
  "options": ["Error, always: every task needs one check that fails first", "Warning: accept the reasons, but list the task in the report", "Allow silently"],
  "recommended": "Warning: accept the reasons, but list the task in the report",
  "rationale": "A pure refactor legitimately has no check that fails first, so a hard error would push authors into inventing a fake one. But a weak planner could also declare everything to get past the check, so it must stay visible. An outer harness that wants a hard stop can match the code.",
  "target": "human", "answer": ["Warning: accept the reasons, but list the task in the report"] }
:::

## When the base cannot run the checks

:::warn
This is the main way fail-first could give false comfort. A fresh worktree has no `node_modules`, virtual environment or other untracked files. If the tools are missing, **every** check fails, and a naive version would report that as a perfect plan.
:::

Three signals tell "the work is missing" from "the tools are missing":

1. The plan's preflights are meant to pass before any task runs. If one fails, the result is inconclusive.
2. Checks declared `passesOnBase` act as a positive control. If they fail, something is wrong.
3. Exit codes 126 and 127 (command not runnable, command not found) and aborted scripts count as inconclusive.

A plan with no preflights and no declared checks has no positive control, and the report will say so.

:::question
{ "id": "inconclusive", "title": "How should an inconclusive result affect the exit code?",
  "mode": "single",
  "options": ["Fail, with a message that says inconclusive rather than bad plan", "Warn and exit 0"],
  "recommended": "Fail, with a message that says inconclusive rather than bad plan",
  "rationale": "You asked for this check by passing the flag, so 'could not tell' must not look like 'passed'. Unattended runs only see the exit code. The cost is that a plan needing untracked files fails until a preflight or setup step provides them, which a worktree-mode run would hit anyway.",
  "target": "human", "answer": ["Fail, with a message that says inconclusive rather than bad plan"] }
:::

## Should a run enforce it?

The flag helps planners that use it. A plan can still reach `guardrails run` without it.

:::question
{ "id": "run-enforcement", "title": "Should guardrails run also do this check before the first task?",
  "mode": "single",
  "options": ["Not yet: ship the flag, have the skill and guardrails breakdown use it, then decide from real results", "Yes, as a halt on every fresh run", "Yes, but only as a warning"],
  "recommended": "Not yet: ship the flag, have the skill and guardrails breakdown use it, then decide from real results",
  "rationale": "Existing plans were not written with passesOnBase, so a halt would stop plans that work today. The check also runs the whole check set once before any work, which can take minutes on a .NET plan. Your overnight harness can call the flag itself in the meantime.",
  "target": "human", "answer": ["Not yet: ship the flag, have the skill and guardrails breakdown use it, then decide from real results"] }
:::

## Cost and time

- No tokens: only scripts run.
- Checks run in parallel up to the plan's `maxParallelism`. Checks that build in the same folder can collide, so each parallel lane gets its own worktree.
- Each check uses its own configured timeout. A timeout is inconclusive.

:::question
{ "id": "slow-checks", "title": "Should slow checks (full builds and test suites) run too?",
  "mode": "single",
  "options": ["Yes, run everything", "Skip checks over a time budget and report them as not checked"],
  "recommended": "Yes, run everything",
  "rationale": "The checks that fooled us were test runs, so skipping the slow ones would skip the ones that matter. The skill's hand-run version already skips them, which is part of the gap.",
  "target": "human", "answer": ["Yes, run everything"] }
:::

## What this does not catch

Fail-first proves a check can fail. It does not prove the check can pass, or that it fails for the right reason.

| Gap | Tracked by |
|---|---|
| Tests no correct code could satisfy | #840, #749 |
| A check that needs code only a later task may change | #851 |
| A check that looks at the wrong folder | #858 (`GR2091`, written, in review as PR #863) |
| A check with several conditions, where one already passes | #478 |

## Security

This runs the plan's scripts, exactly as `guardrails run` would, with your permissions. Plain `validate` stays safe to use on a plan you do not trust. The flag's help text will say that it runs the plan's scripts.

## Build steps

1. The engine: worktree, runner, classification and rules, with tests.
2. The chosen surface, the `passesOnBase` sidecar key, diagnostics and SSOT updates.
3. The plan-breakdown skill and `guardrails breakdown` use it, replacing the hand-run step.
4. Compare against the interim version on the same archived plans.

### How we will know it works

- The two archived Qwen plans above are rejected, and the errors name the checks that pass on the base.
- A plan whose tools are missing from the worktree is reported as inconclusive, never as OK.
- A plain `guardrails validate` starts no plan script, proved by a check that would leave a file behind.
- After a normal run, a failure and Ctrl+C, no worktree is left and the checkout is unchanged.
