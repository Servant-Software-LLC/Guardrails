# Schema quick-reference for generated plan folders

**This is an excerpt.** The single source of truth is
`docs/plans/02-schemas-and-contracts.md` in the Guardrails repo
(https://github.com/Servant-Software-LLC/Guardrails). If this file and the SSOT
disagree, the SSOT wins — and this file is due an update.

## Folder shape (generated next to `<plan-name>.md`)

```
plan-name/
├── guardrails.json
├── state/seed.json              # optional committed initial state
├── preflights/                  # OPTIONAL plan-level "Full Flight Checks" — run ONCE, before the DAG (§3.3/§4)
│   ├── 01-<precondition>.ps1     #   guardrail-shaped file (same parser as tasks/<id>/guardrails/)
│   └── 01-<precondition>.json    #   optional metadata sidecar
├── guardrails/                  # OPTIONAL plan-level "Terminal Gate" — run ONCE, at run end, on the merged HEAD (§3.3/§4)
│   ├── 01-<integration-check>.ps1  #   ≥1 real integration-set re-run for a multi-leaf/fan-in plan (GR2028)
│   └── 01-<integration-check>.json #   optional sidecar (e.g. `"scope": "integration"`)
└── tasks/<NN-verb-object>/
    ├── task.json
    ├── action.prompt.md | action.ps1 | action.sh | …   # exactly ONE action.* file
    ├── preflights/              # OPTIONAL task-level JIT dependency-delivery check — run at taskBase, before the action
    │   └── 01-<dep-delivered>.ps1
    └── guardrails/              # ≥1 guardrail or validation FAILS
        ├── 01-<what-it-proves>.ps1
        ├── 01-<what-it-proves>.json    # optional sidecar: description/args/timeoutSeconds/passesOnBase (why it passes before any work, #850)
        └── 02-<what-it-proves>.prompt.md
```

Never generate `state/state.json`, `state/run.json`, or `state/logs/` — those are
harness-owned runtime artifacts (and gitignored). The ONE `state/` file a breakdown does
write is a WAVE's `state/breakdown-intent.json` (waved plans only — see below).

**Two scopes, four folders (SSOT §1/§3.3).** `preflights/` and `guardrails/` are first-class
folders at TWO scopes. **Plan-level** `<plan>/preflights/` (the "Full Flight Checks") runs ONCE
before the DAG against the starting repo; **plan-level** `<plan>/guardrails/` (the "Terminal Gate")
runs ONCE at run end on the merged plan-branch HEAD — it REPLACES the retired `integrationGate: true`
sink-task (see `task.json` below). **Task-level** `tasks/<id>/preflights/` is a per-task JIT
dependency-delivery check run in the task's segment worktree before its action, the sibling of the
postcondition `tasks/<id>/guardrails/`. All four folders share **one** guardrail-file parser (same
`NN-name.ps1`/`.sh`/`.py` + optional `.json` sidecar, or `NN-name.prompt.md`; ordinal sort); every
file MUST open with a `catches:` declaration and a malformed one (no `catches:`) is a hard load error,
**GR2027**. See SKILL.md Step 4 (four-folder doctrine) and Step 5 (the `<plan>/preflights/` baseline).

`diagram.md` at the plan-folder root is also **generated, not hand-authored** —
emitted by `guardrails graph`, carrying a `<!-- guardrails:graph … source-sha256=… -->`
provenance comment whose hash is the staleness key. It is not plan input and must not
be hand-edited; the loader/validator ignore it. See SSOT §10 (Diagram artifact).

## Waved plans — nested layout (SSOT §14)

A **waved** plan (a plan of ordered STAGES, each building on the prior stage's materialized output —
SKILL.md Step 0.8 / Step 9) replaces the plan-root `tasks/` with ordered **wave subfolders**, each a
self-contained mini-plan. This is an excerpt of SSOT §14 — if they disagree, §14 wins.

```
plan-name/
├── guardrails.json                 # ONE shared run config for the whole plan (no per-wave config in v1)
├── state/seed.json                 # optional; ONE continuous state/journal for the whole run
├── preflights/  guardrails/        # OPTIONAL plan-root Full Flight Checks / Terminal Gate (additive)
├── diagram.md                      # OPTIONAL plan-level wave map (generated)
└── wave-01-<slug>/                 # a wave = a mini-plan folder
    ├── preflights/                 #   wave ENTRY gate  ("the prior wave's outputs materialized")
    ├── guardrails/                 #   wave EXIT gate   ("this wave's terminal postconditions")
    └── tasks/<NN-verb-object>/…    #   the wave's own task DAG (same shape as a flat plan's tasks/)
    wave-02-<slug>/ …
```

- **Detection:** a plan is *waved* iff it has **no root `tasks/`** AND ≥1 immediate subdir matching
  **`^wave-([0-9]+)-[a-z0-9-]+$`**. The numeric `NN` is **load-bearing** — it drives the strict total
  order (there is no `dependsOnWave` edge). Number contiguously from `01`.
- **Validation codes (SSOT §14.1):** **GR2032** mixed layout (both a root `tasks/` AND wave dirs);
  **GR2033** wave numbering (duplicate `NN`, or a non-conforming sibling dir next to wave dirs = error;
  a numbering **gap** = warning); **GR2034** a cross-wave `dependsOn` edge (`dependsOn` is intra-wave,
  plain sibling folder names only — cross-wave ordering is the barrier's job).
- **Wave-qualified identity (SSOT §14.2):** a task's canonical id is **`<waveDir>/<taskFolder>`** (e.g.
  `wave-02-provision/01-author-tests`). This is the journal key, the resume trailer value, AND the
  **§6.2 single-writer state-fragment key** — a waved-plan prompt action's fragment MUST be keyed by
  the wave-qualified id: `{ "wave-02-provision/01-author-tests": { … } }` (a bare `01-author-tests` key
  is rejected as foreign every attempt). Two waves may reuse `01-` numbering with zero collision.
- **The wave four-folder scope (SSOT §14.3):** `<plan>/<wave>/preflights/` = the wave ENTRY gate
  (the prior wave materialized — the #181 positive-baseline archetype at the boundary);
  `<plan>/<wave>/guardrails/` = the wave EXIT gate (this wave's terminal postconditions; **GR2028
  per wave** — a multi-leaf/fan-in wave needs ≥1 real integration re-run). The **last wave's exit gate
  runs on the fully-merged HEAD** and is the whole-plan terminal soundness boundary, so a plan-root
  `<plan>/guardrails/` is optional-additive. All folders share the ONE guardrail-file parser (a
  malformed file with no `catches:` is GR2027).
- **Wave breakdown intent (SSOT §14.11, #385/#402):** `<plan>/<wave>/state/breakdown-intent.json` —
  `{ version, declaredAt, tasks: [{ folder, purpose }] }` — the ordered decomposition `plan-breakdown`
  declares **before** authoring that wave's task folders (SKILL.md §9.2a; reader
  `Guardrails.Core/Loading/BreakdownIntent.cs`). `folder` is a **bare** folder name under that wave's
  `tasks/`; entries carrying a path separator, blanks, and duplicates are dropped **silently**, and a
  manifest left with no usable entry reads as ABSENT. **TRANSIENT** — gitignored
  (`/wave-*/state/breakdown-intent.json`), outside every definition hash and `guardrails.baseline`,
  cleared by `--fresh`, removed once the wave settles complete: **never commit it**. A declared folder
  with no complete task folder (`task.json` + a resolved action) is **GR2063 `WaveBreakdownIncomplete`**
  — a WARNING at `validate`, but the harness routes on the code and will not call the wave complete.

## `guardrails.json` — minimum to emit

```jsonc
{
  "version": 1,                  // REQUIRED
  "maxParallelism": 4,
  "defaultRetries": 2,
  "defaultTimeoutSeconds": 1800,
  "guardrailMode": "failFast",   // keep failFast; order guardrails cheapest-first
  "workspace": ".."              // the repo the plan operates ON, relative to plan dir
}
```

**Mind the workspace depth.** `".."` is right only when the plan folder sits directly
in the workspace root. A plan nested deeper points further up — e.g. a plan at
`docs/plans/my-plan/` operating on the repo root needs `"workspace": "../../.."`.
Compute it from where the folder actually lives; `guardrails plan` + a dry-run of the
first guardrail are cheap sanity checks.

**If ANY task or guardrail is a `.prompt.md`, a `promptRunners` block is REQUIRED**
(validation error GR2008 otherwise), with a resolvable default:

<!-- canonical-schema:promptRunners — MIRRORS docs/plans/02-schemas-and-contracts.md §2 verbatim.
     Keep byte-identical to the SSOT's `"promptRunners": { … }` block (drift-tested). Edit the
     SSOT first, then copy here — never diverge. The leading indent is the SSOT's (it is nested in
     the full guardrails.json example there); preserved so the two regions compare byte-for-byte. -->
```jsonc
  "promptRunners": {                  // §9
    "default": "claude",
    "claude": {
      "command": "claude",
      "permissionMode": "acceptEdits",
      "allowedTools": ["Read", "Edit", "Write", "Grep", "Glob", "Bash(dotnet *)"],
      "maxTurns": 50,
      "model": null,                  // null = CLI default
      "kind": "claude",               // OPTIONAL provider discriminator (#224); DEFAULT "claude" — omit it and nothing changes. Recognized: claude | codex | openrouter | local | openai-compat | cursor. "claude", "openai-compat" (#223) AND "cursor" (#764, §9.9 — Cursor's Agent CLI; `command` defaults to "agent"; runs with no per-tool allowlist, its approval flag chosen by `approvalMode`, so every cursor block draws the GR2080 warning) are IMPLEMENTED; codex | openrouter | local remain reserved names with no runner class. An unrecognized OR recognized-but-unimplemented kind is a GR2044 validate ERROR, never a silent fallback to claude (§9)
      "endpoint": null,               // OPTIONAL, openai-compat ONLY (§9.8, issue #223). REQUIRED when kind is "openai-compat": an absolute http/https base URL for the chat-completions endpoint, e.g. "http://127.0.0.1:11434/v1" (GR2065) — declaring it on a block of another kind is GR2065 too. `command` is IGNORED for kind "openai-compat": there is no local executable to launch, so GR2009's PATH probe is skipped for it (§9)
      "contextTokens": null,          // OPTIONAL, openai-compat AND claude gateway blocks (#782). REQUIRED when kind is "openai-compat": the model's context window in tokens, integer >= 1 (GR2065) — the runner's own before/after context-overflow check (§9.8) is its only reader. On a claude GATEWAY block (one with `baseUrl`, §9.10) it is the backend's PER-SLOT window (llama-server -c C -np N gives each slot C/N), set as CLAUDE_CODE_MAX_CONTEXT_TOKENS and checked by the preflight against the backend's per-slot n_ctx; < 1 there is GR2084. On a claude block WITHOUT `baseUrl` it is still GR2065
      "stallTimeoutSeconds": null,    // OPTIONAL, any kind (§9, issue #811). How long a task ACTION's session on this block may produce no PROGRESS (model output, reasoning (`thinking_tokens`), a tool call, a tool heartbeat (`tool_progress`) or result, a successful compaction (`compact_boundary`), the terminal result; never a status line) before it is killed as `stalled`. Absent = derived from the action's timeout after the #119 extension: clamp(timeout / 3, 15 min, 20 min) on a cloud block, clamp(timeout / 2, 30 min, 60 min) on a local backend (a claude gateway block with `baseUrl`, or kind "openai-compat"), and no bound when that is not shorter than the timeout. 0 = no stall bound. A positive integer = that many seconds, used as given (still no bound when not shorter than the timeout). Negative = GR2088. Block-level only (under guardrailOverrides it is GR2089, a warning): judges do not read it, and breakdowns keep their own 20-minute bound
      "apiKeyEnv": null,               // OPTIONAL, openai-compat ONLY. The NAME of an env var holding a bearer token — NEVER the token itself, since this file is committed and hashed into PlanDefinitionHash. Absent = no Authorization header is sent
      "wire": null,                    // OPTIONAL, openai-compat ONLY. A verbatim request-body passthrough map merged into the outgoing JSON, e.g. { "options": { "num_ctx": 32768 } } — the HTTP sibling of `env`. A key that shadows a harness-owned request field (model/messages/stream/stream_options/tools/max_tokens) is GR2065, never a runtime throw
      "approvalMode": null,            // OPTIONAL, cursor ONLY (§9.9, issue #767). "force" | "auto-review" | "none"; absent = "force". How Cursor approves tool calls in print mode: "force" → --force (Run Everything; refused at launch where a team admin disabled it — a runner-configuration halt), "auto-review" → --auto-review (Cursor's classifier may refuse individual commands), "none" → no approval flag (shell refused unless extraArgs carries "--sandbox", "enabled"). Block-level only. Unknown or non-string value, the key on a non-cursor block, or guardrailOverrides.approvalMode = GR2081; an approval flag (--force/-f/--yolo/--auto-review) in extraArgs of a cursor block = GR2082
      "baseUrl": null,                 // OPTIONAL, claude ONLY (§9.10, issue #782). Makes the block a claude GATEWAY block: an Anthropic-compatible gateway (e.g. LiteLLM at "http://127.0.0.1:4000") that the child reaches as ANTHROPIC_BASE_URL. Absolute http/https, no userinfo, no query, and NOT ending in /v1 or /v1/messages (Claude Code appends /v1/messages); a trailing "/" is normalized. A gateway block REQUIRES `model`. Absent = the block launches byte-identically to a pre-#782 claude block. Block-level only. Every shape fault, the key on a non-claude block, or under guardrailOverrides = GR2084
      "authTokenEnv": null,            // OPTIONAL, claude gateway blocks ONLY (§9.10, #782). The NAME of an env var whose value becomes the child's ANTHROPIC_AUTH_TOKEN — NEVER the token itself ([A-Za-z_][A-Za-z0-9_]*, GR2084). Absent = the fixed non-secret placeholder "guardrails-gateway-no-auth" is sent. Unset or empty at run start = a preflight halt naming the variable
      "backendModel": null,            // OPTIONAL, claude gateway blocks ONLY (§9.10, #782). What the backend behind the gateway must have LOADED, e.g. "qwen3.6-35b-a3b": matched by the pre-DAG preflight against the backend's own report (alias, else model_path basename), a mismatch halts. At least 4 characters (GR2084). Absent = no expectation; the resolved identity is still recorded, or "unverified"
      "thinking": null,                // OPTIONAL, claude gateway blocks ONLY (§9.10, #853). true | false: whether the model may think. Absent = OFF when `baseUrl` is on this machine (loopback), else Claude Code's own default (high-effort thinking). Off is sent as MAX_THINKING_TOKENS=0. With the key set, MAX_THINKING_TOKENS in `env` is GR2084; without it, that variable overrides the default
      "engine": null,                  // OPTIONAL, openai-compat ONLY. "ollama" | "llama.cpp" | "mlx" | "lm-studio" | "vllm" | "apple-fm" — OPERATOR-FACING TEXT ONLY (§9.8): selects the model-not-found remedy sentence and nothing else, never a code path or a request field. Absent = a neutral remedy sentence naming the model and endpoint
      "effort": null,                 // OPTIONAL thinking-effort knob (#201); an OPAQUE string shape-checked like `model` (GR2050) and TRANSLATED by the runner CLASS, so the vendor spelling stays quarantined there. Same model at two efforts = two blocks
      "costly": null,                 // OPTIONAL axis 1/3 (#201). TRUE = the harness may NEVER auto-select this block — only an explicit task pin (action.runner/action.model) or the `default` pointer reaches it. TRI-STATE: absent = null = "not stated", distinct from an explicit false = "stated cheap"; at the candidacy predicate null behaves as NOT-costly (an un-annotated registry stays routable). Non-boolean = GR2045
      "strength": null,               // OPTIONAL axis 2/3 (#201). Integer >= 1, HIGHER = stronger — the ONLY totally-ordered axis. Orders same-rung candidates ASCENDING (the weakest model that can serve the tier goes first); absent sorts LAST. Malformed = GR2045
      "specialization": null,         // OPTIONAL axis 3/3 (#201). "coding" | "planning-reasoning" | "general" | "unspecified" (absent = "unspecified", which is also writable). A PREFERENCE, never an ordering. Outside the enum = GR2045
      "routing": null,                // OPTIONAL (#224/#201). ABSENT/null (shown) = this block is NEVER a tier target — reachable only by an explicit pin or as `default`, exactly today's behavior. PRESENT opts the block into tier resolution AND makes tiering CONFIGURED for the plan. Shape when present: { "tiers": [...], "notes": "…" } — `tiers` is REQUIRED and non-empty, a subset of "easy"|"medium"|"hard", and is the MACHINE-CONSUMED half (missing/empty/wrong-type/out-of-enum = GR2047); `notes` is prose surfaced to humans and MAY be appended to a composed prompt, but is NEVER parsed for a routing decision. `routing.rank` is RETIRED (GR2046 warning)
      "extraArgs": [],
      "maxOutputTokens": 64000,       // per-response output-token cap (#114); default 64000 (> Claude Code's 32000); GR2023 if <= 0
      "env": {},                      // extra env vars passed verbatim to the runner process (#114); user keys win last
      "guardrailOverrides": {         // tighter profile for verdict-only guardrail prompts
        "permissionMode": "default",
        "allowedTools": ["Read", "Grep", "Glob", "Write"],
        "maxTurns": 20
      }
    }
  }
```
<!-- /canonical-schema:promptRunners -->

Scope `allowedTools` to what the plan's actions genuinely need — `Bash(dotnet *)` for
a .NET plan, not blanket `Bash`.

**The model-tiering keys above (`kind` / `effort` / `costly` / `strength` / `specialization` /
`routing`) are OPT-IN, and every one is shown in its ABSENT state (`null`) on purpose. Emit them
that way — or omit them entirely — unless the user has explicitly asked for tiering.** `routing`
in particular is the switch: a single block declaring it makes tiering **configured** for the
whole plan, which changes what `guardrails validate` reports and what a future resolver does.
With no `routing` block anywhere, write **no `action.tier` fields, no `tiering` block, and no
classification lines in the breakdown report** — a single-model user's breakdown must stay
byte-identical to one produced before tiering existed (#201 Invariant 7). Registering providers
is a deliberate, separate act by the human, not something a breakdown infers.

**The gateway keys (`baseUrl` / `authTokenEnv` / `backendModel` / `thinking`, plus `contextTokens` on a claude
block) are operator configuration, never breakdown output (#782, SSOT §9.10).** Emit them `null`
or omit them. When the plan folder's existing `guardrails.json` already has a gateway block (a
`kind: "claude"` block with a `baseUrl`), keep it byte-for-byte: it points at the operator's own
LiteLLM and local model, and a breakdown has no way to know which backend is loaded. Two things
change for a task that runs on such a block:
- Don't put `ANTHROPIC_*`, `CLAUDE_CODE_MAX_CONTEXT_TOKENS`,
  `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC`, `CLAUDE_CONFIG_DIR` or the model-alias variables in its
  `env`, and don't put `--settings`, `--model` or `--fallback-model` in its `extraArgs` or
  `guardrailOverrides.extraArgs`. The harness owns them (`GR2084`).
- Don't pin a Claude model name (`action.model: "sonnet"`, anything containing `claude`) to a task
  that dispatches to a gateway block. It reaches the gateway's model list, not Claude (`GR2085`).

**Multi-task plans (≥2 tasks joined by `dependsOn`) should default-include read-only git
inspection (#252).** Add `Bash(git log*)`, `Bash(git diff*)`, `Bash(git show*)`,
`Bash(git status*)` to the default alongside the stack-specific entries, so a downstream
task's action prompt can inspect what an ancestor task already committed instead of
burning turns on rejected `git log`/`git diff` attempts and falling back to broad
`Grep`/`Glob` sweeps. Never add **state-mutating** git commands (`restore`, `reset`,
`checkout`, `push`, `commit`, `stash`) to this default — keep it read-only.
**`allowedTools` is a floor, not a ceiling:** Claude Code merges it with the operator's
`~/.claude/settings.json`, so the list can only GRANT — it never withholds. Leaving
`checkout` out does not make `git checkout` unavailable where the operator's settings
already allow it. Author the read-only default because it is the whole grant on a clean
box or in CI, not because it blocks anything — and never rely on a state-mutating verb
being absent. A single-task plan has nothing yet to inspect — omit the git entries
there. **The exception is a claude gateway block (`baseUrl`, #782, SSOT §9.10).** Its child
runs with an isolated, empty `CLAUDE_CONFIG_DIR`, so the operator's `~/.claude/settings.json`
is not read, and a project's own permissions may not apply without recorded workspace trust.
Treat `allowedTools` as the whole grant there, on every machine, just as on a clean box.

## `tasks/<id>/task.json`

```jsonc
{
  "description": "One line — feeds retry feedback and the UI",   // REQUIRED
  "stableId": "k3f9a1",     // OPTIONAL — short minted token, UNIQUE within the plan — the
                            // regeneration merge's identity key (§11). Mint once; reuse for the
                            // same task across regenerations; never reuse for a different task.
                            // absent ⇒ identity falls back to the folder name (§3);
                            // duplicate ⇒ GR2010; must match ^[a-z0-9][a-z0-9._-]*$ ⇒ GR2011.
  "dependsOn": ["01-other-task"],                                // REQUIRED (may be [])
  // NOTE: "integrationGate": true is RETIRED — the terminal gate is now the <plan>/guardrails/
  //       folder (§3.3), NOT a task kind. Still declaring it is a HARD validation error (GR2029).
  //       Do NOT add this key to a new task.json.
  "writeScope": ["src/Foo/"], // optional; workspace-relative path prefixes/globs the task may
                            // add/modify/delete/rename — a deterministic READ-ONLY check (§3.4).
                            // ABSENT ⇒ NO check. Renames = paired D+A (both in scope); the check
                            // NEVER reverts. A vacuous "**"/bare top-level dir is a granularity
                            // smell. Escapes the workspace ⇒ GR2019; vacuous/over-broad ⇒ GR2020.
  "retries": 3,             // optional; overrides defaultRetries
  "timeoutSeconds": 3600    // optional
}
```

Task ids = folder names, `NN-verb-object` kebab-case; NN is a topological hint for
human scanning, `dependsOn` is the truth. `stableId` is OPTIONAL in the schema but the breakdown
**mints one per task by default** — it is the identity that survives a renumber/rename (the
regeneration merge's key, §11). Absent ⇒ identity falls back to the folder name; duplicate within
the plan ⇒ GR2010; a value not matching `^[a-z0-9][a-z0-9._-]*$` ⇒ GR2011. Omit the `action` block
when the task folder has exactly one `action.*` file (the convention); zero or multiple =
validation error.

**The terminal integration gate is a FOLDER, not a task (SSOT §3.3).** The `integrationGate: true`
task kind is **retired** — there is no terminal-sink task. The terminal whole-repo integration gate
now lives in the plan-root **`<plan>/guardrails/`** folder (a sibling of `tasks/`, evaluated once at
run end on the fully merged plan-branch HEAD; it re-runs the integration set — typically the whole-repo
build and full suite — as the whole-repo soundness boundary). A plan that STILL declares
`integrationGate: true` is a **hard validation error (GR2029)** — there is no coexistence window.
**GR2017 is gone.** **GR2018's content teeth are re-homed onto the folder as GR2028:** a plan with ≥2
leaf tasks or any fan-in — in worktree mode (`maxParallelism > 1`) — MUST have a `<plan>/guardrails/`
folder carrying **≥1 deterministic check that ACTUALLY re-runs the integration set** (a whole-repo
build / full suite / a union invariant, NOT a tautological `exit 0`). A single linear chain (one leaf,
no fan-in) forms no union and is exempt. `scope: "integration"` is **unchanged** — it stays the §4.3
per-union tag (see the guardrail sidecar, below). See SKILL.md Step 4 and `example-breakdown.md` for
the worked terminal folder.

`writeScope` (optional) is a list of workspace-relative path prefixes/globs declaring the surface a
task may add/modify/delete/rename. It drives a **deterministic, read-only** harness check (SSOT
§3.4): after the action and before the task's own guardrails, the harness diffs the task's segment
worktree and asserts every changed path is in scope — a violation retries with feedback naming the
out-of-scope paths (eventual `needs-human`). The check **never reverts**. **Renames** are a paired
**D + A** (both paths must be in scope); **deletions** — the deleted path must be in scope. **Absent
⇒ no check** (the off-switch): a task you cannot confidently scope omits the field and is reported as
a broad surface — **never** give it a vacuous `**`. A scope that escapes the workspace ⇒ **GR2019**
(error); a vacuous/over-broad scope ⇒ **GR2020** (warning). **An extensionless bare entry is a
DIRECTORY prefix (#838):** `"Dockerfile"` means `Dockerfile/**` and never claims the file `Dockerfile` — write
**`"Dockerfile*"`** (likewise `"Makefile*"`, `"LICENSE*"`, `"Jenkinsfile*"`); `validate` warns **GR2090** on these
well-known names (dotfiles like `.dockerignore` are matched literally and are fine). **TDD test-protection:** the test-author
task owns its test files in `writeScope`; the implementation task's `writeScope` EXCLUDES them, so
the check deterministically enforces "the implementation may not write the tests" — the replacement
for the removed `captureHashes`/`tests-untouched`/`restoreOnRetry` triad. See SKILL.md Step 5.

## Prompt files (`.prompt.md`)

Optional YAML frontmatter: `description`, `runner`, `maxTurns`, `timeoutSeconds`.
Precedence for prompt actions: `task.json action.*` → frontmatter → runner config.

<!-- BEGIN ADDED SECTION #94 — per-task maxTurns budgeting (cites SSOT §2/§3; auto-merge friendly) -->
### Per-task `maxTurns` (prompt actions only) (#94)

`maxTurns` caps the agent's turn budget for a prompt action. It resolves in three places, highest
precedence first (SSOT §2/§3):

| Where | Field | Scope | Notes |
|---|---|---|---|
| `task.json` | `action.maxTurns` | one task | prompt actions only; overrides the two below |
| `.prompt.md` frontmatter | `maxTurns:` | one prompt file | overrides the runner config below |
| `guardrails.json` | `promptRunners.<name>.maxTurns` (default **50**) | every prompt task | the flat fallback; `guardrailOverrides.maxTurns` (default 20) for verdict-only guardrail prompts |

The default 50 is right for most tasks. The breakdown raises **only** the turn-expensive archetypes
(integration/smoke/e2e + in-process harness, unfamiliar-SDK discovery, terminal aggregation/wiring)
to a fixed **75** via the per-task `action.maxTurns` (or frontmatter) override — see SKILL.md Step 4a
and the catalogue's "maxTurns budgeting (#94)" section. Script tasks have no `maxTurns`. A guessed
exact budget is unguessable; the fixed bump is a first-attempt cushion, paired with a harness-side
auto-escalate-on-`max_turns` retry policy (a separate harness concern, not emitted by the breakdown).
<!-- END ADDED SECTION #94 -->


The harness automatically appends to every composed prompt: the shared state (inline
or by path), the fragment output contract + `needsHuman` escape (actions), prior
attempt feedback (actions, attempt ≥ 2), and the full verdict contract (guardrails).
**Authored prompts should NOT restate those mechanics** — but every prompt ACTION
must still carry the harness-contract header block (see SKILL.md Step 6) because the
human reviewing the folder needs the contract visible, and the instructions must
survive if a human runs the prompt outside the harness.

## Contracts cheat-sheet

- Deterministic guardrail: exit 0 = pass; on failure print ONE actionable line to stdout.
- Prompt guardrail: write `{ "pass": bool, "reason": string }` to `GUARDRAILS_VERDICT_OUT`.
- Action state: read `GUARDRAILS_STATE_IN` (snapshot), write a JSON object fragment to
  `GUARDRAILS_STATE_OUT`. **Single-writer-per-key is ENFORCED (SSOT §6.2):** a fragment's
  top-level keys must each be the task's **own id = its FOLDER NAME** — the directory the
  `task.json` lives in, e.g. `{ "02-generate-greeting": { … } }` (reserved keys — none in v1).
  **The key is NOT the `stableId`** (an internal regeneration token, §3); a `stableId`-shaped
  top-level key is a foreign/unowned key. A foreign task id or any arbitrary shared key makes the
  fragment invalid — it is rejected (not stripped), the attempt fails, and nothing merges (every
  retry). Invalid (non-object/unparseable) fragment = attempt fails too.
- Retry: attempt ≥ 2 receives `GUARDRAILS_FEEDBACK` (path to feedback.md).
- Guardrails see `GUARDRAILS_ACTION_STDOUT/_STDERR/_RESULT` and `GUARDRAILS_STATE_FRAGMENT`.
- cwd of every child process = `workspace`. Plan-folder paths arrive absolute via env vars.
- Harness exit codes: 0 green · 1 error · 2 needs-human · 3 cancelled.

## Regeneration merge (§11.5)

`guardrails merge <folder> --remote <dir> [--apply]` runs the identity-aware regeneration merge
(SSOT §11.3/§11.5). `<folder>` is LOCAL (carries `guardrails.baseline` = BASE); `--remote` is the
freshly staged candidate from the changed plan.

- **Dry-run exit codes:** `0` = no conflicts (proceed) · `2` = conflicts **OR** missing baseline —
  *disambiguate by the output message* (`guardrails.baseline missing` ⇒ run `guardrails lock <folder>`
  first to adopt BASE; otherwise `CONFLICT …` lines ⇒ stop and have a human resolve) · `1` = a
  genuine error (missing folder/remote, corrupt baseline, invalid plan either side incl. GR2010).
- **`--apply`** materializes the merge in place and **re-writes the baseline**; it **must not run
  with conflicts present** (changes nothing, exits `2`). After apply: delete staging,
  `guardrails validate` (fix to green), `guardrails graph` (regenerate the stale diagram). Do
  **not** re-run `guardrails lock`.
- `--apply` leaves the generated `diagram.md` and harness-owned `state/` runtime **untouched**.
