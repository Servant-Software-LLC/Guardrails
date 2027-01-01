namespace Guardrails.Core.Loading;

/// <summary>
/// Stable diagnostic codes emitted by <see cref="PlanLoader"/> and
/// <see cref="PlanValidator"/>. Codes are part of the tool's contract — tests assert
/// on them, so do not renumber. Loading errors are GR10xx; validation errors GR20xx.
/// </summary>
public static class DiagnosticCodes
{
    // --- Loading (structural / parse) -------------------------------------------------
    /// <summary>GR1001 (ERROR) — The plan folder or a required file does not exist.</summary>
    public const string MissingFile = "GR1001";

    /// <summary>GR1002 (ERROR) — A JSON manifest failed to parse.</summary>
    public const string InvalidJson = "GR1002";

    /// <summary>GR1003 (ERROR) — A required manifest field is missing or empty.</summary>
    public const string MissingRequiredField = "GR1003";

    /// <summary>GR1004 (ERROR) — A task folder has no <c>action.*</c> file (and no explicit path).</summary>
    public const string NoActionFile = "GR1004";

    /// <summary>GR1005 (ERROR) — A task folder has more than one <c>action.*</c> file and no explicit path.</summary>
    public const string AmbiguousActionFile = "GR1005";

    /// <summary>GR1006 (ERROR) — An explicit <c>action.path</c> points at a file that does not exist.</summary>
    public const string ActionPathNotFound = "GR1006";

    /// <summary>GR1007 (ERROR) — A guardrail directory contains a bare <c>.json</c> with no sibling script (orphan sidecar).</summary>
    public const string OrphanGuardrailMetadata = "GR1007";

    /// <summary>GR1008 (ERROR) — An unknown value was supplied for an enum-valued field (e.g. guardrailMode).</summary>
    public const string InvalidFieldValue = "GR1008";

    /// <summary>GR1009 (ERROR) — The <c>tasks</c> directory exists but contains no task folders (an empty plan).</summary>
    public const string NoTasks = "GR1009";

    /// <summary>
    /// GR1010 (ERROR) — The target is a WAVE folder of a nested (waved) plan, not a loadable plan (issue #472). A wave holds
    /// <c>preflights/</c> + <c>guardrails/</c> + <c>tasks/</c> but no <c>guardrails.json</c> BY DESIGN
    /// (SSOT §14.1 — ONE shared run config), so loading it as a plan can only ever produce
    /// <see cref="MissingFile"/>. Still an ERROR — a wave is not independently loadable, and silently
    /// validating the parent plan instead of what was asked would be worse — but the message names the
    /// parent plan root, the wave-aware `validate <plan>` invocation, and the two verbs
    /// (<c>plan-hash</c> / <c>mark-reviewed</c>) that DO accept a wave folder and resolve it through its
    /// parent plan (SSOT §13).
    /// </summary>
    public const string WaveFolderIsNotALoadablePlan = "GR1010";

    // --- Validation (semantic) --------------------------------------------------------
    /// <summary>GR2001 (ERROR) — A <c>dependsOn</c> entry references a task id that does not exist.</summary>
    public const string UnknownDependency = "GR2001";

    /// <summary>GR2002 (ERROR) — Two tasks share the same id (should be impossible by folder, guarded anyway).</summary>
    public const string DuplicateTaskId = "GR2002";

    /// <summary>GR2003 (ERROR) — A task has zero guardrails.</summary>
    public const string NoGuardrails = "GR2003";

    /// <summary>GR2004 (ERROR) — A task references a prompt runner name not declared in <c>promptRunners</c>.</summary>
    public const string UnknownPromptRunner = "GR2004";

    /// <summary>GR2005 (ERROR) — An extension used by the plan has no resolvable interpreter on PATH.</summary>
    public const string UnresolvableInterpreter = "GR2005";

    /// <summary>GR2006 (ERROR) — An extension is only valid on a different operating system (e.g. .cmd off Windows).</summary>
    public const string InterpreterWrongPlatform = "GR2006";

    /// <summary>GR2007 (ERROR) — The <c>dependsOn</c> graph contains a cycle.</summary>
    public const string DependencyCycle = "GR2007";

    /// <summary>GR2008 (ERROR) — The plan has prompt actions or prompt guardrails but no <c>promptRunners</c> config to run them.</summary>
    public const string NoPromptRunners = "GR2008";

    /// <summary>
    /// GR2009 (WARNING) — A declared prompt runner's <c>command</c> is not resolvable on PATH. WARNING, not
    /// error — the plan may run on another machine where the runner is installed.
    /// </summary>
    public const string PromptRunnerNotOnPath = "GR2009";

    /// <summary>
    /// GR2010 (ERROR) — Two tasks declare the same <c>stableId</c> (SSOT §3/§11). The regeneration merge keys
    /// task identity on <c>stableId</c>, so a duplicate would make two tasks indistinguishable —
    /// almost always a copy-paste slip. Only declared (non-null) ids are checked.
    /// </summary>
    public const string DuplicateStableId = "GR2010";

    /// <summary>
    /// GR2011 (ERROR) — A declared <c>stableId</c> is not in the allowed format <c>^[a-z0-9][a-z0-9._-]*$</c>
    /// (SSOT §3/§11). The regeneration merge derives a synthetic identity (<c>folder:&lt;name&gt;</c>)
    /// for tasks without a stableId; reserving the format keeps a real stableId from ever colliding
    /// with that synthetic key, and keeps ids stable across path/JSON handling.
    /// </summary>
    public const string InvalidStableId = "GR2011";

    /// <summary>
    /// GR2012 (ERROR) — A present <c>maxCostUsd</c> (SSOT §2) is zero or negative. A non-positive cap would halt the
    /// run before any work runs — a configuration mistake — so it is an ERROR. (Plan 04 reserved
    /// "GR2010", but GR2010/GR2011 were taken by the stableId checks, which landed after that slice
    /// was planned; this uses the next free validation code.)
    /// </summary>
    public const string CostCapNonPositive = "GR2012";

    /// <summary>
    /// GR2015 (ERROR) — The plan workspace is not inside a git repository (plan 08 M2, SSOT §1). Emitted ONLY in
    /// worktree mode (<c>maxParallelism &gt; 1</c>, the PO decision): parallel tasks need per-segment
    /// worktree isolation (plan branch, segment worktrees), which requires the workspace to reside
    /// within a git repository. An ERROR — the harness cannot create worktrees without git. A SERIAL
    /// run (<c>maxParallelism == 1</c>) uses the shared workspace and does NOT require git, so this is
    /// not emitted there.
    /// </summary>
    public const string WorkspaceNotGitRoot = "GR2015";

    /// <summary>
    /// GR2016 (WARNING) — The configured <c>worktreeRoot</c> path is long enough that harness-managed paths may
    /// exceed the Windows MAX_PATH limit of 260 characters (plan 08 M2, SSOT §2). A WARNING —
    /// the plan may work but is at risk; enable long-path support with
    /// <c>git config --system core.longpaths true</c>.
    /// </summary>
    public const string MaxPathRisk = "GR2016";

    // ─── RETIRED CODES — GR2017 / GR2018 (do NOT re-wire) ────────────────────────────────────────
    // These two constants are EMITTED NOWHERE. Their rules were retired/re-homed by the four-folder
    // preflights/guardrails model (design-of-record 09-preflight-first-class, SSOT §3.3):
    //   • GR2017 (MissingIntegrationGate)   — the "a multi-leaf/fan-in plan must declare exactly one
    //       integrationGate:true sink" rule is RETIRED. The terminal gate is now the <plan>/guardrails/
    //       FOLDER; a plan that still declares the legacy key is rejected by GR2029 instead.
    //   • GR2018 (IntegrationGateEmpty)     — the "that sink must carry ≥1 scope:'integration'
    //       guardrail" content teeth were RE-HOMED onto the folder as GR2028 (see below), not deleted.
    // They are kept here (not deleted) ONLY so their code numbers stay reserved and are never
    // re-allocated to a new rule. Do NOT wire either back up — the migration that retired them is
    // complete and every consumer moved to GR2028/GR2029.

    /// <summary>GR2017 (RETIRED) — the old "missing integrationGate sink" rule, superseded by GR2029. See the block above; do NOT re-wire.</summary>
    public const string MissingIntegrationGate = "GR2017";

    /// <summary>GR2018 (RETIRED) — the old "empty integration gate" content rule, re-homed onto the folder as GR2028. See the block above; do NOT re-wire.</summary>
    public const string IntegrationGateEmpty = "GR2018";

    /// <summary>
    /// GR2019 (ERROR) — A <c>writeScope</c> entry is an absolute path or contains <c>..</c> segments that could
    /// reference files outside the workspace root (plan 08 §2/§3.4, SSOT §3.4). Such an entry can
    /// never match a git-diff path (which is always relative to the repo root) and is almost always
    /// a configuration mistake — an ERROR.
    /// </summary>
    public const string WriteScopeEscapesWorkspace = "GR2019";

    /// <summary>
    /// GR2020 (WARNING) — A <c>writeScope</c> entry is vacuous or over-broad (e.g. <c>**</c> or <c>*</c>) and provides
    /// no meaningful constraint (plan 08 §2/§3.4, SSOT §3.4). A scope that matches everything defeats
    /// the purpose of write-scope isolation — a WARNING (may still be intentional during migration).
    /// </summary>
    public const string WriteScopeVacuous = "GR2020";

    /// <summary>
    /// GR2021 (ERROR) — A guardrail <c>scope</c> value is not one of the recognised values <c>integration</c> or
    /// <c>local</c> (plan 08 M2, SSOT §4.3). An unrecognised scope silently degrades to <c>local</c>
    /// at runtime, dropping the guardrail from the integration union re-verify set — a deterministic
    /// gate quietly stops re-running without any warning. Validation must FAIL so the typo is caught
    /// at validate time, never at silent runtime — an ERROR.
    /// </summary>
    public const string InvalidGuardrailScopeValue = "GR2021";

    /// <summary>
    /// GR2022 (ERROR) — A guardrail or script-action body reads another task's state namespace in the canonical
    /// state-access form (<c>$state.'&lt;task-id&gt;'</c> / <c>state["&lt;task-id&gt;"]</c>) but the
    /// referenced producer is not a transitive <c>dependsOn</c> ancestor of the referencing task and
    /// is not satisfied by a <c>seed.json</c> top-level key (SSOT §6.2, issue #121). The scheduler
    /// orders only on <c>dependsOn</c>, so the consumer can run before the producer and the read
    /// returns null — failing at runtime as <c>needs-human</c> for a reason knowable at load time.
    /// An ERROR: turns the runtime cascade into a deterministic load-time catch.
    /// </summary>
    public const string CrossTaskStateReferenceWithoutDependency = "GR2022";

    /// <summary>
    /// GR2023 (ERROR) — A prompt runner's <c>maxOutputTokens</c> (SSOT §2/§9, issue #114) — or its
    /// <c>guardrailOverrides.maxOutputTokens</c> — is zero or negative. The value caps the runner's
    /// per-response output budget and is translated into the CLI's output-token env var; a
    /// non-positive cap would make every prompt response fail, so it is an ERROR.
    /// </summary>
    public const string MaxOutputTokensNonPositive = "GR2023";

    /// <summary>
    /// GR2024 (ERROR) — A <c>stagingOutputs</c> entry is malformed (SSOT §3.5, issue #130): the array is present but
    /// empty; an entry has a missing/empty <c>from</c> or <c>to</c>; a <c>to</c> does not normalize to
    /// a path under <c>.claude/</c>; a <c>to</c> escapes the workspace (absolute or <c>..</c> climbing
    /// out, the same family as <see cref="WriteScopeEscapesWorkspace"/>); or a <c>from</c> escapes the
    /// staging root. <c>stagingOutputs</c> exists only to land <c>.claude/</c> deliverables; a
    /// malformed contract would produce a task that runs, moves nothing (or the wrong thing), and then
    /// fails its <c>.claude/</c> guardrail for a reason that was knowable at validate time — so it is an
    /// ERROR, turning a knowable runtime cascade into a load-time catch.
    /// </summary>
    public const string StagingOutputsInvalid = "GR2024";

    /// <summary>
    /// GR2025 (WARNING) — The plan folder has not been through <c>/guardrails-review</c> (no <c>state/guardrails-review.json</c>
    /// marker), or it has changed since the last review (the marker's <c>planHash</c> no longer matches the
    /// plan, SSOT §13, issue #79). A WARNING, never an error: the review is a token-costing Claude skill and
    /// a quick/intentional run is legitimate, so this is an honest nudge — run <c>/guardrails-review</c>, or
    /// pass <c>--skip-review-check</c> on <c>run</c> to proceed. (GR2024 is reserved elsewhere.)
    ///
    /// <para>The remediation is SURFACE-SPECIFIC (<see cref="Review.ReviewNudgeSurface"/>, issue #410):
    /// <c>--skip-review-check</c> exists only on <c>run</c>, so the <c>validate</c> wording points at
    /// <c>guardrails mark-reviewed</c> instead of a flag that command would reject.</para>
    ///
    /// <para>On a WAVED plan (§14) this is emitted <b>per wave</b> and NOT at plan level (issues
    /// #471/#472/#488): each wave carries its own marker keyed on its <c>WaveDefinitionHash</c>, so
    /// authoring a downstream wave — which every JIT breakdown does — no longer de-attests an already
    /// reviewed, stamped, run, green upstream wave. Un-authored JIT stubs are silent (nothing to attest).
    /// A warning that fires on every healthy run is noise, and noise is how a real post-review guardrail
    /// weakening gets waved through later.</para>
    /// </summary>
    public const string ReviewMarkerMissingOrStale = "GR2025";

    /// <summary>
    /// GR2026 (WARNING) — A task's <c>covers-key-behaviors</c>-style guardrail requires a coverage token that the SAME
    /// task's action prompt never mentions (SSOT §3/§4, issue #157 §1). When an action prompt is
    /// edited (a scenario removed, scope narrowed) but its coverage guardrail is not updated to match,
    /// the guardrail keeps requiring the now-removed token — a correct implementation following the
    /// prompt can never satisfy it, so the task dead-ends at <c>needs-human</c> on every attempt. A
    /// WARNING, never an error: this is a HEURISTIC (case-insensitive keyword-presence cross-reference),
    /// only emitted when the covers-key-behaviors archetype and a clear literal token are both
    /// confidently identified — when in doubt it stays silent (zero-false-positive spirit, even for a
    /// warning).
    /// </summary>
    public const string StaleCoverageToken = "GR2026";

