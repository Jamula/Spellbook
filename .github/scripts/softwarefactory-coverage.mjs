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
const measurementFiles = [
  '.github/workflows/build.yml',
  'coverage.runsettings',
  'global.json',
  'Spellbook.Tests/Spellbook.Tests.csproj',
  'Spellbook/Spellbook.csproj',
  'Spellbook.Tests/packages.lock.json',
  'Spellbook/packages.lock.json'
];
const uploadStep = 'Save test and coverage diagnostics';
const measurementSteps = [
  'Test with Cobertura coverage',
  'Summarize test results and verify tests executed',
  'Verify coverage gate boundary cases',
  'Check application coverage is at least 97% lines and 90% branches',
  uploadStep
];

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
  let output;
  try {
    output = match.method === 8 ? inflateRawSync(match.value, {maxOutputLength: maxReport}) : match.value;
  } catch {
    throw new Error('INVALID_COVERAGE_ARCHIVE_DEFLATE');
  }
  if (output.length !== match.uncompressed || crc32(output) !== match.checksum) {
    throw new Error('INVALID_COVERAGE_ARCHIVE_CHECKSUM');
  }
  return output.toString('utf8');
}

function coverageRoot(xml) {
  let position = 0;
  const skipWhitespace = () => {
    while (position < xml.length && /\s/.test(xml[position])) position++;
  };
  skipWhitespace();
  if (xml.startsWith('<?xml', position)) {
    const end = xml.indexOf('?', position + 5);
    if (end < 0 || xml[end + 1] !== '>') return null;
    position = end + 2;
    skipWhitespace();
  }
  // Consume each comment only once; nested matching can backtrack exponentially.
  while (xml.startsWith('<!--', position)) {
    const end = xml.indexOf('-->', position + 4);
    if (end < 0) return null;
    position = end + 3;
    skipWhitespace();
  }
  const end = tagEnd(xml, position);
  if (end < 0) return null;
  return xml.slice(position, end).match(/^<coverage\b([\s\S]*)$/)?.[1];
}

function tagEnd(xml, position) {
  let quote = null;
  for (let index = position; index < xml.length; index++) {
    const char = xml[index];
    if (quote) {
      if (char === quote) quote = null;
    } else if (char === '"' || char === "'") {
      quote = char;
    } else if (char === '>') {
      return index;
    }
  }
  return -1;
}

const namePattern = '[A-Za-z_][A-Za-z0-9_.:-]*';
function xmlAttributes(raw) {
  const values = new Map();
  let remaining = raw;
  while (remaining.trim()) {
    const attr = remaining.match(new RegExp(`^\\s+(${namePattern})\\s*=\\s*(?:"([^"]*)"|'([^']*)')`));
    if (!attr || values.has(attr[1])) return null;
    values.set(attr[1], attr[2] ?? attr[3]);
    remaining = remaining.slice(attr[0].length);
  }
  return values;
}

export function coverageReport(xml, head) {
  if (!shaPattern.test(head) || typeof xml !== 'string' || xml.length > maxReport) {
    throw new Error('INVALID_COVERAGE_REPORT');
  }
  const root = coverageRoot(xml);
  const attrs = root === undefined || root === null ? null : xmlAttributes(root);
  const count = name => {
    const text = attrs?.get(name);
    if (text === undefined) throw new Error(`INVALID_COVERAGE_${name}`);
    if (!/^\d{1,9}$/.test(text)) throw new Error(`INVALID_COVERAGE_${name}`);
    return Number(text);
  };
  if (root === null || root === undefined) throw new Error('INVALID_COVERAGE_ROOT');
  if (attrs === null) throw new Error('INVALID_COVERAGE_XML');
  if (/<!DOCTYPE\b|<!ENTITY\b/i.test(xml)) throw new Error('INVALID_COVERAGE_XML');
  if (!wellFormed(xml)) throw new Error('INVALID_COVERAGE_XML');
  const lineTotal = count('lines-valid');
  const lines = count('lines-covered');
  const branchTotal = count('branches-valid');
  const branches = count('branches-covered');
  if (lineTotal <= 0 || lineTotal > 100000000 || lines > lineTotal ||
      branchTotal <= 0 || branchTotal > 100000000 || branches > branchTotal ||
      !/<packages\b[^>]*>/.test(xml) || !/<class\b[^>]*\bfilename\s*=\s*["']Spellbook\/[^"']+["']/.test(xml) ||
      !/<\/coverage>\s*$/.test(xml)) {
    throw new Error('INVALID_COVERAGE_REPORT');
  }
  return {component, head, lines, lineTotal, branches, branchTotal};
}

