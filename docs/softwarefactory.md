# SoftwareFactory onboarding

Spellbook's [#103](https://github.com/Jamula/Spellbook/issues/103) wiring uses
`mode: "shadow"` and `killSwitch: false`, with all three reusable-workflow
callers enabled. The issue-intake caller is installed separately and stays
disabled at rest; this change does not set `FACTORY_ISSUE_INTAKE_ENABLED`.
The pinned automode workflow only evaluates in read-only shadow mode; it does
not enqueue or merge pull requests. The default-branch
coverage collector reads the exact-head `spellbook-coverage` artifact from a
successful same-repository `Build Spellbook` pull-request run. It verifies the
`Test coverage` job's measurement and upload steps, artifact head and upload
time, and matching default-branch measurement definitions, then reports
well-formed Cobertura counts as diagnostics for one component (`spellbook`).
Missing, failed, fork, or stale evidence is not fabricated;
malformed reports are omitted with a diagnostic. Leading XML comments are
scanned without backtracking. The collector is checked out from the trusted
default branch, not the proposed PR, and has only read permissions. The proposed PR separately
runs its collector tests. The first rollout PR can report unverified coverage
until this collector is present on `main`. This does not bypass review,
checks, native queue protections, or a Stage 2 owner gate.
These counts are **PR-produced diagnostics only**: the .NET tests execute
PR-controlled code in a writable checkout, so an independent trusted
measurement boundary is not established. The callers retain empty eligibility
evidence rather than presenting these diagnostics as verified coverage.
The native 97/90 gate remains enforced separately; shadow eligibility stays
unverified until an independent trusted measurement is available.
GitHub retains same-named artifacts across reruns; only an artifact created
during the latest successful `Test coverage` upload step is eligible. PR-controlled
Node boundary tests run after that upload and cannot poison its measurement.
The .NET tests use a separate checkout for their subsequent verifier and
gate; it is still writable by the same runner user and is not an independent
security boundary. These counts are diagnostic-only.
GitHub runner-managed `GITHUB_PATH` and `GITHUB_ENV` cannot be redirected
through step-level environment entries; PR-controlled tests may affect later
steps in the same job. No environment-isolation guarantee is claimed.
The workflow completion must identify the same main-base PR; ambiguous attempt
timestamps are rejected for that PR only. A PR changing measurement definitions
or adding build imports is unverified until those definitions are on trusted
`main`. PR-local evidence failures are logged without discarding peer evidence.