    // --- Four-folder preflights/guardrails model (preflights-impl deliverable 2) -------
    // Next-free allocation confirmed at authoring time: GR2026 (StaleCoverageToken) is the last
    // taken; GR2013/GR2014 are historical gaps — they belonged to the `captureHashes`/`restoreOnRetry`
    // triad, removed with SSOT §3.1, and like GR2017/GR2018 they stay RESERVED rather than recycled, since
    // an archived run's journal can still carry them — but GR2015–GR2026 are contiguous above them, so
    // GR2027 is the next free code. The three codes below are a CONTIGUOUS block (GR2027–GR2029)
    // for the two-scope preflights/guardrails feature (design-of-record 09-preflight-first-class,
    // SSOT §1/§3.3/§4). Deliverable 2 (the loader/validator) READS these constants from this file —
    // it is the source-of-truth allocation, so do not renumber.

    /// <summary>
    /// GR2027 (ERROR) — A guardrail file in one of the four folders (<c>&lt;plan&gt;/preflights/</c>,
    /// <c>&lt;plan&gt;/guardrails/</c>, <c>tasks/&lt;id&gt;/preflights/</c>, or
    /// <c>tasks/&lt;id&gt;/guardrails/</c>) does not open with the required <c>catches:</c> comment
    /// (script) or frontmatter field (prompt) — SSOT §4. A guardrail whose author cannot state what
    /// wrong implementation it catches is decorative; the loader rejects the malformed declaration
    /// rather than run a check nobody can justify. The canonical per-folder "malformed declaration"
    /// diagnostic for the four-folder model.
    /// </summary>
    public const string GuardrailMissingCatches = "GR2027";

    /// <summary>
    /// GR2028 (ERROR) — A multi-leaf or fan-in plan's terminal <c>&lt;plan&gt;/guardrails/</c> folder does not carry
    /// at least one deterministic check that actually RE-RUNS the integration set (the whole-repo
    /// build / full suite / a union invariant) — SSOT §3.3. This is the RE-HOMED GR2018 rule: the
    /// terminal-sink obligation moved off the retired <c>integrationGate</c> task and onto the folder,
    /// with its CONTENT teeth preserved. An empty terminal folder fails; so does a folder carrying only
    /// a tautological <c>exit 0</c> file (a present-but-verifies-nothing gate) — the check is content,
    /// not mere non-emptiness. An ERROR: a parallel plan whose terminal gate verifies nothing is not a
    /// sound whole-repo soundness boundary. (The §4.3 <c>scope:"integration"</c> per-union tag is
    /// unchanged and independent — only the terminal-sink obligation re-homed here.)
    /// </summary>
    public const string PlanGuardrailsMissingIntegrationReRun = "GR2028";

    /// <summary>
    /// GR2029 (ERROR) — A task still declares the retired <c>integrationGate: true</c> task kind (SSOT §3.3). Under the
    /// four-folder model the terminal checks live in <c>&lt;plan&gt;/guardrails/</c>; the
    /// <c>integrationGate</c> task kind and its GR2017 presence rule are RETIRED with no coexistence
    /// window. A plan that still carries the key gets a HARD validation ERROR (honest-over-silent,
    /// lead decision) so the stale declaration is caught at validate time instead of silently
    /// ignored — every committed consumer of the old behavior is migrated in the same feature.
    /// </summary>
    public const string RetiredIntegrationGateKey = "GR2029";

    // Historical: as of issue #200, GR2029 (RetiredIntegrationGateKey) was the last taken code, so GR2030
    // was next-free at that point. (Current next-free is at the END of this file — issue #320.)

    /// <summary>
    /// GR2030 (ERROR) — A <c>model</c> value (SSOT §2/§3, issue #200) is present but empty, whitespace-only, or contains
    /// leading/trailing whitespace or a control character — at any of the three sites it can be
    /// declared: <c>promptRunners.&lt;name&gt;.model</c>, <c>promptRunners.&lt;name&gt;.guardrailOverrides.model</c>,
    /// or a task's <c>task.json action.model</c>. There is no enumerable list of valid Claude model
    /// names to check against, but a value that is empty/blank/malformed like this can never be a real
    /// model identifier — it is always a configuration mistake (an empty string left by templating, a
    /// stray quoted space) that would otherwise reach the runner's <c>--model</c> flag verbatim and fail
    /// every attempt. A <c>null</c>/absent <c>model</c> is fine (means "no override") and is not flagged.
    /// An ERROR: turns a runtime prompt-invocation failure into a load-time catch.
    /// </summary>
    public const string ModelInvalid = "GR2030";

    // Historical: as of issue #274 Part C, GR2030 (ModelInvalid) was the last taken code, so GR2031 was
    // next-free at that point.

    /// <summary>
    /// GR2031 (ERROR) — An <c>autonomyPolicy</c> value (SSOT §2.1/§7.2, #254/#269/#274) is present but not one of the three
    /// recognised values <c>prompt</c> (default), <c>halt</c>, or <c>auto</c>. The field is the unified
    /// autonomy knob governing every prompt/halt/auto decision boundary; an unrecognised value can never map
    /// to a policy and is always a configuration mistake (a typo, a stale value — including the pre-fold
    /// <c>reprocess</c>) that would otherwise silently degrade to a default a CI-strict user did not intend.
    /// An ERROR: turns a silent-wrong-policy footgun into a load-time catch. A <c>null</c>/absent value is
    /// fine (means the default, <c>prompt</c>). (Generalised from the #274 Part C <c>driftPolicy</c> check —
    /// same code, one check.)
    /// </summary>
    public const string InvalidAutonomyPolicy = "GR2031";

    // --- Multi-wave plans (nested layout, #254 / SSOT §14) ----------------------------
    // Next-free allocation confirmed at authoring time: GR2031 (InvalidAutonomyPolicy) is the last taken
    // code above, so GR2032–GR2034 are the next free CONTIGUOUS block for the multi-wave feature
    // (design-of-record 10-multi-wave-plans, SSOT §14.1). Do not renumber.

    /// <summary>
    /// GR2032 (ERROR) — A plan folder has a MIXED layout: both a root <c>tasks/</c> directory AND one or more
    /// <c>wave-*/</c> wave subdirectories (SSOT §14.1). A plan is either FLAT (a root <c>tasks/</c>) or
    /// WAVED (no root <c>tasks/</c>, ≥1 <c>wave-NN-slug/</c> subdir) — never both. A mixed layout is
    /// ambiguous (would the root tasks run before, after, or interleaved with the waves?) and is always an
    /// authoring mistake. An ERROR.
    /// </summary>
    public const string MixedWaveLayout = "GR2032";

    /// <summary>
    /// GR2033 (ERROR or WARNING) — A waved plan's wave numbering is malformed (SSOT §14.1, Open Decision F): two wave dirs share the
    /// same numeric prefix <c>NN</c> (a duplicate — the strict total order is then ambiguous), OR a
    /// subdirectory sitting alongside the wave dirs does not conform to the wave-dir pattern
    /// <c>^wave-([0-9]+)-[a-z0-9-]+$</c> and is not a recognised plan-root folder (a typo'd wave dir, e.g.
    /// <c>wave-scaffold</c> with no number). Both are ERRORS — the numeric prefix is load-bearing (it drives
    /// the wave order, there is no <c>dependsOnWave</c> edge). A numbering GAP (e.g. wave-01 then wave-03,
    /// no wave-02) is a WARNING, not an error — the order is still unambiguous.
    /// </summary>
    public const string WaveNumbering = "GR2033";

    /// <summary>
    /// GR2034 (ERROR) — A task in a waved plan declares a <c>dependsOn</c> edge that names a task in ANOTHER wave (SSOT
    /// §14.1/§14.2). Cross-wave ordering is the job of the wave barrier (a wave never starts until the
    /// prior wave fully drained), NOT a task edge, so each wave's DAG must be self-contained ("no DAG of
    /// waves"). A <c>dependsOn</c> references siblings within the SAME wave by plain folder name; a
    /// wave-qualified reference (<c>&lt;otherWave&gt;/&lt;task&gt;</c>) or a plain name that resolves to a
    /// task in a different wave is an ERROR.
    /// </summary>
    public const string CrossWaveDependency = "GR2034";

    // --- Per-folder check-name uniqueness (#332) --------------------------------------
    // Historical: as of issue #332, GR2034 (CrossWaveDependency) was the last taken code, so GR2035 was
    // next-free at that point.

    /// <summary>
    /// GR2035 (ERROR) — Two checks in the SAME folder share a <c>Name</c> (SSOT §4.5, issue #332). A guardrail's
    /// <see cref="Model.GuardrailDefinition.Name"/> is its filename with the final extension dropped
    /// (<c>PlanLoader.GuardrailName</c>), so a portable pair like <c>01-build.ps1</c> + <c>01-build.sh</c>
    /// in ONE folder both collapse to Name <c>"01-build"</c>. Every surface that keys a check by
    /// <c>(taskId, Name)</c> or bare <c>Name</c> — the #219 live-status badges, the journal's
    /// <c>FailedGuardrail.Name</c>, the resume seed — then silently collapses the two distinct checks into
    /// one entry: the second overwrites the first, one node is unbadgeable, and a result is misattributed
    /// to the wrong box. An ERROR: the ambiguity is knowable at load time, and rejecting it makes the
    /// <c>(taskId, Name)</c> key provably unique. Applied per folder to every folder in the four-folder
    /// model — each task's <c>guardrails/</c> and <c>preflights/</c>, each wave's <c>guardrails/</c> and
    /// <c>preflights/</c> (SSOT §14.3), and the plan-level <c>preflights/</c> and <c>guardrails/</c>.
    /// Remedy: rename one of the colliding files so the two Names differ.
    /// </summary>
    public const string DuplicateCheckName = "GR2035";

    // Historical: as of issue #331, GR2035 (DuplicateCheckName) was the last taken code, so GR2036 was
    // next-free at that point.

    /// <summary>
    /// GR2036 (ERROR) — A guardrail's optional <c>expectedDurationSeconds</c> metadata (SSOT §4.1.1, issue #331) is present
    /// but not a positive integer (zero or negative). The field is a read-only progress hint — the
    /// running-guardrail heartbeat surfaces it as "expected ~Xm" — so a non-positive value can never be a
    /// real duration and would render nonsensically ("expected ~0m"); it is always an authoring mistake. An
    /// ERROR, mirroring the other optional-positive checks (cf. GR2012 <c>maxCostUsd</c>, GR2023
    /// <c>maxOutputTokens</c>). A <c>null</c>/absent value is fine (no hint) and is not flagged. Validated
    /// across all four guardrail-shaped folders (task guardrails/preflights, <c>&lt;plan&gt;/preflights/</c>,
    /// <c>&lt;plan&gt;/guardrails/</c>), like the guardrail <c>scope</c> check (GR2021).
    /// </summary>
    public const string ExpectedDurationNonPositive = "GR2036";

    // Historical: as of issue #346, GR2036 (ExpectedDurationNonPositive) was the last taken code, so
    // GR2037 was next-free at that point.

    /// <summary>
    /// GR2037 (ERROR) — A generated guardrail SCRIPT contains a KNOWN-BAD regex construction listed in the data-driven
    /// banned-pattern registry (SSOT §4.6, issue #346). <c>guardrails validate</c> scans every
    /// four-folder script guardrail's comment-stripped body (task <c>guardrails/</c>+<c>preflights/</c>,
    /// wave <c>guardrails/</c>+<c>preflights/</c>, plan <c>guardrails/</c>+<c>preflights/</c>) against
    /// each registry entry's <c>badPattern</c> and emits ONE GR2037 per match, citing the entry
    /// <c>id</c> + <c>reason</c> + <c>goodPatternHint</c>. A CURATED set of three, grown only by reviewed
    /// addition: <c>#73</c> (the hollow-assertion AVOID construction), <c>#187a</c> (the unanchored
    /// <c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c>/<c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c> conflict-marker
    /// construction — the exact #346 regression; the bare <c>=======</c> was the design's deferred #187b
    /// and is NOT banned, to avoid a setext-underline / banner false-positive), and <c>#462</c> (a
    /// <c>dotnet test</c> carrying <c>-v q</c> in the same script as a grep for the failure-detail block,
    /// which the flag suppresses — a dead #179 re-emit, so the retry sees WHAT failed and never WHY). An ERROR: correct SKILL.md text does not guarantee an
    /// LLM applies it every generation, so a fixed-spelling catalogue lesson is enforced
    /// deterministically here — complementing, not replacing, the #302 smoke-test and
    /// <c>/guardrails-review</c>. The comment-strip-before-scan is itself the #97 lesson: a
    /// <c>catches:</c>/header comment that DESCRIBES the banned construction must not false-fire.
    /// </summary>
    public const string BannedGuardrailPattern = "GR2037";

    // Historical: as of issue #383, GR2037 (BannedGuardrailPattern) was the last taken code, so GR2038
    // was next-free at that point.

    /// <summary>
    /// GR2038 (ERROR) — A WORKTREE-mode run's segment path would exceed the Windows MAX_PATH limit of 260 characters
    /// (issue #383, SSOT §2). Unlike <see cref="MaxPathRisk"/> (GR2016 — a validate-time WARNING against a
    /// deep <em>configured</em> <c>worktreeRoot</c>), this is the RUN-START authoritative check: it is
    /// computed against the machine's ACTUAL worktree root (the <c>GUARDRAILS_WORKTREE_ROOT</c>-aware
    /// <see cref="SchedulerFactory.WorktreeRootFor"/>), so it cannot live in <c>guardrails validate</c>
    /// alone. For each task the harness measures the segment base
    /// <c>&lt;root&gt;/&lt;runId&gt;/&lt;taskId&gt;/attempt-1</c> and adds a reserved build-output budget
    /// (<see cref="Execution.WorktreePathPreflight.BuildOutputReserve"/>, ~90 chars, sized for
    /// <c>\bin\Debug\net8.0\&lt;assembly&gt;.exe</c>); if the total exceeds 260 the run FAILS FAST before
    /// any task executes. The real #383 case: a built test-exe hit 264 chars and CreateProcessW failed with
    /// Win32 206 (ERROR_FILENAME_EXCED_RANGE) — which Windows LongPathsEnabled does NOT prevent (it does not
    /// lift CreateProcess's application-name ceiling). An ERROR, Windows-only + worktree-only; the remedy is
    /// to point <c>GUARDRAILS_WORKTREE_ROOT</c> at a short path (e.g. <c>C:\gw</c>).
    /// </summary>
    public const string WorktreePathTooLong = "GR2038";

