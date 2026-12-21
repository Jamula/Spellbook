import {execFileSync} from 'node:child_process';
import {pathToFileURL} from 'node:url';
import {crc32, inflateRawSync} from 'node:zlib';

const repository = 'Jamula/Spellbook';
const component = 'spellbook';
const artifactName = 'spellbook-coverage';
const reportName = 'coverage.cobertura.xml';
const maxArchive = 32 * 1024 * 1024;
const maxReport = 8 * 1024 * 1024;
const shaPattern = /^[0-9a-f]{40}$/;

const gh = (path, binary = false) => execFileSync('gh', ['api', path], {
  encoding: binary ? 'buffer' : 'utf8',
  maxBuffer: maxArchive + 1024
});

const uint16 = (data, offset) => data.readUInt16LE(offset);
const uint32 = (data, offset) => data.readUInt32LE(offset);

export function zipEntry(data, name) {
  if (!Buffer.isBuffer(data) || data.length > maxArchive || data.length < 22) {
    throw new Error('INVALID_COVERAGE_ARCHIVE_SIZE');
  }
  let end = data.length - 22;
  while (end >= 0 && (uint32(data, end) !== 0x06054b50 ||
    end + 22 + uint16(data, end + 20) !== data.length)) end--;
  if (end < 0 || uint16(data, end + 4) !== 0 || uint16(data, end + 6) !== 0) {
    throw new Error('INVALID_COVERAGE_ARCHIVE_DIRECTORY');
  }
  const entries = uint16(data, end + 10);
  if (entries !== uint16(data, end + 8) || entries > 5000) {
    throw new Error('INVALID_COVERAGE_ARCHIVE_ENTRIES');
  }
  const start = uint32(data, end + 16);
  const size = uint32(data, end + 12);
  if (start + size !== end) throw new Error('INVALID_COVERAGE_ARCHIVE_BOUNDS');
  let position = start;
  let match = null;
  for (let index = 0; index < entries; index++) {
    if (position + 46 > end || uint32(data, position) !== 0x02014b50) {
      throw new Error('INVALID_COVERAGE_ARCHIVE_ENTRY');
    }
    const flags = uint16(data, position + 8);
    const method = uint16(data, position + 10);
    const checksum = uint32(data, position + 16);
    const compressed = uint32(data, position + 20);
    const uncompressed = uint32(data, position + 24);
    const nameLength = uint16(data, position + 28);
    const extraLength = uint16(data, position + 30);
    const commentLength = uint16(data, position + 32);
    const disk = uint16(data, position + 34);
    const local = uint32(data, position + 42);
    const next = position + 46 + nameLength + extraLength + commentLength;
    if (next > end || disk !== 0) throw new Error('INVALID_COVERAGE_ARCHIVE_ENTRY');
    const entryName = data.subarray(position + 46, position + 46 + nameLength).toString('utf8');
    if (entryName === name) {
      if (match !== null || flags & 0x41 || ![0, 8].includes(method) ||
          uncompressed > maxReport || compressed > maxArchive || local + 30 > start ||
          uint32(data, local) !== 0x04034b50) {
        throw new Error('INVALID_COVERAGE_ARCHIVE_REPORT');
      }
      const localName = uint16(data, local + 26);
      const localExtra = uint16(data, local + 28);
      const content = local + 30 + localName + localExtra;
      if (content + compressed > start) throw new Error('INVALID_COVERAGE_ARCHIVE_REPORT');
      const value = data.subarray(content, content + compressed);
      match = {method, checksum, uncompressed, value};
    }
    position = next;
  }
  if (position !== end || match === null) throw new Error('COVERAGE_REPORT_NOT_FOUND');
  const output = match.method === 8 ? inflateRawSync(match.value, {maxOutputLength: maxReport}) : match.value;
  if (output.length !== match.uncompressed || crc32(output) !== match.checksum) {
    throw new Error('INVALID_COVERAGE_ARCHIVE_CHECKSUM');
  }
  return output.toString('utf8');
}

export function coverageReport(xml, head) {
  if (!shaPattern.test(head) || typeof xml !== 'string' || xml.length > maxReport) {
    throw new Error('INVALID_COVERAGE_REPORT');
  }
  const root = xml.match(/^\s*(?:<\?xml[^?]*\?>\s*)?<coverage\b([^>]*)>/)?.[1];
  const count = name => {
    const values = [...(root ?? '').matchAll(new RegExp(`(?:^|\\s)${name}\\s*=\\s*(?:"([^"]*)"|'([^']*)')`, 'g'))];
    if (values.length !== 1) throw new Error(`INVALID_COVERAGE_${name}`);
    const text = values[0][1] ?? values[0][2];
    if (!/^\d{1,9}$/.test(text)) throw new Error(`INVALID_COVERAGE_${name}`);
    return Number(text);
  };
  if (!root) throw new Error('INVALID_COVERAGE_ROOT');
  const lineTotal = count('lines-valid');
  const lines = count('lines-covered');
  const branchTotal = count('branches-valid');
  const branches = count('branches-covered');
  if (lineTotal <= 0 || lineTotal > 100000000 || lines > lineTotal ||
      branchTotal <= 0 || branchTotal > 100000000 || branches > branchTotal ||
      !/<packages\b[^>]*>/.test(xml) || !/<class\b[^>]*\bfilename\s*=\s*["']Spellbook\/[^"']+["']/.test(xml) ||
      !/<\/coverage>\s*$/.test(xml) || /<!DOCTYPE\b|<!ENTITY\b/i.test(xml)) {
    throw new Error('INVALID_COVERAGE_REPORT');
  }
  return {component, head, lines, lineTotal, branches, branchTotal};
}

