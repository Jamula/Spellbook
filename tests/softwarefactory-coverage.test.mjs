import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {crc32, deflateRawSync} from 'node:zlib';
import {test} from 'node:test';
import {collectCoverage, coverageReport, zipEntry} from '../.github/scripts/softwarefactory-coverage.mjs';
import {candidate, changedFiles, checks, mainHealth, refresh, refreshAdmission} from '../.github/scripts/softwarefactory-refresh.mjs';

const repo = 'Jamula/Spellbook';
const head = 'a'.repeat(40);
const otherHead = 'b'.repeat(40);
const reportName = 'coverage.cobertura.xml';
const started = '2026-12-21T05:29:24Z';
const completed = '2026-12-21T05:31:00Z';
const created = '2026-12-21T05:30:50Z';
const measurementFiles = [
  '.github/workflows/build.yml', '.github/scripts/CoverageChecker/Program.cs',
  '.github/scripts/CoverageChecker/CoverageChecker.csproj', 'coverage.runsettings', 'global.json',
  'Spellbook.Tests/Spellbook.Tests.csproj', 'Spellbook/Spellbook.csproj',
  'Spellbook.Tests/packages.lock.json', 'Spellbook/packages.lock.json',
  '.github/scripts/test-coverage-checker.sh', '.github/scripts/check-test-results.py', 'Directory.Build.props'
];
const measurementSteps = [
  'Test with Cobertura coverage', 'Summarize test results and verify tests executed',
  'Verify coverage gate boundary cases', 'Check application coverage is at least 97% lines and 90% branches',
  'Save test and coverage diagnostics'
];
const report = (lines = '98', branches = '91') =>
  `<?xml version="1.0"?><coverage lines-valid="100" lines-covered="${lines}" branches-valid="100" branches-covered="${branches}"><packages><package><classes><class filename="Spellbook/Services/DeckStore.cs"/></classes></package></packages></coverage>`;

const zip = (entries, comment = '') => {
  const local = [];
  const central = [];
  let offset = 0;
  for (const entry of entries) {
    const name = Buffer.from(entry.name);
    const value = Buffer.from(entry.value);
    const method = entry.method ?? 8;
    const data = entry.data ?? (method === 8 ? deflateRawSync(value) : value);
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50, 0);
    header.writeUInt16LE(20, 4);
    header.writeUInt16LE(method, 8);
    header.writeUInt32LE(crc32(value), 14);
    header.writeUInt32LE(data.length, 18);
    header.writeUInt32LE(value.length, 22);
    header.writeUInt16LE(name.length, 26);
    local.push(header, name, data);
    const record = Buffer.alloc(46);
    record.writeUInt32LE(0x02014b50, 0);
    record.writeUInt16LE(20, 4);
    record.writeUInt16LE(20, 6);
    record.writeUInt16LE(method, 10);
    record.writeUInt32LE(crc32(value), 16);
    record.writeUInt32LE(data.length, 20);
    record.writeUInt32LE(value.length, 24);
    record.writeUInt16LE(name.length, 28);
    record.writeUInt32LE(offset, 42);
    central.push(record, name);
    offset += header.length + name.length + data.length;
  }
  const directory = Buffer.concat(central);
  const end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0);
  end.writeUInt16LE(entries.length, 8);
  end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(directory.length, 12);
  end.writeUInt32LE(offset, 16);
  end.writeUInt16LE(Buffer.byteLength(comment), 20);
  return Buffer.concat([...local, directory, end, Buffer.from(comment)]);
};