    // --- Autonomy criticality dial (the OPTIONAL `autonomy` block, issue #361 / doc 12 §3.4/§3.5/§5.2,
    //     decided §10 M) ---------------------------------------------------------------------------------
    // Historical: GR2038 (WorktreePathTooLong, #383/#384) is the last taken code above; the two
    // autonomy-block checks below take the next codes — the value check (GR2039) and the compound-config
    // gate (GR2040). (The #361 branch had provisionally reserved GR2038 for design-360 and placed these at
    // GR2039/GR2040; #384 landed WorktreePathTooLong at GR2038 first, so that reservation is void and the
    // GR2039/GR2040 numbering stands unchanged.)

    /// <summary>
    /// GR2039 (ERROR) — A value in the OPTIONAL <c>autonomy</c> criticality-dial block (issue #361, doc 12 §3.4/§3.5;
    /// decided §10 M) is not one of its recognised tokens: an <c>escalationThreshold</c> that is not
    /// <c>low</c>/<c>moderate</c>/<c>high</c>/<c>critical</c>, a <c>gateThresholds.needs-human</c> or
    /// <c>gateThresholds.wave-checkpoint</c> that is not a criticality level, or a
    /// <c>gateThresholds.review-gate</c> that is neither <c>escalate</c> nor <c>proceed-unreviewed</c>. The
    /// parse falls an unrecognised value back to the dial/default rather than failing (so the block still
    /// loads), which means the typo would otherwise silently degrade to a policy the operator never
    /// intended — GR2039 catches it at validate time. An ERROR, mirroring GR2031
    /// (<see cref="InvalidAutonomyPolicy"/>) for the orthogonal <c>autonomyPolicy</c> field. A
    /// <c>null</c>/absent value is the default and is not flagged.
    /// </summary>
    public const string InvalidAutonomyDialValue = "GR2039";

    /// <summary>
    /// GR2040 (ERROR) — The <c>autonomy</c> block declares the FORBIDDEN compound configuration (issue #361, doc 12
    /// §5.2/§3.4; decided §10 M/A): <c>gateThresholds.review-gate == "proceed-unreviewed"</c> AND the
    /// reachable end-state best-guesses a hard call — <c>escalationThreshold == "critical"</c> OR any
    /// in-wave <c>gateThresholds</c> criticality value (<c>needs-human</c> / <c>wave-checkpoint</c>)
    /// <c>== "critical"</c>. Keyed on the REACHABLE END-STATE (Finding 3), so a per-gate override like
    /// <c>{ "needs-human": "critical", "review-gate": "proceed-unreviewed" }</c> under
    /// <c>escalationThreshold: "high"</c> cannot route around it. Auto-best-guessing a critical hard call
    /// while ALSO skipping review is "Guardrails with no guardrails" (self-defeating), so this is a
    /// load-time ERROR, not merely discouraged. <c>proceed-unreviewed</c> stays a valid named opt-in at
    /// the cautious / <c>high</c> dials (no reachable <c>critical</c>) and is NOT flagged there. The core
    /// is a reusable predicate re-checkable on the EFFECTIVE config after <c>--dial</c>/<c>--autonomous</c>
    /// mutate it post-load (implemented by a later task).
    /// </summary>
    public const string IncompatibleAutonomyCompoundConfig = "GR2040";

    // --- writeScope required on every task (issue #389, SSOT §3.4) ------------------------------------

    /// <summary>
    /// GR2041 (ERROR) — A task's <c>task.json</c> omits <c>writeScope</c> entirely — the field is absent/null (issue #389,
    /// SSOT §3.4). <c>writeScope</c> is REQUIRED on EVERY task; omitting it is the "lazy planning" this
    /// forbids, because an absent scope would skip the write-scope check and let the task write anywhere
    /// in the repo unbounded. The three states are: <c>"writeScope": ["src/Foo/"]</c> — writes those
    /// paths; <c>"writeScope": []</c> — a DELIBERATE "writes nothing to the repo" declaration, which is
    /// VALID and never flagged (the correct form for a verification/read-only check, a database-configure
    /// task, or a state-only task whose only output is <c>GUARDRAILS_STATE_OUT</c>, which is NOT a repo
    /// write and never appears in the segment diff); and the field ABSENT/null — this ERROR. Requiring a
    /// scope everywhere makes every write surface explicit and reviewable and closes the #375 Q2 loophole
    /// (a no-<c>writeScope</c> task could silently edit its own <c>guardrails/</c>). The runtime
    /// belt-and-suspenders is <see cref="Execution.WriteScopeCheck"/>, which fail-closes a null scope to
    /// an empty one (writes nothing allowed) rather than passing.
    /// </summary>
    public const string MissingWriteScope = "GR2041";

    // --- structural over-scope lint (issue #378, SSOT §3.4) ------------------------------------------

    /// <summary>
    /// GR2042 (WARNING) — A task's emitted <c>task.json</c> carries the co-occurring STRUCTURAL over-scope fingerprint of a
    /// fan-in / composition-root-wiring SINK (issue #378, SSOT §3.4). A WARNING, not an error: the signals
    /// are mechanically checkable from the task graph, but "over-scoped" is a judgement the author may have
    /// a defensible reason for, so this surfaces it for <c>/guardrails-review</c> to acknowledge or resolve
    /// rather than hard-failing <c>validate</c>. Fires when ANY of the following holds — each is a profile
    /// that thrashes and times out mid-run, re-running the whole oversized action on every guardrail miss:
    /// <list type="bullet">
    ///   <item>(i) <c>action.maxTurns &gt;= </c><see cref="Loading.PlanValidator.OverScopeTurnThreshold"/>
    ///     AND <c>writeScope.Count &gt;= 4</c> — the author's own turn-heavy budget bump co-occurring with a
    ///     multi-file surface is the exact thrash-and-timeout profile (the motivating task-15 shape);</item>
    ///   <item>(ii) <c>writeScope.Count &gt;= 6</c> regardless of budget — a wide blast radius whose retry
    ///     re-does the whole multi-file change;</item>
    ///   <item>(iii) <c>dependsOn.Count &gt;= 5</c> AND <c>writeScope.Count &gt;= 3</c> — a fan-in sink that
    ///     composes ≥5 upstream producers into a multi-file composition root.</item>
    /// </list>
    /// The message names the offending signals and the split remedy (one task per collaborator wiring, with
    /// the turn-expensive composition-root proof isolated to a thin sink). Post-#389 every task has a
    /// <c>writeScope</c>, so cardinality is always present; a non-writing task's <c>[]</c> (Count 0) never
    /// trips any clause. Keys on a NAMED turn threshold (≈60), NOT the current literal max (75), so the lint
    /// does not silently break when the #94 max budget bump moves.
    /// </summary>
    public const string StructuralOverScope = "GR2042";

    // --- difficulty tier (`action.tier` / `tiering.defaultTier`, issue #225, SSOT §2/§3) ---------------

    /// <summary>
    /// GR2043 (ERROR) — A declared difficulty tier is not one of the recognised tokens <c>easy</c>, <c>medium</c> or
    /// <c>hard</c> (SSOT §3, issue #225) — at either site a tier can be declared: a task's
    /// <c>task.json action.tier</c>, or the plan-wide <c>tiering.defaultTier</c> in <c>guardrails.json</c>.
    /// The tier is a CLOSED token set (unlike a model identifier, GR2030, which has no enumerable valid
    /// set), so an unrecognised value can only ever be a typo — and one that would otherwise fail silently:
    /// nothing routes on a tier in Stage 1, so a garbage value would sit in the plan undetected until the
    /// Stage 2 resolver could not match it. The plan-wide default is checked too, and is the more dangerous
    /// of the two: a typo there applies a garbage tier to EVERY untagged task in the plan. Matched
    /// VERBATIM — no trimming, no case-folding — so <c>"hard "</c> is reported rather than silently
    /// accepted (the GR2030 "preserve the malformed signal" doctrine). An ERROR; a <c>null</c>/absent tier
    /// at either site is fine (untagged) and is never flagged.
    /// </summary>
    public const string InvalidTierValue = "GR2043";

    // --- provider registry: the kind discriminator + the three per-model axes (issue #224, SSOT §9) ---
    //
    // GR2043 is deliberately SKIPPED here: it is allocated by the concurrent action-tier change in this same
    // model-tiering Stage 1 plan (InvalidTierValue). Taking it twice for two different meanings is the one
    // outcome a code registry must not produce, and a gap costs nothing — codes are opaque identifiers.
    // (Post-merge: that action-tier change has landed, so GR2043 = InvalidTierValue now sits directly above
    // and no gap remains; this block still starts at GR2044.)

    /// <summary>
    /// GR2044 (ERROR) — A <c>promptRunners.&lt;name&gt;.kind</c> value is present but is not one of the recognised runner
    /// kinds <c>claude</c> / <c>codex</c> / <c>openrouter</c> / <c>local</c> (SSOT §9, issue #224). The
    /// discriminator selects which runner IMPLEMENTATION serves the block; a value that names no
    /// implementation can only ever be a typo or a kind from a newer Guardrails, and the message NAMES the
    /// offending value so an operator with several blocks knows which one to fix. An ERROR — the loader
    /// falls the block back to the <c>claude</c> default only so the REST of validation still reports, never
    /// so the run proceeds (any error blocks it). Distinct from the RECOGNISED-but-unimplemented kind, which
    /// loads clean and fails at registry construction with an actionable message (charter §A.2 — the
    /// backstop, not the gate).
    /// </summary>
    public const string InvalidPromptRunnerKind = "GR2044";

    /// <summary>
    /// GR2045 (ERROR) — One of the three per-model AXES on a <c>promptRunners.&lt;name&gt;</c> block is malformed (SSOT §9,
    /// issue #224 / charter Decision 7): a <c>costly</c> that is not a boolean, a <c>strength</c> that is
    /// not an integer or is below 1 (higher = stronger, so there is no meaningful zeroth or negative
    /// capability), or a <c>specialization</c> outside
    /// <c>coding</c>/<c>planning-reasoning</c>/<c>general</c>/<c>unspecified</c>. All three axes are
    /// OPTIONAL and an absent axis is never flagged — but a PRESENT one that cannot be understood is an
    /// ERROR rather than a silent drop, because silently ignoring it would leave the operator believing they
    /// had expressed a routing preference the Stage 2 resolver (#226) will never see. The message names the
    /// offending AXIS (and its value), one diagnostic per malformed axis. The type checks live in
    /// <see cref="PlanLoader"/> (the only place holding the raw JSON); the <c>strength &gt;= 1</c> range
    /// check lives in <see cref="PlanValidator"/> alongside the other optional-positive checks (cf. GR2012
    /// <c>maxCostUsd</c>, GR2023 <c>maxOutputTokens</c>, GR2036 <c>expectedDurationSeconds</c>).
    /// </summary>
    public const string InvalidRunnerAxis = "GR2045";

    /// <summary>
    /// GR2046 (WARNING) — A <c>promptRunners.&lt;name&gt;.routing</c> block still carries the RETIRED <c>rank</c> key (SSOT §9,
    /// issue #224, settled OD-F). Ordering is ascending <c>strength</c> — the weakest model that can serve
    /// the tier goes first — and <c>rank</c> is not modelled anywhere, so the key is IGNORED. A WARNING, not
    /// an error: a config mid-migration must keep loading. Not silence either: accepting <c>rank</c> quietly
    /// is exactly how a migrated config's ordering would change without anyone being told, which is the one
    /// outcome this key's retirement must not produce.
    /// </summary>
    public const string RetiredRoutingRank = "GR2046";

    // --- model tiering Stage 1.5: the DoR reconciliation (issue #201, docs/plans/17-model-tiering.md
    //     §13.2) --------------------------------------------------------------------------------------
    //
    // Next-free allocation RE-CONFIRMED against this file at landing time, per §13's standing
    // instruction: GR2046 (RetiredRoutingRank) was the last taken code and the marker line read
    // "CURRENT next-free code: GR2047". The design-of-record reserved GR2043–GR2054 on 2026-08-12 after
    // its ORIGINAL GR2037–GR2045 reservation was overtaken by #346, #383, #361, #389 and #378 while the
    // design sat in draft; Stage 1 then allocated GR2043–GR2046 on its own numbering WITHOUT
    // re-verifying, so the remaining codes were re-reserved at GR2047–GR2054. This slice takes the first
    // four of that re-reservation — GR2047–GR2050 — at the numbers §13.2 names, which are the numbers the
    // file agrees with. The lesson §13 draws is the one this block exists to honour: a code reservation
    // held in an unmerged document is a wish; THE FILE WINS, so re-verify here, not there.
    //
    // Deliberately NOT taken by this slice: GR2051 (NonRoutableBlockIsDefault), GR2052
    // (CostlyBlockRoutingInert) and GR2053 (PinAndTierCoexist) — the three v1 WARNINGS — which
    // Stage 3 later ALLOCATED at exactly those numbers; they are shipped constants below, not gaps.
    // GR2054 (RoutingNumericNonPositive), the one v2 (#227 probes) code, is still RESERVED and free.

    /// <summary>
    /// GR2047 (ERROR) — A <c>promptRunners.&lt;name&gt;.routing</c> block is malformed (SSOT §9, issue #224 / DoR §4.2):
    /// <c>tiers</c> is missing, is not an array, is EMPTY, holds a non-string element, or holds a value
    /// that is not one of <c>easy</c>/<c>medium</c>/<c>hard</c>. <c>tiers</c> is the MACHINE-CONSUMED half
    /// of <c>routing</c> — it is what makes the block a candidate for a rung (DoR §6.2's candidacy
    /// predicate reads nothing else) — so a <c>routing</c> block without a usable <c>tiers</c> declares an
    /// eligibility it cannot express. An ERROR rather than a warning because the failure is silent
    /// otherwise: the block would simply never be selected, and its author would read the config as
    /// opting in. Matched VERBATIM — no trimming, no case-folding — so <c>"hard "</c> is reported rather
    /// than silently accepted (the GR2030/GR2043 "preserve the malformed signal" doctrine). The sibling
    /// keys <c>guidance</c>/<c>notes</c>/<c>tags</c> are prose/advisory and are never parsed for a routing
    /// decision (invariant 1), so nothing about them is checked here.
    /// </summary>
    public const string MalformedRoutingGuidance = "GR2047";

