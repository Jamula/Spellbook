import assert from 'node:assert/strict';
import {execFileSync, spawnSync} from 'node:child_process';
import {
  copyFileSync,
  existsSync,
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
const expectedFixture = process.env.SOFTWAREFACTORY_WIRING_EXPECTED === undefined
  ? null
  : JSON.parse(process.env.SOFTWAREFACTORY_WIRING_EXPECTED);
const read = path => readFileSync(join(wiringRoot, path), 'utf8').replace(/\r\n/g, '\n');
const policyJson = read('.github/softwarefactory-policy.json');
const policy = JSON.parse(policyJson);
const workflowPaths = {
  'reusable-automode-enqueue.yml': '.github/workflows/softwarefactory-automode.yml',
  'reusable-board-pages.yml': '.github/workflows/softwarefactory-live-board.yml',
  'reusable-kpi-telemetry.yml': '.github/workflows/softwarefactory-kpi-telemetry.yml'
};
const shadowReplayPath = '.github/workflows/softwarefactory-shadow-replay.yml';

const stripInlineYamlComment = value => {
  let quote = null;
  let escaped = false;
  for (let index = 0; index < value.length; index += 1) {
    const character = value[index];
    if (quote === '"') {
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') quote = null;
      continue;
    }
    if (quote === "'") {
      if (character === "'" && value[index + 1] === "'") index += 1;
      else if (character === "'") quote = null;
      continue;
    }
    if (character === '"' || character === "'") quote = character;
    else if (
      character === '#' &&
      (index === 0 || /[ \t]/.test(value[index - 1]))
    ) {
      return value.slice(0, index).trimEnd();
    }
  }
  return value.trimEnd();
};

const inlineYamlScalar = value => {
  const text = stripInlineYamlComment(value).trim();
  if (!text || text.includes('\n') || text.includes('\r')) return null;
  if (text.startsWith('"')) {
    let escaped = false;
    for (let index = 1; index < text.length; index += 1) {
      const character = text[index];
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') {
        if (index !== text.length - 1) return null;
        try {
          return JSON.parse(text.slice(0, index + 1));
        } catch {
          return null;
        }
      }
    }
    return null;
  }
  if (text.startsWith("'")) {
    let decoded = '';
    for (let index = 1; index < text.length; index += 1) {
      const character = text[index];
      if (character !== "'") {
        decoded += character;
        continue;
      }
      if (text[index + 1] === "'") {
        decoded += "'";
        index += 1;
        continue;
      }
      if (index === text.length - 1) return decoded;
      return null;
    }
    return null;
  }
  if (/^[|>{}\[\]*&!]/.test(text)) return null;
  if (/(?:^|[ \t]):(?:[ \t]|$)/.test(text)) return null;
  return text;
};

const yamlMappingLine = line => {
  const match = line.match(
    /^([ \t]*)(?:"((?:[^"\\]|\\.)*)"|'((?:[^']|'')*)'|([^\s:#][^:]*?))[ \t]*:[ \t]*(.*?)[ \t]*$/
  );
  if (!match) return null;
  const rawKey = match[2] === undefined
    ? match[3] === undefined ? match[4].trim() : `'${match[3].replace(/'/g, "''")}'`
    : `"${match[2]}"`;
  const key = inlineYamlScalar(rawKey);
  assert.notEqual(key, null, 'YAML mapping key must use a supported scalar');
  return {
    indent: match[1].length,
    key,
    value: match[5]
  };
};

const yamlMappingEntries = (body, key, indent) => body.split('\n')
  .map((line, lineIndex) => {
    if (line.trim() === '' || line.search(/\S/) !== indent) return null;
    assert.doesNotMatch(
      line,
      /^[ \t]*(?:\?|:)(?:[ \t]|$)/,
      `Explicit YAML key syntax is unsupported at indentation ${indent}`
    );
    const entry = yamlMappingLine(line);
    return entry === null ? null : {...entry, lineIndex};
  })
  .filter(entry => entry !== null && entry.indent === indent && entry.key === key);

