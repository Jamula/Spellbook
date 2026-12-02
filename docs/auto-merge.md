# Default pull request auto-merge

Pull requests are not automatically enrolled in auto-merge. Keep a PR as a
draft while it needs more work. Only enroll a PR after verifying independent
approval of its exact head, resolved threads, and all required current checks.
Do not use an administrator bypass.

When those conditions and the actual ruleset enforcement are verified, a PR
may be enrolled with:

```sh
gh pr merge NUMBER --repo Jamula/Spellbook --auto --squash
```

Repository settings must allow auto-merge and squash merging. Verify that the
default-branch ruleset requires one approval, stale-review dismissal, resolved
threads, and all seven checks listed in the SoftwareFactory policy. Verify
merge queue support and required checks before relying on a queue.

CI, coverage uploads, previews, and deployment retain their existing behavior.
No paid services or additional credentials are needed.
