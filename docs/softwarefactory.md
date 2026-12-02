# SoftwareFactory onboarding

Spellbook's [#103](https://github.com/Jamula/Spellbook/issues/103) wiring uses
`mode: "shadow"` and `killSwitch: false`, with all three reusable-workflow
callers enabled. The pinned automode workflow only evaluates in read-only
shadow mode; it does not enqueue or merge pull requests. The caller does not
yet supply the exact-head coverage evidence needed for eligible shadow
decisions.

The callers and their `factory_ref` inputs must use the same reviewed 40-hex
SoftwareFactory commit. Dependabot checks GitHub Actions weekly; review and
update all matching pins together. On pull requests the local wiring test
validates the proposed merge tree's policy using that pinned factory validator.
The reusable workflows themselves read the policy from the default branch, so
their green PR runs do not prove that the proposed policy has been loaded by
those workflows.

The Live Board caller deploys only a verified bundle from `main`; enabling it
does not itself establish a working GitHub Pages site. The owner opted in to
learning receipts. The pinned telemetry implementation stores sanitized
artifacts in this repository's Actions storage; it does not export them to
SoftwareFactory. No schedules are added.

## Billing assumption and activation gates

The policy's quota and zero-overage fields record the owner's requested
onboarding assumptions: an owner-managed $0 incremental-spend hard stop and
per-repository quota verification. These are not independently verified by the
repository or this wiring. The billed account is shared, not isolated. Confirm
the actual account controls, included quota, usage and $0 incremental spend
before activation; a policy flag or status receipt is not billing evidence.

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
local configuration checks run, but the upstream parser check is skipped.
