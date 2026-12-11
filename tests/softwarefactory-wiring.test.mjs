import assert from 'node:assert/strict';
import {execFileSync, spawnSync} from 'node:child_process';
import {
  copyFileSync,
  mkdirSync,
  mkdtempSync,
  readFileSync,
  rmSync,
  writeFileSync
} from 'node:fs';
import {dirname, join} from 'node:path';
import {test} from 'node:test';
import {fileURLToPath, pathToFileURL} from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const wiringRoot = process.env.SOFTWAREFACTORY_WIRING_ROOT ?? root;
const read = path => readFileSync(join(wiringRoot, path), 'utf8').replace(/\r\n/g, '\n');
const policyJson = read('.github/softwarefactory-policy.json');
const policy = JSON.parse(policyJson);
const workflowPaths = {
  'reusable-automode-enqueue.yml': '.github/workflows/softwarefactory-automode.yml',
  'reusable-board-pages.yml': '.github/workflows/softwarefactory-live-board.yml',
  'reusable-kpi-telemetry.yml': '.github/workflows/softwarefactory-kpi-telemetry.yml'
};
const shadowReplayPath = '.github/workflows/softwarefactory-shadow-replay.yml';

const workflowJobs = text => {
  const jobsText = text.split(/^jobs:\s*\n/m)[1];
  assert.ok(jobsText, 'Missing jobs section');
  const starts = [...jobsText.matchAll(/^  ([\w-]+):[ \t]*(?:#.*)?$/gm)];
  return starts.map((start, index) => {
    const body = jobsText.slice(
      start.index + start[0].length,
      starts[index + 1]?.index ?? jobsText.length
    );
    return {
      id: start[1],
      name: body.match(/^    name:\s*(.+?)\s*$/m)?.[1] ?? start[1],
      body
    };
  });
};

const workflowSteps = job => {
  const starts = [...job.body.matchAll(/^      -(?:\s+.*)?$/gm)];
  return starts.map((start, index) => ({
    name: job.body.slice(start.index, start.index + start[0].length)
      .match(/^      - name:\s*(.+?)\s*$/)?.[1] ?? null,
    body: job.body.slice(
      start.index,
      starts[index + 1]?.index ?? job.body.length
    )
  }));
};

const isCheckoutStep = step =>
  /^[ \t]*(?:-[ \t]+)?uses:[ \t]*(?:actions\/checkout@[^\s"'#]+|["']actions\/checkout@[^"'\s]+["'])[ \t]*(?:#.*)?$/m.test(step);

const usesReference = (body, indent) => {
  const match = body.match(
    new RegExp(`^ {${indent}}uses:\\s*(?:["']([^"'#]+)["']|([^\\s#]+))\\s*(?:#.*)?$`, 'm')
  );
  return match?.[1] ?? match?.[2] ?? null;
};

const indentedBlock = (body, key, indent) => {
  const lines = body.split('\n');
  const keyPattern = new RegExp(`^ {${indent}}${key}:\\s*(?:#.*)?$`);
  const start = lines.findIndex(line => keyPattern.test(line));
  if (start < 0) return null;
  let end = start + 1;
  while (end < lines.length) {
    const line = lines[end];
    if (line.trim() === '' || line.search(/\S/) > indent) {
      end += 1;
      continue;
    }
    break;
  }
  return lines.slice(start + 1, end).join('\n');
};

const assertCheckoutCredentialsDisabled = (step, path) => {
  if (!isCheckoutStep(step.body)) return false;
  const withBlock = indentedBlock(step.body, 'with', 8);
  assert.ok(
    withBlock,
    `${path} checkout step "${step.name ?? 'unnamed'}" must define with inputs`
  );
  const persistCredentials = withBlock.match(
    /^          persist-credentials:\s*(true|false)\s*(?:#.*)?$/m
  )?.[1];
  assert.equal(
    persistCredentials,
    'false',
    `${path} checkout step "${step.name ?? 'unnamed'}" must disable with.persist-credentials`
  );
  return true;
};

const jobWithValue = (job, key) => {
  const withBlock = indentedBlock(job.body, 'with', 4);
  assert.ok(withBlock, `Reusable workflow job "${job.id}" must define with inputs`);
  return withBlock.match(
    new RegExp(`^ {6}${key}:\\s*(?:["']([^"']+)["']|([^\\s#]+))\\s*(?:#.*)?$`, 'm')
  )?.slice(1).find(Boolean) ?? null;
};

const jobNeeds = job => {
  const match = job.body.match(/^    needs:\s*(.+?)\s*$/m)?.[1];
  if (!match) return [];
  if (match.startsWith('[') && match.endsWith(']')) {
    return match.slice(1, -1).split(',').map(value =>
      value.trim().replace(/^['"]|['"]$/g, '')
    ).filter(Boolean);
  }
  return [match.replace(/^['"]|['"]$/g, '')];
};

const reusableCallerJob = (text, workflow) => {
  const matches = workflowJobs(text).filter(job =>
    usesReference(job.body, 4)?.includes(
      `Jamula/SoftwareFactory/.github/workflows/${workflow}@`
    )
  );
  assert.equal(matches.length, 1, `${workflow} must be called by exactly one job`);
  return matches[0];
};

const callerEnablement = (text, workflow) => {
  const value = jobWithValue(reusableCallerJob(text, workflow), 'enabled');
  assert.ok(['true', 'false'].includes(value), `${workflow} enabled input must be boolean`);
  return value === 'true';
};

const configuration = {
  policyActive: policy.mode !== 'disabled' && !policy.killSwitch,
  callers: Object.fromEntries(
    Object.entries(workflowPaths).map(([workflow, path]) => [
      workflow,
      callerEnablement(read(path), workflow)
    ])
  )
};
configuration.active = configuration.policyActive &&
  Object.values(configuration.callers).every(enabled => enabled);

const stepRun = step => {
  const inline = step.body.match(/^        run:[ \t]+(?![|>])(.+?)[ \t]*$/m)?.[1];
  if (inline) {
    const quoted = inline.match(/^(['"])(.*)\1$/);
    return quoted?.[2] ?? inline;
  }

  const block = step.body.match(
    /^        run:[ \t]+[|>][^\n]*\n((?:          .*(?:\n|$))*)/m
  )?.[1];
  assert.ok(block, `Step "${step.name}" must define a run command`);
  return block.split('\n').map(line => line.slice(10)).join('\n');
};

const assertBlockingShellBehavior = (run, label, shell = null) => {
  if (shell !== null) {
    const builtIn = /^(?:bash|sh)$/.test(shell);
    const failFastOption =
      /(?:^|\s)-[A-Za-z]*e[A-Za-z]*(?:\s|$)/.test(shell) ||
      /(?:^|\s)--errexit(?:\s|$)/.test(shell) ||
      /(?:^|\s)-o\s+errexit(?:\s|$)/.test(shell);
    assert.ok(
      builtIn || failFastOption,
      `${label} shell must enable fail-fast behavior`
    );
  }
  assert.doesNotMatch(
    run,
    /(?:^|[;&|])[ \t]*set\s+\+e\b/m,
    `${label} cannot disable shell error propagation`
  );
  assert.doesNotMatch(
    run,
    /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*exit\s+0\b/m,
    `${label} cannot convert a failed command into success`
  );
  assert.doesNotMatch(
    run,
    /\|\|\s*(?:true|:)(?=[ \t;|&)}]|$)/,
    `${label} cannot ignore command failures`
  );
  assert.doesNotMatch(
    run,
    /\btrap\b[^\n]*(?:^|[;&|])[ \t]*exit\s+0\b/,
    `${label} cannot override exit status with a trap`
  );
  assert.doesNotMatch(
    run,
    /\btrap[ \t]+['"][^'"]*\bexit\s+0\b[^'"]*['"][ \t]+(?:EXIT|ERR)\b/,
    `${label} cannot override exit status with a trap`
  );
};

const assertWebKitStatusPropagation = (run, label) => {
  const statusAssignments = [...run.matchAll(
    /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*status\s*=\s*([^;&|}\n]+?)[ \t]*(?=[;&|}\n]|$)/gm
  )]
    .map(match => match[1]);
  assert.deepEqual(statusAssignments, ['$?'], `${label} must capture status exactly once`);
  assert.match(
    run,
    /^node\s+--test\s+['"]?tests\/browser\/webkit-smoke\.test\.mjs['"]?[^\n]*\n[ \t]*status\s*=\s*\$\?\s*$/m,
    `${label} must capture the smoke status immediately`
  );
  const exits = [...run.matchAll(
    /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*exit[ \t]+([^;&|}\n]+?)[ \t]*(?=[;&|}\n]|$)/gm
  )]
    .map(match => match[1]);
  assert.deepEqual(exits, ['"$status"'], `${label} must have only the final captured-status exit`);
  assert.equal(
    run.trimEnd().split('\n').at(-1).trim(),
    'exit "$status"',
    `${label} must propagate the captured status at the end`
  );
};

const assertNoWritePermissions = (workflow, path) => {
  assert.doesNotMatch(
    workflow,
    /^[ \t]*permissions:[ \t]*(?:write-all|["']write-all["'])[ \t]*(?:#.*)?$/m,
    `${path} must not grant write-all permissions`
  );
  for (const match of workflow.matchAll(
    /^[ \t]*permissions:[ \t]*\{([^}\n]*)\}[ \t]*(?:#.*)?$/gm
  )) {
    assert.doesNotMatch(
      match[1],
      /(?:^|,)[ \t]*[\w-]+[ \t]*:[ \t]*(?:write|["']write["'])(?=[ \t]*(?:,|$))/,
      `${path} must not grant a flow-style write permission`
    );
  }
  assert.doesNotMatch(
    workflow,
    /^[ \t]+[\w-]+:[ \t]*(?:write|["']write["'])[ \t]*(?:#.*)?$/m,
    `${path} must not grant a write permission`
  );
};

const scalarValue = (body, key, indent) => {
  const match = body.match(
    new RegExp(`^ {${indent}}${key}:[ \\t]*(?:"([^"]*)"|'([^']*)'|([^\\n#]*\\S))[ \\t]*(?:#.*)?$`, 'm')
  );
  return match?.[1] ?? match?.[2] ?? match?.[3]?.trim() ?? null;
};

const effectiveStepShell = (workflow, job, step) => {
  const stepShell = scalarValue(step.body, 'shell', 8);
  if (stepShell !== null) return stepShell;
  const jobDefaults = indentedBlock(job.body, 'defaults', 4);
  const jobRun = jobDefaults === null ? null : indentedBlock(jobDefaults, 'run', 6);
  const jobShell = jobRun === null ? null : scalarValue(jobRun, 'shell', 8);
  if (jobShell !== null) return jobShell;
  const workflowDefaults = indentedBlock(workflow, 'defaults', 0);
  const workflowRun = workflowDefaults === null ? null : indentedBlock(workflowDefaults, 'run', 2);
  return workflowRun === null ? null : scalarValue(workflowRun, 'shell', 4);
};

test('checkout detection handles named and unnamed steps', () => {
  assert.equal(isCheckoutStep('- uses: actions/checkout@0123456789abcdef'), true);
  assert.equal(isCheckoutStep("- uses: 'actions/checkout@0123456789abcdef'"), true);
  assert.equal(isCheckoutStep('- uses: "actions/checkout@0123456789abcdef"'), true);
  assert.equal(
    isCheckoutStep('- name: Check out source\n        uses: actions/checkout@0123456789abcdef'),
    true
  );
  assert.equal(
    isCheckoutStep("- name: Check out source\n        uses: 'actions/checkout@0123456789abcdef'"),
    true
  );
  assert.equal(
    isCheckoutStep('- name: Check out source\n        uses: "actions/checkout@0123456789abcdef"'),
    true
  );
  assert.equal(isCheckoutStep("- uses: 'actions/setup-node@0123456789abcdef'"), false);
});

test('workflow parsing feeds unnamed checkout steps to the credential guard', () => {
  const job = {
    id: 'validate',
    body: `    steps:
      - uses: actions/checkout@0123456789abcdef
        with:
          persist-credentials: false
`
  };
  const steps = workflowSteps(job);
  assert.equal(steps.length, 1);
  assert.equal(steps[0].name, null);
  assert.equal(assertCheckoutCredentialsDisabled(steps[0], 'fixture.yml'), true);

  const unsafeJob = {...job, body: job.body.replace('persist-credentials: false', 'persist-credentials: true')};
  assert.throws(
    () => assertCheckoutCredentialsDisabled(workflowSteps(unsafeJob)[0], 'fixture.yml'),
    /must disable with\.persist-credentials/
  );
});

test('job headers with inline comments remain subject to checkout safety', () => {
  const workflow = `jobs:
  validate-policy: # proposed tree
    steps:
      - uses: actions/checkout@0123456789abcdef
        with:
          persist-credentials: true
`;
  const [job] = workflowJobs(workflow);
  assert.equal(job.id, 'validate-policy');
  assert.throws(
    () => assertCheckoutCredentialsDisabled(workflowSteps(job)[0], 'fixture.yml'),
    /must disable with\.persist-credentials/
  );
});

test('read-only permission guard rejects quoted job-level writes', () => {
  assert.doesNotThrow(() => assertNoWritePermissions('permissions:\n  contents: read\n', 'fixture.yml'));
  assert.throws(
    () => assertNoWritePermissions('jobs:\n  validate:\n    permissions:\n      contents: "write"\n', 'fixture.yml'),
    /must not grant a write permission/
  );
  for (const fixture of [
    'permissions: write-all\n',
    'permissions: "write-all"\n',
    'permissions: {contents: write}\n',
    'permissions: {contents: "write", pull-requests: read}\n'
  ]) {
    assert.throws(
      () => assertNoWritePermissions(fixture, 'fixture.yml'),
      /must not grant/
    );
  }
});

test('blocking shell assertions reject commands that mask failures', () => {
  const requiredCommand = 'node --test tests/media-video.test.mjs';
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand}\nset +e\nexit 0`, 'fixture step'),
    /disable shell error propagation/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand} || true`, 'fixture step'),
    /ignore command failures/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`echo setup; set +e\n${requiredCommand}\necho done`, 'fixture step'),
    /disable shell error propagation/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand}; exit 0\necho done`, 'fixture step'),
    /convert a failed command into success/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand} || true; echo done`, 'fixture step'),
    /ignore command failures/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`{ ${requiredCommand}; } || :`, 'fixture step'),
    /ignore command failures/
  );
  assert.throws(
    () => assertBlockingShellBehavior(
      `if ! ${requiredCommand}; then exit 0; fi`,
      'fixture step'
    ),
    /convert a failed command into success/
  );
  assert.throws(
    () => assertBlockingShellBehavior(
      `trap 'exit 0' EXIT\n${requiredCommand}`,
      'fixture step'
    ),
    /override exit status with a trap/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand}\necho done`, 'fixture step', 'bash {0}'),
    /shell must enable fail-fast behavior/
  );
  assert.doesNotThrow(
    () => assertBlockingShellBehavior(`${requiredCommand}\necho done`, 'fixture step', 'bash -e {0}')
  );
  for (const shell of ['bash', 'sh', 'bash -eo pipefail {0}', 'bash -ex {0}', 'bash --norc -e {0}']) {
    assert.doesNotThrow(
      () => assertBlockingShellBehavior(`${requiredCommand}\necho done`, 'fixture step', shell)
    );
  }

  const webKitRun = `python3 -m http.server 4173 &
node --test tests/browser/webkit-smoke.test.mjs
status=$?
exit "$status"`;
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace('exit "$status"', '  exit 0\nexit "$status"'),
      'WebKit fixture step'
    ),
    /only the final captured-status exit/
  );
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace('status=$?', '  status=0'),
      'WebKit fixture step'
    ),
    /capture status exactly once/
  );
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace('exit "$status"', '[ "$status" -ne 0 ] && exit 0\nexit "$status"'),
      'WebKit fixture step'
    ),
    /only the final captured-status exit/
  );
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace('exit "$status"', 'if [ "$status" -ne 0 ]; then exit 0; fi\nexit "$status"'),
      'WebKit fixture step'
    ),
    /only the final captured-status exit/
  );
});

test('effective shell extraction preserves full step, job, and workflow scalars', () => {
  const workflowShell = `name: fixture
defaults:
  run:
    shell: bash -e {0}
jobs:
  build:
    steps:
      - name: Build
        run: dotnet build
`;
  const workflowJob = workflowJobs(workflowShell)[0];
  const workflowStep = workflowSteps(workflowJob)[0];
  const inheritedWorkflowShell = effectiveStepShell(workflowShell, workflowJob, workflowStep);
  assert.equal(inheritedWorkflowShell, 'bash -e {0}');
  assert.doesNotThrow(() => assertBlockingShellBehavior('dotnet build', 'workflow shell', inheritedWorkflowShell));

  const jobShell = `jobs:
  build:
    defaults:
      run:
        shell: "bash -eo pipefail {0}"
    steps:
      - name: Build
        run: dotnet build
`;
  const [jobWithShell] = workflowJobs(jobShell);
  const jobStep = workflowSteps(jobWithShell)[0];
  assert.equal(
    effectiveStepShell(jobShell, jobWithShell, jobStep),
    'bash -eo pipefail {0}'
  );

  const stepShell = `jobs:
  build:
    steps:
      - name: Build
        shell: bash -ex {0}
        run: dotnet build
`;
  const [jobWithStepShell] = workflowJobs(stepShell);
  const overriddenStep = workflowSteps(jobWithStepShell)[0];
  assert.equal(
    effectiveStepShell(stepShell, jobWithStepShell, overriddenStep),
    'bash -ex {0}'
  );
});

test('consumer policy keeps the requested safeguards for the selected configuration', () => {
  assert.equal(policy.repository, 'Jamula/Spellbook');
  assert.equal(policy.repositoryId, 1448979947);
  assert.ok(['shadow', 'disabled'].includes(policy.mode), `Unexpected policy mode: ${policy.mode}`);
  assert.equal(typeof policy.killSwitch, 'boolean');
  assert.equal(configuration.policyActive, policy.mode !== 'disabled' && !policy.killSwitch);
  assert.equal(policy.requireFormalApproval, true);
  assert.equal(policy.maxActive, 2);
  assert.deepEqual(policy.coverage, {line: 97, branch: 90});
  assert.deepEqual(policy.checks, [
    {name: 'build', appId: 15368},
    {name: 'Test coverage', appId: 15368},
    {name: 'webkit-smoke', appId: 15368},
    {name: 'ios-safari-compat', appId: 15368},
    {name: 'release-readiness', appId: 15368},
    {name: 'CodeQL', appId: 57789},
    {name: 'validate-policy', appId: 15368}
  ]);
  assert.deepEqual(policy.telemetry, {enabled: true, shareSanitizedMetadataWithFactory: false});
  assert.equal(policy.telemetryLearning.enabled, true);
  assert.deepEqual(policy.billingAttribution, {
    usageAttributedToRepository: true,
    billedAccountIsolated: false,
    perRepoQuotaVerified: false,
    zeroOverageHardStopVerified: false,
    quotaEvidenceRef: null
  });
  for (const path of ['.github/workflows', '.github/softwarefactory-policy.json', 'docs/softwarefactory.md']) {
    assert.ok(policy.protectedPaths.includes(path), `Missing protected path: ${path}`);
  }
});

test('all factory callers use one immutable matching pin and valid independent enablement', () => {
  const pins = [];
  for (const [workflow, path] of Object.entries(workflowPaths)) {
    const text = read(path);
    const job = reusableCallerJob(text, workflow);
    const use = usesReference(job.body, 4)?.match(
      new RegExp(`^Jamula/SoftwareFactory/\\.github/workflows/${workflow.replace('.', '\\.')}@([0-9a-f]{40})$`)
    );
    const ref = jobWithValue(job, 'factory_ref');
    assert.ok(use && ref, `${path} must pin the reusable workflow and factory_ref`);
    assert.equal(use[1], ref, `${path} has mismatched factory pins`);
    assert.equal(
      callerEnablement(text, workflow),
      configuration.callers[workflow],
      `${path} has inconsistent enablement`
    );
    pins.push(use[1]);
  }
  assert.equal(new Set(pins).size, 1, 'Factory callers must use the same reviewed revision');
  assert.match(read(workflowPaths['reusable-kpi-telemetry.yml']), /^\s*share_with_software_factory: true$/m);
});

test('file configuration preserves a strict active state and explicit stops', () => {
  const hasCallerStop = Object.values(configuration.callers).includes(false);
  assert.equal(
    configuration.active,
    configuration.policyActive && !hasCallerStop,
    'Active state must agree with the policy and every caller input'
  );
  if (configuration.active) {
    assert.equal(policy.mode, 'shadow');
    assert.equal(policy.killSwitch, false);
    assert.deepEqual(Object.values(configuration.callers), [true, true, true]);
  } else {
    assert.ok(!configuration.policyActive || hasCallerStop, 'A stopped configuration must be file-backed');
  }
});

test('synthetic shadow replay remains a separately pinned read-only caller', () => {
  const shadowReplay = read(shadowReplayPath);
  assert.match(
    shadowReplay,
    /^    uses: Jamula\/SoftwareFactory\/\.github\/workflows\/shadow-tests\.yml@([0-9a-f]{40})$/m
  );
  assert.match(shadowReplay, /^permissions:\n  contents: read$/m);
  assert.doesNotMatch(shadowReplay, /pull_request_target|:\s*write\b|secrets:|workflow_run:/);
});

test('consumer workflow gates remain non-weakening', () => {
  const build = read('.github/workflows/build.yml');
  const jobs = workflowJobs(build);
  const requiredJobChecks = new Map([
    ['build', 'build'],
    ['coverage', 'Test coverage'],
    ['webkit-smoke', 'webkit-smoke'],
    ['ios-safari-compat', 'ios-safari-compat'],
    ['release-readiness', 'release-readiness']
  ]);
  for (const [jobId, check] of requiredJobChecks) {
    assert.ok(policy.checks.some(candidate => candidate.name === check), `Missing policy check: ${check}`);
    const job = jobs.find(candidate => candidate.id === jobId);
    assert.ok(job, `build.yml is missing required job: ${jobId}`);
    assert.equal(job.name, check, `${jobId} must emit required check: ${check}`);
  }

  const protectedCondition = "github.event_name != 'workflow_dispatch' || github.ref == 'refs/heads/main'";
  const blockingJobs = [
    {
      id: 'build',
      condition: protectedCondition,
      needs: [],
      steps: [
        {
          name: 'Verify main-CI recovery contracts',
          command: /^python3\s+-m\s+unittest\s+discover\s+-s\s+\.github\/scripts\s+-p\s+['"]?test_reconcile\.py['"]?\s+-v\s*$/m
        },
        {
          name: 'Build',
          command: /^dotnet\s+build\s+['"]?Spellbook\/Spellbook\.csproj['"]?\s+--configuration(?:\s+|=)Release\s+--no-restore\s+--warnaserror\s*$/m
        }
      ]
    },
    {
      id: 'webkit-smoke',
      needs: ['build'],
      steps: [
        {
          name: 'Run iPhone WebKit smoke against published static output',
          command: /^node\s+--test\s+['"]?tests\/browser\/webkit-smoke\.test\.mjs['"]?(?:\s+>+\s*[\w.-]+(?:\s+2>&1)?)?\s*$/m,
          preservesStatus: true
        }
      ]
    },
    {
      id: 'ios-safari-compat',
      needs: ['build'],
      steps: [
        {
          name: 'Verify iPhone PWA metadata',
          command: /^python3\s+-\s*<<\s*['"]?PY['"]?\s*$/m,
          contents: [
            /manifest\["display"\]\s*==\s*["']standalone["']/,
            /manifest\["start_url"\]\s*==\s*["']\/["']/,
            /['"]apple-mobile-web-app-title['"]\s+in\s+index/,
            /['"]rel="apple-touch-icon"['"]\s+in\s+index/,
            /manifest\["icons"\]/
          ]
        },
        {
          name: 'Verify local video readiness',
          command: /^node\s+--test\s+['"]?tests\/media-video\.test\.mjs['"]?\s*$/m
        }
      ]
    },
    {
      id: 'release-readiness',
      needs: ['build'],
      steps: [
        {
          name: 'Verify release safety contracts',
          command: /^python3\s+-m\s+unittest\s+discover\s+-s\s+\.github\/release-tools\s+-p\s+['"]?test_release\.py['"]?\s+-v\s*$/m
        },
        {
          name: 'Verify release static SPA server',
          command: /^node\s+--test\s+['"]?tests\/release-serve-site\.test\.mjs['"]?\s*$/m
        },
        {
          name: 'Verify packaged release integrity and Pages Functions bundle',
          command: /^python3\s+['"]?\.github\/release-tools\/release\.py['"]?\s+verify\s+['"]?release-bundle\/spellbook-site\.zip['"]?\s+['"]?\$COMMIT['"]?\s+--require-functions\s+--destination\s+['"]?release-site['"]?\s*$/m
        },
        {
          name: 'Verify Wrangler compiles packaged Pages Functions',
          command: /^[ \t]*['"]?\.?\.?\/\.github\/release-tools\/node_modules\/\.bin\/wrangler['"]?\s+pages\s+functions\s+build\s+functions\s+\\?\s*$/m
        }
      ]
    }
  ];
  for (const expected of blockingJobs) {
    const job = jobs.find(candidate => candidate.id === expected.id);
    assert.ok(job, `Missing blocking job: ${expected.id}`);
    assert.equal(
      job.body.match(/^    if:\s*(.+)$/m)?.[1],
      expected.condition,
      `${expected.id} has an unexpected job condition`
    );
    assert.deepEqual(
      jobNeeds(job),
      expected.needs,
      `${expected.id} has an unexpected dependency graph`
    );
    assert.doesNotMatch(
      job.body,
      /^    continue-on-error\s*:/m,
      `${expected.id} failures must propagate`
    );
    for (const expectedStep of expected.steps) {
      const step = workflowSteps(job).find(candidate => candidate.name === expectedStep.name);
      assert.ok(step, `${expected.id} is missing substantive step: ${expectedStep.name}`);
      assert.doesNotMatch(
        step.body,
        /^        if\s*:/m,
        `${expected.id} step "${expectedStep.name}" cannot be conditionally disabled`
      );
      assert.doesNotMatch(
        step.body,
        /^        continue-on-error\s*:/m,
        `${expected.id} step "${expectedStep.name}" failures must propagate`
      );
      const run = stepRun(step);
      assert.match(
        run,
        expectedStep.command,
        `${expected.id} step "${expectedStep.name}" must execute its intended command`
      );
      for (const content of expectedStep.contents ?? []) {
        assert.match(
          run,
          content,
          `${expected.id} step "${expectedStep.name}" must retain its substantive validation`
        );
      }
      if (expectedStep.preservesStatus) {
        assertWebKitStatusPropagation(run, `${expected.id} step "${expectedStep.name}"`);
      } else {
        assertBlockingShellBehavior(
          run,
          `${expected.id} step "${expectedStep.name}"`,
          effectiveStepShell(build, job, step)
        );
      }
    }
  }

  const coverageJob = jobs.find(job => job.id === 'coverage');
  assert.ok(coverageJob, 'Missing coverage job');
  assert.equal(coverageJob.name, 'Test coverage');
  assert.deepEqual(jobNeeds(coverageJob), [], 'Test coverage must not depend on a skippable job');
  assert.equal(
    coverageJob.body.match(/^    if:\s*(.+)$/m)?.[1],
    "github.event_name != 'workflow_dispatch' || github.ref == 'refs/heads/main'",
    'Coverage must remain enabled for protected events'
  );
  assert.doesNotMatch(
    coverageJob.body,
    /^    continue-on-error\s*:/m,
    'Coverage job failures must propagate'
  );

  const coverageGate = workflowSteps(coverageJob).find(step =>
    step.body.includes(
      'CoverageChecker/CoverageChecker.csproj --configuration Release -- coverage.cobertura.xml --require-branch'
    )
  );
  assert.ok(coverageGate, 'Missing application coverage gate');
  assert.doesNotMatch(coverageGate.body, /^        if\s*:/m, 'Coverage gate cannot be conditionally disabled');
  assert.doesNotMatch(
    coverageGate.body,
    /^        continue-on-error\s*:/m,
    'Coverage gate failures must propagate'
  );
  const run = coverageGate.body.match(/^        run: \|\n((?:          .*(?:\n|$))+)/m)?.[1];
  assert.ok(run, 'Coverage gate must have a blocking multiline run');
  const finalCommand = run.trimEnd().split('\n').at(-1).trim();
  assert.equal(
    finalCommand,
    'dotnet run --project .github/scripts/CoverageChecker/CoverageChecker.csproj --configuration Release -- coverage.cobertura.xml --require-branch'
  );
  assertBlockingShellBehavior(
    run,
    'coverage gate',
    effectiveStepShell(build, coverageJob, coverageGate)
  );
});

test('read-only evaluators never execute consumer PR code with write permissions', () => {
  for (const path of [
    '.github/workflows/softwarefactory-automode.yml',
    '.github/workflows/softwarefactory-kpi-telemetry.yml',
    shadowReplayPath
  ]) {
    const workflow = read(path);
    assert.doesNotMatch(workflow, /pull_request_target/);
    assertNoWritePermissions(workflow, path);
  }

  const automodePath = '.github/workflows/softwarefactory-automode.yml';
  const automode = read(automodePath);
  assert.match(automode, /^permissions:\n  contents: read\n  pull-requests: read\n  checks: read$/m);
  assert.match(automode, /ref: \$\{\{ github\.sha \}\}/);

  for (const path of [...Object.values(workflowPaths), shadowReplayPath]) {
    const workflow = read(path);
    const jobs = workflowJobs(workflow);
    for (const job of jobs) {
      for (const step of workflowSteps(job)) {
        assertCheckoutCredentialsDisabled(step, path);
      }

      if (usesReference(job.body, 4)?.startsWith(
        'Jamula/SoftwareFactory/.github/workflows/'
      )) {
        assert.doesNotMatch(
          job.body,
          /\bsecrets\b/,
          `${path} reusable workflow job "${job.id}" must not receive secrets`
        );
      }
    }
  }
});

test('policy validation runs for merge queue candidates without shadow evaluation', () => {
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(automode, /^  merge_group:$/m);
  assert.match(automode, /^  evaluate:\n    if: github\.event_name != 'merge_group'$/m);
});

test('Pages deployment requires the verified main-branch bundle', () => {
  const text = read(workflowPaths['reusable-board-pages.yml']);
  const deploy = text.split('\n  deploy:\n')[1];
  assert.ok(deploy, 'Missing Pages deployment job');
  const condition = deploy.match(/^    if: >-\n((?:      .+\n)+)/m)?.[1];
  assert.ok(condition, 'Missing Pages deployment condition');
  assert.deepEqual(condition.trim().split('\n').map(line => line.trim()), [
    "(github.event_name == 'push' || github.event_name == 'workflow_dispatch') &&",
    "github.ref == 'refs/heads/main' &&",
    "github.repository == 'Jamula/Spellbook' &&",
    "github.repository_id == '1448979947' &&",
    "needs.board.outputs.status == 'BUNDLE_READY' &&",
    "needs.board.outputs.bundle_ready == 'true' &&",
    "needs.board.outputs.target_repo == 'Jamula/Spellbook'"
  ]);
  assert.match(deploy, /actions\/download-artifact@[0-9a-f]{40}/);
  assert.match(deploy, /actions\/upload-pages-artifact@[0-9a-f]{40}/);
  assert.match(deploy, /actions\/deploy-pages@[0-9a-f]{40}/);
});

test('Pages upload and deployment select the same attempt-specific artifact', () => {
  const text = read(workflowPaths['reusable-board-pages.yml']);
  const upload = text.split('      - name: Upload the GitHub Pages artifact\n')[1]?.split('      - name:')[0];
  const deploy = text.split('      - name: Deploy the Live Board\n')[1]?.split('      - name:')[0];
  assert.ok(upload && deploy, 'Missing Pages upload or deployment step');
  assert.match(upload, /^          name: github-pages-\$\{\{ github\.run_attempt \}\}$/m);
  assert.match(deploy, /^          artifact_name: github-pages-\$\{\{ github\.run_attempt \}\}$/m);
});

test('the pinned factory validator accepts the proposed policy', {
  skip: !process.env.SOFTWAREFACTORY_DIR && 'Set SOFTWAREFACTORY_DIR to the pinned factory checkout'
}, async () => {
  const factoryDir = process.env.SOFTWAREFACTORY_DIR;
  const factorySha = execFileSync('git', ['-C', factoryDir, 'rev-parse', 'HEAD'], {encoding: 'utf8'}).trim();
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(automode, new RegExp(`^\\s*factory_ref: ${factorySha}$`, 'm'));
  assert.match(automode, new RegExp(`^\\s*ref: ${factorySha}$`, 'm'));
  const validatorUrl = pathToFileURL(join(factoryDir, 'tools/engineering-factory/anti-rogue-audit.mjs'));
  const {parseRepositoryGatePolicyJson} = await import(validatorUrl.href);
  const result = parseRepositoryGatePolicyJson(policyJson, {expectedRepositoryId: 1448979947});
  assert.equal(result.valid, true, result.reason);
  assert.equal(result.policy.mode, policy.mode);
  assert.deepEqual(result.policy.mainRequiredChecks, policy.checks);
  assert.equal(
    result.policy.effectivelyDisabled,
    policy.mode === 'disabled' || policy.killSwitch
  );
});

test('documented file-based stops pass the full wiring suite', {
  skip: process.env.SOFTWAREFACTORY_WIRING_FIXTURE_CHILD === '1' &&
    'variant suites do not recurse'
}, () => {
  const fixturePaths = [
    '.github/softwarefactory-policy.json',
    '.github/workflows/build.yml',
    shadowReplayPath,
    ...Object.values(workflowPaths)
  ];
  const scenarios = [
    {
      name: 'active',
      mode: 'shadow',
      killSwitch: false,
      callers: {
        'reusable-automode-enqueue.yml': true,
        'reusable-board-pages.yml': true,
        'reusable-kpi-telemetry.yml': true
      }
    },
    {
      name: 'policy-disabled',
      mode: 'disabled',
      killSwitch: false,
      callers: {
        'reusable-automode-enqueue.yml': true,
        'reusable-board-pages.yml': true,
        'reusable-kpi-telemetry.yml': true
      }
    },
    {
      name: 'kill-switch',
      mode: 'shadow',
      killSwitch: true,
      callers: {
        'reusable-automode-enqueue.yml': true,
        'reusable-board-pages.yml': true,
        'reusable-kpi-telemetry.yml': true
      }
    },
    {
      name: 'automode-disabled',
      mode: 'shadow',
      killSwitch: false,
      callers: {
        'reusable-automode-enqueue.yml': false,
        'reusable-board-pages.yml': true,
        'reusable-kpi-telemetry.yml': true
      }
    },
    {
      name: 'board-disabled',
      mode: 'shadow',
      killSwitch: false,
      callers: {
        'reusable-automode-enqueue.yml': true,
        'reusable-board-pages.yml': false,
        'reusable-kpi-telemetry.yml': true
      }
    },
    {
      name: 'telemetry-disabled',
      mode: 'shadow',
      killSwitch: false,
      callers: {
        'reusable-automode-enqueue.yml': true,
        'reusable-board-pages.yml': true,
        'reusable-kpi-telemetry.yml': false
      }
    }
  ];

  for (const variant of scenarios) {
    const fixtureRoot = mkdtempSync(join(root, '.softwarefactory-wiring-'));
    try {
      for (const path of fixturePaths) {
        const destination = join(fixtureRoot, path);
        mkdirSync(dirname(destination), {recursive: true});
        copyFileSync(join(wiringRoot, path), destination);
      }

      const variantPolicy = {
        ...policy,
        mode: variant.mode,
        killSwitch: variant.killSwitch
      };
      writeFileSync(
        join(fixtureRoot, '.github/softwarefactory-policy.json'),
        `${JSON.stringify(variantPolicy, null, 2)}\n`
      );
      for (const [caller, path] of Object.entries(workflowPaths)) {
        const workflow = readFileSync(join(fixtureRoot, path), 'utf8').replace(/\r\n/g, '\n');
        const job = reusableCallerJob(workflow, caller);
        const configuredBody = job.body.replace(
          /^      enabled:[ \t]*(?:true|false)[ \t]*$/m,
          `      enabled: ${variant.callers[caller]}`
        );
        assert.equal(
          jobWithValue({...job, body: configuredBody}, 'enabled'),
          String(variant.callers[caller]),
          `${path} must set the caller enabled input`
        );
        const configured = workflow.replace(job.body, configuredBody);
        writeFileSync(join(fixtureRoot, path), configured);
      }

      const childEnv = {
        ...process.env,
        SOFTWAREFACTORY_WIRING_ROOT: fixtureRoot,
        SOFTWAREFACTORY_WIRING_FIXTURE_CHILD: '1'
      };
      delete childEnv.NODE_TEST_CONTEXT;
      const child = spawnSync(process.execPath, [
        '--test',
        fileURLToPath(import.meta.url)
      ], {
        cwd: root,
        encoding: 'utf8',
        env: childEnv
      });
      assert.equal(
        child.status,
        0,
        `${variant.name} wiring fixture failed\n${child.stdout}\n${child.stderr}`
      );
      assert.match(
        `${child.stdout}${child.stderr}`,
        /fail 0/m,
        `${variant.name} wiring fixture must have no failures`
      );
    } finally {
      rmSync(fixtureRoot, {recursive: true, force: true});
    }
  }
});
