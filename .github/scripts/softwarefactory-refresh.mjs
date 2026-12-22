import {execFileSync} from 'node:child_process';
import {mkdirSync, writeFileSync} from 'node:fs';
import {join} from 'node:path';
import {pathToFileURL} from 'node:url';
import {collectCoverage} from './softwarefactory-coverage.mjs';

const repo = 'Jamula/Spellbook';
const observer = 'refresh-pr';

const gh = args => JSON.parse(execFileSync('gh', ['api', ...args], {encoding: 'utf8', maxBuffer: 16 * 1024 * 1024}));
const rest = path => gh([`repos/${repo}/${path}`]);
const graphql = (query, vars) => gh(['graphql', '-f', `query=${query}`, ...Object.entries(vars)
  .flatMap(([key, value]) => [typeof value === 'number' ? '-F' : '-f', `${key}=${value}`])]).data.repository;

const check = item => ({
  name: item.name, status: String(item.status ?? '').toLowerCase(),
  conclusion: item.status === 'completed' ? String(item.conclusion ?? '').toLowerCase() : null,
  appId: item.app?.id ?? 0, headSha: item.head_sha
});

export const checks = (head, api = rest) => {
  const items = [];
  for (let page = 1; page <= 5; page++) {
    const data = api(`commits/${head}/check-runs?per_page=100&page=${page}`);
    if (!Array.isArray(data.check_runs) || typeof data.total_count !== 'number') throw new Error('INVALID_REFRESH_CHECKS');
    items.push(...data.check_runs);
    if (data.total_count > 500) throw new Error('INCOMPLETE_REFRESH_CHECKS');
    if (items.length >= data.total_count) {
      if (items.length !== data.total_count) throw new Error('INCOMPLETE_REFRESH_CHECKS');
      return items;
    }
    if (data.check_runs.length < 100) throw new Error('INCOMPLETE_REFRESH_CHECKS');
  }
  throw new Error('INCOMPLETE_REFRESH_CHECKS');
};

export function mainHealth(head, rollup, items, runId, contexts = null) {
  const own = items.filter(item => item.name === observer && item.app?.id === 15368 &&
    item.details_url === `https://github.com/${repo}/actions/runs/${runId}/job/${item.id}`);
  const others = items.filter(item => !own.includes(item));
  if (rollup === 'PENDING' && own.length === 1 && own[0].status !== 'completed' &&
      others.every(item => item.status === 'completed' && ['success', 'skipped', 'neutral'].includes(item.conclusion)) &&
      Array.isArray(contexts) && contexts.length > 0 && contexts.every(context => {
        if (context.__typename === 'CheckRun' && context.name === observer && context.detailsUrl === own[0].details_url) return true;
        if (context.__typename === 'CheckRun') return context.status === 'COMPLETED' &&
          ['SUCCESS', 'SKIPPED', 'NEUTRAL'].includes(context.conclusion);
        if (context.__typename === 'StatusContext') return context.state === 'SUCCESS';
        return false;
      })) {
    rollup = 'SUCCESS';
  }
  return {headOid: head, rollupState: rollup, checksComplete: true, checkRuns: others.map(check)};
}

const prQuery = `query($number:Int!) {
  repository(owner:"Jamula", name:"Spellbook") { pullRequest(number:$number) {
    number isDraft baseRefName headRefOid mergeable mergeStateStatus mergeQueueEntry { id }
    author { __typename login } headRepository { databaseId }
    commits(last:1) { nodes { commit { oid statusCheckRollup { state } } } }
    reviewThreads(first:100) { pageInfo { hasNextPage } nodes { isResolved } }
    reviews(first:100) { pageInfo { hasNextPage } nodes { databaseId state body commit { oid } author { __typename login } } }
    files(first:100) { pageInfo { hasNextPage } nodes { path } }
  } }
}`;

const mainQuery = `query {
  repository(owner:"Jamula", name:"Spellbook") {
    defaultBranchRef { name target { oid ... on Commit { statusCheckRollup { state contexts(first:100) { pageInfo { hasNextPage } nodes { __typename ... on CheckRun { name status conclusion detailsUrl } ... on StatusContext { state } } } } } } }
  }
}`;

export function refreshAdmission(event) {
  return event?.head_repository?.full_name === repo &&
    ((event.name === 'Build Spellbook' && event.event === 'pull_request') ||
    (event.event === 'dynamic' && event.head_branch?.startsWith('refs/pull/') &&
      event.head_branch?.endsWith('/head') &&
      (event.path === 'dynamic/github-code-scanning/codeql' || event.name?.startsWith('PR #'))));
}

