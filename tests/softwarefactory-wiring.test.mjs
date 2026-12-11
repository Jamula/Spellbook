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
const scenarios = {
  active: {mode: 'shadow', killSwitch: false, callersEnabled: true},
  'policy-disabled': {mode: 'disabled', killSwitch: false, callersEnabled: true},
  'kill-switch': {mode: 'shadow', killSwitch: true, callersEnabled: true},
  'callers-disabled': {mode: 'shadow', killSwitch: false, callersEnabled: false}
};
const scenarioName = process.env.SOFTWAREFACTORY_WIRING_SCENARIO ?? 'active';
const scenario = scenarios[scenarioName];
assert.ok(scenario, `Unknown SoftwareFactory wiring scenario: ${scenarioName}`);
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
  const starts = [...jobsText.matchAll(/^  ([\w-]+):\s*$/gm)];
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
  const starts = [...job.body.matchAll(/^      - name:\s*(.+?)\s*$/gm)];
  return starts.map((start, index) => ({
    name: start[1],
    body: job.body.slice(
      start.index + start[0].length,
      starts[index + 1]?.index ?? job.body.length
    )
  }));
};

const isCheckoutStep = step =>
  /^[ \t]*-?[ \t]*uses:\s*actions\/checkout@/m.test(step);

test('checkout detection handles named and unnamed steps', () => {
  assert.equal(isCheckoutStep('- uses: actions/checkout@0123456789abcdef'), true);
  assert.equal(
    isCheckoutStep('- name: Check out source\n        uses: actions/checkout@0123456789abcdef'),
    true
  );
});