const pull = (overrides = {}) => ({
  number: 12, head: {sha: head, repo: {full_name: repo}}, base: {ref: 'main'}, ...overrides
});
const run = (overrides = {}) => ({
  id: 1, head_sha: head, event: 'pull_request', status: 'completed', conclusion: 'success',
  run_attempt: 1, run_started_at: started, head_repository: {full_name: repo}, repository: {full_name: repo},
  pull_requests: [{number: 12, base: {ref: 'main'}, head: {sha: head}}], ...overrides
});
const job = (overrides = {}) => ({
  name: 'Test coverage', head_sha: head, status: 'completed', conclusion: 'success',
  run_attempt: 1, started_at: started, completed_at: completed, steps: measurementSteps.map(name => ({
    name, status: 'completed', conclusion: 'success',
    ...(name === 'Save test and coverage diagnostics' ? {started_at: '2026-12-21T05:30:49Z', completed_at: created} : {})
  })), ...overrides
});
const artifact = (overrides = {}) => ({
  id: 2, name: 'spellbook-coverage', expired: false, created_at: created,
  workflow_run: {head_sha: head}, ...overrides
});
const listed = (key, items, total = items.length) => ({[key]: items, total_count: total});
const mock = ({pulls = [pull()], runs = [run()], jobs = [job()], artifacts = [artifact()],
  archive = zip([{name: reportName, value: report()}]), failure = null, changedFile = null,
  addedFile = null, missingFile = null} = {}) => {
  const calls = [];
  const api = (path, binary = false) => {
    calls.push([path, binary]);
    if (failure?.path === path) throw failure.error;
    if (path.includes('/pulls?')) return JSON.stringify(pulls);
    if (path.includes('/actions/workflows/')) return JSON.stringify(listed('workflow_runs', runs));
    if (path.endsWith('/jobs?per_page=100')) return JSON.stringify(listed('jobs', jobs));
    if (path.endsWith('/artifacts?per_page=100')) return JSON.stringify(listed('artifacts', artifacts));
    if (path.includes('/git/trees/')) {
      const ref = path.split('/git/trees/')[1].split('?')[0];
      const paths = [...measurementFiles, 'scripts/privacy.test.cjs', 'tests/shortlinks.test.mjs',
        ...(addedFile && ref !== 'main' ? [addedFile] : [])]
        .filter(item => !(item === missingFile && ref !== 'main'));
      return JSON.stringify({truncated: false, tree: paths.map(item => ({
        path: item, type: 'blob', mode: '100644',
        sha: item === changedFile && ref !== 'main' ? 'b'.repeat(40) : 'a'.repeat(40)
      }))});
    }
    if (path.endsWith('/zip')) {
      assert.equal(binary, true);
      return archive;
    }
    throw new Error(`UNEXPECTED_API:${path}`);
  };
  return {api, calls};
};

test('collects verified exact-head application counts and only one component', () => {
  const source = mock({runs: [
    run({id: 3, run_attempt: 2, run_started_at: '2026-12-21T05:29:23Z'}),
    run({id: 4, run_attempt: 1, run_started_at: started}),
    run({id: 5, head_sha: otherHead, run_attempt: 3}),
    run({id: 6, event: 'push', run_attempt: 4})
  ], jobs: [job({run_attempt: 1})]});
  assert.deepEqual(collectCoverage(source), [{
    prNumber: 12, headSha: head, expectedComponents: ['spellbook'], coverageReports: [{
      component: 'spellbook', head, lines: 98, lineTotal: 100, branches: 91, branchTotal: 100
    }]
  }]);
  assert.ok(source.calls.some(([path]) => path.includes('/runs/4/attempts/1/jobs')));
  assert.ok(!source.calls.some(([path]) => path.includes('/runs/3/attempts/2/jobs')));
});

test('accepts stored and deflated reports and an archive comment', () => {
  const archive = zip([
    {name: 'other.txt', value: 'ignore'},
    {name: reportName, value: report(), method: 0}
  ], 'comment');
  assert.equal(zipEntry(archive, reportName), report());
  assert.equal(zipEntry(zip([{name: reportName, value: report()}]), reportName), report());
});

test('rejects invalid, duplicate, missing and corrupt archive entries', () => {
  assert.throws(() => zipEntry(Buffer.from('invalid'), reportName), /ARCHIVE_SIZE/);
  assert.throws(() => zipEntry(zip([{name: 'other', value: 'ignore'}]), reportName), /REPORT_NOT_FOUND/);
  assert.throws(() => zipEntry(zip([
    {name: reportName, value: report()}, {name: reportName, value: report()}
  ]), reportName), /ARCHIVE_REPORT/);
  const archive = zip([{name: reportName, value: report(), method: 0}]);
  const local = archive.indexOf(Buffer.from('<?xml'));
  archive[local] ^= 1;
  assert.throws(() => zipEntry(archive, reportName), /ARCHIVE_CHECKSUM/);
  assert.throws(() => zipEntry(zip([{name: reportName, value: report(), data: Buffer.from([0xff, 0xff, 0xff])}]), reportName), /ARCHIVE_DEFLATE/);
});