The organization [profile](https://github.com/Jamula/.github/blob/main/profile/README.md)
puts people in control of agent actions, makes decisions traceable through
issues/PRs/tests, favors provider choice and low cost, and excludes personal
information and credentials from public reports. The [open organization
guidelines](https://github.com/Jamula/.github/pull/2) are documentation, not
proof of live organization settings; repository-specific protections below
remain authoritative. No live organization Copilot instruction setting is
inferred from either source.

The reusable automode and telemetry workflows consume default-branch policy and
repository metadata under read-only `GITHUB_TOKEN` permissions. A policy at
`mode: "disabled"` or with `killSwitch: true`, or the shared
`vars.FACTORY_KILL_SWITCH=true`, disables factory evaluation across those
reusable workflows. Each caller's `enabled` input stops only that caller; it
does not stop peer callers. The pinned implementations still validate policy
and emit an explicitly disabled receipt when disabled, so rollback should be
verified by receipt status rather than treating every disabled workflow as
unstarted. The caller's `validate-policy` job executes the proposed tree's
Node wiring test, but its token remains read-only. Other workflows are
outside this guarantee: for example, `build.yml` executes pull-request tests
with `code-quality: write`.

The automode caller also reevaluates read-only shadow receipts after
`Build Spellbook` and `CodeQL` workflow runs on `main`, and after same-repository
exact-head coverage refresh. PR refresh uses a dedicated feature completion
observer for successful Build and CodeQL runs, including reruns. It calls the
pinned evaluator and ignores only its own pending main observer when all other
main checks succeeded; it never ignores required checks or candidate failures.
Immediately before evaluation it refreshes main's rollup and check inventory,
so a rerun that changes health without a new main commit is reflected in the
receipt.
Main and feature completion observers share the default-ref group; each
observer ignores only its own pending check, while all other main checks must
succeed. A separate main-push workflow emits `validate-policy` independently,
so a displaced pending observer cannot suppress that required check. `validate-policy`
remains unconditional so excluded observer events cannot poison main health.
Its read-only evaluator still
requires current main health and every configured exact-head gate, so stale or
failed upstream completions cannot bypass validation.
All completion events for the same main ref share one concurrency group, so
rejected validation cannot overlap and poison an admitted refresh with pending
observer evidence. Admitted completions and manual workflow dispatches queue
rather than cancel another refresh already in progress. Main push runs,
including reruns, use the same non-cancelling behavior; only replaceable pull
request and merge-group validations cancel in progress. This gives the initial
push-time receipt a later exact-head health check after required work finishes.
Because GitHub retains only one pending run per concurrency group, the final
queued completion always evaluates current main instead of losing the only
refresh behind a later stale event. It does not enable live dispatch or merge
behavior.
If coverage collection fails after successful policy validation, evaluation
still runs with empty coverage evidence so a disabled policy can emit its
rollback receipt. The collection failure remains visible.

The synthetic shadow replay is pinned separately, does not consume the
consumer policy, and does not observe the automode/telemetry stop inputs or
`FACTORY_KILL_SWITCH`. It runs the pinned factory's synthetic tests with
read-only contents access; stopping it requires disabling the replay workflow.

The automode, Live Board, and telemetry callers and their `factory_ref` inputs
must use the same reviewed 40-hex SoftwareFactory commit. Dependabot checks
GitHub Actions weekly; review and update all matching pins together. The
issue-intake caller is pinned separately to
`e8f4f8199344403b22ccec22cb370251a2225f20`, the reviewed commit that contains
`reusable-issue-intake.yml`. That workflow is absent from the shared caller pin
`19b0e24f80fc2231bb6ee17b09e268c455a8d41d`, so this install does not upgrade the
other pins. Its job runs only when `vars.FACTORY_ISSUE_INTAKE_ENABLED` is
`true` and `vars.FACTORY_KILL_SWITCH` is not `true`. It copies no evaluator and
does not dispatch, merge, or record a Stage 2 go. On pull requests the local
wiring test validates the proposed merge tree's policy using that pinned factory
validator.
The reusable workflows themselves read the policy from the default branch, so
their green PR runs do not prove that the proposed policy has been loaded by
those workflows.

The Blazor project uses runtime and `WebAssembly`/ILLink workload pack patch
`10.0.15`, the servicing version bundled with the pinned .NET SDK
`10.0.404`. This prevents a preinstalled newer host runtime from changing
implicit package references during locked restore without disabling runtime
servicing updates by default.

The Live Board caller deploys only a verified bundle from `main`; enabling it
does not itself establish a working GitHub Pages site. The owner opted in to
local learning receipts. The pinned telemetry implementation stores sanitized
artifacts in this repository's Actions storage. At this revision,
`share_with_software_factory: true` selects the opted-in local learning-receipt
format, including consent binding, provenance, and an execution receipt;
despite the input's name, the pinned workflow never exports externally and
always reports `learning_loop_shared: false`. The policy's
`shareSanitizedMetadataWithFactory: false` retains the separate explicit
external-sharing intent. No schedules, cross-repository transport, or external
telemetry destinations are added.

## Billing evidence and activation gates

On 2026-12-05, GitHub's organization billing page and budget API confirmed
organization-scoped hard-stop budgets of $0 for all AI-credit SKUs and Sandbox.
Both budgets are marked "Usage blocked"; the AI-credit budget already showed
$5.07 used against $0, so that amount is not erased by the new limit. Existing
organization budgets also set Actions, Codespaces, Packages, and Git LFS to $0
with hard stops.

These are shared organization limits, not Spellbook-specific quotas. No
repository-scoped budgets or isolated billing account were verified, and the
organization's current-month billing report still shows net charges for
Advanced Security licenses and Code Quality. The account had also exhausted
its $18 included compute usage and reported billed Sandbox usage before the
Sandbox limit was added. These controls therefore do not prove a universal
$0-spend guarantee, cover another payer, or establish that all usage is
attributable to Spellbook. Repository billing reports attribute some product
SKUs to Spellbook, but Sandbox remains visible only at organization scope.
Accordingly, the policy keeps its account-isolation and quota-verification
claims false and has no quota evidence reference; its existing attribution
field is not proof that every SKU is attributable to this repository.
Budget changes apply prospectively; they do not reverse charges already
incurred. See [GitHub's budget behavior documentation](https://docs.github.com/en/billing/concepts/budgets-and-alerts)
and [cloud sandbox billing](https://docs.github.com/en/billing/concepts/product-billing/cloud-and-local-sandboxes).

Do not treat the organization hard stops as authorization to activate the
factory. Verify payer scope, remaining included capacity, applicable metered
SKUs, and repository attribution before claiming zero incremental spend.

## Current governance evidence

The current `Default-Branch-Ruleset` (`26750893`) was read on 2026-12-21. It
is active and now contains a native squash Merge Queue (`ALLGREEN`, 60-minute
check timeout). It requires strict up-to-date status checks for `build`,
`Test coverage`, `webkit-smoke`, `ios-safari-compat`, `release-readiness`,
`validate-policy`, and `CodeQL`; it also requires resolved review threads and
stale-review dismissal. Its live `required_approving_review_count` is **0**,
and `require_last_push_approval` is **false**; the Spellbook policy still
requires formal independent exact-head approval. The ruleset therefore does
not prove a native formal independent-review gate. Older issue comments
reporting no Merge Queue or one approval are stale; no setting was changed by
this readiness work. Verify the current rules before relying on them, and do
not bypass missing independent approval or current checks.

Spellbook [#103](https://github.com/Jamula/Spellbook/issues/103) is closed.
[PR #159](https://github.com/Jamula/Spellbook/pull/159) is merged (merge commit
`d7d9145590adaae51d48e4528b6a15a56ad1ef66`); do not recreate it. The shadow
refresh merged there does not itself establish Stage 2 authorization.
[Jamula/SoftwareFactory#11](https://github.com/Jamula/SoftwareFactory/issues/11)
remains the external acceptance issue; no live dispatch, deployment, approval,
ruleset, credential, billing, or Merge Queue mutation is authorized here.
Verify separate Spellbook-scoped owner approval, attributable $0/included
capacity, independent exact-head approval, and a bounded non-overlapping pilot
before any activation. An owner "go" and separate learning consent were
recorded for earlier onboarding; they are not evidence of current protections
or billing controls.

To run the wiring checks locally, point `SOFTWAREFACTORY_DIR` at a checkout of
the pinned factory revision and run
`node --test tests/softwarefactory-wiring.test.mjs`. Without that checkout the
local configuration checks run, but the upstream parser and exact-pinned
caller stop checks are skipped. With the pinned checkout, the suite executes
the reusable callers' embedded Node evaluators with mocked repository
metadata. It verifies disabled receipts for each caller stop, policy-wide
disablement, and `FACTORY_KILL_SWITCH`, including no live mutation or external
export. It also executes enabled peer callers under a shared disabled policy
and compares their receipts with the enabled baseline after each caller-only
stop. The suite also materializes file-based
variants for `mode: "disabled"`, a true policy `killSwitch`, an active
configuration, and each reusable caller's `enabled` input disabled
independently, then runs the full wiring suite against each variant. Every run
selects its configuration from those files, so the same checks validate
production and stop paths without a scenario-only override.
Run `node --test tests/softwarefactory-coverage.test.mjs` for mocked exact-head
artifact selection, ZIP integrity, and Cobertura parsing without GitHub access.