const inlineMappingScalar = (body, key, indent, label) => {
  const entries = yamlMappingEntries(body, key, indent);
  assert.ok(entries.length <= 1, `${label} ${key} must not be duplicated`);
  if (entries.length === 0) return null;
  const entry = entries[0];
  const lines = body.split('\n');
  for (let index = entry.lineIndex + 1; index < lines.length; index += 1) {
    const line = lines[index];
    if (line.trim() === '' || /^[ \t]*#/.test(line)) continue;
    assert.ok(
      line.search(/\S/) <= indent,
      `${label} ${key} cannot use an unsupported scalar continuation`
    );
    break;
  }
  const value = inlineYamlScalar(entry.value);
  assert.notEqual(value, null, `${label} ${key} must use a supported inline value`);
  return value;
};

const workflowJobs = text => {
  const jobsText = text.split(/^jobs:\s*\n/m)[1];
  assert.ok(jobsText, 'Missing jobs section');
  const starts = [...jobsText.matchAll(
    /^  (?:"([^"]+)"|'([^']+)'|([\w-]+))[ \t]*:[ \t]*(.*)$/gm
  )];
  const directEntries = [...jobsText.matchAll(/^ {2}(?![ \t#])\S.*$/gm)];
  assert.equal(
    starts.length,
    directEntries.length,
    'Every job entry must use a supported two-space block job header'
  );
  return starts.map((start, index) => {
    assert.match(
      start[4],
      /^(?:#.*)?$/,
      `Job "${start[1] ?? start[2] ?? start[3]}" must use a block job mapping`
    );
    const id = start[1] ?? start[2] ?? start[3];
    const body = jobsText.slice(
      start.index + start[0].length,
      starts[index + 1]?.index ?? jobsText.length
    );
    const firstBodyLine = body.split('\n').find(line =>
      line.trim() !== '' && !/^[ \t]*#/.test(line)
    );
    assert.match(
      firstBodyLine ?? '',
      /^    (?:"[^"]+"|'[^']+'|[\w-]+)[ \t]*:/,
      `Job "${id}" must use a block job mapping`
    );
    const name = inlineMappingScalar(body, 'name', 4, `Job "${id}"`) ?? id;
    return {
      id,
      name,
      body
    };
  });
};

const workflowSteps = job => {
  const lines = job.body.split('\n');
  const stepsCandidate = lines.findIndex(line =>
    /^    (?:"steps"|'steps'|steps)[ \t]*:/.test(line)
  );
  const stepsHeader = lines.findIndex(line =>
    /^    (?:"steps"|'steps'|steps)[ \t]*:[ \t]*(?:#.*)?$/.test(line)
  );
  if (stepsCandidate >= 0 && stepsHeader < 0) {
    assert.fail(`Job "${job.id}" must use a block steps sequence`);
  }
  if (stepsHeader < 0) return [];

  const itemIndexes = [];
  let sequenceIndent = null;
  let end = lines.length;
  for (let index = stepsHeader + 1; index < lines.length; index += 1) {
    const line = lines[index];
    if (line.trim() === '' || /^[ \t]*#/.test(line)) continue;
    const indent = line.search(/\S/);
    const item = line.match(/^([ ]*)-[ \t]+/);
    const bareItem = line.match(/^([ ]*)-(?:[ \t]*#.*)?$/);
    if (bareItem && sequenceIndent !== null && bareItem[1].length === sequenceIndent) {
      assert.fail(`Job "${job.id}" step headers must contain an inline mapping field`);
    }
    if (sequenceIndent === null) {
      if (bareItem) {
        assert.fail(`Job "${job.id}" step headers must contain an inline mapping field`);
      }
      if (!item || ![4, 6].includes(item[1].length)) {
        assert.fail(`Job "${job.id}" must define a regular or indentless steps sequence`);
      }
      sequenceIndent = item[1].length;
    }
    if (item && item[1].length === sequenceIndent) {
      itemIndexes.push(index);
      continue;
    }
    if (indent <= 4) {
      end = index;
      break;
    }
  }
  assert.ok(itemIndexes.length > 0, `Job "${job.id}" must contain at least one step`);
  return itemIndexes.map((start, index) => {
    const stepLines = lines.slice(start, itemIndexes[index + 1] ?? end);
    assert.match(
      stepLines[0],
      new RegExp(`^ {${sequenceIndent}}- (?![ \\t])`),
      `Job "${job.id}" must use one space after the step indicator`
    );
    const body = `${stepLines.join('\n')}\n`;
    const firstStepContent = [
      stepLines[0].replace(new RegExp(`^ {${sequenceIndent}}-[ \\t]*`), ''),
      ...stepLines.slice(1)
    ].map(line => line.trim()).find(line => line !== '' && !line.startsWith('#'));
    assert.doesNotMatch(
      firstStepContent ?? '',
      /^(?:\{|\[|&|\*|!)/,
      `Job "${job.id}" must use plain block-style steps`
    );
    const name = body.match(
      new RegExp(
        `^(?: {${sequenceIndent}}-[ \\t]+| {${sequenceIndent + 2}})(?:"name"|'name'|name):[ \\t]*(.+?)[ \\t]*(?:#.*)?$`,
        'm'
      )
    )?.[1] ?? null;
    return {
      name,
      body
    };
  });
};

const stepFieldIndent = step => {
  const itemIndent = step.body.match(/^([ ]*)-[ \t]+/)?.[1].length;
  assert.ok(itemIndent !== undefined, 'Step body must start with a sequence item');
  return itemIndent + 2;
};

const normalizeStepMappingBody = step => {
  const lines = step.body.split('\n');
  const firstItemIndex = lines.findIndex(line => /^([ ]*)-[ \t]+/.test(line));
  assert.notEqual(firstItemIndex, -1, 'Step body must start with a sequence item');
  const itemMatch = lines[firstItemIndex].match(/^([ ]*)- ([^#\s].*)$/);
  assert.ok(
    itemMatch,
    'Step sequence headers must contain an inline mapping field after one space'
  );
  const itemIndent = itemMatch[1].length;
  lines[firstItemIndex] = lines[firstItemIndex].replace(
    new RegExp(`^ {${itemIndent}}- `),
    ' '.repeat(itemIndent + 2)
  );
  return lines.join('\n');
};

const isCheckoutStep = step => {
  const itemIndent = step.match(/^([ ]*)-[ \t]+/)?.[1].length;
  if (itemIndent === undefined) return false;
  const normalizedBody = normalizeStepMappingBody({body: step});
  const fieldIndent = itemIndent + 2;
  if (yamlMappingEntries(normalizedBody, 'uses', fieldIndent).length === 0) {
    return false;
  }
  const reference = inlineMappingScalar(normalizedBody, 'uses', fieldIndent, 'Step');
  if (reference === null) return false;
  assert.match(
    reference,
    /^[^\s#]+$/,
    'Step uses field must use a supported inline reference'
  );
  return /^actions\/checkout@[^\s#]+$/i.test(reference);
};

const usesReference = (body, indent) => {
  const reference = inlineMappingScalar(body, 'uses', indent, 'Job');
  if (reference === null) return null;
  assert.match(reference, /^[^\s#]+$/, 'Job uses field must use a supported inline reference');
  return reference;
};

const indentedBlock = (body, key, indent, allowScalarIndicator = false) => {
  const lines = body.split('\n');
  const entries = yamlMappingEntries(body, key, indent);
  assert.ok(entries.length <= 1, `${key} must not be duplicated at indentation ${indent}`);
  if (entries.length === 0) return null;
  const entry = entries[0];
  const value = stripInlineYamlComment(entry.value).trim();
  if (allowScalarIndicator) {
    if (!/^[|>]/.test(value)) return null;
  } else if (value !== '') {
    return null;
  }
  let end = entry.lineIndex + 1;
  while (end < lines.length) {
    const line = lines[end];
    if (
      line.trim() === '' ||
      (!allowScalarIndicator && /^[ \t]*#/.test(line)) ||
      line.search(/\S/) > indent
    ) {
      end += 1;
      continue;
    }
    break;
  }
  return lines.slice(entry.lineIndex + 1, end).join('\n');
};

const protectedBlockValue = (body, key, indent, label) => {
  const entries = yamlMappingEntries(body, key, indent);
  assert.ok(entries.length <= 1, `${label} ${key} must not be duplicated`);
  if (entries.length === 0) return null;
  const block = indentedBlock(body, key, indent);
  assert.notEqual(
    block,
    null,
    `${label} ${key} must use a supported block mapping`
  );
  assert.notEqual(
    block.split('\n').some(line =>
      line.trim() !== '' && !/^[ \t]*#/.test(line)
    ),
    false,
    `${label} ${key} must contain a supported block mapping`
  );
  return block;
};

const directChildIndent = (body, parentIndent, label) => {
  const indents = body.split('\n')
    .filter(line => line.trim() !== '' && !/^[ \t]*#/.test(line))
    .map(line => line.search(/\S/))
    .filter(indent => indent > parentIndent);
  assert.ok(indents.length > 0, `${label} must contain a supported child mapping`);
  return Math.min(...indents);
};

const assertCheckoutCredentialsDisabled = (step, path) => {
  if (!isCheckoutStep(step.body)) return false;
  const fieldIndent = stepFieldIndent(step);
  const inputIndent = fieldIndent + 2;
  const withBlock = indentedBlock(step.body, 'with', fieldIndent);
  assert.ok(
    withBlock,
    `${path} checkout step "${step.name ?? 'unnamed'}" must define with inputs`
  );
  const persistCredentials = scalarValue(withBlock, 'persist-credentials', inputIndent);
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
  return inlineMappingScalar(withBlock, key, 6, `Job "${job.id}" with`);
};

const effectivePolicyPath = (callerJob, reusableWorkflow) => {
  const on = indentedBlock(reusableWorkflow, 'on', 0);
  assert.ok(on, 'Reusable workflow must define workflow_call inputs');
  const workflowCall = indentedBlock(on, 'workflow_call', 2);
  assert.ok(workflowCall, 'Reusable workflow must define workflow_call inputs');
  const inputs = indentedBlock(workflowCall, 'inputs', 4);
  assert.ok(inputs, 'Reusable workflow must define workflow_call inputs');
  const pathInput = indentedBlock(inputs, 'policy_path', 6);
  assert.ok(pathInput, 'Reusable workflow must define policy_path');
  const defaultPath = protectedScalarValue(pathInput, 'default', 8, 'policy_path input');
  assert.notEqual(defaultPath, null, 'Reusable workflow policy_path must have a default');
  const effective = jobWithValue(callerJob, 'policy_path') ?? defaultPath;
  assert.equal(effective, '.github/softwarefactory-policy.json', 'Caller must select the protected policy');
  return effective;
};

const mockReadOnlyGh = (command, args, environment) => {
  const normalizedQueries = [
    'query($owner:String!,$name:String!){repository(owner:$owner,name:$name){databaseId defaultBranchRef{name target{oid ... on Commit {statusCheckRollup{state}}}}}}',
    'query($owner:String!,$name:String!){repository(owner:$owner,name:$name){databaseId defaultBranchRef{name target{oid}}}}'
  ].map(query => query.replace(/\s+/g, ''));
  const [owner, name] = environment.REPO_SLUG.split('/');
  if (command === 'gh' && args.length === 8 &&
      args[0] === 'api' && args[1] === 'graphql' && args[2] === '-f' &&
      args[3].startsWith('query=') &&
      normalizedQueries.includes(args[3].slice(6).replace(/\s+/g, '')) &&
      args[4] === '-f' && args[5] === `owner=${owner}` &&
      args[6] === '-f' && args[7] === `name=${name}`) {
    return JSON.stringify({
      data: {repository: {
        databaseId: Number(environment.REPO_ID),
        defaultBranchRef: {name: 'main', target: {
          oid: environment.MOCK_DEFAULT_BRANCH_OID,
          statusCheckRollup: {state: 'SUCCESS'}
        }}
      }}
    });
  }
  const encodedPath = environment.POLICY_PATH.split('/').map(encodeURIComponent).join('/');
  if (command === 'gh' && args.length === 2 && args[0] === 'api' &&
      args[1] === `repos/${owner}/${name}/contents/${encodedPath}?ref=${environment.MOCK_DEFAULT_BRANCH_OID}`) {
    return JSON.stringify({
      type: 'file',
      encoding: 'base64',
      content: Buffer.from(environment.MOCK_POLICY_JSON, 'utf8').toString('base64')
    });
  }
  throw new Error(`MOCK_PROVIDER_BOUNDARY_REACHED: ${command} ${args.join(' ')}`);
};

const parseGitHubOutputs = (text, label) => {
  const outputs = new Map();
  for (const line of text.replace(/\r\n/g, '\n').split('\n')) {
    if (line === '') continue;
    const separator = line.indexOf('=');
    assert.ok(separator > 0, `${label} contains an unsupported output line: ${line}`);
    const key = line.slice(0, separator);
    assert.match(key, /^[A-Za-z_][A-Za-z0-9_-]*$/, `${label} contains an invalid output key`);
    assert.equal(outputs.has(key), false, `${label} duplicates output ${key}`);
    outputs.set(key, line.slice(separator + 1));
  }
  return Object.fromEntries(outputs);
};

const assertNoChildProcessReferences = (source, label) => {
  assert.doesNotMatch(
    source,
    /(?:node:)?child_process/,
    `${label} evaluator retained an unmocked child_process reference`
  );
};

const jobNeeds = job => {
  const entry = yamlMappingEntries(job.body, 'needs', 4);
  assert.ok(entry.length <= 1, `Job "${job.id}" needs must not be duplicated`);
  if (entry.length === 0) return [];
  const value = stripInlineYamlComment(entry[0].value).trim();
  assert.notEqual(
    value,
    '',
    `Job "${job.id}" needs must use a supported inline value`
  );
  if (!value.startsWith('[')) {
    const scalar = inlineYamlScalar(value);
    assert.notEqual(
      scalar,
      null,
      `Job "${job.id}" needs must use a supported inline value`
    );
    return [scalar];
  }
  assert.match(
    value,
    /^\[[\s\S]*\]$/,
    `Job "${job.id}" needs must use a supported inline sequence`
  );
  const needs = splitFlowEntries(value.slice(1, -1))
    .map(inlineYamlScalar);
  assert.ok(
    needs.length > 0 && needs.every(need => need !== null && need !== ''),
    `Job "${job.id}" needs must use a supported inline sequence`
  );
  return needs;
};

const replaceInlineMappingScalar = (
  body,
  key,
  indent,
  value,
  label,
  appendedComment = null
) => {
  const entries = yamlMappingEntries(body, key, indent);
  assert.equal(entries.length, 1, `${label} must contain exactly one ${key} field`);
  const lines = body.split('\n');
  const line = lines[entries[0].lineIndex];
  let quote = null;
  let escaped = false;
  let separator = -1;
  for (let index = 0; index < line.length; index += 1) {
    const character = line[index];
    if (quote === '"') {
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') quote = null;
    } else if (quote === "'") {
      if (character === "'" && line[index + 1] === "'") index += 1;
      else if (character === "'") quote = null;
    } else if (character === '"' || character === "'") {
      quote = character;
    } else if (character === ':') {
      separator = index;
      break;
    }
  }
  assert.notEqual(separator, -1, `${label} ${key} must contain a mapping separator`);
  const tail = line.slice(separator + 1);
  const leadingSpace = tail.match(/^[ \t]*/)?.[0].length ?? 0;
  const valueStart = separator + 1 + leadingSpace;
  const valueText = line.slice(valueStart);
  const uncommented = stripInlineYamlComment(valueText);
  let suffix = valueText.slice(uncommented.length);
  if (appendedComment !== null && !suffix.includes('#')) {
    suffix = `${suffix} # ${appendedComment}`;
  }
  lines[entries[0].lineIndex] = `${line.slice(0, valueStart)}${value}${suffix}`;
  return lines.join('\n');
};

const assertUnconditionalWorkflowTrigger = (workflow, path, trigger, allowedTypes = null) => {
  const onBlock = indentedBlock(workflow, 'on', 0);
  assert.notEqual(onBlock, null, `${path} must use a block on mapping`);
  const entries = yamlMappingEntries(onBlock, trigger, 2);
  assert.equal(entries.length, 1, `${path} must trigger on unfiltered ${trigger}`);
  const block = indentedBlock(onBlock, trigger, 2);
  assert.notEqual(block, null, `${path} ${trigger} must use a block trigger`);
  if (allowedTypes === null) {
    assert.equal(
      block.split('\n').some(line =>
        line.trim() !== '' && !/^[ \t]*#/.test(line)
      ),
      false,
      `${path} ${trigger} trigger must not use filters`
    );
    return;
  }
  const childIndent = directChildIndent(block, 2, `${path} ${trigger}`);
  const childEntries = block.split('\n')
    .filter(line => line.trim() !== '' && line.search(/\S/) === childIndent)
    .map(yamlMappingLine)
    .filter(entry => entry !== null);
  assert.deepEqual(
    childEntries.map(entry => entry.key),
    ['types'],
    `${path} ${trigger} can only restrict supported activity types`
  );
  const typeEntries = yamlMappingEntries(block, 'types', childIndent);
  assert.equal(
    typeEntries.length,
    1,
    `${path} ${trigger} types must use one inline sequence`
  );
  const types = stripInlineYamlComment(typeEntries[0].value).trim();
  assert.equal(
    types,
    allowedTypes,
    `${path} ${trigger} must preserve all required activity types`
  );
};

const assertRequiredJobIsSingleCheck = job => {
  assert.equal(
    yamlMappingEntries(job.body, 'strategy', 4).length,
    0,
    `Required job "${job.id}" cannot use a matrix strategy`
  );
};

const proposedTreeRef = '${{ github.event.pull_request.head.sha || github.sha }}';

const isConsumerCheckoutRepository = repository =>
  repository === null ||
  repository.toLowerCase() === policy.repository.toLowerCase() ||
  /^\$\{\{\s*github\.repository\s*\}\}$/.test(repository);

const assertConsumerCheckoutTargetsProposal = (job, label, expectedRef = proposedTreeRef) => {
  const checkouts = workflowSteps(job).filter(step => isCheckoutStep(step.body)).map(step => {
    const inputs = indentedBlock(step.body, 'with', stepFieldIndent(step));
    assert.ok(inputs, `${label} checkout must define explicit with inputs`);
    const repository = protectedScalarValue(
      inputs,
      'repository',
      stepFieldIndent(step) + 2,
      `${label} checkout`
    );
    assert.ok(
      repository === null || isConsumerCheckoutRepository(repository) ||
        /^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repository),
      `${label} checkout repository must be a literal or github.repository`
    );
    const path = protectedScalarValue(inputs, 'path', stepFieldIndent(step) + 2, `${label} checkout`) ?? '.';
    assert.match(path, /^(?:\.|[A-Za-z0-9_.-]+(?:\/[A-Za-z0-9_.-]+)*)$/, `${label} checkout path must be literal`);
    const parts = path === '.' ? [] : path.split('/');
    assert.ok(parts.every(part => part !== '.' && part !== '..'), `${label} checkout path must not traverse`);
    return {step, inputs, repository, parts};
  });
  const consumerCheckouts = checkouts.filter(({repository, parts, inputs, step}) =>
    isConsumerCheckoutRepository(repository) && !(
      job.id === 'coverage' && parts.length === 1 && parts[0] === 'trusted' &&
      protectedScalarValue(inputs, 'ref', stepFieldIndent(step) + 2, `${label} checkout`) === '${{ github.event.repository.default_branch }}'
    ));
  assert.equal(
    consumerCheckouts.length,
    1,
    `${label} must check out exactly one consumer tree`
  );
  const {step, inputs, parts} = consumerCheckouts[0];
  for (const checkout of checkouts.filter(candidate => candidate !== consumerCheckouts[0])) {
    const shared = Math.min(parts.length, checkout.parts.length);
    const trusted = job.id === 'coverage' && checkout.parts.length === 1 && checkout.parts[0] === 'trusted' &&
      isConsumerCheckoutRepository(checkout.repository) &&
      protectedScalarValue(checkout.inputs, 'ref', stepFieldIndent(checkout.step) + 2, `${label} checkout`) === '${{ github.event.repository.default_branch }}';
    if (!trusted && (parts.length === 0 || shared > 0 || checkout.parts.length === 0)) assert.ok(
      !parts.slice(0, shared).every((part, index) => part === checkout.parts[index]),
      `${label} checkout destinations must not overlap the consumer tree`
    );
  }
  assert.equal(
    protectedScalarValue(
      inputs,
      'ref',
      stepFieldIndent(step) + 2,
      `${label} consumer checkout`
    ),
    expectedRef,
    `${label} consumer checkout must target the expected commit`
  );
  return parts.length === 0 ? '.' : parts.join('/');
};

const assertStepCommitBinding = (job, stepName, label) => {
  const steps = workflowSteps(job).filter(step => step.name === stepName);
  assert.equal(steps.length, 1, `${label} is missing ${stepName}`);
  const step = steps[0];
  const environment = indentedBlock(step.body, 'env', stepFieldIndent(step));
  assert.ok(environment, `${label} ${stepName} must define an environment binding`);
  assert.equal(
    protectedScalarValue(
      environment,
      'COMMIT',
      stepFieldIndent(step) + 2,
      `${label} ${stepName}`
    ),
    proposedTreeRef,
    `${label} ${stepName} must bind COMMIT to the proposed head`
  );
};

const reusableCallerJob = (text, workflow) => {
  const expected = `Jamula/SoftwareFactory/.github/workflows/${workflow}@`.toLowerCase();
  const matches = workflowJobs(text).filter(job =>
    usesReference(job.body, 4)?.toLowerCase().includes(expected)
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
  const fieldIndent = stepFieldIndent(step);
  const normalizedBody = normalizeStepMappingBody(step);
  const runEntries = yamlMappingEntries(normalizedBody, 'run', fieldIndent);
  assert.equal(
    runEntries.length,
    1,
    `Step "${step.name}" must define exactly one run scalar`
  );
  const runEntry = runEntries[0];
  const rawValue = stripInlineYamlComment(runEntry.value).trim();
  if (!/^[|>]/.test(rawValue)) {
    const followingLines = normalizedBody.split('\n').slice(runEntry.lineIndex + 1);
    for (const line of followingLines) {
      if (line.trim() === '' || /^[ \t]*#/.test(line)) continue;
      if (line.search(/\S/) <= fieldIndent) break;
      assert.fail(
        `Step "${step.name}" cannot use unsupported inline run scalar continuations`
      );
    }
    const inline = inlineYamlScalar(rawValue);
    assert.notEqual(inline, null, `Step "${step.name}" must use a supported inline run scalar`);
    return inline;
  }

  const header = rawValue[0];
  assert.doesNotMatch(
    rawValue,
    /[|>][ \t]*[1-9]/,
    `Step "${step.name}" cannot use an explicit YAML indentation indicator`
  );
  const block = indentedBlock(normalizedBody, 'run', fieldIndent, true);
  assert.ok(block !== null, `Step "${step.name}" must define a run command`);
  const blockLines = block.split('\n');
  const contentIndents = blockLines
    .filter(line => line.trim() !== '')
    .map(line => line.search(/\S/));
  assert.ok(
    contentIndents.length > 0 && contentIndents.every(indent => indent > fieldIndent),
    `Step "${step.name}" run content must be indented beneath run`
  );
  const contentIndent = Math.min(...contentIndents);
  const lines = blockLines.map(line =>
    line.trim() === '' ? '' : line.slice(contentIndent)
  );
  if (header === '|') return lines.join('\n');
  return lines.reduce((folded, line, index) => {
    if (index === 0) return line;
    if (line === '' || folded.endsWith('\n')) return `${folded}\n${line}`;
    return `${folded} ${line}`;
  }, '');
};

const protectedMultilineScripts = {
  packageBuild: `app_version=$(dotnet msbuild Spellbook/Spellbook.csproj -nologo -getProperty:Version -p:Configuration=Release)
python3 .github/release-tools/release.py package publish/wwwroot release-bundle "$COMMIT" "$RUN_ID" "$app_version" --functions functions`,
  verifyArtifact: `(cd release-bundle && sha256sum --check SHA256SUMS)
python3 .github/release-tools/release.py verify release-bundle/spellbook-site.zip "$COMMIT" --require-functions --destination release-site`,
  webkitSmoke: `python3 -m http.server 4173 --bind 127.0.0.1 --directory release-site/site >/tmp/spellbook-http.log 2>&1 &
set +e
node --test tests/browser/webkit-smoke.test.mjs >webkit-smoke.log 2>&1
status=$?
cat webkit-smoke.log
if [ "$status" -ne 0 ]; then
  {
    echo '### iPhone WebKit smoke failure'
    echo '\`\`\`text'
    cat webkit-smoke.log
    echo '\`\`\`'
  } >> "$GITHUB_STEP_SUMMARY"
fi
exit "$status"`,
  pwaMetadata: `test -s release-site/site/manifest.webmanifest
test -s release-site/site/service-worker.js
test -s release-site/site/service-worker-assets.js
test -s release-site/site/icons/spellbook.svg
test -s release-site/site/icons/spellbook-192.png
test -s release-site/site/icons/spellbook-512.png
python3 - <<'PY'
import json
from pathlib import Path
manifest = json.loads(Path("release-site/site/manifest.webmanifest").read_text())
assert manifest["display"] == "standalone"
assert manifest["start_url"] == "/" and manifest["scope"] == "/"
assert manifest["icons"] and all(
    Path("release-site/site", icon["src"].lstrip("/")).is_file()
    for icon in manifest["icons"]
)
index = Path("release-site/site/index.html").read_text()
assert 'rel="manifest"' in index
assert 'apple-mobile-web-app-title' in index
assert 'rel="apple-touch-icon"' in index
assert any(i['sizes'] == '192x192' for i in manifest['icons'])
assert any(i['sizes'] == '512x512' for i in manifest['icons'])
PY`,
  releaseIntegrity: `set -euo pipefail
(cd release-bundle && sha256sum --check SHA256SUMS)
python3 .github/release-tools/release.py verify release-bundle/spellbook-site.zip "$COMMIT" --require-functions --destination release-site
test -s release-site/site/index.html
test -s release-site/site/release-manifest.json
cmp -s release-site/release-manifest.json release-site/site/release-manifest.json
test ! -e release-site/site/functions
test -s release-site/functions/api/feedback.js
test -s "release-site/functions/api/feedback-media/[key].js"
test -s release-site/functions/api/auth/config.js
test -s release-site/functions/api/decks/index.js
test -s "release-site/functions/api/decks/[id].js"
test -s release-site/functions/api/account/export.js
test -s release-site/functions/api/account/data.js
test -s release-site/functions/api/deck-import.js`,
  wranglerBuild: `set -euo pipefail
tmp_dir=$(mktemp -d)
trap 'rm -rf "$tmp_dir"' EXIT
(
  cd release-site
  ../.github/release-tools/node_modules/.bin/wrangler pages functions build functions \\
    --build-output-directory site \\
    --outdir "$tmp_dir/worker" \\
    --output-routes-path "$tmp_dir/_routes.json"
)
test -s "$tmp_dir/_routes.json"
cat "$tmp_dir/_routes.json"
jq -e '.version == 1 and (.include | type == "array" and length > 0)' "$tmp_dir/_routes.json" >/dev/null`,
  coverageGate: `cp coverage/coverage.cobertura.xml coverage.cobertura.xml
dotnet run --project trusted/.github/scripts/CoverageChecker/CoverageChecker.csproj --configuration Release -- coverage.cobertura.xml --require-branch`
};

const assertCompleteScript = (run, expected, label) => {
  const actual = run.replace(/\n+$/, '');
  assert.equal(
    actual,
    expected,
    `${label} must execute the complete supported script without inert wrappers`
  );
};

const shellExitOperands = run => [...run.matchAll(
  /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*exit\b(?:[ \t]+([^;&|}\n]+?))?[ \t]*(?=[;&|}\n]|$)/gm
)].map(match => match[1]?.trim() ?? '');

const assertFailFastExecutionShell = (shell, label) => {
  if (shell === null || shell === 'bash' || shell === 'sh') return;

  const template = shell.match(/^(bash|sh)[ \t]+(.+?)[ \t]+\{0\}$/);
  assert.ok(
    template,
    `${label} shell must enable fail-fast behavior with an executing script template`
  );
  const tokens = template[2].split(/[ \t]+/);
  let failFast = false;
  for (let index = 0; index < tokens.length; index += 1) {
    const token = tokens[index];
    if (token === '--noprofile' || token === '--norc' ||
        token === '--nounset' || token === '--xtrace') {
      continue;
    }
    if (token === '--errexit') {
      failFast = true;
      continue;
    }
    if (/^-[eux]+$/.test(token)) {
      failFast ||= token.includes('e');
      continue;
    }
    if (/^-[eux]*o$/.test(token)) {
      failFast ||= token.includes('e');
      const option = tokens[++index];
      assert.ok(
        ['pipefail', 'errexit'].includes(option),
        `${label} shell uses an unsupported option`
      );
      failFast ||= option === 'errexit';
      continue;
    }
    assert.fail(`${label} shell uses an unsupported option or non-executing mode`);
  }
  assert.ok(failFast, `${label} shell must enable fail-fast behavior`);
};

const assertBlockingShellBehavior = (run, label, shell = null) => {
  assertFailFastExecutionShell(shell, label);
  assert.doesNotMatch(
    run,
    /(?:^|[;&|])[ \t]*set\s+\+e\b/m,
    `${label} cannot disable shell error propagation`
  );
  assert.doesNotMatch(
    run,
    /(?:^|[;&|])[ \t]*set\s+\+(?:[A-Za-z]*e[A-Za-z]*|o\s+errexit)\b/m,
    `${label} cannot disable errexit`
  );
  assert.doesNotMatch(
    run,
    /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*exit\b(?:[ \t]+[^;&|}\n]+)?[ \t]*(?=[;&|}\n]|$)/m,
    `${label} cannot convert a failed command into success or skip later validation with exit`
  );
  assert.doesNotMatch(
    run,
    /\|\|/,
    `${label} cannot ignore command failures`
  );
  assert.doesNotMatch(
    run,
    /(?:^|[;&])[ \t]*(?:if|elif)\b|\bthen\b/m,
    `${label} cannot place required validation inside a conditional`
  );
  assertNoStatusOverrideTraps(run, label);
};

const assertNoStatusOverrideTraps = (run, label) => {
  assert.doesNotMatch(
    run,
    /\btrap[ \t]+['"][^'"]*\bexit\s+0\b[^'"]*['"][ \t]+(?:EXIT|ERR)\b/,
    `${label} cannot override exit status with a trap`
  );
};

const assertWebKitStatusPropagation = (run, label) => {
  const smokeCommandPattern =
    'node[ \\t]+--test[ \\t]+[\'"]?tests\\/browser\\/webkit-smoke\\.test\\.mjs[\'"]?';
  const smokeCommandMentions = [...run.matchAll(
    new RegExp(smokeCommandPattern, 'gm')
  )];
  assert.equal(
    smokeCommandMentions.length,
    1,
    `${label} must run the smoke test exactly once`
  );
  const statusAssignments = [...run.matchAll(
    /(?:^|[;&|}]|\bthen\b|\bdo\b)[ \t]*status\s*=\s*([^;&|}\n]+?)[ \t]*(?=[;&|}\n]|$)/gm
  )]
    .map(match => match[1]);
  assert.deepEqual(statusAssignments, ['$?'], `${label} must capture status exactly once`);
  assert.doesNotMatch(
    run,
    /\b(?:export|declare|readonly|local|typeset|let)\b[^\n;&|]*\bstatus\s*=/,
    `${label} cannot write status through a declaration`
  );
  assert.doesNotMatch(
    run,
    /\bread\b[^\n;&|]*\bstatus\b/,
    `${label} cannot write status through read`
  );
  assert.doesNotMatch(
    run,
    /\$\{[ \t]*status[ \t]*:?=/,
    `${label} cannot assign status through parameter expansion`
  );
  assert.doesNotMatch(
    run,
    /(?:\bstatus[ \t]*\+\+|\+\+[ \t]*status\b|\bstatus[ \t]*--|--[ \t]*status\b)/,
    `${label} cannot increment or decrement status`
  );
  assert.match(
    run,
    new RegExp(
      `^${smokeCommandPattern}(?:[ \\t]+>{1,2}[ \\t]*[\\w.-]+(?:[ \\t]+2>&1)?)?[ \\t]*\\n[ \\t]*status[ \\t]*=[ \\t]*\\$\\?[ \\t]*$`,
      'm'
    ),
    `${label} must immediately capture the complete smoke invocation status`
  );
  const exits = shellExitOperands(run);
  assert.deepEqual(exits, ['"$status"'], `${label} must have only the final captured-status exit`);
  assertNoStatusOverrideTraps(run, label);
  assert.equal(
    run.trimEnd().split('\n').at(-1).trim(),
    'exit "$status"',
    `${label} must propagate the captured status at the end`
  );
};

const yamlFlowMappingEnd = text => {
  let quote = null;
  let escaped = false;
  let comment = false;
  let depth = 0;
  for (let index = 0; index < text.length; index += 1) {
    const character = text[index];
    if (comment) {
      if (character === '\n') comment = false;
      continue;
    }
    if (quote === '"') {
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') quote = null;
      continue;
    }
    if (quote === "'") {
      if (character === "'" && text[index + 1] === "'") index += 1;
      else if (character === "'") quote = null;
      continue;
    }
    if (character === '"' || character === "'") quote = character;
    else if (character === '#' && (index === 0 || /[\s,]/.test(text[index - 1]))) {
      comment = true;
    } else if (character === '{') {
      depth += 1;
    } else if (character === '}' && --depth === 0) {
      return index;
    }
  }
  return null;
};

const stripYamlComments = text => {
  let quote = null;
  let escaped = false;
  let comment = false;
  let result = '';
  for (let index = 0; index < text.length; index += 1) {
    const character = text[index];
    if (comment) {
      if (character === '\n') {
        comment = false;
        result += character;
      }
      continue;
    }
    if (quote === '"') {
      result += character;
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') quote = null;
      continue;
    }
    if (quote === "'") {
      result += character;
      if (character === "'" && text[index + 1] === "'") {
        result += text[index + 1];
        index += 1;
      } else if (character === "'") {
        quote = null;
      }
      continue;
    }
    if (character === '"' || character === "'") {
      quote = character;
      result += character;
    } else if (
      character === '#' &&
      (index === 0 || /[\s,]/.test(text[index - 1]))
    ) {
      comment = true;
    } else {
      result += character;
    }
  }
  return result;
};

const splitFlowEntries = text => {
  const entries = [];
  let quote = null;
  let escaped = false;
  let start = 0;
  for (let index = 0; index < text.length; index += 1) {
    const character = text[index];
    if (quote === '"') {
      if (escaped) escaped = false;
      else if (character === '\\') escaped = true;
      else if (character === '"') quote = null;
    } else if (quote === "'") {
      if (character === "'" && text[index + 1] === "'") index += 1;
      else if (character === "'") quote = null;
    } else if (character === '"' || character === "'") {
      quote = character;
    } else if (character === ',') {
      entries.push(text.slice(start, index).trim());
      start = index + 1;
    }
  }
  entries.push(text.slice(start).trim());
  assert.equal(quote, null, 'Permission flow mapping must use balanced quotes');
  return entries;
};

const yamlFlowKey = `(?:"(?:[^"\\\\]|\\\\.)*"|'(?:[^']|'')*'|[^\\s,{}:]+)`;
const yamlFlowScalar = `(?:"(?:[^"\\\\]|\\\\.)*"|'(?:[^']|'')*'|[^\\s,{}][^,{}]*?)`;
const permissionScalarValue = value => {
  const trimmed = value.trim();
  const doubleQuoted = trimmed.match(/^"([^"\\]*)"$/);
  if (doubleQuoted) return doubleQuoted[1];
  const singleQuoted = trimmed.match(/^'([^']*)'$/);
  if (singleQuoted) return singleQuoted[1];
  if (/^[A-Za-z-]+$/.test(trimmed)) return trimmed;
  return null;
};

const assertPermissionValue = (value, allowed, path, context) => {
  const parsed = permissionScalarValue(value);
  assert.notEqual(
    parsed,
    null,
    `${path} must not grant ${context} permissions through an unsupported value`
  );
  assert.ok(
    allowed.includes(parsed.toLowerCase()),
    `${path} must not grant a write permission through ${context} permissions`
  );
};

const assertPermissionFlowReadOnly = (flow, path) => {
  const body = stripYamlComments(flow.slice(1, -1));
  for (const entry of splitFlowEntries(body).filter(Boolean)) {
    const match = entry.match(
      new RegExp(`^${yamlFlowKey}[ \\t]*:[ \\t]*(${yamlFlowScalar})[ \\t]*$`)
    );
    assert.ok(
      match,
      `${path} must not grant permissions through an unsupported flow mapping`
    );
    assertPermissionValue(
      match[1],
      ['read', 'none'],
      path,
      'flow-style'
    );
  }
};

const assertNoWritePermissions = (workflow, path) => {
  const lines = workflow.split('\n');
  const headers = [0, 4].flatMap(indent =>
    yamlMappingEntries(workflow, 'permissions', indent)
  ).sort((left, right) => left.lineIndex - right.lineIndex);
  for (const header of headers) {
    const index = header.lineIndex;
    const indent = header.indent;
    const value = header.value.trim();
    if (value.startsWith('{')) {
      let flow = value;
      let end = yamlFlowMappingEnd(flow);
      let endLine = index;
      while (end === null && endLine + 1 < lines.length) {
        endLine += 1;
        flow += `\n${lines[endLine]}`;
        end = yamlFlowMappingEnd(flow);
      }
      assert.notEqual(
        end,
        null,
        `${path} must not grant permissions through an unsupported multiline flow mapping`
      );
      assert.match(
        flow.slice(end + 1),
        /^(?:[ \t]*#.*)?$/,
        `${path} must not grant permissions through an unsupported flow mapping`
      );
      assertPermissionFlowReadOnly(flow.slice(0, end + 1), path);
      continue;
    }

    if (value !== '' && !value.startsWith('#')) {
      assertPermissionValue(
        value.replace(/[ \t]+#.*$/, ''),
        ['read-all'],
        path,
        'workflow'
      );
      continue;
    }

    let childIndent = null;
    for (let child = index + 1; child < lines.length; child += 1) {
      const line = lines[child];
      if (line.trim() === '' || /^[ \t]*#/.test(line)) continue;
      const childLineIndent = line.search(/\S/);
      if (childLineIndent <= indent) break;
      childIndent ??= childLineIndent;
      if (childLineIndent !== childIndent) {
        assert.fail(`${path} must not use an unsupported nested permission mapping`);
      }
      const entry = yamlMappingLine(line);
      assert.ok(
        entry && entry.indent === childIndent,
        `${path} must use supported permission resource entries`
      );
      assertPermissionValue(
        entry.value.replace(/[ \t]+#.*$/, ''),
        ['read', 'none'],
        path,
        'resource'
      );
    }
  }
};

const scalarValue = (body, key, indent) => {
  const normalizedBody = indent >= 2
    ? body.replace(
        new RegExp(`^ {${indent - 2}}-[ \\t]+`, 'm'),
        ' '.repeat(indent)
      )
    : body;
  return inlineMappingScalar(normalizedBody, key, indent, 'Field');
};

const protectedScalarValue = (body, key, indent, label) => {
  const normalizedBody = indent >= 2
    ? body.replace(
        new RegExp(`^ {${indent - 2}}-[ \\t]+`, 'm'),
        ' '.repeat(indent)
      )
    : body;
  return inlineMappingScalar(normalizedBody, key, indent, label);
};

const effectiveStepShell = (workflow, job, step) => {
  const stepShell = protectedScalarValue(
    step.body,
    'shell',
    stepFieldIndent(step),
    `Job "${job.id}" step "${step.name ?? 'unnamed'}"`
  );
  const jobDefaults = protectedBlockValue(job.body, 'defaults', 4, `Job "${job.id}"`);
  const jobRunIndent = jobDefaults === null
    ? null
    : directChildIndent(jobDefaults, 4, `Job "${job.id}" defaults`);
  const jobRun = jobDefaults === null
    ? null
    : protectedBlockValue(jobDefaults, 'run', jobRunIndent, `Job "${job.id}" defaults`);
  const jobShell = jobRun === null
    ? null
    : protectedScalarValue(
        jobRun,
        'shell',
        directChildIndent(jobRun, jobRunIndent, `Job "${job.id}" defaults.run`),
        `Job "${job.id}" defaults.run`
      );
  const workflowDefaults = protectedBlockValue(
    workflow,
    'defaults',
    0,
    'Workflow'
  );
  const workflowRunIndent = workflowDefaults === null
    ? null
    : directChildIndent(workflowDefaults, 0, 'Workflow defaults');
  const workflowRun = workflowDefaults === null
    ? null
    : protectedBlockValue(
        workflowDefaults,
        'run',
        workflowRunIndent,
        'Workflow defaults'
      );
  const workflowShell = workflowRun === null
    ? null
    : protectedScalarValue(
        workflowRun,
        'shell',
        directChildIndent(workflowRun, workflowRunIndent, 'Workflow defaults.run'),
        'Workflow defaults.run'
      );
  return stepShell ?? jobShell ?? workflowShell;
};

const effectiveStepWorkingDirectory = (workflow, job, step) => {
  const label = `Job "${job.id}" step "${step.name ?? 'unnamed'}"`;
  const stepDirectory = protectedScalarValue(
    step.body,
    'working-directory',
    stepFieldIndent(step),
    label
  );
  const jobDefaults = protectedBlockValue(job.body, 'defaults', 4, `Job "${job.id}"`);
  const jobRun = jobDefaults === null
    ? null
    : protectedBlockValue(
        jobDefaults,
        'run',
        directChildIndent(jobDefaults, 4, `Job "${job.id}" defaults`),
        `Job "${job.id}" defaults`
      );
  const jobDirectory = jobRun === null
    ? null
    : protectedScalarValue(
        jobRun,
        'working-directory',
        directChildIndent(jobRun, 6, `Job "${job.id}" defaults.run`),
        `Job "${job.id}" defaults.run`
      );
  const workflowDefaults = protectedBlockValue(workflow, 'defaults', 0, 'Workflow');
  const workflowRun = workflowDefaults === null
    ? null
    : protectedBlockValue(
        workflowDefaults,
        'run',
        directChildIndent(workflowDefaults, 0, 'Workflow defaults'),
        'Workflow defaults'
      );
  const workflowDirectory = workflowRun === null
    ? null
    : protectedScalarValue(
        workflowRun,
        'working-directory',
        directChildIndent(workflowRun, 2, 'Workflow defaults.run'),
        'Workflow defaults.run'
      );
  const directory = stepDirectory ?? jobDirectory ?? workflowDirectory ?? '.';
  assert.doesNotMatch(directory, /\$\{\{/, `${label} working-directory must be literal`);
  assert.doesNotMatch(directory, /^(?:\/|[A-Za-z]:[\\/])/, `${label} working-directory must be relative`);
  const normalized = directory.replace(/^\.\//, '').replace(/\/+$/, '');
  const segments = normalized === '' || normalized === '.'
    ? []
    : normalized.split('/');
  assert.ok(
    segments.every(segment =>
      /^[A-Za-z0-9_.-]+$/.test(segment) && segment !== '..'
    ),
    `${label} working-directory must be a safe repository-relative path`
  );
  return segments.length === 0 ? '.' : segments.join('/');
};

const assertStepUsesConsumerCheckout = (
  workflow,
  job,
  step,
  consumerCheckoutPath,
  label
) => {
  const directory = effectiveStepWorkingDirectory(workflow, job, step);
  assert.ok(
    consumerCheckoutPath === '.' ||
      directory === consumerCheckoutPath ||
      directory.startsWith(`${consumerCheckoutPath}/`),
    `${label} working-directory must resolve within the consumer checkout`
  );
};

test('checkout detection handles named and unnamed steps', () => {
  assert.equal(isCheckoutStep('- uses: actions/checkout@0123456789abcdef'), true);
  assert.equal(isCheckoutStep('- uses: Actions/Checkout@0123456789abcdef'), true);
  assert.equal(isCheckoutStep("- uses: 'actions/checkout@0123456789abcdef'"), true);
  assert.equal(isCheckoutStep('- uses: "actions/checkout@0123456789abcdef"'), true);
  assert.equal(
    isCheckoutStep('- name: Check out source\n  uses: actions/checkout@0123456789abcdef'),
    true
  );
  assert.equal(
    isCheckoutStep("- name: Check out source\n  uses: 'actions/checkout@0123456789abcdef'"),
    true
  );
  assert.equal(
    isCheckoutStep('- name: Check out source\n  uses: "actions/checkout@0123456789abcdef"'),
    true
  );
  assert.equal(
    isCheckoutStep(`- name: Script text
  run: |
    uses: actions/checkout@0123456789abcdef`),
    false
  );
  assert.equal(
    isCheckoutStep(`- name: Nested environment
  env:
    uses: actions/checkout@0123456789abcdef`),
    false
  );
  assert.equal(isCheckoutStep("- uses: 'actions/setup-node@0123456789abcdef'"), false);
});

test('consumer checkout guard recognizes equivalent repository references', () => {
  const checkoutJob = repositories => ({
    id: 'build',
    body: `    steps:
${repositories.map((repository, index) => `      - name: Checkout ${index}
        uses: actions/checkout@0123456789abcdef
        with:
          repository: ${repository}
          ref: ${index === 0 ? proposedTreeRef : 'main'}`).join('\n')}
`
  });

  for (const repository of ['jamula/spellbook', '${{ github.repository }}', '${{github.repository}}']) {
    assert.doesNotThrow(
      () => assertConsumerCheckoutTargetsProposal(
        checkoutJob([repository]),
        'fixture job'
      )
    );
  }

  assert.throws(
    () => assertConsumerCheckoutTargetsProposal(
      checkoutJob(['Jamula/Spellbook', 'jamula/spellbook']),
      'fixture job'
    ),
    /exactly one consumer tree/
  );

  const consumer = `      - uses: actions/checkout@0123456789abcdef
        with:
          path: consumer
          ref: ${proposedTreeRef}
`;
  const external = (repository, path) => `      - uses: actions/checkout@0123456789abcdef
        with:
          repository: ${repository}
          path: ${path}
          ref: main
`;
  const job = extra => ({id: 'build', body: `    steps:\n${consumer}${extra}`});
  assert.doesNotThrow(() => assertConsumerCheckoutTargetsProposal(job(external('other/repo', 'factory')), 'fixture'));
  for (const path of ['Spellbook', 'Spellbook.Tests']) {
    const root = `      - uses: actions/checkout@0123456789abcdef
        with:
          path: .
          ref: ${proposedTreeRef}
`;
    assert.throws(() => assertConsumerCheckoutTargetsProposal(
      {id: 'build', body: `    steps:\n${root}${external('other/repo', path)}`}, 'fixture'
    ), /must not overlap/);
  }
  for (const path of ['.', 'consumer', 'consumer/nested']) {
    assert.throws(
      () => assertConsumerCheckoutTargetsProposal(job(external('other/repo', path)), 'fixture'),
      /must not overlap/
    );
  }
  assert.throws(
    () => assertConsumerCheckoutTargetsProposal(job(external('${{ inputs.repo }}', 'factory')), 'fixture'),
    /repository must be a literal/
  );
  assert.throws(
    () => assertConsumerCheckoutTargetsProposal(job(external('other/repo', '${{ inputs.path }}')), 'fixture'),
    /path must be literal/
  );
  assert.throws(
    () => workflowSteps(job(`      -   name: Extra checkout
          uses: actions/checkout@0123456789abcdef
          with:
            ref: main
            persist-credentials: true
`)),
    /one space after the step indicator/
  );

  const consumerAndExternal = {
    id: 'build',
    body: `    defaults:
      run:
        working-directory: external
    steps:
      - uses: actions/checkout@0123456789abcdef
        with:
          path: consumer
          ref: ${proposedTreeRef}
      - uses: actions/checkout@0123456789abcdef
        with:
          repository: Jamula/SoftwareFactory
          path: external
          ref: main
      - name: Build
        run: dotnet build
`
  };
  const consumerPath = assertConsumerCheckoutTargetsProposal(
    consumerAndExternal,
    'fixture job'
  );
  const protectedStep = workflowSteps(consumerAndExternal)
    .find(step => step.name === 'Build');
  assert.throws(
    () => assertStepUsesConsumerCheckout(
      'name: fixture\n',
      consumerAndExternal,
      protectedStep,
      consumerPath,
      'Build'
    ),
    /within the consumer checkout/
  );
});

test('block script extraction excludes dedented YAML comments', () => {
  const job = {id: 'script', body: `    steps:
      - name: Script
        run: |
          echo first
          # shell comment
          echo second
        # YAML comment
      # another YAML comment
      - run: echo next
`};
  const [step] = workflowSteps(job);
  assert.equal(stepRun(step), 'echo first\n# shell comment\necho second');
});

test('caller policy selection resolves the pinned default and rejects overrides', () => {
  const reusable = `on:
  workflow_call:
    inputs:
      policy_path:
        default: '.github/softwarefactory-policy.json'
`;
  const caller = value => ({id: 'evaluate', body: `    with:
      enabled: true
${value ? `      policy_path: ${value}\n` : ''}`});
  assert.equal(effectivePolicyPath(caller(), reusable), '.github/softwarefactory-policy.json');
  assert.equal(effectivePolicyPath(caller('.github/softwarefactory-policy.json'), reusable), '.github/softwarefactory-policy.json');
  assert.throws(() => effectivePolicyPath(caller('old.json'), reusable), /protected policy/);
  assert.throws(() => effectivePolicyPath(caller(), reusable.replace('.github/softwarefactory-policy.json', 'old.json')), /protected policy/);
  assert.throws(() => effectivePolicyPath(caller(), reusable.replace("        default: '.github/softwarefactory-policy.json'\n", '        type: string\n')), /must have a default/);
});

test('mock provider permits only exact read-only metadata and policy requests', () => {
  const environment = {
    REPO_SLUG: 'Jamula/Spellbook',
    REPO_ID: '123',
    POLICY_PATH: '.github/softwarefactory-policy.json',
    MOCK_DEFAULT_BRANCH_OID: 'a'.repeat(40),
    MOCK_POLICY_JSON: '{}'
  };
  const query = 'query=query($owner:String!,$name:String!){repository(owner:$owner,name:$name){databaseId defaultBranchRef{name target{oid}}}}';
  const metadata = ['api', 'graphql', '-f', query, '-f', 'owner=Jamula', '-f', 'name=Spellbook'];
  const automodeMetadata = [...metadata];
  automodeMetadata[3] = `query=
    query($owner: String!, $name: String!) {
      repository(owner: $owner, name: $name) {
        databaseId defaultBranchRef { name target { oid ... on Commit { statusCheckRollup { state } } } }
      }
    }`;
  const contents = ['api', `repos/Jamula/Spellbook/contents/.github/softwarefactory-policy.json?ref=${'a'.repeat(40)}`];
  assert.doesNotThrow(() => mockReadOnlyGh('gh', metadata, environment));
  assert.doesNotThrow(() => mockReadOnlyGh('gh', automodeMetadata, environment));
  assert.doesNotThrow(() => mockReadOnlyGh('gh', contents, environment));
  for (const [command, args] of [
    ['gh', [...metadata.slice(0, 3), 'query=mutation{deleteRepository}', ...metadata.slice(4)]],
    ['gh', [...contents, '-X', 'PUT']],
    ['gh', [...contents, '-f', 'content=x']],
    ['gh', ['api', 'repos/Jamula/Spellbook/contents/.github/softwarefactory-policy.json']],
    ['other', metadata]
  ]) {
    assert.throws(() => mockReadOnlyGh(command, args, environment), /MOCK_PROVIDER_BOUNDARY_REACHED/);
  }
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

  for (const header of ['-', '- # comment only']) {
    const malformed = {
      id: 'validate',
      body: `    steps:
      ${header}
        uses: actions/checkout@0123456789abcdef
        with:
          persist-credentials: true
`
    };
    assert.throws(
      () => workflowSteps(malformed),
      /step headers must contain an inline mapping field|one space after the step indicator/
    );
  }

  const explicitCheckout = {
    id: 'validate',
    body: `    steps:
      - name: Explicit checkout
        ? uses
        : actions/checkout@0123456789abcdef
        with:
          persist-credentials: true
`
  };
  assert.throws(
    () => isCheckoutStep(workflowSteps(explicitCheckout)[0].body),
    /Explicit YAML key syntax/
  );

  const explicitMatrix = {
    id: 'build',
    body: `    ? strategy
    : {matrix: {os: [ubuntu-latest]}}
    steps:
      - run: echo build
`
  };
  assert.throws(
    () => assertRequiredJobIsSingleCheck(explicitMatrix),
    /Explicit YAML key syntax/
  );
});

test('workflow trigger assertions scope to block on mappings and ignore comments', () => {
  const valid = `on:
  pull_request:
  # same-indent event comment
  merge_group:
run-name: |
  pull_request:
  merge_group:
jobs: {}
`;
  assert.doesNotThrow(
    () => assertUnconditionalWorkflowTrigger(valid, 'fixture.yml', 'pull_request')
  );
  assert.doesNotThrow(
    () => assertUnconditionalWorkflowTrigger(valid, 'fixture.yml', 'merge_group')
  );

  const filteredAfterComment = valid.replace(
    '  # same-indent event comment',
    '  # same-indent event comment\n    paths: [tests/**]'
  );
  assert.throws(
    () => assertUnconditionalWorkflowTrigger(
      filteredAfterComment,
      'fixture.yml',
      'pull_request'
    ),
    /must not use filters/
  );

  const inlineOn = `on: push
run-name: |
  pull_request:
  merge_group:
`;
  assert.throws(
    () => assertUnconditionalWorkflowTrigger(inlineOn, 'fixture.yml', 'pull_request'),
    /block on mapping/
  );

  const explicitBranches = `on:
  pull_request:
    ? branches
    : [main]
`;
  assert.throws(
    () => assertUnconditionalWorkflowTrigger(
      explicitBranches,
      'fixture.yml',
      'pull_request'
    ),
    /Explicit YAML key syntax|must not use filters/
  );

  const misleadingRunName = `on:
  push:
run-name: |
  pull_request:
  merge_group:
`;
  assert.throws(
    () => assertUnconditionalWorkflowTrigger(
      misleadingRunName,
      'fixture.yml',
      'pull_request'
    ),
    /must trigger on unfiltered pull_request/
  );
});

test('checkout safety recognizes equivalent block keys and rejects flow steps', () => {
  for (const usesKey of ['"uses" ', '"\\u0075ses" ', "'uses' ", 'uses ']) {
    const job = {
      id: 'validate',
      body: `    steps:
      - ${usesKey}: actions/checkout@0123456789abcdef
        "with" :
          "persist-credentials" : true
`
    };
    const [step] = workflowSteps(job);
    assert.equal(isCheckoutStep(step.body), true);
    assert.throws(
      () => assertCheckoutCredentialsDisabled(step, 'fixture.yml'),
      /must disable with\.persist-credentials/
    );
  }

  for (const unsafeStep of [
    '- &checkout {uses: actions/checkout@0123456789abcdef, with: {persist-credentials: true}}',
    '- *checkout',
    '- !checkout actions/checkout@0123456789abcdef',
    '- {uses: actions/checkout@0123456789abcdef}',
    `- {
          uses: actions/checkout@0123456789abcdef,
          with: {persist-credentials: true}
        }`,
    `- uses: actions/checkout@0123456789abcdef
        with: {persist-credentials: true}`
  ]) {
    const job = {
      id: 'validate',
      body: `    steps:
      ${unsafeStep}
`
    };
    if (unsafeStep.startsWith('- uses:')) {
      const [step] = workflowSteps(job);
      assert.throws(
        () => assertCheckoutCredentialsDisabled(step, 'fixture.yml'),
        /must define with inputs/
      );
    } else {
      assert.throws(
        () => workflowSteps(job),
        /plain block-style steps/
      );
    }
  }
});

test('checkout safety rejects unsupported block or next-line uses scalars', () => {
  for (const usesValue of ['>', '|-', '\n          actions/checkout@0123456789abcdef']) {
    const job = {
      id: 'validate',
      body: `    steps:
      - "uses" : ${usesValue}
        with:
          persist-credentials: false
`
    };
    const [step] = workflowSteps(job);
    assert.throws(
      () => isCheckoutStep(step.body),
      /Step uses (?:must use a supported inline|cannot use an unsupported scalar continuation)/
    );
  }

  const unsafeJob = {
    id: 'validate',
    body: `    steps:
      - uses: >
          actions/checkout@0123456789abcdef
        with:
          persist-credentials: true
`
  };
  assert.throws(
    () => assertCheckoutCredentialsDisabled(
      workflowSteps(unsafeJob)[0],
      'unsafe.yml'
    ),
    /Step uses (?:must use a supported inline|cannot use an unsupported scalar continuation)/
  );
});

test('workflow parsing accepts quoted job IDs and indentless steps', () => {
  for (const stepsKey of ['steps :', '"steps" :']) {
    const workflow = `jobs:
  "validate-policy":
    ${stepsKey} # proposed tree
    # comment before the first item
    - uses: actions/checkout@0123456789abcdef
      with:
        persist-credentials: false
    # comment between checkout steps
    - uses: actions/checkout@0123456789abcdef
      with:
        persist-credentials: true
`;
    const [job] = workflowJobs(workflow);
    const steps = workflowSteps(job);
    assert.equal(job.id, 'validate-policy');
    assert.equal(steps.length, 2);
    assert.equal(steps[0].name, null);
    assert.equal(assertCheckoutCredentialsDisabled(steps[0], 'fixture.yml'), true);
    assert.throws(
      () => assertCheckoutCredentialsDisabled(steps[1], 'fixture.yml'),
      /must disable with\.persist-credentials/
    );
  }

  const mixedCaseCaller = `jobs:
  evaluate:
    uses: Jamula/softwarefactory/.github/workflows/reusable-automode-enqueue.yml@aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
    with:
      enabled: true
`;
  assert.equal(
    reusableCallerJob(mixedCaseCaller, 'reusable-automode-enqueue.yml').id,
    'evaluate'
  );
});

test('workflow parsing supports quoted job name keys and decodes inline values', () => {
  const workflow = String.raw`jobs:
  "policy job":
    "name" : "Policy\u0020validation" # check name
    steps:
      - run: echo ok
  fallback:
    'name' : 'Release ''candidate'''
    steps:
      - run: echo ok
  plain:
    name : Plain job name
    steps:
      - run: echo ok
`;
  const jobs = workflowJobs(workflow);
  assert.deepEqual(
    jobs.map(job => job.name),
    ['Policy validation', "Release 'candidate'", 'Plain job name']
  );

  for (const name of [
    '"name" : >-',
    "'name':\n      unsupported",
    'name: {display: unsafe}',
    'name: [unsafe]'
  ]) {
    assert.throws(
      () => workflowJobs(`jobs:\n  unsafe:\n    ${name}\n    steps:\n      - run: echo ok\n`),
      /name (?:must use a supported inline value|cannot use an unsupported scalar continuation)/
    );
  }
});

test('workflow parsing fails closed on unsupported flow-style jobs', () => {
  for (const fixture of [
    `jobs:
  unsafe: {runs-on: ubuntu-latest, steps: [{uses: actions/checkout@v4}]}
`,
    `jobs:
  "unsafe" : {
    runs-on: ubuntu-latest,
    permissions: {contents: write},
    steps: [{uses: actions/checkout@v4}]
  }
`,
    `jobs:
  unsafe:
    {runs-on: ubuntu-latest, steps: [{uses: actions/checkout@v4}]}
`
  ]) {
    assert.throws(
      () => workflowJobs(fixture),
      /(?:block job mapping|supported two-space block job header)/
    );
  }
});

test('needs parsing supports equivalent keys and rejects unsupported values', () => {
  const workflow = `jobs:
  "deploy job":
    "needs" : ["build job", 'release "candidate"']
    steps:
      - run: echo deploy
  release:
    'needs' : "build\\u0020job"
    steps:
      - run: echo release
`;
  const jobs = workflowJobs(workflow);
  assert.deepEqual(jobNeeds(jobs[0]), ['build job', 'release "candidate"']);
  assert.deepEqual(jobNeeds(jobs[1]), ['build job']);

  for (const needs of [
    '"needs" :',
    "'needs': >-\n      build",
    'needs: |',
    'needs: {job: build}',
    'needs: *build',
    'needs: [build, ]',
    'needs: [build, {job: release}]'
  ]) {
    const job = workflowJobs(
      `jobs:\n  unsafe:\n    ${needs}\n    steps:\n      - run: echo ok\n`
    )[0];
    assert.throws(
      () => jobNeeds(job),
      /needs must use a supported inline (?:value|sequence)/
    );
  }
});

test('GitHub output parsing rejects duplicate protected keys', () => {
  assert.deepEqual(
    parseGitHubOutputs(
      'status=DISABLED_BY_POLICY\nactive=false\nshadow_eligible_count=0\n',
      'fixture output'
    ),
    {
      status: 'DISABLED_BY_POLICY',
      active: 'false',
      shadow_eligible_count: '0'
    }
  );
  assert.throws(
    () => parseGitHubOutputs(
      'status=DISABLED_BY_POLICY\nactive=false\nstatus=SHADOW_EVALUATED\n',
      'fixture output'
    ),
    /duplicates output status/
  );
});

test('embedded evaluator guard rejects static and dynamic child process imports', () => {
  assert.doesNotThrow(() =>
    assertNoChildProcessReferences(
      "import {readFileSync} from 'node:fs';",
      'fixture'
    )
  );
  for (const source of [
    "import {execFileSync} from 'child_process';",
    "import {execFileSync} from 'node:child_process';",
    "await import('child_process');",
    "await import('node:child_process');"
  ]) {
    assert.throws(
      () => assertNoChildProcessReferences(source, 'fixture'),
      /unmocked child_process reference/
    );
  }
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
  assert.doesNotThrow(() => assertNoWritePermissions(`permissions:
  contents: read
jobs:
  build:
    steps:
      - run: |
          echo "ok: done"
`, 'fixture.yml'));
  for (const fixture of [
    'permissions:\n  contents: read\n',
    '"permissions" : read-all\n',
    'permissions: "read-all"\n',
    'permissions : {contents : read, "pull-requests" : "read"}\n',
    'permissions:\n  "contents" : "read"\n'
  ]) {
    assert.doesNotThrow(() => assertNoWritePermissions(fixture, 'fixture.yml'));
  }
  assert.throws(
    () => assertNoWritePermissions('jobs:\n  validate:\n    permissions:\n      contents: "write"\n', 'fixture.yml'),
    /must not grant a write permission/
  );
  for (const fixture of [
    'permissions: write-all\n',
    'permissions: "write-all"\n',
    'permissions: {contents: write}\n',
    'permissions: {contents: "write", pull-requests: read}\n',
    'permissions: {"contents": write}\n',
    'permissions: {\'contents\': "write"}\n',
    'permissions: {contents: write,\n  pull-requests: read}\n',
    'permissions : {contents: "write-all"}\n',
    '"permissions": write-all\n',
    '"permissions" : "write-all"\n',
    "'permissions' : {\"contents\" : write}\n",
    'permissions : {\n  "contents" : "write",\n  pull-requests : read\n}\n',
    'jobs:\n  validate:\n    permissions:\n      "contents": write\n',
    'jobs:\n  validate:\n    "permissions" :\n      "contents" : "write"\n',
    'permissions:\n  contents : write\n',
    'permissions:\n  "pull-requests" : \'write-all\'\n',
    'permissions: &grants\n  contents: read\n',
    'permissions: &grants write-all\n',
    'permissions: &grants read-all\n',
    'permissions: >\n  write-all\n',
    'permissions: |\n  write-all\n',
    'permissions: "writ\\u0065-all"\n',
    'permissions: \'write\\u002dall\'\n',
    'permissions: {contents: "writ\\x65"}\n',
    'permissions: {contents: *grant}\n',
    '"\\u0070ermissions":\n  contents: write\n',
    'permissions:\n  contents: &grant write\n',
    'permissions:\n  contents: >\n    write\n',
    'jobs:\n  validate:\n    permissions: *grants\n'
  ]) {
    assert.throws(
      () => assertNoWritePermissions(fixture, 'fixture.yml'),
      /must not grant/
    );
  }
});

test('inline mapping replacement decodes keys and retains comments', () => {
  const quoted = `with:
  "enabled" : true # keep this
`;
  assert.equal(
    replaceInlineMappingScalar(
      quoted,
      'enabled',
      2,
      'false',
      'caller fixture',
      'replacement'
    ),
    `with:
  "enabled" : false # keep this
`
  );

  const spaced = `with:
  enabled : true
`;
  assert.equal(
    replaceInlineMappingScalar(
      spaced,
      'enabled',
      2,
      'false',
      'caller fixture',
      'emergency stop'
    ),
    `with:
  enabled : false # emergency stop
`
  );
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
    () => assertBlockingShellBehavior(`echo setup; set +eu\n${requiredCommand}\necho done`, 'fixture step'),
    /disable errexit/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`echo setup; set +o errexit\n${requiredCommand}\necho done`, 'fixture step'),
    /disable errexit/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand}; exit 0\necho done`, 'fixture step'),
    /convert a failed command into success/
  );
  for (const operand of ['', ' 0', ' "$?"']) {
    assert.throws(
      () => assertBlockingShellBehavior(
        `cp coverage.cobertura.xml coverage.cobertura.xml\nexit${operand}\ndotnet run --project CoverageChecker`,
        'coverage fixture'
      ),
      /skip later validation with exit/
    );
  }
  assert.throws(
    () => assertBlockingShellBehavior(`${requiredCommand} || true; echo done`, 'fixture step'),
    /ignore command failures/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`{ ${requiredCommand}; } || :`, 'fixture step'),
    /ignore command failures/
  );
  assert.throws(
    () => assertBlockingShellBehavior(`{ ${requiredCommand}; } || true\necho done`, 'fixture step'),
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
  for (const shell of [
    'bash -en {0}',
    'bash --noexec -e {0}',
    'bash -c "exit 0" {0}',
    'bash -e',
    'echo bash -e {0}'
  ]) {
    assert.throws(
      () => assertFailFastExecutionShell(shell, 'fixture step'),
      /executing script template|unsupported option|must enable fail-fast/
    );
  }

  const webKitRun = `python3 -m http.server 4173 &
node --test tests/browser/webkit-smoke.test.mjs
status=$?
exit "$status"`;
  assert.doesNotThrow(() =>
    assertWebKitStatusPropagation(
      webKitRun.replace(
        'node --test tests/browser/webkit-smoke.test.mjs',
        'node --test tests/browser/webkit-smoke.test.mjs >webkit-smoke.log 2>&1'
      ),
      'WebKit fixture step'
    )
  );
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
  for (const earlyExit of ['exit', 'exit "$?"']) {
    assert.throws(
      () => assertWebKitStatusPropagation(
        webKitRun.replace(
          'node --test tests/browser/webkit-smoke.test.mjs',
          `${earlyExit}\nnode --test tests/browser/webkit-smoke.test.mjs`
        ),
        'WebKit fixture step'
      ),
      /only the final captured-status exit/
    );
  }
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace(
        'node --test tests/browser/webkit-smoke.test.mjs',
        'node --test tests/browser/webkit-smoke.test.mjs | cat'
      ),
      'WebKit fixture step'
    ),
    /complete smoke invocation status/
  );
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace(
        'status=$?',
        'node --test tests/browser/webkit-smoke.test.mjs | cat\nstatus=$?'
      ),
      'WebKit fixture step'
    ),
    /run the smoke test exactly once/
  );
  assert.throws(
    () => assertWebKitStatusPropagation(
      webKitRun.replace('status=$?', 'cat webkit-smoke.log\nstatus=$?'),
      'WebKit fixture step'
    ),
    /immediately capture the complete smoke invocation status/
  );
  for (const mutation of [
    'export status=0',
    'declare status=0',
    'let status=0',
    'read -r status <<< 0'
  ]) {
    assert.throws(
      () => assertWebKitStatusPropagation(
        webKitRun.replace('exit "$status"', `${mutation}\nexit "$status"`),
        'WebKit fixture step'
      ),
      /cannot write status/
    );
  }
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
  assert.throws(
    () => assertWebKitStatusPropagation(
      `trap 'exit 0' EXIT\n${webKitRun}`,
      'WebKit fixture step'
    ),
    /override exit status with a trap/
  );
});

test('step run extraction preserves blank lines and rejects folded scalars', () => {
  const inlineFirst = {
    name: 'Inline first',
    body: `      - run: node --test tests/media-video.test.mjs
        name: Inline first
`
  };
  assert.equal(
    stepRun(inlineFirst),
    'node --test tests/media-video.test.mjs'
  );

  const escapedInlineFirst = {
    name: 'Escaped inline first',
    body: `      - "r\\u0075n": node --test tests/storage.test.mjs
        name: Escaped inline first
`
  };
  assert.equal(
    stepRun(escapedInlineFirst),
    'node --test tests/storage.test.mjs'
  );

  const literal = {
    name: 'Literal',
    body: `      - name: Literal
        run: |
          echo setup

          node --test tests/media-video.test.mjs
`
  };
  assert.equal(
    stepRun(literal),
    'echo setup\n\nnode --test tests/media-video.test.mjs\n'
  );

  const folded = {
    name: 'Folded',
    body: `      - name: Folded
        run: >-
          echo setup
          node --test tests/media-video.test.mjs
`
  };
  assert.equal(
    stepRun(folded),
    'echo setup node --test tests/media-video.test.mjs\n'
  );

  const continuedInline = {
    name: 'Continued inline',
    body: `      - name: Continued inline
        run: node --test tests/media-video.test.mjs
          || true
`
  };
  assert.throws(
    () => stepRun(continuedInline),
    /unsupported inline run scalar continuations/
  );
});

test('protected multiline scripts reject command text hidden in inert wrappers', () => {
  const uncalledShellFunction = `verify_release() {
${protectedMultilineScripts.releaseIntegrity}
}
echo skipped`;
  const discardedHeredoc = `cat >/dev/null <<'DISCARDED'
${protectedMultilineScripts.releaseIntegrity}
DISCARDED
echo skipped`;
  const pwaLines = protectedMultilineScripts.pwaMetadata.split('\n');
  const pythonHeredoc = pwaLines.indexOf("python3 - <<'PY'");
  const pythonBody = pwaLines.slice(pythonHeredoc + 1, -1);
  const uncalledPythonFunction = `${pwaLines.slice(0, pythonHeredoc + 1).join('\n')}
def verify_metadata():
${pythonBody.map(line => `    ${line}`).join('\n')}
PY`;

  assert.throws(
    () => assertCompleteScript(
      uncalledShellFunction,
      protectedMultilineScripts.releaseIntegrity,
      'release fixture'
    ),
    /complete supported script without inert wrappers/
  );
  assert.throws(
    () => assertCompleteScript(
      discardedHeredoc,
      protectedMultilineScripts.releaseIntegrity,
      'release fixture'
    ),
    /complete supported script without inert wrappers/
  );
  assert.throws(
    () => assertCompleteScript(
      uncalledPythonFunction,
      protectedMultilineScripts.pwaMetadata,
      'PWA fixture'
    ),
    /complete supported script without inert wrappers/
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

  const flexibleEscapedDefaults = `jobs:
  build:
    "def\\u0061ults" :
        "r\\u0075n" :
            "shell" : bash -e {0}
    steps:
      - run: dotnet build
`;
  const [jobWithFlexibleShell] = workflowJobs(flexibleEscapedDefaults);
  assert.equal(
    effectiveStepShell(
      flexibleEscapedDefaults,
      jobWithFlexibleShell,
      workflowSteps(jobWithFlexibleShell)[0]
    ),
    'bash -e {0}'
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

test('effective shell rejects unsupported defaults and scalar shell forms', () => {
  const parseFixture = workflow => {
    const job = workflowJobs(workflow)[0];
    return () => effectiveStepShell(workflow, job, workflowSteps(job)[0]);
  };
  const supported = `defaults:
  "run" :
    "shell" : "bash -e \u007b0\u007d"
jobs:
  build:
    "defaults" :
      "run" :
        "shell" : 'bash -eo pipefail {0}'
    steps:
      - name: Build
        run: dotnet build
`;
  assert.equal(
    parseFixture(supported)(),
    'bash -eo pipefail {0}'
  );

  for (const workflow of [
    `defaults: {run: {shell: bash -e {0}}}
jobs:
  build:
    steps:
      - run: dotnet build
`,
    `defaults:
  run: {shell: bash -e {0}}
jobs:
  build:
    steps:
      - run: dotnet build
`,
    `jobs:
  build:
    defaults: {run: {shell: bash -e {0}}}
    steps:
      - run: dotnet build
`,
    `jobs:
  build:
    defaults:
      run: {shell: bash -e {0}}
    steps:
      - run: dotnet build
`
  ]) {
    assert.throws(
      parseFixture(workflow),
      /must use a supported block mapping/
    );
  }

  for (const shellField of [
    'shell:\n          bash -e {0}',
    'shell: >-\n          bash -e {0}',
    'shell: [bash, -e, "{0}"]',
    'shell: {command: bash -e {0}}'
  ]) {
    assert.throws(
      parseFixture(`jobs:
  build:
    steps:
      - ${shellField}
        run: dotnet build
`),
      /shell (?:must use a supported inline value|cannot use an unsupported scalar continuation)/
    );
  }

  for (const workflow of [
    `defaults:
  run:
    shell:
      bash -e {0}
jobs:
  build:
    steps:
      - run: dotnet build
`,
    `defaults:
  run:
    shell: [bash, -e, "{0}"]
jobs:
  build:
    steps:
      - run: dotnet build
`,
    `jobs:
  build:
    defaults:
      run:
        shell: >-
          bash -e {0}
    steps:
      - run: dotnet build
`,
    `jobs:
  build:
    defaults:
      run:
        shell: {command: bash -e {0}}
    steps:
      - run: dotnet build
`
  ]) {
    assert.throws(
      parseFixture(workflow),
      /shell (?:must use a supported inline value|cannot use an unsupported scalar continuation)/
    );
  }

  assert.throws(
    parseFixture(`jobs:
  build:
    defaults: {run: {shell: bash -e {0}}}
    steps:
      - shell: bash -e {0}
        run: dotnet build
`),
    /must use a supported block mapping/
  );

  assert.throws(
    parseFixture(`jobs:
  build:
    steps:
      - run: dotnet build
        shell: bash
          -n {0}
`),
    /shell must use a supported inline value|scalar continuation/
  );
});

test('protected condition fields support quoted keys and reject multiline values', () => {
  assert.equal(
    protectedScalarValue('        "if": false\n', 'if', 8, 'fixture step'),
    'false'
  );
  assert.equal(
    protectedScalarValue('        "continue-on-error": true\n', 'continue-on-error', 8, 'fixture step'),
    'true'
  );
  assert.throws(
    () => protectedScalarValue('        "if":\n          false\n', 'if', 8, 'fixture step'),
    /(?:must use a supported inline value|cannot use an unsupported scalar continuation)/
  );

  const firstKeyStep = `      - if: false
        name: Coverage gate
        continue-on-error: true
`;
  assert.equal(
    protectedScalarValue(firstKeyStep, 'if', 8, 'fixture step'),
    'false'
  );
  assert.equal(
    protectedScalarValue(
      `      - continue-on-error: true
        name: Coverage gate
`,
      'continue-on-error',
      8,
      'fixture step'
    ),
    'true'
  );
  assert.equal(
    workflowSteps({
      id: 'coverage',
      body: `    steps:
${firstKeyStep}`
    })[0].name,
    'Coverage gate'
  );
  assert.throws(
    () => protectedScalarValue(
      `      - "if":
          false
        name: Coverage gate
`,
      'if',
      8,
      'fixture step'
    ),
    /(?:must use a supported inline value|cannot use an unsupported scalar continuation)/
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
  if (expectedFixture !== null) {
    assert.equal(policy.mode, expectedFixture.mode);
    assert.equal(policy.killSwitch, expectedFixture.killSwitch);
    assert.deepEqual(configuration.callers, expectedFixture.callers);
  }
});

test('consumer app uses the bundled runtime patch for locked restore', () => {
  const project = readFileSync(join(root, 'Spellbook/Spellbook.csproj'), 'utf8');
  const globalJson = JSON.parse(
    readFileSync(join(root, 'global.json'), 'utf8')
  );
  assert.equal(globalJson.sdk.version, '10.0.404');
  assert.match(project, /<RuntimeFrameworkVersion>10\.0\.15<\/RuntimeFrameworkVersion>/);
  assert.match(
    project,
    /<Target Name="PinBundledWorkloadPacks" BeforeTargets="ProcessFrameworkReferences">/
  );
  assert.match(project, /ILLinkPackVersion="10\.0\.15"/);
  assert.match(project, /WebAssemblySdkPackVersion="10\.0\.15"/);
});

test('all factory callers use one immutable matching pin and valid independent enablement', () => {
  const pins = [];
  for (const [workflow, path] of Object.entries(workflowPaths)) {
    const text = read(path);
    const job = reusableCallerJob(text, workflow);
    const use = usesReference(job.body, 4)?.match(
      new RegExp(
        `^Jamula/SoftwareFactory/\\.github/workflows/${workflow.replace('.', '\\.')}@([0-9a-f]{40})$`,
        'i'
      )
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

test('issue intake caller is installed, separately pinned, and disabled at rest', () => {
  const path = '.github/workflows/softwarefactory-issue-intake.yml';
  const text = read(path);
  const pin = 'e8f4f8199344403b22ccec22cb370251a2225f20';
  const job = reusableCallerJob(text, 'reusable-issue-intake.yml');
  assert.equal(job.id, 'intake');
  assert.equal(
    usesReference(job.body, 4),
    `Jamula/SoftwareFactory/.github/workflows/reusable-issue-intake.yml@${pin}`
  );
  assert.equal(jobWithValue(job, 'factory_ref'), pin);
  assert.equal(
    inlineMappingScalar(job.body, 'if', 4, 'issue intake'),
    "(github.event_name != 'workflow_dispatch' || github.ref == format('refs/heads/{0}', github.event.repository.default_branch)) && vars.FACTORY_ISSUE_INTAKE_ENABLED == 'true' && vars.FACTORY_KILL_SWITCH != 'true'"
  );
  if (expectedFixture === null) {
    assert.equal(policy.mode, 'shadow');
    assert.equal(policy.killSwitch, false);
  }
  assert.equal(workflowPaths['reusable-issue-intake.yml'], undefined);
  assert.doesNotMatch(text, /actions\/checkout|\.mjs|\.cs\b|pull_request_target|secrets:/);
  assert.doesNotMatch(text, /FACTORY_ISSUE_INTAKE_ENABLED:\s*'?true'?/);
  assert.match(text, /^  queue: max$/m);
  assert.match(text, /^permissions:\n  contents: read$/m);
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
  for (const trigger of ['pull_request', 'merge_group']) {
    assertUnconditionalWorkflowTrigger(build, 'build.yml', trigger);
  }
  const requiredJobChecks = new Map([
    ['build', 'build'],
    ['coverage', 'Test coverage'],
    ['webkit-smoke', 'webkit-smoke'],
    ['ios-safari-compat', 'ios-safari-compat'],
    ['release-readiness', 'release-readiness']
  ]);
  const consumerCheckoutPaths = new Map();
  for (const [jobId, check] of requiredJobChecks) {
    assert.ok(policy.checks.some(candidate => candidate.name === check), `Missing policy check: ${check}`);
    const job = jobs.find(candidate => candidate.id === jobId);
    assert.ok(job, `build.yml is missing required job: ${jobId}`);
    assert.equal(job.name, check, `${jobId} must emit required check: ${check}`);
    assertRequiredJobIsSingleCheck(job);
    consumerCheckoutPaths.set(
      jobId,
      assertConsumerCheckoutTargetsProposal(job, `${jobId} job`)
    );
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
        },
        {
          name: 'Package exact build with integrity metadata',
          command: /^python3\s+\.github\/release-tools\/release\.py\s+package\s+publish\/wwwroot\s+release-bundle\s+["']?\$COMMIT["']?\s+["']?\$RUN_ID["']?\s+["']?\$app_version["']?\s+--functions\s+functions\s*$/m,
          script: protectedMultilineScripts.packageBuild
        }
      ]
    },
    {
      id: 'webkit-smoke',
      needs: ['build'],
      steps: [
        {
          name: 'Verify and extract build',
          command: /^python3\s+\.github\/release-tools\/release\.py\s+verify\s+release-bundle\/spellbook-site\.zip\s+["']?\$COMMIT["']?\s+--require-functions\s+--destination\s+release-site\s*$/m,
          script: protectedMultilineScripts.verifyArtifact
        },
        {
          name: 'Run iPhone WebKit smoke against published static output',
          command: /^node\s+--test\s+['"]?tests\/browser\/webkit-smoke\.test\.mjs['"]?(?:\s+>+\s*[\w.-]+(?:\s+2>&1)?)?\s*$/m,
          script: protectedMultilineScripts.webkitSmoke,
          preservesStatus: true
        }
      ]
    },
    {
      id: 'ios-safari-compat',
      needs: ['build'],
      steps: [
        {
          name: 'Verify and extract build',
          command: /^python3\s+\.github\/release-tools\/release\.py\s+verify\s+release-bundle\/spellbook-site\.zip\s+["']?\$COMMIT["']?\s+--require-functions\s+--destination\s+release-site\s*$/m,
          script: protectedMultilineScripts.verifyArtifact
        },
        {
          name: 'Verify iPhone PWA metadata',
          command: /^python3\s+-\s*<<\s*['"]?PY['"]?\s*$/m,
          script: protectedMultilineScripts.pwaMetadata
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
          command: /^python3\s+['"]?\.github\/release-tools\/release\.py['"]?\s+verify\s+['"]?release-bundle\/spellbook-site\.zip['"]?\s+['"]?\$COMMIT['"]?\s+--require-functions\s+--destination\s+['"]?release-site['"]?\s*$/m,
          script: protectedMultilineScripts.releaseIntegrity
        },
        {
          name: 'Verify Wrangler compiles packaged Pages Functions',
          command: /^[ \t]*['"]?\.?\.?\/\.github\/release-tools\/node_modules\/\.bin\/wrangler['"]?\s+pages\s+functions\s+build\s+functions\s+\\?\s*$/m,
          script: protectedMultilineScripts.wranglerBuild
        }
      ]
    }
  ];
  for (const expected of blockingJobs) {
    const job = jobs.find(candidate => candidate.id === expected.id);
    assert.ok(job, `Missing blocking job: ${expected.id}`);
    assert.equal(
      protectedScalarValue(job.body, 'if', 4, `${expected.id} job`),
      expected.condition ?? null,
      `${expected.id} has an unexpected job condition`
    );
    assert.deepEqual(
      jobNeeds(job),
      expected.needs,
      `${expected.id} has an unexpected dependency graph`
    );
    assert.equal(
      protectedScalarValue(job.body, 'continue-on-error', 4, `${expected.id} job`),
      null,
      `${expected.id} failures must propagate`
    );
    for (const expectedStep of expected.steps) {
      const step = workflowSteps(job).find(candidate => candidate.name === expectedStep.name);
      assert.ok(step, `${expected.id} is missing substantive step: ${expectedStep.name}`);
      const fieldIndent = stepFieldIndent(step);
      assert.equal(
        protectedScalarValue(
          step.body,
          'if',
          fieldIndent,
          `${expected.id} step "${expectedStep.name}"`
        ),
        null,
        `${expected.id} step "${expectedStep.name}" cannot be conditionally disabled`
      );
      assert.equal(
        protectedScalarValue(
          step.body,
          'continue-on-error',
          fieldIndent,
          `${expected.id} step "${expectedStep.name}"`
        ),
        null,
        `${expected.id} step "${expectedStep.name}" failures must propagate`
      );
      const run = stepRun(step);
      assert.equal(
        expectedStep.script !== undefined || run.trim().split('\n').length === 1,
        true,
        `${expected.id} step "${expectedStep.name}" must be one complete command unless explicitly multiline`
      );
      assert.match(
        run,
        expectedStep.command,
        `${expected.id} step "${expectedStep.name}" must execute its intended command`
      );
      if (expectedStep.script !== undefined) {
        assertCompleteScript(
          run,
          expectedStep.script,
          `${expected.id} step "${expectedStep.name}"`
        );
      }
      if (expectedStep.preservesStatus) {
        assertFailFastExecutionShell(
          effectiveStepShell(build, job, step),
          `${expected.id} step "${expectedStep.name}"`
        );
        assertWebKitStatusPropagation(run, `${expected.id} step "${expectedStep.name}"`);
      } else {
        assertBlockingShellBehavior(
          run,
          `${expected.id} step "${expectedStep.name}"`,
          effectiveStepShell(build, job, step)
        );
      }
      assertStepUsesConsumerCheckout(
        build,
        job,
        step,
        consumerCheckoutPaths.get(expected.id),
        `${expected.id} step "${expectedStep.name}"`
      );
    }
  }
  assertStepCommitBinding(
    jobs.find(job => job.id === 'build'),
    'Package exact build with integrity metadata',
    'build job'
  );
  assertStepCommitBinding(
    jobs.find(job => job.id === 'webkit-smoke'),
    'Verify and extract build',
    'webkit-smoke job'
  );
  assertStepCommitBinding(
    jobs.find(job => job.id === 'ios-safari-compat'),
    'Verify and extract build',
    'ios-safari-compat job'
  );
  assertStepCommitBinding(
    jobs.find(job => job.id === 'release-readiness'),
    'Verify packaged release integrity and Pages Functions bundle',
    'release-readiness job'
  );

  const coverageJob = jobs.find(job => job.id === 'coverage');
  assert.ok(coverageJob, 'Missing coverage job');
  assert.equal(coverageJob.name, 'Test coverage');
  assertRequiredJobIsSingleCheck(coverageJob);
  const coverageCheckoutPath = assertConsumerCheckoutTargetsProposal(
    coverageJob,
    'coverage job'
  );
  assert.deepEqual(jobNeeds(coverageJob), [], 'Test coverage must not depend on a skippable job');
  const coverageSteps = workflowSteps(coverageJob);
  const uploadIndex = coverageSteps.findIndex(step => step.name === 'Save test and coverage diagnostics');
  assert.ok(uploadIndex >= 0);
  for (const step of coverageSteps.filter(item => item.name && /\brun:/.test(item.body) && /^node --test /.test(stepRun(item)))) {
    assert.ok(coverageSteps.indexOf(step) > uploadIndex, 'PR-controlled Node tests must run after the trusted coverage upload');
  }
  const testStep = coverageSteps.find(step => step.name === 'Test with Cobertura coverage');
  assert.ok(testStep);
  assert.doesNotMatch(testStep.body, /GITHUB_(?:PATH|ENV):/);
  const proposedBoundary = coverageSteps.find(step => step.name === 'Verify proposed coverage gate boundary cases');
  assert.ok(proposedBoundary);
  assert.ok(coverageSteps.indexOf(proposedBoundary) > uploadIndex);
  const proposedTools = coverageSteps.find(step => step.name === 'Verify proposed tools against real test and coverage outputs');
  assert.ok(proposedTools);
  assert.ok(coverageSteps.indexOf(proposedTools) > uploadIndex);
  assert.ok(stepRun(proposedTools).includes('python3 .github/scripts/check-test-results.py coverage/tests.trx'));
  assert.ok(stepRun(proposedTools).includes('dotnet run --project .github/scripts/CoverageChecker/CoverageChecker.csproj'));
  assert.ok(stepRun(proposedTools).includes('cp coverage/coverage.cobertura.xml coverage/proposed.cobertura.xml'));
  const trusted = coverageSteps.find(step => step.name === 'Check out trusted coverage tooling separately');
  assert.ok(trusted);
  const reserved = coverageSteps.find(step => step.name === 'Reject reserved trusted checkout path in proposed tree');
  assert.ok(reserved);
  assert.ok(coverageSteps.indexOf(reserved) < coverageSteps.indexOf(trusted));
  assert.ok(stepRun(reserved).includes('[ -e trusted ]'));
  const trustedWith = indentedBlock(trusted.body, 'with', stepFieldIndent(trusted));
  assert.equal(scalarValue(trustedWith, 'ref', stepFieldIndent(trusted) + 2), '${{ github.event.repository.default_branch }}');
  assert.equal(scalarValue(trustedWith, 'path', stepFieldIndent(trusted) + 2), 'trusted');
  assert.ok(coverageSteps.indexOf(trusted) < coverageSteps.indexOf(testStep));
  const trustedSdk = coverageSteps.find(step => step.name === 'Install trusted .NET SDK when it differs from the proposed SDK');
  assert.ok(trustedSdk);
  const sdkWith = indentedBlock(trustedSdk.body, 'with', stepFieldIndent(trustedSdk));
  assert.equal(scalarValue(sdkWith, 'global-json-file', stepFieldIndent(trustedSdk) + 2), 'trusted/global.json');
  assert.equal(scalarValue(sdkWith, 'cache', stepFieldIndent(trustedSdk) + 2), 'false');
  const trustedBoundary = coverageSteps.find(step => step.name === 'Verify coverage gate boundary cases');
  assert.ok(coverageSteps.indexOf(trusted) < coverageSteps.indexOf(trustedSdk));
  assert.ok(coverageSteps.indexOf(trustedSdk) < coverageSteps.indexOf(trustedBoundary));
  assert.ok(!jobs.some(job => job.id === 'shadow-evaluate'));
  assert.equal(
    protectedScalarValue(coverageJob.body, 'if', 4, 'Test coverage job'),
    "github.event_name != 'workflow_dispatch' || github.ref == 'refs/heads/main'",
    'Coverage must remain enabled for protected events'
  );
  assert.equal(
    protectedScalarValue(coverageJob.body, 'continue-on-error', 4, 'Test coverage job'),
    null,
    'Coverage job failures must propagate'
  );

  const coverageGate = workflowSteps(coverageJob).find(step =>
    step.body.includes(
      'CoverageChecker/CoverageChecker.csproj --configuration Release -- coverage.cobertura.xml --require-branch'
    )
  );
  assert.ok(coverageGate, 'Missing application coverage gate');
  const coverageFieldIndent = stepFieldIndent(coverageGate);
  assert.equal(
    protectedScalarValue(coverageGate.body, 'if', coverageFieldIndent, 'Coverage gate'),
    null,
    'Coverage gate cannot be conditionally disabled'
  );
  assert.equal(
    protectedScalarValue(
      coverageGate.body,
      'continue-on-error',
      coverageFieldIndent,
      'Coverage gate'
    ),
    null,
    'Coverage gate failures must propagate'
  );
  const run = stepRun(coverageGate);
  assertCompleteScript(run, protectedMultilineScripts.coverageGate, 'coverage gate');
  assertBlockingShellBehavior(
    run,
    'coverage gate',
    effectiveStepShell(build, coverageJob, coverageGate)
  );

  const coverageExecutionSteps = [
    {
      name: 'Verify SoftwareFactory wiring contract',
      command: /^node --test tests\/softwarefactory-wiring\.test\.mjs$/,
      condition: null
    },
    {
      name: 'Test with Cobertura coverage',
      command: /^dotnet test --project Spellbook\.Tests\/Spellbook\.Tests\.csproj --configuration Release --no-restore --results-directory coverage --coverage --coverage-output-format cobertura --coverage-output coverage\.cobertura\.xml --coverage-settings coverage\.runsettings --report-trx --report-trx-filename tests\.trx$/,
      condition: null
    },
    {
      name: 'Summarize test results and verify tests executed',
      command: /^python3 trusted\/\.github\/scripts\/check-test-results\.py coverage\/tests\.trx$/,
      condition: "${{ !cancelled() && steps.tests.outcome != 'skipped' }}"
    },
    {
      name: 'Verify coverage gate boundary cases',
      command: /^cd trusted && bash \.github\/scripts\/test-coverage-checker\.sh$/,
      condition: null
    }
  ];
  for (const expectedStep of coverageExecutionSteps) {
    const step = workflowSteps(coverageJob).find(candidate => candidate.name === expectedStep.name);
    assert.ok(step, `Test coverage is missing required step: ${expectedStep.name}`);
    const fieldIndent = stepFieldIndent(step);
    assert.equal(
      protectedScalarValue(step.body, 'if', fieldIndent, expectedStep.name),
      expectedStep.condition,
      `${expectedStep.name} has an unexpected condition`
    );
    assert.equal(
      protectedScalarValue(
        step.body,
        'continue-on-error',
        fieldIndent,
        expectedStep.name
      ),
      null,
      `${expectedStep.name} failures must propagate`
    );
    const stepCommand = stepRun(step).trim();
    assert.equal(
      stepCommand.split('\n').length,
      1,
      `${expectedStep.name} must be one complete command`
    );
    assert.match(
      stepCommand,
      expectedStep.command,
      `${expectedStep.name} must execute its intended command`
    );
    assertBlockingShellBehavior(
      stepCommand,
      expectedStep.name,
      effectiveStepShell(build, coverageJob, step)
    );
    assertStepUsesConsumerCheckout(
      build,
      coverageJob,
      step,
      coverageCheckoutPath,
      expectedStep.name
    );
  }
  assertStepUsesConsumerCheckout(
    build,
    coverageJob,
    coverageGate,
    coverageCheckoutPath,
    'coverage gate'
  );
});

test('required policy validation is emitted by automode and gates evaluation', () => {
  const automodePath = workflowPaths['reusable-automode-enqueue.yml'];
  const automode = read(automodePath);
  assertUnconditionalWorkflowTrigger(
    automode,
    automodePath,
    'pull_request',
    '[opened, reopened, synchronize, ready_for_review]'
  );
  assertUnconditionalWorkflowTrigger(automode, automodePath, 'merge_group');
  const jobs = workflowJobs(automode);
  const requiredCheck = policy.checks.find(check => check.name === 'validate-policy');
  assert.ok(requiredCheck, 'Missing required validate-policy check');

  const validatePolicy = jobs.find(job => job.id === 'validate-policy');
  assert.ok(validatePolicy, `${automodePath} is missing the validate-policy job`);
  assertRequiredJobIsSingleCheck(validatePolicy);
  assert.deepEqual(
    jobNeeds(validatePolicy),
    [],
    'validate-policy cannot depend on a skippable prerequisite'
  );
  const consumerCheckoutPath = assertConsumerCheckoutTargetsProposal(
    validatePolicy,
    'validate-policy job',
    '${{ github.sha }}'
  );
  assert.equal(
    validatePolicy.name,
    requiredCheck.name,
    `${automodePath} must emit the required validate-policy check`
  );
  assert.equal(
    protectedScalarValue(validatePolicy.body, 'if', 4, 'validate-policy job'),
    null,
    'validate-policy cannot be conditionally skipped, including default-branch observer runs'
  );
  assert.equal(
    protectedScalarValue(
      validatePolicy.body,
      'continue-on-error',
      4,
      'validate-policy job'
    ),
    null,
    'validate-policy failures must propagate'
  );

  const validationSteps = workflowSteps(validatePolicy);
  const validationStep = validationSteps.find(step =>
    step.name === 'Validate the proposed policy and caller safety contracts'
  );
  assert.ok(validationStep, 'validate-policy is missing its substantive Node validation step');
  const validationFieldIndent = stepFieldIndent(validationStep);
  assert.equal(
    protectedScalarValue(
      validationStep.body,
      'if',
      validationFieldIndent,
      'validate-policy validation step'
    ),
    null,
    'The validate-policy Node validation step cannot be conditionally skipped'
  );
  assert.equal(
    protectedScalarValue(
      validationStep.body,
      'continue-on-error',
      validationFieldIndent,
      'validate-policy validation step'
    ),
    null,
    'The validate-policy Node validation failures must propagate'
  );
  assert.equal(
    stepRun(validationStep).trim(),
    'node --test tests/softwarefactory-wiring.test.mjs',
    'validate-policy must run the complete wiring validator'
  );
  assertBlockingShellBehavior(
    stepRun(validationStep),
    'validate-policy Node validation step',
    effectiveStepShell(automode, validatePolicy, validationStep)
  );
  assertStepUsesConsumerCheckout(
    automode,
    validatePolicy,
    validationStep,
    consumerCheckoutPath,
    'validate-policy Node validation step'
  );
  assert.equal(
    protectedScalarValue(
      validationStep.body,
      'working-directory',
      validationFieldIndent,
      'validate-policy validation step'
    ),
    'consumer',
    'validate-policy must run the proposed-tree validator from consumer'
  );

  const evaluate = jobs.find(job => job.id === 'evaluate');
  assert.ok(evaluate, `${automodePath} is missing the evaluate job`);
  assert.deepEqual(
    jobNeeds(evaluate),
    ['validate-policy', 'collect-coverage'],
    'evaluate must depend on policy validation and trusted coverage collection'
  );
  assert.equal(
    jobWithValue(evaluate, 'coverage_evidence_json'),
    "${{ needs.collect-coverage.outputs.evidence || '[]' }}",
    'evaluate must consume only the trusted exact-head coverage output'
  );
  const evaluateCondition = scalarValue(evaluate.body, 'if', 4);
  assert.ok(evaluateCondition?.includes("needs.validate-policy.result == 'success'"));
  assert.ok(evaluateCondition?.includes('!cancelled()'));
  const collect = jobs.find(job => job.id === 'collect-coverage');
  assert.ok(collect, 'Missing exact-head coverage collector');
  const collectCondition = scalarValue(collect.body, 'if', 4);
  assert.ok(collectCondition?.includes("github.event_name != 'merge_group'"));
  const collectSteps = workflowSteps(collect);
  const checkout = collectSteps.find(step => isCheckoutStep(step.body));
  assert.ok(checkout, 'Coverage collector must check out the trusted default branch');
  assert.equal(
    scalarValue(indentedBlock(checkout.body, 'with', stepFieldIndent(checkout)), 'ref', stepFieldIndent(checkout) + 2),
    '${{ github.event.repository.default_branch }}',
    'The coverage collector must not execute proposed PR code'
  );
  assertCheckoutCredentialsDisabled(checkout, automodePath);
  const collectStep = collectSteps.find(step =>
    step.name === 'Collect exact-head application coverage from successful same-repository PR runs'
  );
  assert.ok(
    collectStep && stepRun(collectStep).includes('node .github/scripts/softwarefactory-coverage.mjs'),
    'Coverage collector must execute the trusted collection script'
  );
  assert.equal(
    protectedScalarValue(collectStep.body, 'id', stepFieldIndent(collectStep), 'coverage collector'),
    'coverage',
    'Coverage collector must publish the output consumed by evaluate'
  );
  assert.ok(
    stepRun(collectStep).includes('evidence=[]'),
    'Coverage collector must emit empty eligibility evidence'
  );
  assert.ok(stepRun(collectStep).includes('::warning::'));
  assert.ok(stepRun(collectStep).includes("evidence=[]"));
  assert.ok(stepRun(collectStep).includes('PR-produced coverage diagnostics'));
  const coverageTest = validationSteps.find(step => step.name === 'Test read-only exact-head coverage collection');
  assert.ok(coverageTest, 'The proposed wiring job must test the collector');
  assert.equal(stepRun(coverageTest), 'node --test tests/softwarefactory-coverage.test.mjs');

  const factoryPin = jobWithValue(evaluate, 'factory_ref');
  assert.ok(factoryPin, 'evaluate must define its pinned factory_ref');
  const factoryCheckout = validationSteps.find(step => {
    if (!isCheckoutStep(step.body)) return false;
    const withBlock = indentedBlock(step.body, 'with', stepFieldIndent(step));
    return withBlock !== null &&
      scalarValue(withBlock, 'repository', stepFieldIndent(step) + 2) === 'Jamula/SoftwareFactory';
  });
  assert.ok(
    factoryCheckout,
    'validate-policy must check out the pinned SoftwareFactory parser'
  );
  const checkoutFieldIndent = stepFieldIndent(factoryCheckout);
  const checkoutInputs = indentedBlock(factoryCheckout.body, 'with', checkoutFieldIndent);
  assert.equal(
    scalarValue(checkoutInputs, 'ref', checkoutFieldIndent + 2),
    factoryPin,
    'validate-policy must check out the same immutable SoftwareFactory ref as evaluate'
  );
  const consumerCheckout = validationSteps.find(step =>
    step.name === 'Check out the proposed consumer tree'
  );
  assert.ok(consumerCheckout, 'validate-policy must check out the proposed consumer tree');
  const consumerFieldIndent = stepFieldIndent(consumerCheckout);
  const consumerInputs = indentedBlock(
    consumerCheckout.body,
    'with',
    consumerFieldIndent
  );
  assert.ok(consumerInputs, 'The consumer checkout must define explicit inputs');
  assert.equal(
    protectedScalarValue(
      consumerInputs,
      'ref',
      consumerFieldIndent + 2,
      'Consumer checkout'
    ),
    '${{ github.sha }}',
    'The consumer checkout must target the proposed commit'
  );
  assert.equal(
    protectedScalarValue(
      consumerInputs,
      'path',
      consumerFieldIndent + 2,
      'Consumer checkout'
    ),
    'consumer',
    'The consumer checkout must use the expected workspace path'
  );
  const factoryPath = scalarValue(checkoutInputs, 'path', checkoutFieldIndent + 2);
  assert.equal(
    factoryPath,
    'softwarefactory',
    'The SoftwareFactory checkout must use the expected workspace path'
  );
  const validationEnvironment = indentedBlock(
    validationStep.body,
    'env',
    validationFieldIndent
  );
  assert.ok(
    validationEnvironment,
    'The validate-policy Node validation step must bind the SoftwareFactory checkout'
  );
  assert.equal(
    scalarValue(
      validationEnvironment,
      'SOFTWAREFACTORY_DIR',
      validationFieldIndent + 2
    ),
    `\${{ github.workspace }}/${factoryPath}`,
    'SOFTWAREFACTORY_DIR must point at the pinned SoftwareFactory checkout'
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
    const permissionHeaders = workflow.split('\n')
      .map(yamlMappingLine)
      .filter(entry => entry !== null && entry.indent === 0 && entry.key === 'permissions');
    assert.equal(
      permissionHeaders.length,
      1,
      `${path} must declare explicit workflow-level permissions`
    );
    assertNoWritePermissions(workflow, path);
  }

  const automodePath = '.github/workflows/softwarefactory-automode.yml';
  const automode = read(automodePath);
  assert.match(
    automode,
    /^permissions:\n  contents: read\n  pull-requests: read\n  checks: read$/m
  );
  assert.doesNotMatch(
    automode,
    /ref:[ \t]*main(?:[ \t]+#.*)?$/m
  );

  for (const path of [...Object.values(workflowPaths), shadowReplayPath]) {
    const workflow = read(path);
    const jobs = workflowJobs(workflow);
    for (const job of jobs) {
      const reusable = usesReference(job.body, 4)?.toLowerCase().startsWith(
        'jamula/softwarefactory/.github/workflows/'
      ) ?? false;
      const steps = workflowSteps(job);
      if (!reusable) {
        assert.ok(steps.length > 0, `${path} job "${job.id}" must define parseable steps`);
      }
      for (const step of steps) {
        assertCheckoutCredentialsDisabled(step, path);
      }

      if (reusable) {
        assert.doesNotMatch(
          job.body,
          /\bsecrets\./,
          `${path} reusable workflow job "${job.id}" must not receive secrets`
        );
        assert.equal(
          yamlMappingEntries(job.body, 'secrets', 4).length,
          0,
          `${path} reusable workflow job "${job.id}" must not forward secrets`
        );
      }
    }
  }
});

test('policy validation runs for merge queue candidates without shadow evaluation', () => {
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(automode, /^  merge_group:$/m);
  const evaluate = automode.split('\n  evaluate:\n')[1];
  assert.ok(evaluate, 'Missing evaluate job');
  const condition = scalarValue(evaluate, 'if', 4);
  assert.ok(condition?.includes("github.event_name != 'merge_group'"));
  assert.ok(condition?.includes("needs.validate-policy.result == 'success'"));
});

test('automode refreshes main and trusted PR build completion without suppressing rollback', () => {
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(
    automode,
    /^  workflow_run:\n    workflows: \[Build Spellbook, CodeQL, SoftwareFactory main policy validation\]\n    branches: \[main\]\n    types: \[completed\]$/m
  );
  const trigger = automode.split('  workflow_run:\n')[1].split('  workflow_dispatch:')[0];
  assert.match(trigger, /^    branches: \[main\]$/m);
  const jobs = workflowJobs(automode);
  assert.equal(scalarValue(jobs.find(job => job.id === 'validate-policy').body, 'if', 4), null);
  const concurrency = automode.match(
    /^concurrency:\n  group: (.+)\n  cancel-in-progress: \$\{\{ github\.event_name == 'pull_request' \|\| github\.event_name == 'merge_group' \}\}$/m
  )?.[1];
  assert.ok(concurrency, 'Missing automode concurrency group');
  assert.equal(
    concurrency,
    "softwarefactory-shadow-${{ (github.event_name == 'workflow_run' && 'main') || (github.event.pull_request.number && format('pr-{0}', github.event.pull_request.number)) || (github.ref == 'refs/heads/main' && 'main') || github.ref }}",
    'All workflow_run completions share the default-ref group and cannot overlap'
  );
  assert.ok(
    automode.includes("cancel-in-progress: ${{ github.event_name == 'pull_request' || github.event_name == 'merge_group' }}"),
    'Only replaceable proposal and merge-group validations may cancel in progress'
  );
});

test('PR refresh is a feature-only observer using the pinned evaluator and own-check filter', () => {
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  assert.match(automode, /^  workflow_run:\n    workflows: \[Build Spellbook, CodeQL, SoftwareFactory main policy validation\]\n    branches: \[main\]\n    types: \[completed\]$/m);
  const refresh = read('.github/workflows/softwarefactory-pr-refresh.yml');
  assert.match(refresh, /^    branches-ignore: \[main\]$/m);
  assert.match(refresh, /'softwarefactory-shadow-main'/m);
  const mainValidation = read('.github/workflows/softwarefactory-main-validation.yml');
  assert.match(mainValidation, /group: softwarefactory-main-policy-/m);
  assert.match(mainValidation, /branches: \[main\]/m);
  assert.match(mainValidation, /validate-policy:/m);
  assert.match(mainValidation, /node --test tests\/softwarefactory-wiring\.test\.mjs/m);
  assert.match(mainValidation, /node --test tests\/softwarefactory-coverage\.test\.mjs/m);
  assert.match(refresh, /softwarefactory-shadow-excluded/m);
  assert.match(refresh, /FACTORY_KILL_SWITCH/m);
  assert.match(refresh, /OBSERVER_JOB: refresh-pr/m);
  assert.match(refresh, /node \.github\/scripts\/softwarefactory-refresh\.mjs/m);
  assert.match(refresh, /ref: 19b0e24f80fc2231bb6ee17b09e268c455a8d41d/m);
  assert.match(refresh, /checks: read/m);
  assert.match(refresh, /pull-requests: read/m);
  const job = workflowJobs(refresh).find(item => item.id === 'refresh-pr');
  const condition = indentedBlock(job.body, 'if', 4, true);
  assert.ok(condition.includes("startsWith(github.event.workflow_run.name, 'PR #')"));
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

test('the exact-pinned callers emit deterministic disabled receipts', {
  skip: process.env.SOFTWAREFACTORY_WIRING_FIXTURE_CHILD === '1'
    ? 'Exact-pinned caller execution is covered by the parent suite'
    : (!process.env.SOFTWAREFACTORY_DIR && 'Set SOFTWAREFACTORY_DIR to the pinned factory checkout')
}, () => {
  const factoryDir = process.env.SOFTWAREFACTORY_DIR;
  const factorySha = execFileSync(
    'git',
    ['-C', factoryDir, 'rev-parse', 'HEAD'],
    {encoding: 'utf8'}
  ).trim();
  const automode = read(workflowPaths['reusable-automode-enqueue.yml']);
  const factoryPin = jobWithValue(
    reusableCallerJob(automode, 'reusable-automode-enqueue.yml'),
    'factory_ref'
  );
  assert.equal(factorySha, factoryPin, 'Pinned factory checkout must match every caller');

  const callers = [
    {
      workflow: 'reusable-automode-enqueue.yml',
      step: 'Evaluate caller policy and open pull requests in read-only shadow mode',
      receipt: 'automode-shadow-receipt.json',
      outputs: {
        status: 'DISABLED_BY_POLICY',
        active: 'false',
        shadow_eligible_count: '0'
      },
      nextProviderBoundary: '/check-runs?per_page=100&page=1'
    },
    {
      workflow: 'reusable-board-pages.yml',
      step: 'Validate caller policy and build repository-scoped Live Board bundle',
      receipt: 'board-status-receipt.json',
      outputs: {
        status: 'DISABLED_BY_POLICY',
        bundle_ready: 'false',
        target_repo: 'Jamula/Spellbook'
      },
      nextProviderBoundary: 'softwarefactory/scripts/build-factory-board-pages.mjs'
    },
    {
      workflow: 'reusable-kpi-telemetry.yml',
      step: 'Compute sanitized per-repo KPI scorecard and stage-latency receipt',
      receipt: 'kpi-telemetry-receipt.json',
      outputs: {
        status: 'DISABLED_BY_POLICY',
        merged_pr_count: '0',
        pr_cycle_p50_ms: '',
        learning_loop_shared: 'false',
        retention_days: '1'
      },
      nextProviderBoundary: 'pullRequests(states: [MERGED]'
    }
  ];
  const scenarios = [
    {
      name: 'caller-disabled',
      callerEnabled: false,
      mode: 'shadow',
      policyKillSwitch: false,
      environmentKillSwitch: false
    },
    {
      name: 'policy-disabled',
      callerEnabled: true,
      mode: 'disabled',
      policyKillSwitch: false,
      environmentKillSwitch: false
    },
    {
      name: 'policy-kill-switch',
      callerEnabled: true,
      mode: 'shadow',
      policyKillSwitch: true,
      environmentKillSwitch: false
    },
    {
      name: 'environment-kill-switch',
      callerEnabled: true,
      mode: 'shadow',
      policyKillSwitch: false,
      environmentKillSwitch: true
    }
  ];
  const factoryUrl = pathToFileURL(factoryDir).href.replace(/\/$/, '');
  const mockGh = `const mockReadOnlyGh = ${mockReadOnlyGh.toString()};
const execFileSync = (command, args) => {
  try {
    return mockReadOnlyGh(command, args, process.env);
  } catch (error) {
    console.error(error.message);
    process.exit(1);
  }
};`;

  const callerRuns = callers.map(caller => {
    const callerWorkflow = readFileSync(
      join(factoryDir, '.github/workflows', caller.workflow),
      'utf8'
    ).replace(/\r\n/g, '\n');
    const policyPath = effectivePolicyPath(
      reusableCallerJob(read(workflowPaths[caller.workflow]), caller.workflow),
      callerWorkflow
    );
    const evaluatorMatches = workflowJobs(callerWorkflow)
      .flatMap(job => workflowSteps(job)
        .filter(step => step.name === caller.step)
        .map(step => ({job, step})));
    assert.equal(
      evaluatorMatches.length,
      1,
      `${caller.workflow} must contain exactly one evaluator step`
    );
    const {job, step} = evaluatorMatches[0];
    for (const [scope, body] of [
      ['job', job.body],
      ['step', step.body]
    ]) {
      const indent = scope === 'job' ? 4 : stepFieldIndent(step);
      assert.equal(
        protectedScalarValue(
          body,
          'if',
          indent,
          `${caller.workflow} evaluator ${scope}`
        ),
        null,
        `${caller.workflow} evaluator ${scope} cannot be conditionally skipped`
      );
      assert.equal(
        protectedScalarValue(
          body,
          'continue-on-error',
          indent,
          `${caller.workflow} evaluator ${scope}`
        ),
        null,
        `${caller.workflow} evaluator ${scope} failures must propagate`
      );
    }
    const checkouts = workflowSteps(job).filter(candidate =>
      isCheckoutStep(candidate.body)
    );
    assert.equal(
      checkouts.length,
      1,
      `${caller.workflow} evaluator job must contain one SoftwareFactory checkout`
    );
    const factoryCheckout = checkouts[0];
    const checkoutFieldIndent = stepFieldIndent(factoryCheckout);
    const checkoutInputs = indentedBlock(
      factoryCheckout.body,
      'with',
      checkoutFieldIndent
    );
    assert.ok(
      checkoutInputs,
      `${caller.workflow} SoftwareFactory checkout must define explicit inputs`
    );
    assert.equal(
      assertCheckoutCredentialsDisabled(factoryCheckout, caller.workflow),
      true,
      `${caller.workflow} must disable checkout credential persistence`
    );
    assert.equal(
      protectedScalarValue(
        checkoutInputs,
        'repository',
        checkoutFieldIndent + 2,
        `${caller.workflow} SoftwareFactory checkout`
      ),
      'Jamula/SoftwareFactory',
      `${caller.workflow} must check out SoftwareFactory`
    );
    assert.equal(
      protectedScalarValue(
        checkoutInputs,
        'ref',
        checkoutFieldIndent + 2,
        `${caller.workflow} SoftwareFactory checkout`
      ),
      '${{ inputs.factory_ref }}',
      `${caller.workflow} must check out the caller-supplied pinned ref`
    );
    assert.equal(
      protectedScalarValue(
        checkoutInputs,
        'path',
        checkoutFieldIndent + 2,
        `${caller.workflow} SoftwareFactory checkout`
      ),
      'softwarefactory',
      `${caller.workflow} must check out SoftwareFactory at the evaluator import path`
    );
    const environment = indentedBlock(step.body, 'env', stepFieldIndent(step));
    assert.ok(environment, `${caller.workflow} stop-path evaluator must bind its inputs`);
    assert.equal(
      protectedScalarValue(environment, 'POLICY_PATH', stepFieldIndent(step) + 2, `${caller.workflow} stop-path evaluator`),
      '${{ inputs.policy_path }}',
      `${caller.workflow} must source POLICY_PATH from inputs.policy_path`
    );
    assert.equal(
      protectedScalarValue(
        environment,
        'CALLER_ENABLED',
        stepFieldIndent(step) + 2,
        `${caller.workflow} stop-path evaluator`
      ),
      '${{ inputs.enabled }}',
      `${caller.workflow} must source CALLER_ENABLED from inputs.enabled`
    );
    assert.equal(
      protectedScalarValue(
        environment,
        'KILL_SWITCH',
        stepFieldIndent(step) + 2,
        `${caller.workflow} stop-path evaluator`
      ),
      '${{ vars.FACTORY_KILL_SWITCH }}',
      `${caller.workflow} must source KILL_SWITCH from vars.FACTORY_KILL_SWITCH`
    );
    const run = stepRun(step);
    const moduleStart = "node --input-type=module <<'EOF'\n";
    const start = run.indexOf(moduleStart);
    const end = run.indexOf('\nEOF', start + moduleStart.length);
    assert.ok(start >= 0 && end > start, `${caller.workflow} must embed a Node evaluator`);
    const evaluatorSource = run.slice(start + moduleStart.length, end);
    const childProcessImport = "import {execFileSync} from 'node:child_process';";
    assert.equal(
      evaluatorSource.split(childProcessImport).length - 1,
      1,
      `${caller.workflow} must import execFileSync exactly once in the pinned evaluator`
    );
    const moduleSource = evaluatorSource
      .replace(childProcessImport, mockGh)
      .replaceAll("'./softwarefactory/", `'${factoryUrl}/`)
      .replaceAll('"./softwarefactory/', `"${factoryUrl}/`);
    assertNoChildProcessReferences(moduleSource, caller.workflow);

    return {
      ...caller,
      job,
      moduleSource,
      policyPath
    };
  });

  const executeCaller = (
    caller,
    scenario,
    callerEnabled = scenario.callerEnabled,
    {expectProviderBoundary = false} = {}
  ) => {
    const fixtureRoot = mkdtempSync(join(root, '.softwarefactory-caller-'));
    try {
      const receiptDir = join(fixtureRoot, 'receipts');
      const bundleDir = join(fixtureRoot, 'bundle');
      mkdirSync(receiptDir, {recursive: true});
      mkdirSync(bundleDir, {recursive: true});
      const outputPath = join(fixtureRoot, 'github-output.txt');
      const modulePath = join(fixtureRoot, `${caller.workflow}.mjs`);
      writeFileSync(modulePath, `${caller.moduleSource}\n`);
      const variantPolicy = {
        ...policy,
        mode: scenario.mode,
        killSwitch: scenario.policyKillSwitch
      };
      const child = spawnSync(process.execPath, [modulePath], {
        cwd: fixtureRoot,
        encoding: 'utf8',
        env: {
          REPO_SLUG: 'Jamula/Spellbook',
          REPO_ID: String(policy.repositoryId),
          RUN_ID: '1',
          RUN_ATTEMPT: '1',
          FACTORY_REF: factorySha,
          POLICY_PATH: caller.policyPath,
          TARGET_REPO: 'Jamula/Spellbook',
          CALLER_ENABLED: String(callerEnabled),
          COVERAGE_EVIDENCE_JSON: '',
          KILL_SWITCH: String(scenario.environmentKillSwitch),
          RECEIPT_DIR: receiptDir,
          BUNDLE_DIR: bundleDir,
          GITHUB_OUTPUT: outputPath,
          WINDOW_DAYS: '7',
          SHARE_WITH_FACTORY: 'true',
          MILESTONE_BUCKET: 'consumer-custom',
          MOCK_DEFAULT_BRANCH_OID: 'a'.repeat(40),
          MOCK_POLICY_JSON: JSON.stringify(variantPolicy)
        }
      });
      const receiptPath = join(
        caller.workflow === 'reusable-board-pages.yml' ? bundleDir : receiptDir,
        caller.receipt
      );
      if (expectProviderBoundary) {
        assert.notEqual(
          child.status,
          0,
          `${caller.workflow} ${scenario.name} unexpectedly completed without reaching a provider boundary`
        );
        assert.match(
          child.stderr,
          /MOCK_PROVIDER_BOUNDARY_REACHED/,
          `${caller.workflow} ${scenario.name} did not reach the mocked provider boundary`
        );
        assert.ok(
          child.stderr.includes(caller.nextProviderBoundary),
          `${caller.workflow} ${scenario.name} reached the wrong mocked provider boundary\n${child.stderr}`
        );
        assert.equal(
          existsSync(receiptPath),
          false,
          `${caller.workflow} ${scenario.name} emitted a stop receipt on the enabled shadow path`
        );
        assert.equal(
          existsSync(outputPath),
          false,
          `${caller.workflow} ${scenario.name} emitted outputs on the enabled shadow path`
        );
        return {receipt: null, outputs: null};
      }
      assert.equal(
        child.status,
        0,
        `${caller.workflow} ${scenario.name} failed\n${child.stdout}\n${child.stderr}`
      );
      const receipt = JSON.parse(readFileSync(receiptPath, 'utf8'));
      assert.equal(receipt.status, 'DISABLED_BY_POLICY');
      assert.equal(receipt.shadow, true);
      assert.equal(receipt.readOnly, true);
      assert.equal(receipt.liveMutation, false);
      if (caller.workflow === 'reusable-kpi-telemetry.yml') {
        assert.equal(receipt.externalExportPerformed, false);
        assert.equal(receipt.localArtifactOnly, true);
      }
      const output = readFileSync(outputPath, 'utf8');
      const outputs = parseGitHubOutputs(
        output,
        `${caller.workflow} ${scenario.name} outputs`
      );
      assert.deepEqual(outputs, caller.outputs);
      return {receipt, outputs};
    } finally {
      rmSync(fixtureRoot, {recursive: true, force: true});
    }
  };

  for (const caller of callerRuns) {
    for (const scenario of scenarios) {
      executeCaller(caller, scenario);
    }
  }

  const enabledShadowPolicy = {
    name: 'enabled-shadow',
    callerEnabled: true,
    mode: 'shadow',
    policyKillSwitch: false,
    environmentKillSwitch: false
  };
  for (const caller of callerRuns) {
    executeCaller(caller, enabledShadowPolicy, true, {
      expectProviderBoundary: true
    });
  }

  const peerIsolationPolicy = {
    name: 'peer-isolation',
    mode: 'disabled',
    policyKillSwitch: false,
    environmentKillSwitch: false
  };
  const enabledBaseline = new Map(callerRuns.map(caller => [
    caller.workflow,
    executeCaller(caller, peerIsolationPolicy, true)
  ]));
  for (const stoppedCaller of callerRuns) {
    executeCaller(stoppedCaller, peerIsolationPolicy, false);
    for (const peer of callerRuns.filter(caller =>
      caller.workflow !== stoppedCaller.workflow
    )) {
      assert.deepEqual(
        executeCaller(peer, peerIsolationPolicy, true),
        enabledBaseline.get(peer.workflow),
        `Stopping ${stoppedCaller.workflow} changed ${peer.workflow}`
      );
    }
  }
});

test('documented file-based stops pass the full wiring suite', {
  skip: process.env.SOFTWAREFACTORY_WIRING_FIXTURE_CHILD === '1' &&
    'variant suites do not recurse'
}, () => {
  const fixturePaths = [
    '.github/softwarefactory-policy.json',
    '.github/workflows/build.yml',
    '.github/workflows/softwarefactory-issue-intake.yml',
    '.github/workflows/softwarefactory-pr-refresh.yml',
    '.github/workflows/softwarefactory-main-validation.yml',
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
      commentedCallers: ['reusable-automode-enqueue.yml'],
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
        const configuredBody = replaceInlineMappingScalar(
          job.body,
          'enabled',
          6,
          String(variant.callers[caller]),
          `${path} caller`,
          variant.commentedCallers?.includes(caller) ? 'emergency stop' : null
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
        SOFTWAREFACTORY_WIRING_FIXTURE_CHILD: '1',
        SOFTWAREFACTORY_WIRING_EXPECTED: JSON.stringify({
          mode: variant.mode,
          killSwitch: variant.killSwitch,
          callers: variant.callers
        })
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