test('consumer policy keeps the requested safeguards for the scenario', () => {
  assert.equal(policy.repository, 'Jamula/Spellbook');
  assert.equal(policy.repositoryId, 1448979947);
  assert.equal(policy.mode, scenario.mode);
  assert.equal(policy.killSwitch, scenario.killSwitch);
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

test('all factory callers use one immutable matching pin and the expected enablement', () => {
  const pins = [];
  for (const [workflow, path] of Object.entries(workflowPaths)) {
    const text = read(path);
    const use = text.match(new RegExp(`^\\s*uses: Jamula/SoftwareFactory/\\.github/workflows/${workflow.replace('.', '\\.')}@([0-9a-f]{40})$`, 'm'));
    const ref = text.match(/^\s*factory_ref: ([0-9a-f]{40})$/m);
    assert.ok(use && ref, `${path} must pin the reusable workflow and factory_ref`);
    assert.equal(use[1], ref[1], `${path} has mismatched factory pins`);
    const enabled = [...text.matchAll(/^\s*enabled: (\S+)$/gm)].map(match => match[1]);
    assert.deepEqual(enabled, [String(scenario.callersEnabled)], `${path} has unexpected enablement`);
    pins.push(use[1]);
  }
  assert.equal(new Set(pins).size, 1, 'Factory callers must use the same reviewed revision');
  assert.match(read(workflowPaths['reusable-kpi-telemetry.yml']), /^\s*share_with_software_factory: true$/m);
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
  const emittedChecks = new Set(jobs.map(job => job.name));
  const requiredBuildChecks = ['build', 'Test coverage', 'webkit-smoke', 'ios-safari-compat', 'release-readiness'];
  for (const check of requiredBuildChecks) {
    assert.ok(policy.checks.some(candidate => candidate.name === check), `Missing policy check: ${check}`);
    assert.ok(emittedChecks.has(check), `build.yml must emit required check: ${check}`);
  }

  const protectedCondition = "github.event_name != 'workflow_dispatch' || github.ref == 'refs/heads/main'";
  const blockingJobs = [
    {
      id: 'build',
      condition: protectedCondition,
      steps: ['Verify main-CI recovery contracts', 'Build']
    },
    {
      id: 'webkit-smoke',
      steps: ['Run iPhone WebKit smoke against published static output']
    },
    {
      id: 'ios-safari-compat',
      steps: ['Verify iPhone PWA metadata', 'Verify local video readiness']
    },
    {
      id: 'release-readiness',
      steps: [
        'Verify release safety contracts',
        'Verify release static SPA server',
        'Verify packaged release integrity and Pages Functions bundle',
        'Verify Wrangler compiles packaged Pages Functions'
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
    assert.doesNotMatch(
      job.body,
      /^    continue-on-error\s*:/m,
      `${expected.id} failures must propagate`
    );
    for (const stepName of expected.steps) {
      const step = workflowSteps(job).find(candidate => candidate.name === stepName);
      assert.ok(step, `${expected.id} is missing substantive step: ${stepName}`);
      assert.doesNotMatch(
        step.body,
        /^        if\s*:/m,
        `${expected.id} step "${stepName}" cannot be conditionally disabled`
      );
      assert.doesNotMatch(
        step.body,
        /^        continue-on-error\s*:/m,
        `${expected.id} step "${stepName}" failures must propagate`
      );
    }
  }

  const coverageJob = jobs.find(job => job.id === 'coverage');
  assert.ok(coverageJob, 'Missing coverage job');
  assert.equal(coverageJob.name, 'Test coverage');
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
});

test('read-only evaluators never execute consumer PR code with write permissions', () => {
  for (const path of [
    '.github/workflows/softwarefactory-automode.yml',
    '.github/workflows/softwarefactory-kpi-telemetry.yml',
    shadowReplayPath
  ]) {
    const workflow = read(path);
    assert.doesNotMatch(workflow, /pull_request_target/);
    assert.doesNotMatch(workflow, /:\s*write\b/, `${path} must remain read-only`);
  }

  const automodePath = '.github/workflows/softwarefactory-automode.yml';
  const automode = read(automodePath);
  assert.match(automode, /^permissions:\n  contents: read\n  pull-requests: read\n  checks: read$/m);
  assert.match(automode, /ref: \$\{\{ github\.sha \}\}/);

  for (const path of [...Object.values(workflowPaths), shadowReplayPath]) {
    const workflow = read(path);
    const jobs = workflowJobs(workflow);
    for (const job of jobs) {
      const stepStarts = [...job.body.matchAll(/^      - /gm)];
      for (let index = 0; index < stepStarts.length; index += 1) {
        const step = job.body.slice(
          stepStarts[index].index,
          stepStarts[index + 1]?.index ?? job.body.length
        );
        if (isCheckoutStep(step)) {
          assert.match(
            step,
            /^          persist-credentials:\s*false\s*$/m,
            `${path} checkout step "${step.match(/^      - name:\s*(.+)$/m)?.[1] ?? 'unnamed'}" must disable credential persistence`
          );
        }
      }

      if (/^\s*uses:\s*Jamula\/SoftwareFactory\/\.github\/workflows\//m.test(job.body)) {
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
  assert.equal(result.policy.mode, scenario.mode);
  assert.deepEqual(result.policy.mainRequiredChecks, policy.checks);
  assert.equal(
    result.policy.effectivelyDisabled,
    scenario.mode === 'disabled' || scenario.killSwitch
  );
});

test('documented file-based stops pass the full wiring suite', {
  skip: scenarioName !== 'active' && 'variant suites do not recurse'
}, () => {
  const fixturePaths = [
    '.github/softwarefactory-policy.json',
    '.github/workflows/build.yml',
    shadowReplayPath,
    ...Object.values(workflowPaths)
  ];

  for (const [name, variant] of Object.entries(scenarios)) {
    if (name === 'active') continue;
    const fixtureRoot = mkdtempSync(join(root, '.softwarefactory-wiring-'));
    try {
      for (const path of fixturePaths) {
        const destination = join(fixtureRoot, path);
        mkdirSync(dirname(destination), {recursive: true});
        copyFileSync(join(root, path), destination);
      }

      const variantPolicy = {...policy, mode: variant.mode, killSwitch: variant.killSwitch};
      writeFileSync(
        join(fixtureRoot, '.github/softwarefactory-policy.json'),
        `${JSON.stringify(variantPolicy, null, 2)}\n`
      );
      if (!variant.callersEnabled) {
        for (const path of Object.values(workflowPaths)) {
          const workflow = readFileSync(join(fixtureRoot, path), 'utf8');
          const disabled = workflow.replace(/^(\s*enabled:\s*)true$/gm, '$1false');
          assert.notEqual(disabled, workflow, `${path} must contain an enabled input to disable`);
          writeFileSync(join(fixtureRoot, path), disabled);
        }
      }

      const childEnv = {
        ...process.env,
        SOFTWAREFACTORY_WIRING_ROOT: fixtureRoot,
        SOFTWAREFACTORY_WIRING_SCENARIO: name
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
        `${name} wiring fixture failed\n${child.stdout}\n${child.stderr}`
      );
      assert.match(
        `${child.stdout}${child.stderr}`,
        /fail 0/m,
        `${name} wiring fixture must have no failures`
      );
    } finally {
      rmSync(fixtureRoot, {recursive: true, force: true});
    }
  }
});