test('Cobertura parsing rejects incomplete and unsafe measurements', () => {
  for (const invalid of [
    '<nope/>', report('101'), report('98', '101'), report('98', '0').replace('branches-valid="100"', 'branches-valid="0"'),
    report().replace('lines-covered="98"', ''), report().replace('lines-covered="98"', 'lines-covered="98" lines-covered="99"'),
    report().replace('filename="Spellbook/Services/DeckStore.cs"', ''),
    report().replace('<coverage', '<!DOCTYPE coverage [<!ENTITY bad "private">]><coverage'),
    report().replace('</packages>', ''),
    report().replace('<packages>', '<!--<packages>').replace('</packages>', '</packages>-->'),
    report().replace('<class ', '<!--<class ').replace('/>', '/>-->'),
    report().replace('</coverage>', '<broken></coverage>'),
    report().replace('lines-valid="100" lines-covered="98" branches-valid="100" branches-covered="91"',
      `note=' lines-valid="100" lines-covered="98" branches-valid="100" branches-covered="91"'`)
  ]) {
    assert.throws(() => coverageReport(invalid, head), /INVALID_COVERAGE/);
  }
  assert.equal(coverageReport(report().replace('lines-valid="100"', `lines-valid="100" note=' lines-valid="50"'`), head).lineTotal, 100);
  assert.throws(() => coverageReport(report(), 'wrong'), /INVALID_COVERAGE/);
});

test('accepts adjacent and whitespace-separated Cobertura comments and rejects malformed prologs', () => {
  const body = report().replace('<?xml version="1.0"?>', '');
  for (const prolog of ['', '<?xml?>', '<?xml version="1.0"?>']) {
    const xml = ` \n${prolog}<!--first--><!--second-->\n  <!--third-->\t${body}`;
    assert.deepEqual(coverageReport(xml, head), {
      component: 'spellbook', head, lines: 98, lineTotal: 100, branches: 91, branchTotal: 100
    });
  }
  assert.equal(coverageReport('<!--item-->'.repeat(1000) + body, head).lines, 98);
  assert.throws(() => coverageReport(`<?xml invalid? text?>${body}`, head), /INVALID_COVERAGE_ROOT/);
  assert.throws(() => coverageReport(`<!--invalid--comment-->${body}`, head), /INVALID_COVERAGE_XML/);
  assert.throws(() => coverageReport(`<!--unterminated${body}`, head), /INVALID_COVERAGE_ROOT/);
});

test('rejects adversarial comment delimiters without exponential backtracking', () => {
  const module = new URL('../.github/scripts/softwarefactory-coverage.mjs', import.meta.url).href;
  const probe = spawnSync(process.execPath, ['--input-type=module', '-e', `
    import assert from 'node:assert/strict';
    import {coverageReport} from ${JSON.stringify(module)};
    const head = 'a'.repeat(40);
    const repeated = '--><!--'.repeat(32);
    assert.throws(() => coverageReport('<!--' + repeated + '<coverage>', head), /INVALID_COVERAGE_ROOT/);
    assert.throws(() => coverageReport('<!--' + repeated + '-->', head), /INVALID_COVERAGE_ROOT/);
  `], {encoding: 'utf8', timeout: 5000});
  assert.ifError(probe.error);
  assert.equal(probe.status, 0, probe.stderr);
});

test('does not collect from fork, stale, failed or unrelated PR runs', () => {
  for (const overrides of [
    {pulls: [pull({head: {sha: head, repo: {full_name: 'someone/Spellbook'}}})]},
    {pulls: [pull({base: {ref: 'other'}})]},
    {runs: [run({head_sha: otherHead})]},
    {runs: [run({event: 'push'})]},
    {runs: [run({head_repository: {full_name: 'someone/Spellbook'}})]},
    {runs: [run({pull_requests: []})]},
    {runs: [run({pull_requests: [{number: 13, base: {ref: 'main'}, head: {sha: head}}]})]},
    {runs: [run({pull_requests: [{number: 12, base: {ref: 'other'}, head: {sha: head}}]})]},
    {runs: [run({status: 'in_progress'})]},
    {runs: [run({conclusion: 'cancelled'})]},
    {jobs: [job({head_sha: otherHead})]},
    {jobs: [job({conclusion: 'failure'})]},
    {jobs: [job({name: 'other'})]},
    {jobs: [job({steps: []})]},
    {jobs: [job({steps: job().steps.map(step => step.name === 'Save test and coverage diagnostics' ? {...step, conclusion: 'failure'} : step)})]},
    {artifacts: []},
    {artifacts: [artifact({expired: true})]}
  ]) {
    const source = mock(overrides);
    assert.deepEqual(collectCoverage({...source, log: () => {}}), []);
    assert.equal(source.calls.some(([, binary]) => binary), false);
  }
});

