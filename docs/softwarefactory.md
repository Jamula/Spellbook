# SoftwareFactory onboarding

Spellbook's [#103](https://github.com/Jamula/Spellbook/issues/103) wiring is
disabled at rest: the policy has `mode: "disabled"` and `killSwitch: true`, and
the three reusable-workflow callers pass `enabled: false`. Telemetry and
learning sharing are off. The pinned automode workflow only evaluates in
read-only shadow mode; it does not enqueue or merge pull requests. The caller
does not yet supply the exact-head coverage evidence needed for eligible
shadow decisions.

The callers and their `factory_ref` inputs must use the same reviewed 40-hex
SoftwareFactory commit. Dependabot checks GitHub Actions weekly; review and
update all matching pins together. On pull requests the local wiring test
validates the proposed merge tree's policy using that pinned factory validator.
The reusable workflows themselves read the policy from the default branch, so
their green PR runs do not prove that the proposed policy has been loaded by
those workflows.

The Live Board caller deploys only a verified bundle from `main`, and only
after the caller and policy are explicitly enabled. While disabled, it produces
a status receipt rather than a board; no GitHub Pages site is implied. The KPI
workflow likewise produces a disabled status receipt. The pinned telemetry
implementation stores sanitized artifacts in this repository's Actions storage;
it does not export them to SoftwareFactory, even with future sharing consent.
No schedules are added.

## Billing assumption and activation gates

The policy's quota and zero-overage fields record the owner's requested
onboarding assumptions: an owner-managed $0 incremental-spend hard stop and
per-repository quota verification. These are not independently verified by the
repository or this wiring. The billed account is shared, not isolated. Confirm
the actual account controls, included quota, usage and $0 incremental spend
before activation; a policy flag or status receipt is not billing evidence.

Do not activate from this wiring alone. First verify GitHub Pages and the active
ruleset, all six exact-head checks, independent approval with stale-review
dismissal, resolved threads and native squash Merge Queue enforcement. The
legacy auto-merge workflow remains until the replacement protections are
verified. A separate owner "go" and separate telemetry-sharing consent are
required before changing the disabled caller or policy. Recheck production
deployment safety and select a bounded, non-overlapping pilot before any merge.

To run the wiring checks locally, point `SOFTWAREFACTORY_DIR` at a checkout of
the pinned factory revision and run
`node --test tests/softwarefactory-wiring.test.mjs`. Without that checkout the
local configuration checks run, but the upstream parser check is skipped.