const list = (api, path, key) => {
  const data = JSON.parse(api(path));
  if (key === 'pulls') {
    if (!Array.isArray(data)) throw new Error('INCOMPLETE_GITHUB_INVENTORY:pulls');
    if (data.length < 100) return data;
    const second = JSON.parse(api(`${path}&page=2`));
    if (!Array.isArray(second) || second.length > 0) throw new Error('INCOMPLETE_GITHUB_INVENTORY:pulls');
    return data;
  }
  if (!Array.isArray(data?.[key]) || typeof data.total_count !== 'number' ||
      data.total_count !== data[key].length || data.total_count < 0) {
    throw new Error(`INCOMPLETE_GITHUB_INVENTORY:${key}`);
  }
  return data[key];
};

const isTrustedRun = (run, head) => run?.head_sha === head && run.event === 'pull_request' &&
  Number.isSafeInteger(run.id) && run.id > 0 && Number.isSafeInteger(run.run_attempt) && run.run_attempt > 0 &&
  run.head_repository?.full_name === repository && run.repository?.full_name === repository;

const instant = value => typeof value === 'string' && /^\d{4}-\d\d-\d\dT/.test(value)
  ? Date.parse(value) : NaN;

const artifactMatchesJob = (artifact, job) => {
  if (artifact.name !== artifactName || artifact.expired !== false) return false;
  if (job.started_at !== undefined || job.completed_at !== undefined) {
    const created = instant(artifact.created_at);
    const started = instant(job.started_at);
    const completed = instant(job.completed_at);
    if (!Number.isFinite(created) || !Number.isFinite(started) || !Number.isFinite(completed) ||
        created < started || created > completed) return false;
  }
  return true;
};

export function collectCoverage({api = gh, listItems = (path, key) => list(api, path, key), log = console.error} = {}) {
  const pulls = listItems(`repos/${repository}/pulls?state=open&base=main&per_page=100`, 'pulls');
  const results = [];
  for (const pr of pulls) {
    if (!Number.isSafeInteger(pr.number) || pr.number <= 0 || !shaPattern.test(pr.head?.sha) ||
        pr.base?.ref !== 'main' || pr.head?.repo?.full_name !== repository) continue;
    const head = pr.head.sha;
    const runs = listItems(`repos/${repository}/actions/workflows/build.yml/runs?head_sha=${head}&event=pull_request&per_page=100`, 'workflow_runs');
    const run = runs.filter(item => isTrustedRun(item, head))
      .sort((a, b) => b.id - a.id || b.run_attempt - a.run_attempt)[0];
    if (!run || run.status !== 'completed' || run.conclusion !== 'success') continue;
    const jobs = listItems(`repos/${repository}/actions/runs/${run.id}/jobs?per_page=100`, 'jobs');
    const coverageJob = jobs.find(job => job.name === 'Test coverage' && job.head_sha === head &&
      job.status === 'completed' && job.conclusion === 'success');
    if (!coverageJob) continue;
    const artifacts = listItems(`repos/${repository}/actions/runs/${run.id}/artifacts?per_page=100`, 'artifacts')
      .filter(item => artifactMatchesJob(item, coverageJob));
    if (artifacts.length !== 1) {
      if (artifacts.length > 1) throw new Error('DUPLICATE_COVERAGE_ARTIFACT');
      log(`Coverage artifact unavailable for PR #${pr.number} at ${head}`);
      continue;
    }
    const artifact = artifacts[0];
    if (!Number.isSafeInteger(artifact.id) || artifact.id <= 0) throw new Error('INVALID_COVERAGE_ARTIFACT');
    if (artifact.workflow_run?.head_sha !== undefined && artifact.workflow_run.head_sha !== head) {
      throw new Error('COVERAGE_ARTIFACT_HEAD_MISMATCH');
    }
    try {
      const report = coverageReport(zipEntry(api(`repos/${repository}/actions/artifacts/${artifact.id}/zip`, true), reportName), head);
      results.push({prNumber: pr.number, headSha: head, expectedComponents: [component], coverageReports: [report]});
    } catch (error) {
      if (error.message === 'COVERAGE_REPORT_NOT_FOUND' || error.message === 'INVALID_COVERAGE_ARCHIVE_CHECKSUM' ||
          error.message === 'INVALID_COVERAGE_ROOT' || error.message.startsWith('INVALID_COVERAGE_')) {
        log(`Coverage report invalid for PR #${pr.number} at ${head}: ${error.message}`);
        continue;
      }
      throw error;
    }
  }
  return results;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  console.log(JSON.stringify(collectCoverage()));
}