test('omits malformed reports without turning them into a passing shadow candidate', () => {
  const messages = [];
  const source = mock({archive: zip([{name: reportName, value: '<invalid/>'}])});
  assert.deepEqual(collectCoverage({...source, log: message => messages.push(message)}), []);
  assert.match(messages[0], /PR #12.*INVALID_COVERAGE_ROOT/);
  const badDeflate = mock({archive: zip([{name: reportName, value: report(), data: Buffer.from([0xff, 0xff, 0xff])}])});
  assert.deepEqual(collectCoverage({...badDeflate, log: message => messages.push(message)}), []);
  assert.match(messages[1], /PR #12.*INVALID_COVERAGE_ARCHIVE_DEFLATE/);
});

test('selects only coverage produced in the current successful job attempt', () => {
  const source = mock({artifacts: [
    artifact({id: 1, created_at: '2026-12-21T05:26:58Z'}),
    artifact({id: 2})
  ]});
  assert.equal(collectCoverage(source).length, 1);
  assert.ok(source.calls.some(([path]) => path.endsWith('/artifacts/2/zip')));
  assert.ok(!source.calls.some(([path]) => path.endsWith('/artifacts/1/zip')));
  assert.deepEqual(collectCoverage({
    ...mock({artifacts: [artifact({id: 1, created_at: '2026-12-21T05:26:58Z'})]}),
    log: () => {}
  }), []);
});

test('a later failed or in-progress same-head run cannot reuse older successful evidence', () => {
  for (const latest of [{conclusion: 'failure'}, {status: 'in_progress'}]) {
    const source = mock({runs: [run(), run({id: 2, run_started_at: '2026-12-21T05:29:30Z', ...latest})]});
    assert.deepEqual(collectCoverage(source), []);
    assert.ok(!source.calls.some(([path]) => path.includes('/jobs')));
  }
  const rerun = mock({runs: [
    run({id: 1, run_attempt: 2, run_started_at: '2026-12-21T05:29:30Z', conclusion: 'failure'}),
    run({id: 2, run_attempt: 1, run_started_at: started})
  ]});
  assert.deepEqual(collectCoverage(rerun), []);
  for (const [runs, reason] of [
    [[run(), run({id: 2})], /AMBIGUOUS_COVERAGE_RUN_ATTEMPTS/],
    [[run({run_started_at: null})], /INVALID_COVERAGE_RUN_ATTEMPT_TIME/]
  ]) {
    const messages = [];
    assert.deepEqual(collectCoverage({...mock({runs}), log: message => messages.push(message)}), []);
    assert.match(messages[0], reason);
  }
});

test('requires trusted measurement files and the named job upload provenance', () => {
  const source = mock({changedFile: '.github/workflows/build.yml'});
  assert.deepEqual(collectCoverage({...source, log: () => {}}), []);
  assert.equal(source.calls.some(([path]) => path.includes('/git/trees/')), true);
  assert.equal(source.calls.some(([path]) => path.endsWith('/zip')), false);
  assert.deepEqual(collectCoverage({...mock({jobs: [job({steps: job().steps.filter(step => step.name !== 'Test with Cobertura coverage')})]}), log: () => {}}), []);
  assert.deepEqual(collectCoverage({...mock({artifacts: [artifact({created_at: '2026-12-21T05:30:48Z'})]}), log: () => {}}), []);
  for (const changedFile of ['.github/scripts/test-coverage-checker.sh', '.github/scripts/check-test-results.py', 'Directory.Build.props']) {
    assert.deepEqual(collectCoverage({...mock({changedFile}), log: () => {}}), []);
  }
  for (const addedFile of ['Directory.Build.targets', 'Spellbook/Imported.props', 'Spellbook/Directory.Build.props', 'NuGet.Config']) {
    assert.deepEqual(collectCoverage({...mock({addedFile}), log: () => {}}), []);
  }
  assert.deepEqual(collectCoverage({...mock({missingFile: '.github/scripts/CoverageChecker/Program.cs'}), log: () => {}}), []);
});

test('omitted PR-controlled scripts are not trusted inputs because upload precedes them', () => {
  for (const changedFile of ['scripts/privacy.test.cjs', 'tests/shortlinks.test.mjs']) {
    const source = mock({changedFile});
    assert.equal(collectCoverage(source).length, 1);
    assert.ok(source.calls.some(([path]) => path.endsWith('/zip')));
  }
});

test('surfaces permission failures and ambiguous artifact identity', () => {
  const source = mock({failure: {path: `repos/${repo}/actions/artifacts/2/zip`, error: new Error('HTTP 403')}});
  assert.throws(() => collectCoverage(source), /HTTP 403/);
  for (const override of [
    {artifacts: [artifact(), artifact()]},
    {artifacts: [artifact({workflow_run: {head_sha: otherHead}})]},
    {artifacts: [artifact({id: 0})]}
  ]) {
    const messages = [];
    assert.deepEqual(collectCoverage({...mock(override), log: message => messages.push(message)}), []);
    assert.match(messages[0], /PR #12/);
  }
});

test('PR-scoped failures are logged and do not discard other PRs', () => {
  const messages = [];
  const source = mock();
  let first = true;
  const scoped = (path, key) => {
    if (key === 'pulls') return [pull(), pull({number: 13})];
    if (key === 'workflow_runs') {
      if (first) { first = false; return [run({id: 1}), run({id: 2})]; }
      return [run({id: 3, pull_requests: [{number: 13, base: {ref: 'main'}, head: {sha: head}}]})];
    }
    return JSON.parse(source.api(path))[key];
  };
  const evidence = collectCoverage({api: source.api, listItems: scoped, log: message => messages.push(message)});
  assert.deepEqual(evidence.map(item => item.prNumber), [13]);
  assert.match(messages[0], /PR #12.*AMBIGUOUS_COVERAGE_RUN_ATTEMPTS/);
});

test('rejects unfinished attempts and older jobs or uploads carried into failed-only reruns', () => {
  for (const overrides of [
    {jobs: [job({run_attempt: 2})]},
    {jobs: [job({started_at: '2026-12-21T05:29:20Z'})]},
    {jobs: [job({status: 'in_progress'})]},
    {artifacts: [artifact({created_at: '2026-12-21T05:29:20Z'})]}
  ]) {
    const messages = [];
    assert.deepEqual(collectCoverage({...mock(overrides), log: message => messages.push(message)}), []);
  }
});

test('an unfinished same-identity workflow never publishes coverage', () => {
  const source = mock({runs: [run({status: 'in_progress', conclusion: null})]});
  const previous = {head: process.env.COVERAGE_HEAD, id: process.env.COVERAGE_RUN_ID, attempt: process.env.COVERAGE_RUN_ATTEMPT};
  process.env.COVERAGE_HEAD = head;
  process.env.COVERAGE_RUN_ID = '1';
  process.env.COVERAGE_RUN_ATTEMPT = '1';
  try {
    assert.deepEqual(collectCoverage(source), []);
  } finally {
    for (const [key, value] of Object.entries({COVERAGE_HEAD: previous.head, COVERAGE_RUN_ID: previous.id, COVERAGE_RUN_ATTEMPT: previous.attempt})) {
      if (value === undefined) delete process.env[key]; else process.env[key] = value;
    }
  }
});

test('PR refresh excludes only its own pending main observer and preserves real failures', () => {
  const own = {id: 3, name: 'refresh-pr', app: {id: 15368}, head_sha: head, status: 'in_progress',
    details_url: 'https://github.com/Jamula/Spellbook/actions/runs/123/job/3'};
  const required = {id: 4, name: 'build', app: {id: 15368}, head_sha: head, status: 'completed', conclusion: 'success'};
  const contexts = [{__typename: 'CheckRun', name: 'refresh-pr', detailsUrl: own.details_url},
    {__typename: 'CheckRun', name: 'build', status: 'COMPLETED', conclusion: 'SUCCESS'}];
  assert.equal(mainHealth(head, 'PENDING', [own, required], '123', contexts).rollupState, 'SUCCESS');
  assert.deepEqual(mainHealth(head, 'PENDING', [own, required], '123', contexts).checkRuns.map(item => item.name), ['build']);
  assert.equal(mainHealth(head, 'PENDING', [own, required], '123').rollupState, 'PENDING');
  assert.equal(mainHealth(head, 'PENDING', [own, required], '123', [contexts[1]]).rollupState, 'PENDING');
  assert.equal(mainHealth(head, 'PENDING', [own, required], '123', [...contexts, {__typename: 'StatusContext', state: 'PENDING'}]).rollupState, 'PENDING');
  assert.equal(mainHealth(head, 'PENDING', [own, {...required, conclusion: 'failure'}], '123').rollupState, 'PENDING');
  assert.equal(mainHealth(head, 'PENDING', [{...own, details_url: 'https://github.com/Jamula/Spellbook/actions/runs/999/job/3'}, required], '123').rollupState, 'PENDING');
  assert.equal(mainHealth(head, 'FAILURE', [own, required], '123').rollupState, 'FAILURE');
  const pr = {number: 12, headRefOid: head, isDraft: false, baseRefName: 'main', mergeable: 'MERGEABLE',
    mergeStateStatus: 'CLEAN', commits: {nodes: [{commit: {oid: head, statusCheckRollup: {state: 'SUCCESS'}}}]},
    reviews: {nodes: []}, files: {nodes: []}, reviewThreads: {nodes: []}};
  assert.equal(candidate(pr, [required]).statusCheckRollupState, 'SUCCESS');
  const invalidReview = {databaseId: 1, state: 'APPROVED', author: null};
  const validReview = {databaseId: 2, state: 'APPROVED', author: {login: 'reviewer', __typename: 'User'}};
  const reviews = candidate({...pr, reviews: {nodes: [invalidReview, validReview]}}, [required]);
  assert.equal(reviews.reviewsComplete, false);
  assert.deepEqual(reviews.reviews.map(item => item.id), [2]);
  const overflow = candidate(pr, Array.from({length: 301}, () => required));
  assert.equal(overflow.checkRunsComplete, false);
  assert.equal(overflow.checkRuns.length, 300);
});

test('refresh inventories reject truncated check lists and typed GraphQL parameters are preserved', () => {
  assert.throws(() => checks(head, () => ({check_runs: [], total_count: 501})), /INCOMPLETE_REFRESH_CHECKS/);
  assert.throws(() => checks(head, () => ({check_runs: [], total_count: 1})), /INCOMPLETE_REFRESH_CHECKS/);
  assert.throws(() => checks(head, () => ({check_runs: [{id: 1}], total_count: 0})), /INCOMPLETE_REFRESH_CHECKS/);
  assert.deepEqual(checks(head, () => ({check_runs: [{id: 1}], total_count: 1})), [{id: 1}]);
});

test('completion admission excludes forks and merge events and reconciles peer PRs', () => {
  assert.equal(refreshAdmission({name: 'Build Spellbook', event: 'pull_request', head_repository: {full_name: repo}}), true);
  assert.equal(refreshAdmission({name: 'PR #12', event: 'dynamic', head_branch: 'refs/pull/12/head', head_repository: {full_name: repo}}), true);
  assert.equal(refreshAdmission({name: 'Build Spellbook', event: 'pull_request', head_repository: {full_name: 'fork/Spellbook'}}), false);
  assert.equal(refreshAdmission({name: 'Build Spellbook', event: 'merge_group', head_repository: {full_name: repo}}), false);
});

test('renamed files retain protected paths and incomplete inventories fail closed', () => {
  assert.deepEqual(changedFiles(12, () => [{filename: 'docs/new.md', previous_filename: '.github/workflows/build.yml'}]),
    ['docs/new.md', '.github/workflows/build.yml']);
  assert.throws(() => changedFiles(12, () => [{filename: null}]), /INVALID_REFRESH_FILES/);
  assert.equal(candidate({number: 12, files: []}, []).changedFilesComplete, false);
  assert.equal(candidate({number: 12, files: Array.from({length: 502}, (_, i) => `f${i}`)}, []).files.length, 500);
  assert.equal(candidate({number: 12, files: Array.from({length: 502}, (_, i) => `f${i}`)}, []).changedFilesComplete, false);
  for (const count of [499, 500, 501]) {
    const items = Array.from({length: count}, (_, i) => ({filename: `f${i}`}));
    const api = path => {
      const page = Number(path.match(/[?&]page=(\d+)/)[1]);
      assert.ok(path.includes('per_page=100'));
      return items.slice((page - 1) * 100, page * 100);
    };
    if (count === 501) assert.throws(() => changedFiles(12, api), /INCOMPLETE_REFRESH_FILES/);
    else assert.equal(changedFiles(12, api).length, count);
  }
});

const pin = '19b0e24f80fc2231bb6ee17b09e268c455a8d41d';
const policy = {repository: repo, repositoryId: 1448979947, defaultBranch: 'main', mode: 'shadow', killSwitch: false, requireFormalApproval: true};
const main = {defaultBranchRef: {name: 'main', target: {oid: head, statusCheckRollup: {state: 'SUCCESS'}}}};
const encoded = value => ({content: Buffer.from(value).toString('base64')});
const refreshFixture = ({stop = false, caller = true, parserValid = true, coverageFails = false, changePin = false,
  callerText = null, headChange = false, filesError = null, mainChange = false, mainSnapshots = null,
  mainCheckSnapshots = null, prHead = head} = {}) => {
  const calls = [];
  const policyText = JSON.stringify({...policy, ...(stop ? {killSwitch: true} : {})});
  const api = path => {
    calls.push(path);
    if (path.includes('softwarefactory-policy')) return encoded(policyText);
    if (path.includes('softwarefactory-automode')) return encoded(callerText ?? `enabled: ${caller}`);
    if (path.includes('pulls?')) return [12, 13].map(number => pull({number, head: {sha: prHead, repo: {full_name: repo}}}));
    if (/pulls\/\d+$/.test(path)) return {head: {sha: headChange ? otherHead : prHead}};
    throw new Error(`unexpected ${path}`);
  };
  const options = {factoryDir: 'fixture', verifyPin: () => changePin ? 'b'.repeat(40) : pin,
    loadFactory: async () => ({
      parseRepositoryGatePolicyJson: () => ({valid: parserValid, reason: 'INVALID_POLICY', policy: {repository: repo, baseBranch: 'main'}}),
      evaluateShadowPullRequestsForPolicy: input => {
        calls.push('evaluate');
        calls.push(input);
        return {valid: true, status: 'SHADOW_EVALUATED', active: true,
          mainHealthy: input.mainHealth.rollupState === 'SUCCESS',
          decisions: input.pullRequests.map(pr => ({number: pr.number, headSha: pr.headRefOid}))};
      }
    }),
    api, query: (query, vars) => {
      if (query.includes('defaultBranchRef')) {
        const index = calls.filter(item => item === 'main-query').length;
        calls.push('main-query');
        if (mainChange && index > 0) return {defaultBranchRef: {name: 'main', target: {oid: otherHead, statusCheckRollup: {state: 'SUCCESS'}}}};
        return mainSnapshots?.[index] ?? main;
      }
      return {pullRequest: {
        number: vars.number, headRefOid: prHead, isDraft: false, baseRefName: 'main', mergeable: 'MERGEABLE',
        mergeStateStatus: 'CLEAN', commits: {nodes: []}, reviews: {nodes: []}, reviewThreads: {nodes: []}
      }};
    },
    getChecks: sha => {
      const index = calls.filter(item => item === 'main-query').length - 1;
      calls.push(`checks:${sha}`);
      return sha === head && mainCheckSnapshots ? mainCheckSnapshots[index] ?? [] : [];
    }, getFiles: () => {
      if (filesError) throw new Error(filesError);
      return ['Spellbook/Services/DeckStore.cs'];
    },
    coverage: () => { if (coverageFails) throw new Error('coverage unavailable'); return []; },
    receiptDir: null, killSwitch: false, triggerHead: 'not-the-second-pr'
  };
  return {options, calls};
};

test('observer reconciles every same-repository PR and preserves receipt identity', async () => {
  const {options} = refreshFixture({coverageFails: true});
  const verdict = await refresh(options);
  assert.equal(verdict.repository, repo);
  assert.equal(verdict.policyCommitSha, head);
  assert.deepEqual(verdict.evaluatedHeads, [{number: 12, headSha: head}, {number: 13, headSha: head}]);
  assert.equal(verdict.decisions.length, 2);
});

test('refresh evaluates final same-SHA main health after a required check rerun fails', async () => {
  const required = {id: 4, name: 'build', app: {id: 15368}, head_sha: head, status: 'completed', conclusion: 'success'};
  const own = {id: 3, name: 'refresh-pr', app: {id: 15368}, head_sha: head, status: 'in_progress',
    details_url: 'https://github.com/Jamula/Spellbook/actions/runs/123/job/3'};
  const snapshot = (state, nodes) => ({defaultBranchRef: {name: 'main', target: {oid: head,
    statusCheckRollup: {state, contexts: {pageInfo: {hasNextPage: false}, nodes}}}}});
  const context = (name, status, conclusion) => ({__typename: 'CheckRun', name, status, conclusion});
  const initial = snapshot('SUCCESS', [context('build', 'COMPLETED', 'SUCCESS')]);
  const latest = snapshot('FAILURE', [context('build', 'COMPLETED', 'FAILURE')]);
  const {options, calls} = refreshFixture({prHead: otherHead, mainSnapshots: [initial, latest],
    mainCheckSnapshots: [[required], [own, {...required, conclusion: 'failure'}]]});
  options.runId = '123';
  const verdict = await refresh(options);
  assert.equal(verdict.mainHealthy, false);
  assert.equal(verdict.policyCommitSha, head);
  const input = calls.find(item => typeof item === 'object');
  assert.deepEqual(input.mainHealth, {headOid: head, rollupState: 'FAILURE', checksComplete: true,
    checkRuns: [{name: 'build', status: 'completed', conclusion: 'failure', appId: 15368, headSha: head}]});
  assert.equal(calls.filter(item => item === `checks:${head}`).length, 1);
  assert.ok(calls.indexOf(`checks:${head}`) > calls.lastIndexOf('main-query'));
  assert.ok(calls.indexOf('evaluate') > calls.indexOf(`checks:${head}`));
});

test('refresh uses final same-SHA rollup contexts for own-observer exclusion', async () => {
  const own = {id: 3, name: 'refresh-pr', app: {id: 15368}, head_sha: head, status: 'in_progress',
    details_url: 'https://github.com/Jamula/Spellbook/actions/runs/123/job/3'};
  const required = {id: 4, name: 'build', app: {id: 15368}, head_sha: head, status: 'completed', conclusion: 'success'};
  const context = {__typename: 'CheckRun', name: 'build', status: 'COMPLETED', conclusion: 'SUCCESS'};
  const snapshot = (state, nodes) => ({defaultBranchRef: {name: 'main', target: {oid: head,
    statusCheckRollup: {state, contexts: {pageInfo: {hasNextPage: false}, nodes}}}}});
  const ownContext = {__typename: 'CheckRun', name: 'refresh-pr', detailsUrl: own.details_url};
  const {options, calls} = refreshFixture({prHead: otherHead,
    mainSnapshots: [snapshot('PENDING', [context, {...ownContext, detailsUrl: 'other'}]), snapshot('PENDING', [context, ownContext])],
    mainCheckSnapshots: [[required], [own, required]]});
  options.runId = '123';
  const verdict = await refresh(options);
  assert.equal(verdict.mainHealthy, true);
  const input = calls.find(item => typeof item === 'object');
  assert.equal(input.mainHealth.rollupState, 'SUCCESS');
  assert.deepEqual(input.mainHealth.checkRuns.map(item => item.name), ['build']);
});

test('observer validates stops before collecting and rejects invalid policy or pin', async () => {
  for (const fixture of [{stop: true}, {caller: false}, {}]) {
    const {options, calls} = refreshFixture(fixture);
    if (Object.keys(fixture).length === 0) options.killSwitch = true;
    const verdict = await refresh(options);
    assert.equal(verdict.status, 'DISABLED_BY_POLICY');
    assert.equal(verdict.policyCommitSha, head);
    assert.ok(calls.every(path => typeof path === 'string'));
  }
  await assert.rejects(refresh(refreshFixture({parserValid: false}).options), /INVALID_REFRESH_POLICY/);
  await assert.rejects(refresh(refreshFixture({changePin: true}).options), /INVALID_FACTORY_PIN/);
  assert.equal((await refresh(refreshFixture({caller: false, callerText: 'enabled: false # emergency stop'}).options)).status, 'DISABLED_BY_POLICY');
  assert.equal((await refresh(refreshFixture({headChange: true}).options)).evaluatedHeads.length, 0);
  assert.equal((await refresh(refreshFixture({filesError: 'INCOMPLETE_REFRESH_FILES'}).options)).evaluatedHeads.length, 0);
  await assert.rejects(refresh(refreshFixture({mainChange: true}).options), /STALE_REFRESH_MAIN/);
  await assert.rejects(refresh(refreshFixture({mainChange: true, stop: true}).options), /STALE_REFRESH_MAIN/);
});

test('fails closed when an inventory is truncated', () => {
  const source = mock();
  const api = path => path.includes('/actions/workflows/')
    ? JSON.stringify(listed('workflow_runs', [run()], 101))
    : source.api(path);
  assert.throws(() => collectCoverage({api}), /INCOMPLETE_GITHUB_INVENTORY:workflow_runs/);
});
