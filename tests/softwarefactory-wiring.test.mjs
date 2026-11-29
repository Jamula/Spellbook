import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {readFileSync} from 'node:fs';
import {join} from 'node:path';
import {test} from 'node:test';
import {fileURLToPath, pathToFileURL} from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const read = path => readFileSync(join(root, path), 'utf8');
const policyJson = read('.github/softwarefactory-policy.json');
const policy = JSON.parse(policyJson);
const workflowPaths = {
  'reusable-automode-enqueue.yml': '.github/workflows/softwarefactory-automode.yml',
  'reusable-board-pages.yml': '.github/workflows/softwarefactory-live-board.yml',
  'reusable-kpi-telemetry.yml': '.github/workflows/softwarefactory-kpi-telemetry.yml'
};

test('consumer policy keeps the requested disabled-at-rest safeguards', () => {
  assert.equal(policy.repository, 'Jamula/Spellbook');
  assert.equal(policy.repositoryId, 1448979947);
  assert.equal(policy.mode, 'disabled');
  assert.equal(policy.killSwitch, true);
  assert.equal(policy.requireFormalApproval, true);
  assert.equal(policy.maxActive, 2);
  assert.deepEqual(policy.coverage, {line: 97, branch: 90});
  assert.deepEqual(policy.checks, [
    {name: 'build', appId: 15368},
    {name: 'Test coverage', appId: 15368},
    {name: 'webkit-smoke', appId: 15368},
    {name: 'ios-safari-compat', appId: 15368},
    {name: 'release-readiness', appId: 15368},
    {name: 'CodeQL', appId: 57789}
  ]);
  assert.deepEqual(policy.telemetry, {enabled: false, shareSanitizedMetadataWithFactory: false});
  assert.equal(policy.telemetryLearning.enabled, false);
  assert.deepEqual(policy.billingAttribution, {
    usageAttributedToRepository: true,
    billedAccountIsolated: false,
    perRepoQuotaVerified: true,
    zeroOverageHardStopVerified: true,
    quotaEvidenceRef: 'docs/softwarefactory.md'
  });
  for (const path of ['.github/workflows', '.github/softwarefactory-policy.json', 'docs/softwarefactory.md']) {
    assert.ok(policy.protectedPaths.includes(path), `Missing protected path: ${path}`);
  }
});

test('all factory callers use one immutable matching pin and remain disabled', () => {
  const pins = [];
  for (const [workflow, path] of Object.entries(workflowPaths)) {
    const text = read(path);
    const use = text.match(new RegExp(`^\\s*uses: Jamula/SoftwareFactory/\\.github/workflows/${workflow.replace('.', '\\.')}@([0-9a-f]{40})$`, 'm'));
    const ref = text.match(/^\s*factory_ref: ([0-9a-f]{40})$/m);
    assert.ok(use && ref, `${path} must pin the reusable workflow and factory_ref`);
    assert.equal(use[1], ref[1], `${path} has mismatched factory pins`);
    const enabled = [...text.matchAll(/^\s*enabled: (\S+)$/gm)].map(match => match[1]);
    assert.deepEqual(enabled, ['false'], `${path} must remain disabled`);
    pins.push(use[1]);
  }
  assert.equal(new Set(pins).size, 1, 'Factory callers must use the same reviewed revision');
  assert.match(read(workflowPaths['reusable-kpi-telemetry.yml']), /^\s*share_with_software_factory: false$/m);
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

test('the pinned factory validator accepts the proposed policy', {
  skip: !process.env.SOFTWAREFACTORY_DIR && 'Set SOFTWAREFACTORY_DIR to the pinned factory checkout'
}, async () => {
  const factoryDir = process.env.SOFTWAREFACTORY_DIR;
  const factorySha = execFileSync('git', ['-C', factoryDir, 'rev-parse', 'HEAD'], {encoding: 'utf8'}).trim();
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(automode, new RegExp(`^\\s*factory_ref: ${factorySha}$`, 'm'));
  const validatorUrl = pathToFileURL(join(factoryDir, 'tools/engineering-factory/anti-rogue-audit.mjs'));
  const {parseRepositoryGatePolicyJson} = await import(validatorUrl.href);
  const result = parseRepositoryGatePolicyJson(policyJson, {expectedRepositoryId: 1448979947});
  assert.equal(result.valid, true, result.reason);
  assert.equal(result.policy.effectivelyDisabled, true);
  assert.deepEqual(result.policy.mainRequiredChecks, policy.checks);
});
