# SoftwareFactory onboarding

Spellbook's [#103](https://github.com/Jamula/Spellbook/issues/103) wiring uses
`mode: "shadow"` and `killSwitch: false`, with all three reusable-workflow
callers enabled. The pinned automode workflow only evaluates in read-only
shadow mode; it does not enqueue or merge pull requests. The caller does not
yet supply the exact-head coverage evidence needed for eligible shadow
decisions.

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
`Build Spellbook` and `CodeQL` workflow runs. Its read-only evaluator still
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

The synthetic shadow replay is pinned separately, does not consume the
consumer policy, and does not observe the automode/telemetry stop inputs or
`FACTORY_KILL_SWITCH`. It runs the pinned factory's synthetic tests with
read-only contents access; stopping it requires disabling the replay workflow.

The callers and their `factory_ref` inputs must use the same reviewed 40-hex
SoftwareFactory commit. Dependabot checks GitHub Actions weekly; review and
update all matching pins together. On pull requests the local wiring test
validates the proposed merge tree's policy using that pinned factory validator.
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

Do not merge the activation change until GitHub Pages and the active ruleset
are verified, including all six application/security checks plus
`validate-policy`, independent approval with stale-review dismissal, and
resolved threads. Verify native squash Merge Queue support and its required
checks before enabling it. An owner "go" and separate learning consent were
given for this activation; they are not evidence of working protections or
billing controls. Recheck production deployment safety and select a bounded,
non-overlapping pilot before any merge.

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