export function candidate(pr, items) {
  const commit = pr.commits?.nodes?.[0]?.commit;
  return {
    number: pr.number, headRefOid: pr.headRefOid, isDraft: pr.isDraft, baseRefName: pr.baseRefName,
    headRepositoryId: pr.headRepository?.databaseId ?? null, mergeQueueEntry: pr.mergeQueueEntry ?? null,
    mergeable: pr.mergeable, mergeStateStatus: pr.mergeStateStatus, authorLogin: pr.author?.login ?? 'unknown',
    authorIsBot: pr.author?.__typename !== 'User', changedFilesComplete: !pr.files?.pageInfo?.hasNextPage,
    files: pr.files?.nodes?.map(item => item.path) ?? [],
    reviewThreadsComplete: !pr.reviewThreads?.pageInfo?.hasNextPage,
    unresolvedThreadCount: pr.reviewThreads?.nodes?.filter(item => !item.isResolved).length ?? 0,
    reviewsComplete: !pr.reviews?.pageInfo?.hasNextPage,
    reviews: (pr.reviews?.nodes ?? []).map(item => ({
      id: item.databaseId, reviewerLogin: item.author?.login, reviewerIsBot: item.author?.__typename !== 'User',
      state: item.state, commitOid: item.commit?.oid ?? null, body: item.body ?? ''
    })),
    statusCheckRollupState: commit?.oid === pr.headRefOid ? commit.statusCheckRollup?.state ?? null : null,
    checkRunsComplete: true, checkRuns: items.map(check)
  };
}

export async function refresh({factoryDir = process.env.FACTORY_DIR, triggerHead = process.env.TRIGGER_HEAD,
  runId = process.env.OBSERVER_RUN_ID, api = rest, query = graphql, coverage = collectCoverage,
  getChecks = checks, killSwitch = process.env.FACTORY_KILL_SWITCH} = {}) {
  const pin = execFileSync('git', ['-C', factoryDir, 'rev-parse', 'HEAD'], {encoding: 'utf8'}).trim();
  if (pin !== '19b0e24f80fc2231bb6ee17b09e268c455a8d41d') throw new Error('INVALID_FACTORY_PIN');
  const {evaluateShadowPullRequestsForPolicy} = await import(pathToFileURL(join(factoryDir, 'tools/engineering-factory/anti-rogue-audit.mjs')).href);
  const repository = query(mainQuery, {});
  const main = repository.defaultBranchRef;
  const raw = api(`contents/.github/softwarefactory-policy.json?ref=${main.target.oid}`);
  const policy = JSON.parse(Buffer.from(raw.content, 'base64').toString('utf8'));
  if (String(killSwitch).toLowerCase() === 'true' || policy.mode === 'disabled' || policy.killSwitch) {
    return emit({valid: true, shadow: true, readOnly: true, liveMutation: false, status: 'DISABLED_BY_POLICY',
      active: false, shadowEligibleCount: 0, enqueue: [], updateBranch: [], decisions: []});
  }
  const mainChecks = getChecks(main.target.oid);
  const pulls = api('pulls?state=open&base=main&per_page=100');
  if (!Array.isArray(pulls)) throw new Error('INVALID_REFRESH_PULLS');
  if (pulls.length >= 100) throw new Error('INCOMPLETE_REFRESH_PULLS');
  const candidates = pulls.filter(pr => pr.head?.repo?.full_name === repo);
  if (triggerHead) console.error(`Completion head ${triggerHead}; reconciling all same-repository PRs.`);
  try {
    const diagnostics = coverage();
    if (diagnostics.length) console.error(`PR-produced coverage diagnostics (not trusted for eligibility): ${JSON.stringify(diagnostics)}`);
  } catch (error) {
    console.error(`Coverage diagnostics unavailable: ${error.message}`);
  }
  const input = {
    policy, policyOptions: {expectedRepositoryId: 1448979947},
    mainHealth: mainHealth(main.target.oid, main.target.statusCheckRollup?.state ?? null, mainChecks, runId,
      main.target.statusCheckRollup?.contexts?.pageInfo?.hasNextPage ? null : main.target.statusCheckRollup?.contexts?.nodes),
    pullRequests: candidates.map(pr => {
      const details = query(prQuery, {number: pr.number}).pullRequest;
      return candidate(details, getChecks(details.headRefOid));
    }),
    coverageByPr: []
  };
  const verdict = evaluateShadowPullRequestsForPolicy(input);
  return emit(verdict);
}

function emit(verdict) {
  console.log(JSON.stringify(verdict));
  if (!verdict.valid) throw new Error(`SHADOW_EVALUATION_INVALID:${verdict.reason}`);
  if (process.env.RECEIPT_DIR) {
    mkdirSync(process.env.RECEIPT_DIR, {recursive: true});
    writeFileSync(join(process.env.RECEIPT_DIR, 'automode-shadow-receipt.json'), `${JSON.stringify(verdict)}\n`);
  }
  return verdict;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  try {
    await refresh();
  } catch (error) {
    console.error(`::warning::Shadow refresh failed: ${error.message}`);
  }
}