    /// <summary>
    /// GR2048 (ERROR) — A tier that the plan actually USES has no CANDIDATE block at or above it, in a plan where tiering
    /// is CONFIGURED (SSOT §9.6, DoR §6.2/§14.1 — settled OD-G). "Used" spans all three declaration
    /// sites: a task's <c>action.tier</c>, a judge guardrail's frontmatter <c>tier</c>, and the plan-wide
    /// <c>tiering.defaultTier</c>. "Candidate" is the ONE predicate the whole feature shares —
    /// <c>routing</c> present AND the rung ∈ <c>routing.tiers</c> AND <c>costly</c> is not <c>true</c>
    /// (an ABSENT <c>costly</c> is "not stated" and behaves as NOT-costly here, because an un-annotated
    /// registry must stay routable).
    ///
    /// <para>Two DIFFERENT configurations reach this error and the message MUST distinguish them, because
    /// they have different fixes: (a) no block declares the rung at all — register one, or widen an
    /// existing block's <c>routing.tiers</c>; (b) blocks DO declare it but every one of them is
    /// <c>costly: true</c>, which the harness may never auto-select — pin the task explicitly
    /// (<c>action.runner</c>/<c>action.model</c>, a costly model is reachable by the USER's assignment,
    /// just never by the harness's choice), or clear the flag, or add the rung to a non-costly block.</para>
    ///
    /// <para>An ERROR, and deliberately so: the actor route is LOAD-BEARING, so it HALTS rather than
    /// degrading (DoR invariant 5 — "degrade what is advisory, halt what is load-bearing"). The harness
    /// will not fall back to a weaker rung (that routes weaker than asked) and will not reach for the
    /// costly block (that is the floor, and the floor has no override). Static and config-only: no
    /// resolver is consulted, so this fires at <c>validate</c> time, before a token is spent. Gated on
    /// tiering being CONFIGURED (≥1 block declares <c>routing</c>) — a plan with tags and NO routing block
    /// anywhere is <see cref="TieringInert"/> (a warning) instead, never a cascade of these.</para>
    /// </summary>
    public const string UnservableTier = "GR2048";

    /// <summary>
    /// GR2049 (WARNING) — The plan carries difficulty tier tags but NO <c>promptRunners</c> block declares <c>routing</c>
    /// (SSOT §2/§9.6, DoR §4.2 — the configured-vs-active rule). Tiering is CONFIGURED iff at least one
    /// block declares <c>routing</c>; without one there is nothing for a tier to resolve against, so every
    /// tag is inert and the plan runs by LEGACY resolution (the runner's own model / the CLI default) —
    /// exactly as it does today.
    ///
    /// <para>A WARNING, not an error: the plan is completely runnable and its behaviour is today's
    /// behaviour, so failing it would break plans that tag ahead of registering providers. Not silence
    /// either — an author who wrote tags believes they are routing, and the gap between "I tagged this
    /// easy" and "it ran on the frontier model anyway" is precisely the kind of quiet no-op this repo
    /// refuses to ship. Reported ONCE per plan, at the config, rather than once per tagged task.</para>
    /// </summary>
    public const string TieringInert = "GR2049";

    /// <summary>
    /// GR2050 (ERROR) — A present <c>effort</c> value (SSOT §2/§3/§9, issue #201) fails the shape check: it is empty,
    /// whitespace-only, or carries leading/trailing/embedded whitespace or a control character. Checked
    /// at both sites <c>effort</c> can be declared — <c>promptRunners.&lt;name&gt;.effort</c> and a task's
    /// <c>task.json action.effort</c>.
    ///
    /// <para><c>effort</c> is an OPAQUE per-block thinking-effort knob (<c>"low"</c>, <c>"xhigh"</c>, …),
    /// TRANSLATED by the runner CLASS into whatever its CLI/API exposes — the spelling is quarantined
    /// there exactly as <c>maxOutputTokens</c> → <c>CLAUDE_CODE_MAX_OUTPUT_TOKENS</c> is. There is
    /// therefore no enumerable set of legal values to check against, which is why this mirrors GR2030's
    /// <c>model</c> check exactly rather than being a membership test: a value shaped like this can never
    /// be a real effort token and is always a configuration mistake (an empty string left by templating, a
    /// stray quoted space) that would otherwise reach the runner verbatim. An ERROR: a load-time catch in
    /// place of a runtime invocation failure. A <c>null</c>/absent <c>effort</c> at either site is fine
    /// and is never flagged. Nothing CONSUMES <c>effort</c> yet — the Stage 2 resolver (#226) is its first
    /// reader — so this stage only proves it parses, validates, and round-trips.</para>
    /// </summary>
    public const string EffortInvalid = "GR2050";

    // --- model tiering Stage 3: the config-net slice (issue #201, docs/plans/17-model-tiering.md
    //     §13.2, §12.6) -------------------------------------------------------------------------------
    //
    // Allocation re-verified against this file at landing time, per §13's standing instruction that a
    // code reservation held in an unmerged document is a wish and THE FILE WINS. These three are not
    // drawn from the marker at the foot of this file: they are the GAPS below it that §13.2 held open
    // for this epic, so that marker stays at GR2065 — filling a gap advances no counter, and advancing
    // it would silently renumber somebody else's next code.
    // GR2054 (RoutingNumericNonPositive) stays RESERVED for the v2 probes work (#227).
    //
    // All three are WARNINGS, and DoR §12.6 gives the reason once for all of them: the plan still runs.
    // Each catches a config that LOADS CLEANLY and then does something other than what its author
    // wrote — the class of defect this repo refuses to leave silent.

    /// <summary>
    /// GR2051 (WARNING) — A NON-ROUTABLE block is named the registry <c>default</c> in a plan where tiering is CONFIGURED
    /// (SSOT §9.6, DoR §4.2 — review comment 7's back door). Non-routable spans BOTH reservation forms
    /// §4.2 declares, because they are not equivalent but have the same effect here: <c>costly: true</c>
    /// (the DECLARED form — "the harness may never choose this; only a human may assign it") and a block
    /// carrying no <c>routing</c> at all (the INCIDENTAL form — it simply has no place in the tier
    /// system). Either way the block sits outside <see cref="UnservableTier"/>'s candidacy predicate,
    /// and pointing <c>default</c> at it re-opens from behind exactly what the reservation closed in
    /// front: an UNTAGGED task with no <c>tiering.defaultTier</c> falls to LEGACY resolution — the
    /// default runner — which is the reserved model. The reservation evaporates through the back door.
    ///
    /// <para>A WARNING, not an error, and the boundary is precise. Naming a block <c>default</c> IS a
    /// user assignment — a plan-wide one — so it does not VIOLATE the costly floor: DoR §6.2's floor has
    /// no override and no dial, but it governs what the HARNESS chooses, and this is a human choosing
    /// (§6.2 lists the <c>default</c> pointer as one of the two sanctioned routes to a costly model).
    /// What earns the flag is that untagged work would then spend that model SILENTLY — this is the §5
    /// cost disclosure with a flag on it, not a refusal. DoR §12.6 is explicit that the plan still
    /// runs.</para>
    /// </summary>
    public const string NonRoutableBlockIsDefault = "GR2051";

    /// <summary>
    /// GR2052 (WARNING) — A <c>costly: true</c> block ALSO declares <c>routing</c> (SSOT §9.6, DoR §4.2/§6.2). The two keys
    /// state opposite things about the same block — <c>routing.tiers</c> says "consider me for these
    /// rungs", <c>costly</c> says "never choose me" — and <c>costly</c> wins: §6.2's ONE candidacy
    /// predicate excludes costly blocks at EVERY rung, their own included, and so does every consumer
    /// built on it (the resolver, the climb to a stronger rung, the §6.5 judge bump, and in v2 the
    /// ladder). The <c>routing</c> declaration is therefore INERT — its author registered an eligibility
    /// nothing will ever read.
    ///
    /// <para>A WARNING rather than an error, and deliberately so that <see cref="UnservableTier"/> can
    /// report the real consequence. The two codes divide the case between them: this one names the
    /// contradiction at the block, while GR2048 — an ERROR — fires only when the inert routing actually
    /// leaves a USED tier with no candidate, which is the outcome that stops a run. Failing here would
    /// reject configs that are merely redundant: a block annotated ahead of an un-reservation, or one
    /// whose <c>routing</c> outlived the day <c>costly</c> was set on it. Both route correctly today, so
    /// the plan still runs (DoR §12.6). Not silence either — the gap between "I declared these tiers"
    /// and "the block was never once considered" is precisely the quiet no-op this repo refuses.</para>
    /// </summary>
    public const string CostlyBlockRoutingInert = "GR2052";

    /// <summary>
    /// GR2053 (WARNING) — One action carries BOTH a full pin — <c>action.runner</c> or <c>action.model</c> — and
    /// <c>action.tier</c> (SSOT §2, DoR §6.1, devil's-advocate finding F3). §6.1's precedence chain puts
    /// the pin FIRST and has it bypass tier resolution ENTIRELY, so the tier is dead weight the pin
    /// overrides: it selects no block, it decides nothing, and it is usually an authoring mistake — a
    /// tag left behind when the task was pinned, or a pin added without the tag being cleared. Note the
    /// deliberate narrowness: a pin plus <c>action.effort</c> is NOT this code and is never flagged,
    /// because effort ALONE legitimately overrides the pinned route's effort (§6.1 item 2, DA F4).
    ///
    /// <para>A WARNING, not an error: the action is unambiguous — the pin runs, exactly as it does
    /// today — so refusing to load a plan over a redundant tag would fail work that behaves correctly.
    /// Not silence either, because the two readings of the same file diverge: an author who wrote
    /// <c>tier</c> believes the task is being ROUTED, and has no other way to learn that a pin is still
    /// deciding for it. DoR §12.6 is explicit that the plan still runs.</para>
    /// </summary>
    public const string PinAndTierCoexist = "GR2053";

    /// <summary>
    /// GR2055 (ERROR) — <b>a guardrail that CANNOT PASS for any input (issue #484).</b> A script guardrail
    /// builds a test <c>--filter</c> from a literal collection of N names and then guards on a
    /// zero-match floor demanding M, with <c>M &gt; N</c>. The filter can never select more than N
    /// tests, so the floor is unreachable and the guardrail exits non-zero on every possible attempt —
    /// the task dead-ends at <c>needs-human</c> with its implementation complete.
    /// <para>Measured instance: a filter naming SIX clauses guarded by <c>if ($ran -lt 14)</c>. The
    /// floor was correct for an earlier WHOLE-CLASS filter (nine + five); a later scoping fix narrowed
    /// the filter and left the floor behind. Each edit was individually sound, and the two numbers sit
    /// ~30 lines apart — which is exactly why a human review pass missed it twice.</para>
    /// <para>Sibling of GR2037's registry and of GR2057 (a clause requiring a token it also forbids, #470):
    /// the family is "unsatisfiable by construction". It is INVISIBLE to execution probes (#479) —
    /// such a guardrail is red before the task runs, which is correct, and red forever, which is not,
    /// and a baseline probe cannot tell those apart.</para>
    /// <para>Deliberately CONSERVATIVE: fires only when the counted collection is demonstrably the one
    /// feeding the filter, so an unrelated array and an unrelated threshold in the same script cannot
    /// collide into a false positive. A validator that cries wolf gets ignored.</para>
    /// </summary>
    public const string UnsatisfiableGuardrailFloor = "GR2055";

    /// <summary>
    /// GR2056 (ERROR) — <b>a guardrail SCRIPT that does not PARSE (issue #473).</b> It fails unconditionally:
    /// every attempt runs the action and then trips over a syntax error the agent cannot fix, because
    /// the guardrail script is not in its write scope. The task burns its whole retry budget and
    /// settles <c>needs-human</c>. Measured cost of one instance: two attempts plus a halt, for a
    /// stray backtick inside a double-quoted string.
    /// <para>Detected by asking the language's own interpreter to PARSE the file — never to run it —
    /// so <c>validate</c> remains read-only and safe for CI. Silence is not proof of validity: an
    /// absent interpreter or an unsupported language reports nothing.</para>
    /// </summary>
    public const string GuardrailScriptDoesNotParse = "GR2056";

    /// <summary>
    /// GR2057 (ERROR) — <b>a guardrail that REQUIRES a token it also FORBIDS (issue #470 ask 1).</b> One script
    /// guardrail carries a required-present clause and a forbidden-present clause over the SAME subject
    /// text, and the literal the first demands trips the pattern the second bans. No file satisfies both:
    /// removing the text fails the required clause, keeping it fails the forbidden one. Every attempt
    /// fails identically, the retry feedback is coherent, actionable and WRONG, and the task dead-ends at
    /// <c>needs-human</c> having never been achievable.
    /// <para>Measured instance: a required <c>[Trait("Category", "TierResolution")]</c> attribute whose own
    /// STRING LITERAL carries the token a clause 40 lines later forbids (<c>TierResolver|TierResolution</c>,
    /// a correctly-motivated #176 negative assertion). Each clause is individually correct, which is why
    /// reading the script top-to-bottom does not find it — it was found by EXECUTING the guardrail. Blast
    /// radius: the guardrail's task authored a wave's conformance suite that three downstream tasks
    /// depended on.</para>
    /// <para>Sibling of GR2055 (an arithmetic dead-end) and GR2056 (a script that does not parse): the
    /// family is "unsatisfiable by construction", the mirror image of the WEAKNESS <c>/guardrails-review</c>
    /// hunts. Like both siblings it is INVISIBLE to the #479 execution probes — such a guardrail is red
    /// before the task runs, which is correct, and red forever, which is not, and a baseline probe cannot
    /// tell those apart. Not to be confused with GR2026, which is the opposite polarity (the guardrail
    /// REQUIRES a token the PROMPT never mentions).</para>
    /// <para>Deliberately CONSERVATIVE: same-file, same-subject-variable clause pairs only, and only where
    /// the required pattern de-regexes to an exact literal. The cross-file variant (one guardrail requires
    /// what a sibling forbids) is strictly harder and out of scope by #470's own direction.</para>
    /// </summary>
    public const string GuardrailRequiresForbiddenToken = "GR2057";

