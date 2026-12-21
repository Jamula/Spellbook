import assert from 'node:assert/strict';
import {crc32, deflateRawSync} from 'node:zlib';
import {test} from 'node:test';
import {collectCoverage, coverageReport, zipEntry} from '../.github/scripts/softwarefactory-coverage.mjs';

const repo = 'Jamula/Spellbook';
const head = 'a'.repeat(40);
const otherHead = 'b'.repeat(40);
const reportName = 'coverage.cobertura.xml';
const started = '2026-12-21T05:29:24Z';
const completed = '2026-12-21T05:31:00Z';
const created = '2026-12-21T05:30:50Z';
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
    const data = method === 8 ? deflateRawSync(value) : value;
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
  run_attempt: 1, head_repository: {full_name: repo}, repository: {full_name: repo}, ...overrides
});
const job = (overrides = {}) => ({
  name: 'Test coverage', head_sha: head, status: 'completed', conclusion: 'success',
  started_at: started, completed_at: completed, ...overrides
});
const artifact = (overrides = {}) => ({
  id: 2, name: 'spellbook-coverage', expired: false, created_at: created,
  workflow_run: {head_sha: head}, ...overrides
});
const listed = (key, items, total = items.length) => ({[key]: items, total_count: total});
const mock = ({pulls = [pull()], runs = [run()], jobs = [job()], artifacts = [artifact()],
  archive = zip([{name: reportName, value: report()}]), failure = null} = {}) => {
  const calls = [];
  const api = (path, binary = false) => {
    calls.push([path, binary]);
    if (failure?.path === path) throw failure.error;
    if (path.includes('/pulls?')) return JSON.stringify(pulls);
    if (path.includes('/actions/workflows/')) return JSON.stringify(listed('workflow_runs', runs));
    if (path.endsWith('/jobs?per_page=100')) return JSON.stringify(listed('jobs', jobs));
    if (path.endsWith('/artifacts?per_page=100')) return JSON.stringify(listed('artifacts', artifacts));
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
    run({id: 3, run_attempt: 2}),
    run({id: 4, run_attempt: 1}),
    run({id: 5, head_sha: otherHead, run_attempt: 3}),
    run({id: 6, event: 'push', run_attempt: 4})
  ]});
  assert.deepEqual(collectCoverage(source), [{
    prNumber: 12, headSha: head, expectedComponents: ['spellbook'], coverageReports: [{
      component: 'spellbook', head, lines: 98, lineTotal: 100, branches: 91, branchTotal: 100
    }]
  }]);
  assert.ok(source.calls.some(([path]) => path.includes('/runs/4/jobs')));
  assert.ok(!source.calls.some(([path]) => path.includes('/runs/3/jobs')));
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
});

test('Cobertura parsing rejects incomplete and unsafe measurements', () => {
  for (const invalid of [
    '<nope/>', report('101'), report('98', '101'), report('98', '0').replace('branches-valid="100"', 'branches-valid="0"'),
    report().replace('lines-covered="98"', ''), report().replace('lines-covered="98"', 'lines-covered="98" lines-covered="99"'),
    report().replace('filename="Spellbook/Services/DeckStore.cs"', ''),
    report().replace('<coverage', '<!DOCTYPE coverage [<!ENTITY bad "private">]><coverage')
  ]) {
    assert.throws(() => coverageReport(invalid, head), /INVALID_COVERAGE/);
  }
  assert.throws(() => coverageReport(report(), 'wrong'), /INVALID_COVERAGE/);
});

test('does not collect from fork, stale, failed or unrelated PR runs', () => {
  for (const overrides of [
    {pulls: [pull({head: {sha: head, repo: {full_name: 'someone/Spellbook'}}})]},
    {pulls: [pull({base: {ref: 'other'}})]},
    {runs: [run({head_sha: otherHead})]},
    {runs: [run({event: 'push'})]},
    {runs: [run({head_repository: {full_name: 'someone/Spellbook'}})]},
    {runs: [run({status: 'in_progress'})]},
    {runs: [run({conclusion: 'cancelled'})]},
    {jobs: [job({head_sha: otherHead})]},
    {jobs: [job({conclusion: 'failure'})]},
    {jobs: [job({name: 'other'})]},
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
    const source = mock({runs: [run(), run({id: 2, ...latest})]});
    assert.deepEqual(collectCoverage(source), []);
    assert.ok(!source.calls.some(([path]) => path.includes('/jobs')));
  }
});

test('surfaces permission failures and ambiguous artifact identity', () => {
  const source = mock({failure: {path: `repos/${repo}/actions/artifacts/2/zip`, error: new Error('HTTP 403')}});
  assert.throws(() => collectCoverage(source), /HTTP 403/);
  assert.throws(() => collectCoverage(mock({artifacts: [artifact(), artifact()]})), /DUPLICATE_COVERAGE_ARTIFACT/);
  assert.throws(() => collectCoverage(mock({artifacts: [artifact({workflow_run: {head_sha: otherHead}})]})), /HEAD_MISMATCH/);
  assert.throws(() => collectCoverage(mock({artifacts: [artifact({id: 0})]})), /INVALID_COVERAGE_ARTIFACT/);
});

test('fails closed when an inventory is truncated', () => {
  const source = mock();
  const api = path => path.includes('/actions/workflows/')
    ? JSON.stringify(listed('workflow_runs', [run()], 101))
    : source.api(path);
  assert.throws(() => collectCoverage({api}), /INCOMPLETE_GITHUB_INVENTORY:workflow_runs/);
});
