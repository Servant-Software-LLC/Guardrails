---
charter-format-version: 1
---

# Re-plan after a halt, when the plan itself was wrong (#854)

Overnight, a run that stops with `needs-human` is lost until morning, even when the agent has already written down exactly what is wrong with the plan. This design adds a command that turns such a halt into a corrected plan, checks it again, and leaves the old plan untouched.

## What the archived runs say

I read why every stopped task stopped in the archived arena runs: 17 tasks in 15 runs. The causes below come from the agents' own accounts and the failed checks. I have only verified two of them against the logs.

| What was wrong | Tasks | Would a new plan help? |
|---|---|---|
| The plan: task order, a missing stub, a `writeScope`, or a broken check script | 8 | Yes |
| An earlier task's work: 4 wrong tests and 2 code bugs | 6 | No. The plan was fine; that earlier task needs to run again |
| Something else, or unclear: permissions, retries used up | 3 | Unlikely |

Two things follow from this:

- **Re-planning on every halt would be wrong about half the time.** It would throw away a good plan and repeat the work.
- **The agent's label is not enough to tell them apart.** Of the 8 plan faults, only 3 were labelled `defective-guardrail`. Four were labelled `blocked-work`, the same label as all 6 earlier-task faults, and one had no label.

:::note
Some of these plans would now be caught before they run, by the fail-first check (#850) and the task-order warning (#851), which both landed this week. So the 8 is a count from before those checks, not a forecast.
:::

## How it works

:::diagram
```mermaid
graph TD
  H[Run stopped: needs-human] --> D{What was at fault?}
  D -->|earlier task's work, or unclear| S[Stop: report the cause, change nothing]
  D -->|the plan| C[Copy the plan to a new folder]
  C --> R[Planner corrects the copy, with the halt as input]
  R --> V{validate and fail-first}
  V -->|errors| S2[Stop: keep both folders]
  V -->|clean| N[New plan, ready to run from the start]
```
:::

- **The old plan is never edited.** The folder, its journal, its logs and its branch stay as evidence.
- **The new plan has its own folder and branch,** named `<plan>-r2`, then `-r3`. It starts from the original base commit, so finished tasks run again.
- **The planner gets** the original plan document, the agent's explanation, the failed checks and the log folder. It is told that the explanation is a claim to verify, not a fact.
- **The result must pass `validate` and fail-first.** A task-order warning (`GR2099`) also counts as a failure here, because nobody is there to read a warning.
- **The new folder records** which plan it came from, why, and every check that was removed or changed.
- **At most two rounds.** The count is read from that record, so a loop cannot run forever.

### Where it lives

:::question
{ "id": "surface", "title": "How should you ask for a re-plan?",
  "mode": "single",
  "options": ["A command: guardrails replan <folder>", "A flag on the run: guardrails run --replan 2", "Both, in one go"],
  "recommended": "A command: guardrails replan <folder>",
  "rationale": "With a command, an unattended loop is a few lines of script: run, and if it stops, replan, then run the new folder. Its exit code says whether there is a new plan to run. It also works the morning after, on a run that has already stopped. A flag means one run command starts a second run with a different folder, branch and journal, which touches the live table, resume and exit codes. It can be added later on top of the command.",
  "target": "human", "answer": ["A command: guardrails replan \u003Cfolder\u003E"] }
:::

### Deciding what was at fault

:::question
{ "id": "trigger", "title": "Which halts should lead to a new plan?",
  "mode": "single",
  "options": ["The planner reads the evidence first and decides", "Only halts labelled defective-guardrail", "Every needs-human halt"],
  "recommended": "The planner reads the evidence first and decides",
  "rationale": "The label would have missed 5 of the 8 plan faults, and every halt would include the 6 where the plan was fine. The cost is one extra read-only model session per halt, and it can be wrong. When it is not sure, it must answer 'unclear', which changes nothing.",
  "target": "human" }
:::

### Starting again, or correcting a copy

The issue asks for a fresh plan. I suggest a corrected copy instead. It is still a new folder with a new hash, but the unchanged parts stay identical, so you can see exactly what the planner touched.

:::question
{ "id": "method", "title": "Should the planner write a whole new plan, or correct a copy of the old one?",
  "mode": "single",
  "options": ["Correct a copy", "Write a whole new plan"],
  "recommended": "Correct a copy",
  "rationale": "A full breakdown may take up to 30 minutes, and it can bring back a different mistake. In the arena, a revision that fixed check problems took 67 seconds and went 6 of 6 green, though that was one plan. A copy also lets Guardrails list every check that changed, which a fresh plan cannot do in a useful way.",
  "target": "human" }
:::

## What keeps it honest

:::warn
This is the real risk. The easiest way to get past a failing check is to write a weaker one. Issue #529 says a repair that touches a check must always stop for a human. A new plan gets around that rule unless something replaces it, because the planner now rewrites the checks after seeing them fail. Fail-first catches a check that can never fail. It does not catch one that is merely weaker.
:::

Correcting a plan often means moving or fixing a task's check, so those cannot be frozen. The whole-repo checks in the plan's `guardrails/` folder are different: they say what the finished work must do, whichever tasks got it there.

:::question
{ "id": "floor", "title": "May a re-plan change the whole-repo checks?",
  "mode": "single",
  "options": ["No: it may add to them, never change or remove one", "Yes, but every change is listed in the report"],
  "recommended": "No: it may add to them, never change or remove one",
  "rationale": "This is the one limit Guardrails can enforce by comparing files, without trusting a model. Task checks can move, but the final bar cannot drop. If a whole-repo check is itself wrong, the halt stays for you. It protects only as much as those checks cover, so a plan with weak whole-repo checks gets little from it.",
  "target": "human", "answer": ["No: it may add to them, never change or remove one"] }
:::

:::question
{ "id": "delivery", "title": "When a re-planned run goes green, may it merge by itself?",
  "mode": "single",
  "options": ["No: the work waits on its own branch for you", "Yes, if the original plan was set to merge on success"],
  "recommended": "No: the work waits on its own branch for you",
  "rationale": "Nobody reviewed the new checks. Guardrails already holds back work shaped by other unreviewed machine decisions in the same way. In the morning you would have a finished branch plus the list of changed checks. You can still pass --merge-on-success to the run.",
  "target": "human", "answer": ["No: the work waits on its own branch for you"] }
:::

The new plan is never marked as reviewed. A run of it prints the usual "not reviewed" warning.

## What this does not do

- **It does not re-run an earlier task.** That is what 6 of the 17 needed, and it is issue #840. This command's diagnosis names the earlier task, so #840 can build on it.
- **It does not keep finished work.** Every task runs again from the base commit.
- **It does not handle plans split into waves** in the first version. It says so and stops.
- **It needs the original plan document.** `guardrails breakdown` records where that is. For a plan written another way, you pass the path.

## Is this the right next step?

:::question
{ "id": "order", "title": "Which should be built first?",
  "mode": "single",
  "options": ["Re-plan (#854), as designed here", "Re-running an earlier task (#840)", "Neither yet: first see how often plans still fail now that #850 and #851 are in"],
  "recommended": "Neither yet: first see how often plans still fail now that #850 and #851 are in",
  "rationale": "#850 and #851 exist to stop faulty plans before they run, so the 8 may already be much smaller. A few more arena rounds would show what is left, and status --json (#852) now records the cause of every halt. The pstack session is also planning its own re-plan step, which would test this idea cheaply. The cost of waiting is that an overnight run can still be lost to a faulty plan in the meantime.",
  "target": "human", "answer": ["Neither yet: first see how often plans still fail now that #850 and #851 are in"] }
:::

## How it will be checked

- **The archived halts are the test set:** the 8 plan faults should lead to a new plan, and the 6 earlier-task faults should not.
- **Automated tests** cover the parts that need no model: the copy, the record, the two-round limit, the whole-repo check comparison and the exit codes.
- **One live run** on the plan from issue #851, from halt to green.