    /// <summary>
    /// GR2058 (WARNING) — <b>the GR2037 banned-pattern scan could not reach a verdict for one (guardrail, entry) pair
    /// (issue #487).</b> A registry entry's matcher hit its bounded match timeout against one guardrail's
    /// body. The pair is SKIPPED and the rest of the scan continues.
    /// <para>WARNING, never an error, and never a crash. <c>validate</c> is read-only, fast, and run in CI;
    /// a timeout says the scan could not reach a verdict, not that the plan is invalid — the same class of
    /// event as GR2056's absent interpreter, which reports nothing because punishing the plan author for
    /// the operator's environment is wrong. It is louder than GR2056's silence for one reason: unlike a
    /// missing interpreter, a timeout is evidence of something genuinely odd in the registry entry or the
    /// script, it should never occur, and silence would leave a pathological entry undiagnosable.</para>
    /// <para>Distinct from GR2037 rather than a second severity on it, so that a consumer keying on GR2037
    /// still reads exactly one thing: a banned construction WAS FOUND. Not reachable by any realistic
    /// guardrail: the registry's costliest entry is strictly linear and would need roughly 7,000 candidate
    /// sites in a single script to reach the ceiling. It is a robustness fix, and must never be cited to
    /// justify weakening a registry entry.</para>
    /// </summary>
    public const string BannedPatternScanTimedOut = "GR2058";

    /// <summary>
    /// GR2059 (WARNING) — <b>a WAVE-ROOT guardrail declares <c>scope:"integration"</c>, where the tag is INERT
    /// (issue #459).</b> On a waved plan the per-union re-verify set is built from the task
    /// <c>&lt;task&gt;/guardrails/</c> folders plus the plan-root <c>&lt;plan&gt;/guardrails/</c> folder
    /// (SSOT §4.3, #451). A wave-root <c>&lt;plan&gt;/&lt;wave&gt;/guardrails/</c> file is the wave's EXIT
    /// gate and is evaluated on a different contract (SSOT §14.3): exactly once, on the merged HEAD at
    /// wave end. Tagging it <c>integration</c> neither adds it to the union set nor is rejected — it
    /// simply does nothing.
    /// <para>Silence is the defect, not the behaviour. The author-facing promise of the tag is "this
    /// re-runs at every union point"; at the wave root that promise is false and nothing says so, so the
    /// plan LOOKS protected at the fan-in the check was most likely written for. That is the shape that
    /// produced #457 — a union-safe invariant (conflict-marker scan, duplicate-definition count) whose
    /// natural home is the wave that owns the colliding siblings, placed exactly there, never firing.</para>
    /// <para>A WARNING, deliberately, and deliberately not a fix. Making wave-root integration scope
    /// MEAN something changes the §14.3 wave-exit-gate contract — those files today have one evaluation
    /// point, and running them at every intra-wave union requires them to be UNION-SAFE (#125/#165): able
    /// to pass on a partial merge where downstream tasks have not run. A terminal postcondition tagged
    /// <c>integration</c> would start red-halting healthy partial merges. That is an architect call
    /// (#459 options 1 and 3), and this warning is the interim answer that is correct under every
    /// destination: whichever way the contract lands, telling the author today beats silence.</para>
    /// <para>Deliberately CONSERVATIVE: waved plans only, the wave-root <c>guardrails/</c> folder only,
    /// and only the exact recognised value <c>integration</c> — GR2021 already owns unrecognised spellings.
    /// It cannot fire on a flat plan, on a task guardrail, or on the plan root, all of which honour the tag.
    /// The adjacent question of whether <c>scope</c> means anything in ANY <c>preflights/</c> folder is a
    /// separate, unfiled one, left alone on purpose rather than folded in here.</para>
    /// </summary>
    public const string WaveIntegrationScopeInert = "GR2059";

    /// <summary>
    /// GR2060 (ERROR) — <b>a script guardrail REQUIRES an exact literal in a TRACKED workspace file that does not
    /// contain it, and NO task in the plan declares that file in its <c>writeScope</c> (issue #474, doc 19
    /// §3.1, plan 33 §5, SSOT §4.8).</b> Nothing the plan can do makes the gate pass, so the run spends its
    /// whole DAG and fails at the gate; the measured price of learning that the expensive way was $115.32.
    /// <para><b>Relational, unlike the §4.7 three.</b> GR2055/GR2056/GR2057 are each decidable from ONE
    /// script's own text. This one reads the script, the UNION of every task's <c>writeScope</c> across
    /// every wave, and the workspace file's current bytes, and asks git whether that file is tracked — so
    /// it lives in <see cref="ProducerCoverage"/> rather than inline in the validator.</para>
    /// <para><b>ERROR, and it is the conditions that earn it.</b> All ten of doc 19 §3.1's conjuncts must
    /// hold: PowerShell only; a statically-known path operand; a one-hop variable association; a
    /// requirement clause whose branch FAILS and whose pattern de-regexes to one exact witness; the witness
    /// absent from current bytes; the file git-TRACKED (a not-known answer is never read as "untracked",
    /// and a known-untracked generated artifact is out of scope entirely); the path not under the plan
    /// folder; no task declaring it under <see cref="Execution.WriteScope.IsInScope"/>; GR2041 clean; and
    /// <c>planIsClosed</c>. The verdict is a provable impossibility about the run ABOUT TO START rather
    /// than a judgement about a document, and its false-positive surface is a PATH — unambiguous, unlike a
    /// member name.</para>
    /// <para><b>Two suppressions, NOT interchangeable</b> (plan 33 §5.3). <c>planIsClosed</c> suppresses
    /// the EMPTY STUB WAVE case here. An authored JIT PARTIAL PREFIX — five task folders of an intended
    /// twelve — has <c>planIsClosed == true</c> and an incomplete union anyway; that case is excused at the
    /// JIT breakdown gate by <c>Scheduler.UnsatisfiableWhileIncomplete</c>, keyed on
    /// <c>wavePrefixIsIncomplete</c>. Excused there means "casts no veto", never "vanishes": the finding
    /// stays in the gate-decision report and still errors under a plain <c>guardrails validate</c>.
    /// Reading either suppression as a substitute for the other reverts JIT work wholesale, which is
    /// verbatim the defect #501 fixed.</para>
    /// </summary>
    public const string UnproducibleGateRequirement = "GR2060";

    /// <summary>
    /// GR2062 (WARNING) — <b>a waved plan INTENDS more waves than it DECLARES, and no wave is left to author
    /// (issue #477, doc 19 §3.2, SSOT §2/§14.1).</b> The plan's <c>intendedWaves</c> disagrees with the
    /// number of <c>wave-*</c> folders on disk while <c>planIsClosed</c> holds — every declared wave has
    /// tasks — so the #365 one-ahead invariant is not merely PENDING, it is GONE.
    /// <para><b>The measured incident.</b> A charter settled THREE waves; the wave-2 brief carried the
    /// one-ahead step verbatim, warning and all; the JIT breakdown that owed the wave-3 stub TRUNCATED
    /// before reaching it. The hand-recovery restored the tasks and missed the stub, "because a stub leaves
    /// no forward reference to trip over the way a task does". <c>validate</c> was clean, <c>graph
    /// --check</c> was clean, two full review passes were clean — and the run drained 20 tasks and $115.32,
    /// whole suite passing, conformance 9/9, before failing at the terminal gate on a wave that was never
    /// authored. Wave intent was recorded NOWHERE machine-readable: <c>guardrails.json</c> carried no wave
    /// information, the SSOT recorded no count, <c>diagram.md</c> is regenerated FROM the folders so it can
    /// never disagree with them, and the charter is a sibling of the plan folder with no reference from
    /// inside it.</para>
    /// <para><b>WARNING, gated on <c>planIsClosed</c>.</b> The gate is what stops this becoming the warning
    /// that fires on every healthy JIT mid-plan state and is therefore ignored: while an un-authored wave
    /// stub is present a shortfall is EXPECTED — that is the one-ahead invariant working. A genuinely final
    /// wave has no successor and an author may legitimately collapse waves, so the value here is not
    /// enforcement; it is that a missing wave becomes NAMEABLE. Today nothing in the plan can be asked the
    /// question. The other polarity (<c>intendedWaves</c> BELOW the declared count — the plan grew past its
    /// stated intent) warns with the same code.</para>
    /// <para><b>Skipped entirely when <c>intendedWaves</c> is absent.</b> The field is optional and no
    /// existing plan is forced to migrate — the same rule GR2063 uses for its own manifest.</para>
    /// <para><b>Why the YAGNI objection does not carry, and the asymmetry worth preserving.</b> The obvious
    /// counter is that <c>intendedWaves</c> is a number the author can lower, and the author is the one who
    /// lost the wave. Doc 18 declined its own deferred lint partly because "the declaring agent is the agent
    /// the declaration grades". That does NOT transfer here, and the reason is TEMPORAL:
    /// <c>intendedWaves</c> is written at plan-folder creation (wave-1 authoring) and it grades a LATER,
    /// SEPARATE JIT-breakdown invocation — the one that truncated. <b>The declaration survives the event it
    /// guards.</b> And lowering it is a one-line diff in a reviewed config file, not a silent absence.</para>
    /// </summary>
    public const string IntendedWaveNotDeclared = "GR2062";

    /// <summary>
    /// GR2063 (WARNING) — <b>a wave's breakdown DECLARED more tasks than it AUTHORED (issue #402, SSOT §14.11).</b>
    /// The wave carries a <c>state/breakdown-intent.json</c> manifest and a declared <c>folder</c> has no
    /// complete task folder under that wave's <c>tasks/</c>. The message names the missing folders.
    /// <para><b>Silent when</b> the manifest is absent, unparseable, satisfied, or present-but-declaring
    /// nothing usable — that last case is GR2064's, not a second silence. Absent ⇒ skipped entirely — the
    /// same rule GR2062 uses for <c>intendedWaves</c>, and the same "silence is not proof of validity"
    /// discipline GR2056 set.</para>
    /// <para><b>WARNING, and the split is the point.</b> The HARNESS routes on the code (GR2063 present ⇒
    /// the wave is incomplete ⇒ it can never be reported <c>BreakdownComplete</c>, and the JIT checkpoint
    /// re-fires to resume it), so the automated path — where the risk actually lives — is fully gated. The
    /// human path gets a nudge, because a human who deliberately finishes a wave with 11 of 14 declared
    /// tasks has done nothing wrong; they have merely not updated the manifest. GR2025 is the shipped
    /// precedent for warn-at-validate / load-bearing-where-the-harness-reads-it.</para>
    /// <para><b>The false-positive claim is STRUCTURAL, not measured</b>, and is stated as the weaker claim
    /// it is: the manifest's lifetime is one breakdown attempt (the harness removes it when the wave
    /// settles), so no committed plan folder in the corpus can carry one — the zero rate is by
    /// construction, unlike GR2055/GR2056/GR2057's measured zero. The remedy named in the message is to
    /// correct or DELETE the manifest, i.e. to record the intent that actually holds.</para>
    /// </summary>
    public const string WaveBreakdownIncomplete = "GR2063";

    /// <summary>
    /// GR2064 (WARNING) — <b>a wave's breakdown-intent manifest EXISTS and PARSES but declares nothing usable
    /// (issue #402 follow-up, SSOT §14.11, doc 20 §4.6).</b> Every <c>tasks[].folder</c> was rejected —
    /// blank, carrying a path separator, or an ordinal duplicate — or there were no <c>tasks</c> entries at
    /// all, or the file's content is the JSON literal <c>null</c>. The message names the manifest path and
    /// lists each rejected entry with its reason.
    /// <para><b>Why this is not a fourth silence.</b> §14.11's three silent cases (absent, unparseable,
    /// satisfied) are each defensible; this fourth one was not, and it was silent only by accident. A
    /// manifest yielding zero folders read as <c>null</c> — byte-for-byte indistinguishable from ABSENT —
    /// so ONE typo bought the operator no GR2063, no prefix preservation, and no diagnostic naming either
    /// loss. A cut-off breakdown was then QUARANTINED rather than resumed, and the halt said "the wave
    /// carries no manifest" while the file sat on disk. That is a failure that fails in the direction that
    /// looks fine, over a mechanism whose entire purpose is salvage.</para>
    /// <para><b>WARNING, on GR2063's reasoning exactly.</b> Nothing here makes the plan invalid — the wave
    /// may be perfectly authored and the manifest merely stale junk — and <c>validate</c> must not fail for
    /// it. What the operator needs is to be TOLD, because the remedy is a one-line edit and the cost of not
    /// knowing is a quarantined wave. The remedy is named both ways: fix the <c>folder</c> values, or DELETE
    /// the manifest if the wave needs no declaration.</para>
    /// <para><b>False-positive rate: structurally zero, like GR2063.</b> The manifest's lifetime is one
    /// breakdown attempt (the harness removes it when the wave settles), so no committed plan folder can
    /// carry one. Measured across every committed plan folder in the corpus: zero. That is the weaker,
    /// by-construction claim, stated as weaker — not GR2055/GR2056/GR2057's measured-over-a-real-corpus
    /// zero.</para>
    /// <para><b>Deliberately NOT extended to the unparseable case.</b> Malformed JSON costs the same
    /// salvage and is arguably the same defect, but SSOT §14.11 and doc 20 §4.6 both record its silence as a
    /// deliberate call, and widening a documented silence is a contract move that belongs to its own
    /// decision, not to this fix.</para>
    /// </summary>
    public const string BreakdownIntentDeclaresNothing = "GR2064";

    // --- openai-compat block diagnostics (plan 28 §3.7/§4/§7, issue #223) -----------------------------
    //
    // GR2066 was reserved BY NAME by the block-schema task above and is now ALLOCATED, in numeric order,
    // to the meaning it was reserved for — plan 28 §3.7's Action-reachability error. Taking a reserved
    // code for a DIFFERENT meaning is the one outcome a code registry must not produce (the same
    // discipline GR2043's own skip-note states); taking it for its OWN meaning is what the reservation
    // was for.