function wellFormed(xml) {
  const stack = [];
  const names = new Set();
  const filename = new Set();
  let position = 0;
  let root = false;
  let closed = false;
  while (position < xml.length) {
    if (xml[position] !== '<') {
      const next = xml.indexOf('<', position);
      const value = xml.slice(position, next < 0 ? xml.length : next);
      if (/[<&]/.test(value) && !/^(?:[^&]|&(?:amp|lt|gt|quot|apos|#\d+|#x[\da-fA-F]+);)*$/.test(value)) return false;
      if (/\S/.test(value)) {
        if (stack.length === 0) return false;
      }
      position = next < 0 ? xml.length : next;
      continue;
    }
    if (xml.startsWith('<!--', position)) {
      const end = xml.indexOf('-->', position + 4);
      if (end < 0 || xml.slice(position + 4, end).includes('--')) return false;
      position = end + 3;
      continue;
    }
    if (xml.startsWith('<?xml', position) && !root && position === xml.search(/\S/)) {
      const end = xml.indexOf('?>', position);
      if (end < 0) return false;
      position = end + 2;
      continue;
    }
    if (xml.startsWith('<![CDATA[', position)) {
      const end = xml.indexOf(']]>', position + 9);
      if (end < 0 || stack.length === 0) return false;
      position = end + 3;
      continue;
    }
    if (xml.startsWith('</', position)) {
      const end = tagEnd(xml, position);
      const name = xml.slice(position + 2, end);
      if (end < 0 || !new RegExp(`^${namePattern}$`).test(name) || stack.pop() !== name) return false;
      if (stack.length === 0) closed = true;
      position = end + 1;
      continue;
    }
    if (xml.startsWith('<!', position) || xml.startsWith('<?', position)) return false;
    const end = tagEnd(xml, position);
    if (end < 0 || (root && stack.length === 0)) return false;
    const raw = xml.slice(position + 1, end);
    const match = raw.match(new RegExp(`^(${namePattern})(?=[\\s/]|$)`));
    if (!match) return false;
    const name = match[1];
    if (!root && (name !== 'coverage' || closed)) return false;
    root = true;
    const parent = stack.at(-1);
    if (name === 'class' && parent === 'classes') {
      const attr = xmlAttributes(raw.slice(match[0].length).replace(/\/$/, ''))?.get('filename');
      if (attr && /^Spellbook\/.+/.test(attr)) filename.add(name);
    }
    if (name === 'packages' && parent === 'coverage') names.add(name);
    if (name === 'classes' && parent === 'package') names.add(name);
    let remaining = raw.slice(match[0].length);
    if (remaining.endsWith('/')) {
      remaining = remaining.slice(0, -1);
    } else {
      stack.push(name);
    }
    const attributes = new Set();
    while (remaining.trim()) {
      const attr = remaining.match(new RegExp(`^\\s+(${namePattern})\\s*=\\s*(?:"([^"]*)"|'([^']*)')`));
      if (!attr || attributes.has(attr[1]) || /[<]/.test(attr[2] ?? attr[3]) ||
          !/^(?:[^&]|&(?:amp|lt|gt|quot|apos|#\d+|#x[\da-fA-F]+);)*$/.test(attr[2] ?? attr[3])) return false;
      attributes.add(attr[1]);
      remaining = remaining.slice(attr[0].length);
    }
    position = end + 1;
  }
  return closed && stack.length === 0 && root && names.has('packages') && names.has('classes') &&
    filename.has('class');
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

const isTrustedRun = (run, head, pr) => run?.head_sha === head && run.event === 'pull_request' &&
  Number.isSafeInteger(run.id) && run.id > 0 && Number.isSafeInteger(run.run_attempt) && run.run_attempt > 0 &&
  run.head_repository?.full_name === repository && run.repository?.full_name === repository &&
  Array.isArray(run.pull_requests) && run.pull_requests.some(item =>
    item?.number === pr.number && item.base?.ref === 'main' && item.head?.sha === head);

const instant = value => typeof value === 'string' && /^\d{4}-\d\d-\d\dT/.test(value)
  ? Date.parse(value) : NaN;

const attemptTime = run => {
  const time = instant(run.run_started_at);
  if (!Number.isFinite(time)) throw new Error('INVALID_COVERAGE_RUN_ATTEMPT_TIME');
  return time;
};

const measurementInput = path => measurementFiles.includes(path) || path.startsWith('.github/scripts/') ||
  /(?:^|\/)[^/]+\.(?:props|targets|csproj|sln|slnx)$/i.test(path) ||
  /(?:^|\/)(?:nuget\.config|packages\.config)$/i.test(path);

const measurementTree = (json, ref) => {
  const result = json(`repos/${repository}/git/trees/${ref}?recursive=1`);
  if (result?.truncated !== false || !Array.isArray(result.tree)) {
    throw new Error('INCOMPLETE_GITHUB_INVENTORY:measurement-tree');
  }
  return new Map(result.tree.filter(item => typeof item.path === 'string' && measurementInput(item.path))
    .map(item => [item.path, `${item.type}:${item.mode}:${item.sha}`]));
};

const trustedMeasurement = (json, head) => {
  const baseline = measurementTree(json, 'main');
  const proposed = measurementTree(json, head);
  return measurementFiles.every(path => baseline.has(path)) &&
    baseline.size === proposed.size &&
    [...baseline].every(([path, sha]) => proposed.get(path) === sha);
};

const trustedJob = (job, head, run) => {
  if (job.name !== 'Test coverage' || job.head_sha !== head || job.status !== 'completed' ||
      job.conclusion !== 'success' || !Array.isArray(job.steps) ||
      job.run_attempt !== run.run_attempt || instant(job.started_at) < attemptTime(run) ||
      !Number.isFinite(instant(job.started_at))) return false;
  return measurementSteps.every(name => {
    const steps = job.steps.filter(step => step.name === name);
    return steps.length === 1 && steps[0].status === 'completed' && steps[0].conclusion === 'success';
  });
};

const artifactMatchesJob = (artifact, job, run) => {
  if (artifact.name !== artifactName || artifact.expired !== false) return false;
  const step = job.steps.find(item => item.name === uploadStep);
  const created = instant(artifact.created_at);
  const started = instant(step.started_at);
  const completed = instant(step.completed_at);
  if (!Number.isFinite(created) || !Number.isFinite(started) || !Number.isFinite(completed) ||
      created < started || created > completed || created < attemptTime(run)) return false;
  return true;
};

export function collectCoverage({api = gh, listItems = (path, key) => list(api, path, key),
  json = path => JSON.parse(api(path)), log = console.error} = {}) {
  const pulls = listItems(`repos/${repository}/pulls?state=open&base=main&per_page=100`, 'pulls');
  const results = [];
  for (const pr of pulls) {
    if (!Number.isSafeInteger(pr.number) || pr.number <= 0 || !shaPattern.test(pr.head?.sha) ||
        pr.base?.ref !== 'main' || pr.head?.repo?.full_name !== repository) continue;
    try {
      const head = pr.head.sha;
      const runs = listItems(`repos/${repository}/actions/workflows/build.yml/runs?head_sha=${head}&event=pull_request&per_page=100`, 'workflow_runs')
        .filter(item => isTrustedRun(item, head, pr));
      if (runs.length > 0) attemptTime(runs[0]);
      runs.sort((a, b) => attemptTime(b) - attemptTime(a));
      if (runs.length > 1 && attemptTime(runs[0]) === attemptTime(runs[1])) {
        throw new Error('AMBIGUOUS_COVERAGE_RUN_ATTEMPTS');
      }
      const run = runs[0];
      const currentRun = process.env.COVERAGE_HEAD === head &&
        String(run?.id) === process.env.COVERAGE_RUN_ID &&
        String(run?.run_attempt) === process.env.COVERAGE_RUN_ATTEMPT;
      if (!run || (run.status !== 'completed' || run.conclusion !== 'success') && !currentRun) continue;
      if (currentRun && run.status === 'completed' && run.conclusion !== 'success') continue;
      const jobs = listItems(`repos/${repository}/actions/runs/${run.id}/attempts/${run.run_attempt}/jobs?per_page=100`, 'jobs');
      const coverageJobs = jobs.filter(job => job.name === 'Test coverage');
      if (coverageJobs.length !== 1 || !trustedJob(coverageJobs[0], head, run)) continue;
      const coverageJob = coverageJobs[0];
      if (!trustedMeasurement(json, head)) {
        log(`Coverage measurement differs from trusted main for PR #${pr.number} at ${head}`);
        continue;
      }
      const artifacts = listItems(`repos/${repository}/actions/runs/${run.id}/artifacts?per_page=100`, 'artifacts')
        .filter(item => artifactMatchesJob(item, coverageJob, run));
      if (artifacts.length !== 1) {
        if (artifacts.length > 1) throw new Error('DUPLICATE_COVERAGE_ARTIFACT');
        log(`Coverage artifact unavailable for PR #${pr.number} at ${head}`);
        continue;
      }
      const artifact = artifacts[0];
      if (!Number.isSafeInteger(artifact.id) || artifact.id <= 0) throw new Error('INVALID_COVERAGE_ARTIFACT');
      if (artifact.workflow_run?.head_sha !== head) {
        throw new Error('COVERAGE_ARTIFACT_HEAD_MISMATCH');
      }
      try {
        const report = coverageReport(zipEntry(api(`repos/${repository}/actions/artifacts/${artifact.id}/zip`, true), reportName), head);
        results.push({prNumber: pr.number, headSha: head, expectedComponents: [component], coverageReports: [report]});
      } catch (error) {
        if (error.message === 'COVERAGE_REPORT_NOT_FOUND' || error.message.startsWith('INVALID_COVERAGE_')) {
          log(`Coverage report invalid for PR #${pr.number} at ${head}: ${error.message}`);
          continue;
        }
        throw error;
      }
    } catch (error) {
      if (/^(?:AMBIGUOUS_COVERAGE_|DUPLICATE_COVERAGE_|INVALID_COVERAGE_|COVERAGE_)/.test(error.message) ||
          /\b(?:HTTP 404|Not Found)\b/i.test(error.message)) {
        log(`Coverage evidence unavailable for PR #${pr.number} at ${pr.head.sha}: ${error.message}`);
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