    /// <summary>
    /// GR2065 (ERROR) — an <c>openai-compat</c> <c>promptRunners</c> block is malformed, or a block of
    /// another <c>kind</c> carries one of the four openai-compat-only keys (plan 28 §4/§7, issue #223).
    /// <c>validate</c> stays STATIC and OFFLINE for every clause: nothing here opens a socket or spawns a
    /// process, only <c>guardrails.json</c> itself is read. The clauses, each its own diagnostic:
    /// <list type="bullet">
    /// <item><c>endpoint</c> missing, or present but not a well-formed ABSOLUTE http/https URL — no scheme,
    ///   the wrong scheme, and a relative path all fail the same way;</item>
    /// <item><c>model</c> missing;</item>
    /// <item><c>contextTokens</c> missing, or present and below 1;</item>
    /// <item><c>wire</c> overriding a harness-owned request field (<c>model</c> / <c>messages</c> /
    ///   <c>stream</c> / <c>stream_options</c> / <c>tools</c> / <c>max_tokens</c>) — the exact
    ///   <c>wire: {"stream": false}</c> typo that would otherwise silently disable streaming;</item>
    /// <item>any of <c>endpoint</c> / <c>contextTokens</c> / <c>apiKeyEnv</c> / <c>wire</c> declared on a
    ///   block whose <c>kind</c> is NOT <c>openai-compat</c> — a key that does nothing where it was
    ///   written is indistinguishable from one that works.</item>
    /// </list>
    /// </summary>
    public const string OpenAiCompatBlockSchema = "GR2065";

    /// <summary>
    /// GR2066 (ERROR) — an <c>openai-compat</c> <c>promptRunners</c> block is REACHABLE FOR AN
    /// <b>Action</b> (plan 28 §3.7/§7, issue #223). v1's local runner is a VERIFIER, not an actor: it may
    /// render a judge's verdict or an advisory, and nothing else (§3.2). Every manifest-visible route by
    /// which the harness could hand it an ACTION is an error at <c>validate</c> time, because the only
    /// other place to catch it is mid-DAG with a task's work already in flight. Static and offline, like
    /// every clause of GR2065. The five routes — one diagnostic per block, naming every route that
    /// reaches it:
    /// <list type="bullet">
    /// <item>the block declares <c>routing</c>, which makes it a tier candidate for ACTORS;</item>
    /// <item>the block is the EFFECTIVE default — the <c>default</c> pointer OR the sole declared runner,
    ///   which <c>PromptRunnerRegistry.ResolveDefault</c> treats identically. The sole-runner half fires
    ///   on the most natural misconfiguration there is: a plan with a single local runner;</item>
    /// <item>a task's <c>task.json action.runner</c> names it;</item>
    /// <item>a task's ACTION PROMPT names it in its own YAML frontmatter <c>runner:</c> —
    ///   <c>ActionRunner</c> already resolves that at RUN time, and <c>PlanLoader</c> folds it onto the
    ///   task definition purely so this check can see it at all (§3.7's chosen way out);</item>
    /// <item>the block is declared under a reserved ACTION-role profile name — <c>ai-merge</c> or
    ///   <c>breakdown</c>, whose runner <c>SchedulerFactory</c> hands straight to a resolver that WRITES.</item>
    /// </list>
    /// <para><b>The two LEGAL reachability paths must never fire here.</b> A judge guardrail's frontmatter
    /// <c>runner:</c> pin (SSOT §9.6 rule 1 — an explicit pin "names a block and bypasses selection
    /// entirely") and the two ADVISORY reserved profile names are how a human assigns a local model to
    /// verification, which is the whole of what v1 ships. A blunt ban on every <c>openai-compat</c> block
    /// would pass a route-by-route reading of this list and take the flagship deliverable with it.</para>
    /// <para>GR2067's unreachable clause is the OPPOSITE failure — a block NO route reaches — so the two
    /// codes bound the same axis from either end and share the one reserved-profile list, split by role.</para>
    /// </summary>
    public const string OpenAiCompatActionReachable = "GR2066";

    /// <summary>
    /// GR2067 (WARNING) — an <c>openai-compat</c> block is declared but practically inert, in either of two
    /// independent forms (plan 28 §7, issue #223):
    /// <list type="bullet">
    /// <item>no <c>strength</c> declared — <c>TierResolver.IsWeakVerifier</c>
    ///   (<c>block.Strength is null &amp;&amp; block.Kind != PromptRunnerKind.Claude</c>) treats an
    ///   undeclared <c>openai-compat</c> block as PERMANENTLY weak, so every judge routed to it carries a
    ///   #229 advisory forever — an advisory that always fires stops being read;</item>
    /// <item>the block is UNREACHABLE — neither pinned by any guardrail's frontmatter <c>runner:</c> key
    ///   nor named as one of the harness's reserved <c>promptRunners</c> profiles (§3.7: with the actor
    ///   routes closed by GR2066, those two are the only sanctioned ways left to reach one). This is the
    ///   check that catches the <c>triage</c>-for-<c>ai-triage</c> misspelling, which otherwise fails
    ///   silently — the block loads, validates, and simply never runs.</item>
    /// </list>
    /// A WARNING, not an error: both forms describe a working config that nothing has told the author is
    /// pointless, not an invalid one.
    /// </summary>
    public const string OpenAiCompatWeakOrUnreachable = "GR2067";

    /// <summary>
    /// GR2068 (WARNING) — a handoff row names a RESOLVABLE path that <b>no task's</b> <c>writeScope</c>
    /// covers, so the row cannot be delivered under any implementation (plan 31 §4, issue #553).
    /// <para>Shared extraction with <see cref="HandoffRowSplitAcrossTasks"/>: candidates are the
    /// backticked code spans of the plan document's implementation-handoff table that carry a separator
    /// or a file extension, and a candidate is RESOLVABLE only when its first path segment equals a WHOLE
    /// path segment of some <c>writeScope</c> entry in the plan — so a vague fragment like
    /// <c>Cli/Commands/</c>, where the real segment is <c>Guardrails.Cli</c>, is dropped silently rather
    /// than reported. The verdict is per row, against ONE task. Static and offline. Silent when the
    /// sibling <c>&lt;plan-folder&gt;.md</c> is absent, when it carries no <c>filesTouched</c> column, or
    /// when no candidate resolves.</para>
    /// <para>The two codes are MUTUALLY EXCLUSIVE per row. This is the precise half — a provable
    /// impossibility rather than a judgement call — and its message deliberately offers NO suggested
    /// correction, because a wrong suggestion is worse than none. A WARNING in v1 only because
    /// <c>RunCommand</c> refuses to run a plan carrying any validation error, and a correct shipped plan
    /// can carry a stale cell; promotion to ERROR when a hand-run of this code alone across every plan
    /// carrying the convention produces only genuine defects (§4.7).</para>
    /// </summary>
    public const string HandoffPathUnreachable = "GR2068";

    /// <summary>
    /// GR2069 (WARNING) — every path a handoff row names is writable by <i>some</i> task, but NO SINGLE
    /// task can write them all: the row is delivered by several tasks, and each half must be reachable by
    /// the task implementing THAT half (plan 31 §4, issue #553).
    /// <para>A CONFIRM, not a fault: a deliberately split row legitimately triggers it, and the message
    /// says so in its own words while naming, per path, the task(s) that cover it. It is a SEPARATE code
    /// from <see cref="HandoffPathUnreachable"/> by design — it fires on 3 of 10 rows of a correct plan,
    /// and under one shared code a reviewer learns to skim the code itself, taking GR2068's precision
    /// with it (#229). It should probably never be an ERROR: it reports a shape the check cannot
    /// adjudicate, so blocking on it would refuse a plan whose author already made the right call.</para>
    /// <para>Note it is GR2069, not GR2068, that catches BOTH of plan 28's real failures: in each the row
    /// was reachable ACROSS the plan and unreachable by the ONE task that owned it (§4.6).</para>
    /// </summary>
    public const string HandoffRowSplitAcrossTasks = "GR2069";

    /// <summary>
    /// GR2071 (WARNING) — a task's <c>action.prompt.md</c> INSTRUCTS the agent to run a shell command that
    /// the task's own effective <c>allowedTools</c> do not grant, so the single command the task is told to
    /// build its work on is refused the moment it is tried (issue #587 check A).
    /// <para>Both inputs are STATIC and sit in the same plan folder — the prompt text and the
    /// <c>promptRunners.&lt;name&gt;.allowedTools</c> array the task resolves to — so this is a string
    /// comparison, decided offline, that nothing was doing. The measured defect: plan 33 task 09's prompt
    /// said "you enumerate them with <c>git ls-tree</c>" while the grants ran to <c>Bash(dotnet *)</c>,
    /// <c>Bash(git log*)</c>, <c>Bash(git diff*)</c>, <c>Bash(git show*)</c>, <c>Bash(git status*)</c>.
    /// Two attempts burned, <c>needs-human</c>, run halted — after <c>validate</c>, <c>graph --check</c> and
    /// a full <c>/guardrails-review</c> had all passed the folder.</para>
    /// <para><b>Deliberately narrow</b>, on the GR2057 model — it refuses every case it cannot prove. A
    /// candidate is an INLINE backticked span in an imperative context (a trigger word in the two tokens
    /// before it, no negation cue in that line's prefix), or a line inside a fence the prompt HANDS OVER
    /// (colon-introduced, shell-or-untagged); its head must be a known binary; and the paragraph must
    /// address the AGENT in the second person, which is the narrowing that separates an instruction to run
    /// a command from a description of what the ARTIFACT the agent authors must do. Measured over the
    /// committed corpus, 488 backticked binary-led spans reduce to 6 the check will adjudicate at all.
    /// A candidate is then split on unquoted <c>|</c>/<c>||</c>/<c>&amp;&amp;</c>/<c>;</c> exactly as the
    /// runner splits a compound, and EVERY segment is tested — which catches the pipeline half of the same
    /// defect without a second rule assuming the pipe target is ungranted, and reports one finding naming
    /// every ungranted segment rather than one finding per segment.</para>
    /// <para><b>Two gates that produce SILENCE.</b> A task whose resolved runner declares NO
    /// <c>allowedTools</c> at all is skipped — an unconstrained task cannot violate a grant — and so is one
    /// whose declared list carries no <c>Bash(...)</c> entry, because <c>allowedTools</c> is a FLOOR and not
    /// a ceiling (#252): a plan that names no shell grant has expressed no shell policy for the operator's
    /// own settings to be measured against. An unscoped <c>Bash</c> / <c>Bash(*)</c> grants everything and
    /// is skipped too.</para>
    /// <para>A WARNING, not an error, for the reason GR2068/GR2069 are: <c>RunCommand</c> refuses to run a
    /// plan whose validation emits any error, and the extractor reads free prose — so an ERROR here would
    /// refuse a correct plan on a sentence it misread. The grants it compares against are also only the
    /// plan's own floor; an operator's <c>~/.claude/settings.json</c> can satisfy a command this check
    /// reports, which is a second reason it may not block.</para>
    /// </summary>
    public const string PromptInstructsUngrantedCommand = "GR2071";

    /// <summary>
    /// GR2072 (WARNING) — the RUNNING binary predates checks the SOURCE TREE declares (issue #564,
    /// SSOT §16). Every other code on this ladder is about the PLAN. This one is about the TOOL, and it
    /// exists because the tool's silence was doing more damage than any plan defect on the list:
    /// <c>validate</c> reported clean and skipped every check the installed binary predated, saying
    /// nothing either way.
    ///
    /// <para><b>The measured defect.</b> Same plan (<c>docs/plans/28-local-inference-runner</c>), same
    /// command, same exit code — <b>4 findings from a build of master, 0 from the installed 1.12.0</b>,
    /// which was tagged before GR2068/GR2069 merged. It was caught only because a verification agent
    /// string-searched the installed DLL for <c>GR2068</c> before trusting the zero. That is not a
    /// repeatable defence, and it is the worst failure shape this product has: a gate reporting clean
    /// because it does not know about the check, occurring in Guardrails.</para>
    ///
    /// <para><b>Fires only inside a Guardrails checkout.</b> The comparison needs a source of truth
    /// reachable without a network call, and the only one is this repository's own
    /// <c>DiagnosticCodes.cs</c> (<see cref="CheckSetProbe"/>). That is also precisely where the defect
    /// bites: here a diagnostic is authored, merged, and then immediately used to validate the next
    /// plan. Everywhere else a tool lagging its source is normal and harmless, and everywhere else this
    /// code is silent — a warning that fired for people merely using the released tool would be the
    /// muting failure (#229) with extra steps.</para>
    ///
    /// <para><b>WARNING, and it must stay one.</b> Running an older tool against a newer tree is
    /// legitimate: a release build, a CI pinned to a version, a contributor who has not updated, or a
    /// deliberate reproduction against a shipped binary. Blocking would break all of those and would be
    /// a worse cure than the disease. The goal is that a green <c>validate</c> can be <i>trusted or
    /// discounted</i>, not that it becomes an error — so the exit code is untouched.</para>
    ///
    /// <para><b>The companion is unconditional.</b> This code only fires when the comparison is both
    /// possible and negative; <c>validate</c> separately prints its check-set line on EVERY run
    /// (version, code count, highest code, and whether a comparison was made at all), so the silent
    /// case is impossible even where the comparison cannot be made. The diagnostic is the loud half;
    /// the summary line is the half that is always correct.</para>
    /// </summary>
    public const string CheckSetPredatesSourceTree = "GR2072";

    /// <summary>
    /// GR2073 (WARNING) — a task's <c>writeScope</c> mixes a <c>.claude/</c> deliverable with a normal
    /// one, so ONE ATOMIC ATTEMPT must deliver through TWO DIFFERENT WRITE MECHANISMS (issue #540).
    ///
    /// <para><b>The measured failure.</b> <c>27-operator-visibility</c> task
    /// <c>08-record-visibility-surfaces-in-ssot</c>: <b>12 attempts, ~$4.66, never green</b>, on the last
    /// task of an otherwise-green 8-task plan whose other seven passed in 8 attempts total (7 of them
    /// first-pass). Two paths, <c>dependsOn</c> fan-in of 1, no <c>maxTurns</c> bump — GR2042 is silent
    /// and correctly so. The task was not too big by any measure the tooling reads. It was two
    /// mechanisms:</para>
    /// <list type="bullet">
    ///   <item><c>docs/plans/02-schemas-and-contracts.md</c> — a direct <c>Edit</c>, which works;</item>
    ///   <item><c>.claude/skills/…/SKILL.md</c> — <c>needsHarnessWrite</c>, because the tool-permission
    ///     layer refuses a direct write (SSOT §9.3, #191/#313).</item>
    /// </list>
    ///
    /// <para><b>Why it costs the whole task and not half of it.</b> An attempt is atomic and a failed
    /// attempt is rolled back — correct, deliberate design, and not the defect. The consequence when a
    /// task spans two mechanisms is that partial progress is IMPOSSIBLE. Attempt 7 wrote the SSOT
    /// correctly (+35 lines, verified in its salvage ref) and never wrote the skill, so the whole attempt
    /// rolled back INCLUDING the good half; by attempt 10 the SSOT guardrail — the half already solved —
    /// was failing again. The task oscillated between the two halves for twelve attempts, relearning the
    /// same ground each time. Getting 90% right scores zero.</para>
    ///
    /// <para><b>Why no existing check sees it.</b> <c>plan-breakdown</c> Step 2's over-size triggers read
    /// distinct deliverables, blast radius, milestone mapping and retry cost; GR2042 reads
    /// <c>writeScope</c> cardinality, <c>action.maxTurns</c> and <c>dependsOn</c> fan-in. <b>None of them
    /// reads the WRITE MECHANISM a path requires.</b> Two paths is a small task by every metric the
    /// tooling has, and in prose this one is arguably a single deliverable ("record the new surfaces in
    /// the SSOT and the skill") — which is exactly why it was authored as one task and why a full
    /// <c>/guardrails-review</c> pass did not flag it either.</para>
    ///
    /// <para>Yet it is precisely the boundary Step 2's own rule 2 describes — <i>split where verification
    /// changes character</i> — in its sharpest form: not merely different checks, but different DELIVERY
    /// PATHS, one of which cannot be exercised at all by the tool the other uses.</para>
    ///
    /// <para><b>Measured across this repository's own history, not asserted.</b> The predicate selects
    /// SEVEN committed tasks (412 <c>task.json</c> files scanned), and every one is the same archetype —
    /// "record the new surfaces in the SSOT and the skill". Their outcomes:</para>
    /// <code>
    /// 24-plan-source-provenance     1 attempt   succeeded
    /// 32-executed-definition-hash   1 attempt   succeeded
    /// 30-telemetry-phase-1          2 attempts  succeeded
    /// 31-unattended-run-hardening   3 attempts  succeeded  (one max-turns)
    /// 26-guardrail-quality-gate     4 attempts  succeeded
    /// model-evidence-and-graduation 3 attempts  NEEDS-HUMAN
    /// 27-operator-visibility       12 attempts  NEVER GREEN  (~$4.66, the #540 case)
    /// </code>
    ///
    /// <para><b>That distribution is exactly why this is a WARNING and not an ERROR.</b> Two of the seven
    /// went first-pass, so the shape is not fatal and a split would have bought them nothing — the issue's
    /// claim that it has "no false-positive story" is stronger than the evidence supports, and this code
    /// should not repeat it. But the other five average well above the ~1.1 attempts their sibling tasks
    /// took, one settled <c>needs-human</c>, and one never went green at all. A shape that is usually
    /// survivable and occasionally catastrophic is precisely what a warning is for.</para>
    ///
    /// <para>The remedy is a split, which is an authoring decision; and a human who has read this and
    /// wants the task anyway (a one-line change to each half, say) should not be blocked from running
    /// their own plan. The cost of ignoring it is attempts, not correctness.</para>
    /// </summary>
    public const string MixedWriteMechanisms = "GR2073";

    /// <summary>
    /// GR2074 (WARNING) — a required-present clause anchors on a DOTTED MENTION where its own
    /// <c>catches:</c> line claims to prove a CALL (issue #521 gap 1).
    ///
    /// <para><b>This is not a missing rule; it is a rule with no teeth.</b> The mention-vs-use doctrine is
    /// precise and sits in two places — <c>guardrails-review</c> Probe B operator 9 ("reference the type via
    /// <c>nameof</c> in a dead field | dies against a DOTTED CALL") and #76 in <c>stacks/dotnet.md</c>,
    /// which spells out the trailing paren. The guardrail that was gamed had been authored by a specialist
    /// agent <b>with that doctrine loaded</b>, and it wrote <c>Invoker\.PrepareInvocation</c> — dotted, no
    /// <c>\s*\(</c>.</para>
    ///
    /// <para><b>The word carrying the whole rule is "call"; the word that gets remembered is "dotted."</b> A
    /// clause can satisfy a reader's memory of the rule while satisfying none of its teeth. Measured: a
    /// mutant whose only references to the required symbols were inside <c>nameof(...)</c> — zero
    /// invocations — exited <b>0</b>, while the committed valid sample still passed, so the check was not
    /// broadly broken, only toothless in the one direction that mattered.</para>
    ///
    /// <para>Deliberately CONSERVATIVE, in the GR2057 shape: it fires only when the guardrail's own
    /// <c>catches:</c> line CLAIMS a call, an invocation or wiring, because a clause legitimately asserting a
    /// DECLARATION or a type reference is correct as written and must not be flagged. Silent wherever intent
    /// cannot be proven.</para>
    ///
    /// <para>A WARNING, not an error: "the clause is weaker than its stated intent" is a judgement about
    /// strength, and there are dotted-without-paren clauses that are exactly right.</para>
    /// </summary>
    public const string ClauseProvesMentionNotCall = "GR2074";

    /// <summary>
    /// GR2075 (WARNING) — a task AUTHORS ITS OWN TEST and then grades itself with it (issue #521 gap 2).
    ///
    /// <para>Fires when a task's <c>writeScope</c> covers a test file, the same task carries a check over
    /// that file, and NO ancestor authored it. Such a task has <b>no TDD-red half</b>: #155's red-then-green
    /// is not weakened, it is <b>absent entirely</b>, because there is no upstream test-author task whose
    /// files could be excluded — so the "tests gameable" rule is VACUOUSLY satisfied and the strongest
    /// anti-tautology control in the system simply does not apply.</para>
    ///
    /// <para><b>Legitimate to DO</b> — a composition-root test often cannot be authored before the thing it
    /// wires exists — so this is not a ban. It is that the case must be NAMED and must carry a compensating
    /// control, because the alternative is that it passes unnoticed.</para>
    ///
    /// <para><b>Why it is filed with GR2074 rather than alone.</b> Neither gap alone reaches blocker. With a
    /// real TDD-red half, a hollow test is caught by the census whatever the grep accepts. With a
    /// call-anchored grep, the missing red half is covered by the structural check. TOGETHER the only
    /// control over the test's honesty is a grep, and the grep accepts a mention — so the task goes green
    /// with nothing wired. That is the #120 built-but-unwired false green arriving through a door neither
    /// the #120 probe nor the tests-gameable probe is watching.</para>
    ///
    /// <para>The general lesson, worth more than either lint: <b>when a task's anti-tautology proof rests on
    /// exactly ONE control, that control's known-weak operators become BLOCKERs rather than WEAKs.</b> The
    /// severity rubric grades each control in isolation; nothing grades the SET.</para>
    /// </summary>
    public const string TaskGradesItsOwnAuthoredTest = "GR2075";

    /// <summary>
    /// GR2076 (WARNING) — one task REQUIRES a literal in a file that ANOTHER task's guardrail FORBIDS in
    /// the same file (issue #601 candidate 1).
    ///
    /// <para><b>GR2057 already does the within-one-file case. The cross-task case had no reader at all.</b>
    /// Neither <c>validate</c>, <c>graph --check</c>, nor a full <c>/guardrails-review</c> has a reading
    /// that spans two tasks: Probe C reconciles clauses inside a guardrail file, #474 traces a datum to its
    /// carrier, and the write-scope check asks whether a scope covers a path — which, on the measured
    /// plan, it did.</para>
    ///
    /// <para>Measured on plan 35 task 13: task 12's test required the terminal row to survive listener
    /// teardown while task 13's prompt forbade the only change that allows it. <b>Three attempts and an
    /// overwatch intervention</b> before an agent proved it and halted. The plan was unsatisfiable from the
    /// moment it was authored, and every gate it passed on the way said so about a different scope.</para>
    ///
    /// <para>Conservative on the GR2057 model, and more so, because the cross-task claim is weaker: it
    /// fires only when both guardrails read the SAME LITERAL PATH, the required side yields a literal
    /// witness long enough to be meaningful, and the forbidding pattern actually matches that witness. Any
    /// dynamic path, any computed subject, any witness it cannot extract — silent. A cross-task lint that
    /// guessed would be worse than none, because the remedy costs a re-author.</para>
    ///
    /// <para>A WARNING rather than an error: unlike GR2057's single file, where the collision is provable
    /// from one body, two guardrails reading one path may still be reconcilable by an author who knows
    /// something the text does not carry.</para>
    /// </summary>
    public const string CrossTaskClauseCollision = "GR2076";

    // --- per-wave delivery diagnostics (design 39 §1c/§5, issue #360's incremental-delivery
    //     follow-on) ---------------------------------------------------------------------------------

    /// <summary>
    /// GR2078 (WARNING) — a wave FOLLOWS a delivery point but declares no ENTRY preflight of its own
    /// (design 39 §1c). A delivery point is an earlier wave whose <see cref="Model.WaveNode.IsDeliveryPoint"/>
    /// is true: its <c>brief.md</c> set <c>delivers: true</c> AND it carries at least one exit-gate check, so
    /// the barrier actually merges and hands work forward rather than trivially passing an empty gate. The
    /// wave immediately after it then starts from a workspace no earlier wave in a NON-delivering plan would
    /// have handed it — an incremental delivery, not the run's own baseline — and an entry preflight is how
    /// that wave states what it expects of the workspace it is actually given. A <c>delivers: true</c> wave
    /// with no exit gate never actually delivers (<see cref="Model.WaveNode.IsDeliveryPoint"/> stays false),
    /// so nothing follows IT as a delivery, and this code must stay silent there.
    /// <para>A WARNING, not an error: a wave that happens to need nothing from the delivered workspace is
    /// unguarded, not wrong, and an ERROR would fail plans that are correct-but-unguarded.</para>
    /// </summary>
    public const string PostDeliveryWaveMissingEntryPreflight = "GR2078";

    /// <summary>
    /// GR2079 (WARNING) — a wave sets <c>delivers: true</c> but carries no <c>guardrails/</c> exit gate, so
    /// it cannot deliver (design 39 §5). Reads <see cref="Model.WaveNode.Delivers"/> — the DECLARED flag —
    /// never <see cref="Model.WaveNode.IsDeliveryPoint"/>, which is false for exactly the waves this code
    /// must name: an empty exit gate trivially passes, so a gate-less <c>delivers: true</c> wave never
    /// reaches the barrier delivery it declared. Without this, an author learns that only by the wave's
    /// absence from a delivery report, never told directly, just not there.
    /// <para>A WARNING, not an error: an ERROR would fail plans that are correct-but-unguarded — the wave
    /// may legitimately gain its exit gate later, or the author may accept run-end delivery for it.</para>
    /// </summary>
    public const string DeliveringWaveMissingExitGate = "GR2079";

    // --- the cursor prompt runner (#764, SSOT §9.9) --------------------------------------------------

    /// <summary>
    /// GR2080 (WARNING) — a <c>kind: "cursor"</c> prompt-runner block runs UNGOVERNED by the per-tool
    /// controls a Claude block has (#764, SSOT §9.9). Cursor's print mode has no per-tool allowlist and cannot
    /// load the Claude worktree-containment hook; the approval flag is the block's <c>approvalMode</c> (#767 —
    /// <c>--force</c> by default, full write and shell access), and the message states what that mode grants.
    /// <c>permissionMode</c>, <c>allowedTools</c>, <c>maxTurns</c> and <c>maxOutputTokens</c> —
    /// and any <c>guardrailOverrides</c> of them — are IGNORED, and <c>maxCostUsd</c> cannot trip on it (Cursor
    /// reports no cost). The message states what IS enforced (the worktree-only git-diff write-scope check, the
    /// task-definition tamper check, the stale-verdict clear, the prompt-echo check, and exclusion from the
    /// advisory profiles) and what is NOT (writes outside the worktree: the plan folder via <c>--add-dir</c>,
    /// other worktrees, <c>git stash</c>). Fires ONCE PER cursor block, always, and names every one of those keys
    /// the block (or its <c>guardrailOverrides</c>) declares, so a Claude block copied and flipped to
    /// <c>kind: "cursor"</c> is told exactly what stopped applying.
    /// <para>A WARNING, not an error: running a cursor block is a legitimate operator choice (the #764 recovery
    /// path when Claude is quota-blocked). What must not happen is that choice being made silently.</para>
    /// </summary>
    public const string CursorRunnerUngoverned = "GR2080";

    /// <summary>
    /// GR2081 (ERROR) — a prompt-runner block's <c>approvalMode</c> (#767, SSOT §9.9) cannot be honoured: the
    /// value is not one of <c>force</c> | <c>auto-review</c> | <c>none</c> (reported by the LOADER, which keeps
    /// loading and leaves the mode unset rather than silently serving <c>force</c>), or the key sits on a block
    /// whose kind is not <c>cursor</c> (reported by the VALIDATOR — a key that does nothing where it was
    /// written is indistinguishable from one that works). Also a non-string value, and
    /// <c>guardrailOverrides.approvalMode</c> (loader): the key is block-level only.
    /// </summary>
    public const string CursorApprovalModeInvalid = "GR2081";

    /// <summary>
    /// GR2082 (ERROR) — a <c>kind: "cursor"</c> block's <c>extraArgs</c> (base or <c>guardrailOverrides</c>)
    /// carries one of Cursor's approval flags — <c>--force</c>, <c>--yolo</c> or <c>--auto-review</c> (#767,
    /// SSOT §9.9). The approval flag is owned by <c>approvalMode</c>: a copy in <c>extraArgs</c> either
    /// duplicates the mode or contradicts it, and one contradiction is fatal at launch — Cursor's CLI refuses
    /// <c>--auto-review</c> combined with <c>--force</c>/<c>--yolo</c> ("pick one"). The message names the
    /// <c>approvalMode</c> that expresses what the flag was reaching for.
    /// </summary>
    public const string CursorApprovalFlagInExtraArgs = "GR2082";

    // GR2083 is RESERVED BY NAME for issue #544 (native local-inference actions, the approved
    // docs/plans/544-local-inference-actions.charter.md) and is not yet allocated in master. #782 lands the
    // reservation here and takes GR2084–GR2086 around it. Do not allocate GR2083 for anything else.

    /// <summary>
    /// GR2084 (ERROR) — a claude GATEWAY block (#782, SSOT §9.10) is malformed, or a gateway key is where it does
    /// nothing: <c>baseUrl</c> not an absolute http/https URL, carrying userinfo or a query, or with a path ending
    /// <c>/v1</c> or <c>/v1/messages</c> (Claude Code appends <c>/v1/messages</c> itself); <c>authTokenEnv</c> not a
    /// valid environment-variable NAME (which rejects a pasted secret); a <c>backendModel</c> shorter than 4
    /// characters; a gateway <c>contextTokens</c> below 1; a gateway key on a non-<c>claude</c> block, on a claude
    /// block with no <c>baseUrl</c>, or under <c>guardrailOverrides</c>; a gateway block with no <c>model</c>; an
    /// OWNED variable (<c>ANTHROPIC_BASE_URL</c>, <c>ANTHROPIC_AUTH_TOKEN</c>, the model-alias and subagent pins,
    /// <c>CLAUDE_CODE_MAX_CONTEXT_TOKENS</c>, <c>CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC</c>,
    /// <c>CLAUDE_CONFIG_DIR</c>) in the block's <c>env</c>, compared case-insensitively; <c>MAX_THINKING_TOKENS</c> there
    /// beside a declared <c>thinking</c> (#853); or <c>--settings</c> in
    /// either spelling in the block's <c>extraArgs</c> or <c>guardrailOverrides.extraArgs</c> — on a gateway
    /// dispatch the harness owns that flag.
    /// </summary>
    public const string ClaudeGatewayBlockInvalid = "GR2084";

    /// <summary>
    /// GR2085 (WARNING) — a Claude model name would reach a claude GATEWAY block (#782 §2, #570 trap 1): a string
    /// containing <c>claude</c> anywhere (so <c>anthropic.claude-…</c> and <c>us.anthropic.claude-…</c> count) or
    /// an alias (<c>sonnet</c>, <c>opus</c>, <c>haiku</c>, <c>fable</c>, <c>opusplan</c>, <c>default</c>), compared
    /// case-insensitively after removing any <c>[1m]</c>-style suffix. Sources: the block's <c>model</c> (and
    /// <c>guardrailOverrides.model</c>), an <c>action.model</c> pin dispatched to the block, and <c>--model</c> or
    /// <c>--fallback-model</c> in its <c>extraArgs</c>. A warning, because a LiteLLM <c>model_list</c> may map the
    /// name on purpose.
    /// </summary>
    public const string ClaudeModelNameToGateway = "GR2085";

    /// <summary>
    /// GR2086 (WARNING) — <c>maxParallelism &gt; 1</c> and two or more distinct models resolve to ONE gateway
    /// (#782 §2, #570 trap 3), gateways compared after folding the loopback host spellings and a trailing
    /// <c>/</c>. A single <c>llama-server</c> holds one model, so parallel dispatches can race it; the pre-DAG
    /// backend-identity check is the halting half.
    /// </summary>
    public const string ClaudeGatewayModelsShareEndpoint = "GR2086";

    /// <summary>
    /// GR2087 (WARNING) — a <c>guardrailOverrides</c> sub-block on a NON-claude prompt runner carries a key that is not a
    /// per-prompt setting and so does nothing there (#782 review): today the claude-gateway keys <c>baseUrl</c>,
    /// <c>authTokenEnv</c>, <c>backendModel</c> and <c>contextTokens</c>. On a claude block the same keys are GR2084 (an
    /// ERROR, because they would otherwise silently fail to redirect a gateway); on any other kind the block can never be a
    /// gateway, so the finding is a warning that adds no error to a path unrelated to gateways.
    /// </summary>
    public const string GuardrailOverridesKeyIgnored = "GR2087";

    /// <summary>
    /// GR2088 (ERROR) — a prompt runner block's <c>stallTimeoutSeconds</c> is negative (#811). It bounds how long a
    /// task action's session may produce no progress; <c>0</c> disables the bound and an absent key derives it from the
    /// action timeout (SSOT §9), but a negative bound has no meaning.
    /// </summary>
    public const string StallTimeoutNegative = "GR2088";

    /// <summary>
    /// GR2089 (WARNING) — a prompt runner block's <c>guardrailOverrides</c> carries <c>stallTimeoutSeconds</c> (#811).
    /// The stall bound is block-level and bounds task actions only; the override profile serves judges, which never
    /// read it, so the key does nothing there.
    /// </summary>
    public const string StallTimeoutInGuardrailOverrides = "GR2089";

    /// <summary>
    /// GR2090 (WARNING) — a <c>writeScope</c> entry is a well-known extensionless FILE name (<c>Dockerfile</c>,
    /// <c>Makefile</c>, <c>LICENSE</c>, <c>Jenkinsfile</c>, ...) with no <c>*</c> and no trailing <c>/</c> (#838). The matcher
    /// reads an extensionless bare entry as a DIRECTORY prefix, so a write to the file itself is out of scope and the
    /// attempt fails. The fix is <c>Name*</c>. Only a closed list of known names is reported: <c>src</c> is a legitimate
    /// directory entry, and an unknown extensionless name cannot be told from one, so it is not flagged.
    /// </summary>
    public const string WriteScopeExtensionlessFile = "GR2090";

    /// <summary>
    /// GR2091 (WARNING) — a script check locates the repository from its OWN path (<c>dirname "$0"</c>,
    /// <c>__file__</c>, <c>$PSScriptRoot</c>) instead of <c>GUARDRAILS_WORKSPACE</c> or the cwd (#858). Checks run from the
    /// plan folder in the operator's checkout, so in worktree mode it can never see the task's work. Only a climb ABOVE
    /// the plan folder is reported: reading a file inside the plan folder this way is legitimate. A climb split across
    /// several statements is not detected.
    /// </summary>
    public const string CheckLocatesRepoFromItsOwnPath = "GR2091";

    /// <summary>
    /// GR2092 (ERROR) — no script check of a task fails on the base commit (#850), so the task would go green with no
    /// work done. Reported by <c>validate --fail-first</c> only, which runs the checks.
    /// </summary>
    public const string TaskHasNoFailingCheck = "GR2092";

    /// <summary>
    /// GR2093 (ERROR) — no whole-repo gate fails on the base commit (#850), so the plan would finish green with no work
    /// done. Reported by <c>validate --fail-first</c> only.
    /// </summary>
    public const string NoGateFailsOnBase = "GR2093";

    /// <summary>
    /// GR2094 (WARNING) — a check already passes on the base commit and does not say why (#850). Declare an intended
    /// pass with <c>"passesOnBase": "&lt;why&gt;"</c> in the check's <c>.json</c>. Reported by <c>validate --fail-first</c> only.
    /// </summary>
    public const string CheckPassesOnBase = "GR2094";

    /// <summary>
    /// GR2095 (ERROR) — a check declared <c>passesOnBase</c> FAILS on the base commit (#850): the declaration is wrong, or
    /// the base is already broken. Reported by <c>validate --fail-first</c> only.
    /// </summary>
    public const string DeclaredPassFailsOnBase = "GR2095";

    /// <summary>
    /// GR2096 (ERROR) — the fail-first check could not tell (#850): there is no base commit, a preflight does not pass on
    /// it, or a check that decides the answer gave no verdict (timeout, abort, command not found). It says nothing about
    /// whether the plan is good. Reported by <c>validate --fail-first</c> only.
    /// </summary>
    public const string FailFirstInconclusive = "GR2096";

    /// <summary>
    /// GR2097 (WARNING) — every script check of a task, or every whole-repo gate, is declared <c>passesOnBase</c> (#850),
    /// so none of them shows that the work was done. Right for a pure refactor. Reported by <c>validate --fail-first</c> only.
    /// </summary>
    public const string EveryCheckDeclaredPassing = "GR2097";

    /// <summary>
    /// GR2098 (ERROR) — a check's <c>passesOnBase</c> is not a reason (#850): it must be a non-empty string saying why the
    /// check is meant to pass before any work is done. <c>true</c> is not accepted.
    /// </summary>
    public const string PassesOnBaseNeedsReason = "GR2098";

    /// <summary>
    /// GR2099 (WARNING) — a task's check runs a new test of code that only a later or parallel task may change (#851), so
    /// the task cannot go green in order. The test's subject is found by file name, so this is a warning.
    /// </summary>
    public const string CheckNeedsLaterTask = "GR2099";

    // CURRENT next-free code: GR2100. GR2099 (CheckNeedsLaterTask) is the last taken code
    // above; GR2083 is RESERVED BY NAME above (#544) and GR2077 is RESERVED BY NAME below (issue #587
    // check B) — neither is free.
    // GR2072 (CheckSetPredatesSourceTree) remains the only code on this ladder that is NOT about the
    // plan — it reports the TOOL (issue #564). That is deliberate and not a precedent to widen: it
    // lives here because the codes are the greppable, test-assertable surface a reviewer already
    // reads, and a fact this important must not arrive as unstructured prose.
    // GR2059 is the last CONTIGUOUS code; GR2061 remains a reserved-by-name gap (GR2062 was TAKEN by
    // doc 19 Milestone B, #477; GR2063 by #402). GR2066 is NO LONGER a gap: plan 28 §3.7/§7's
    // Action-reachability error is implemented and ships above as OpenAiCompatActionReachable.
    // GR2068 and GR2069 were taken TOGETHER by plan 31 §4 (#553): the handoff-table path-coverage
    // check needs two codes, so that an operator who decides their tables split legitimately can
    // silence GR2069 while GR2068 keeps meaning "provably broken" forever.
    // GR2071 was taken by issue #587 check A (PromptInstructsUngrantedCommand) — ONE code, not two,
    // even though the check reports two shapes: an ungranted bare command and an ungranted segment of
    // an instructed pipeline. Both are the SAME defect (the prompt names a command the grants refuse)
    // and both have the SAME fix (grant it, or stop naming it), so the GR2068/GR2069 split — which
    // exists because an operator may legitimately want to silence one and not the other — does not
    // apply: nobody wants half of this one.
    // FOUR codes remain RESERVED BY NAME in design documents and must not be re-used:
    //   GR2061 — docs/plans/18-integration-proof-proximity.md §3.4 (the deferred seam-ledger lint, behind an evidence gate)
    //   GR2054 — docs/plans/17-model-tiering.md §13.2, RoutingNumericNonPositive, the v2 (#227 probes) code
    //   GR2070 — docs/plans/33-unproducible-requirements.md §6.3 (a guardrail requiring a named argument
    //     whose declaring member no task may widen). DESIGNED AND DECLINED: it has never fired on a real
    //     defect at any commit in this repository — see §3.4. Do not allocate without a positive control.
    //   GR2077 — issue #587 check B, UnownedRequiredChange (a plan requires a change to a file no task's
    //     writeScope owns). DESIGNED AND DECLINED IN BOTH ITS READINGS, each killed by its own measurement.
    //     What shipped instead is UnownedFailingTestAttribution, which asks the same question at the moment
    //     a gate actually goes red rather than predicting the answer before the run — so it needs no code.
    //       (a) PROSE-SIDE — "a task's action.prompt.md names a file it must change that no task owns."
    //           Swept over all 20 plan folders / 338 authored tasks / 333 prompts: 1,189 distinct
    //           (task, path) pairs, 379 covered by no writeScope in their plan. After subtracting plan
    //           citations and the two pre-writeScope plans, 244 concrete mentions remain and hand-reading
    //           them leaves ONE true positive — a task whose scope is [] BY DECLARATION ("writeScope
    //           omitted deliberately"), so the finding is correct and operationally redundant. Precision
    //           ~1/244. Its measured RECALL against the two expensive instances on record is ZERO:
    //           model-tiering-stage-2's $115.32 terminal gate required an SSOT path NO PROMPT EVER NAMED
    //           (the requirement lived in a guardrail script — GR2060's input, not this one's), and plan
    //           30's ISchedulerJournal defect named its referent only as a TYPE. The dominant false
    //           positives are structural, not incidental: the `Do NOT:` bullet whose negation sits four
    //           lines above the imperative, the "Scope boundary (harness-enforced)" exclusion list present
    //           in 284 of 333 prompts, SSOT section titles spelled exactly like repo files
    //           (guardrails.json, task.json), and member-suffixed pseudo-paths (…/CommandFactory.BuildRootCommand).
    //       (b) CONSUMER-SIDE — "the plan changes symbol X, a test pins X, no task owns that test." This is
    //           the shape of the defect that MOTIVATED the issue (plan 33 broke BreakdownSalvageAllowListTests,
    //           a tripwire no task owned) and it cannot be predicted at author time without a false-red rate
    //           that dead-ends correct work. At TYPE granularity one writeScope entry (Scheduler.cs) draws
    //           85 unowned test files. At MEMBER granularity, run against plan 33's OWN defect commit
    //           c04c3d1, it yields 40 findings — 14 even under a distinctiveness cap of 8 — and ranks the
    //           one true positive 1-of-14, lexically indistinguishable from `Enumerate`, `planIsClosed` and
    //           `filesTouched`. The only precise narrowing — a test that reflects over a closed set and
    //           asserts exhaustive equality — has a population of exactly ONE in this repository, and
    //           recognizing it needs C#-AST reasoning inside an otherwise language-agnostic harness.
    //     Consistent with prior art that reached the same verdict twice by hand and should not be
    //     re-litigated: docs/plans/19-producer-coverage.md §2.2 declines the weaker variant as "the loudest
    //     wolf this family could ship", and docs/plans/33-unproducible-requirements.md §3.2 measured the
    //     unqualified form firing 16 times across six plans with all 16 false positives.
    //     THE BAR TO REVISIT is GR2070's, and a plan that merely looks catchable does not meet it: a
    //     DEFECT, AT A COMMIT, that the static form would have caught AND that the failure-time
    //     attribution does not already name. Do not allocate without a positive control.
    // GR2051–GR2053 were ALLOCATED by Stage 3 of the model-tiering epic (NonRoutableBlockIsDefault /
    // CostlyBlockRoutingInert / PinAndTierCoexist) and are shipped constants above, not gaps: those
    // three were the rest of §13.2's block. When allocating for anything ELSE, take the code named by
    // the CURRENT next-free marker above and update it, rather than colliding with any of the four
    // reserved-by-name codes above (issue #320).
    //
    // GR10xx: next-free is GR1011 — GR1010 (WaveFolderIsNotALoadablePlan) was taken by the per-wave
    // review-marker change (#472). The GR10xx and GR20xx ladders advance independently; a doc that
    // states only one of them is half a fact, which is how the domain-knowledge skill came to claim
    // "GR1010 / GR2055" long after both were taken.
}
