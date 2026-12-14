import { readFileSync, existsSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { setTimeout as pause } from 'node:timers/promises';

const root = fileURLToPath(new URL('../', import.meta.url));
const requiredText = ['title', 'objective', 'scope', 'technical_requirements', 'out_of_scope',
  'expected_artifacts', 'acceptance_criteria', 'required_tests', 'security_requirements',
  'performance_requirements', 'definition_of_done', 'specification'];
const fields = {
  objective: 'Objective', scope: 'Scope', technical_requirements: 'Technical requirements',
  out_of_scope: 'Out of scope', expected_artifacts: 'Expected artifacts',
  acceptance_criteria: 'Acceptance criteria', required_tests: 'Required tests',
  security_requirements: 'Security', performance_requirements: 'Performance',
  definition_of_done: 'Definition of done'
};

function unique(values, name) {
  if (new Set(values).size !== values.length) throw Error('Duplicate ' + name);
}

export function loadBacklog() {
  const read = name => JSON.parse(readFileSync(resolve(root, 'planning', name + '.json'), 'utf8'));
  const data = Object.fromEntries(['issues', 'milestones', 'labels', 'dependencies'].map(n => [n, read(n)]));
  validate(data);
  return data;
}

export function validate(data) {
  const ids = data.issues.map(i => i.id);
  const milestones = data.milestones.map(m => m.id);
  const labels = data.labels.map(l => l.name);
  unique(ids, 'issue ID');
  unique(milestones, 'milestone ID');
  unique(labels.map(x => x.toLowerCase()), 'label');
  for (const m of data.milestones) {
    if (!/^M\d+$/.test(m.id) || !m.title || !m.description || !m.exit_criteria) throw Error('Invalid milestone ' + m.id);
  }
  for (const label of data.labels) {
    if (!label.description || label.description.length > 100) throw Error('Invalid label ' + label.name);
  }
  for (const i of data.issues) {
    if (!/^F\d{2,}$/.test(i.id) || !milestones.includes(i.milestone)) throw Error('Invalid issue ' + i.id);
    for (const f of requiredText) {
      if (typeof i[f] !== 'string' || !i[f].trim()) throw Error(i.id + ' missing ' + f);
    }
    unique(i.depends_on, i.id + ' prerequisite');
    unique(i.labels, i.id + ' label');
    if (!Array.isArray(i.external_dependencies) || !i.labels.every(l => labels.includes(l)) ||
        !['priority:', 'type:', 'area:'].every(p => i.labels.some(l => l.startsWith(p)))) throw Error(i.id + ' metadata');
    if (!i.depends_on.every(d => ids.includes(d))) throw Error(i.id + ' unknown prerequisite');
    if (!/^(docs|planning)\/[\w/-]+\.md$/.test(i.specification) || !existsSync(resolve(root, i.specification))) {
      throw Error(i.id + ' invalid specification');
    }
  }
  const expected = data.issues.flatMap(i => i.depends_on.map(d => d + '>' + i.id)).sort();
  const actual = data.dependencies.map(d => d.prerequisite + '>' + d.dependent).sort();
  if (JSON.stringify(actual) !== JSON.stringify(expected)) throw Error('Dependency projection mismatch');
  const done = new Set();
  while (done.size < ids.length) {
    const ready = data.issues.filter(i => !done.has(i.id) && i.depends_on.every(d => done.has(d)));
    if (!ready.length) throw Error('Dependency cycle among ' + ids.filter(id => !done.has(id)).join(', '));
    for (const issue of ready) done.add(issue.id);
  }
}

function marker(id) { return '<!-- forum-backlog:' + id + ' -->'; }
function title(item) { return item.id + ' · ' + item.title; }

export function issueBody(i, repoUrl, ref) {
  const sections = Object.entries(fields).map(([field, label]) => '## ' + label + '\n\n' + i[field]);
  return [marker(i.id), 'Workflow state: Backlog', ...sections,
    '## Dependencies\n\n' + (i.depends_on.join(', ') || 'None.'),
    '## External inputs\n\n' + (i.external_dependencies.join('\n\n') || 'None.'),
    '## Engineering specification\n\n[Open the approved specification](' + repoUrl + '/blob/' +
      ref.split('/').map(encodeURIComponent).join('/') + '/' + i.specification + ')'].join('\n\n');
}

function findOwned(items, item, field) {
  const marked = items.filter(x => (x[field] || '').split(/\r?\n/).some(line => line.trim() === marker(item.id)));
  const byName = items.filter(x => new RegExp('^' + item.id + '(?:\\b|$)', 'i').test(x.title) || x.title === item.title);
  if (marked.length > 1 || byName.some(x => x !== marked[0])) {
    throw Error('Ambiguous or unmarked existing resource for ' + item.id + '. Inspect its identity before retrying.');
  }
  return marked[0];
}

// The caller serializes publishers per repository. Every run rebuilds the map from server state.
export async function publish(data, api, repoUrl, ref) {
  validate(data);
  const labels = await api.list('labels');
  const milestones = await api.list('milestones?state=all');
  const issues = (await api.list('issues?state=all')).filter(i => !i.pull_request);
  const milMap = new Map(data.milestones.map(m => [m.id, findOwned(milestones, m, 'description')]));
  const issueMap = new Map(data.issues.map(i => [i.id, findOwned(issues, i, 'body')]));
  for (const map of [milMap, issueMap]) {
    unique([...map.values()].filter(Boolean).map(resource => resource.number), 'remote resource claimed by multiple markers');
  }
  let writes = 0;
  async function create(path, payload) {
    const result = await api.create(path, payload);
    writes++;
    return result;
  }
  const colors = {type:'1d76db', area:'d4c5f9', priority:'fbca04', status:'e99695'};
  for (const l of data.labels) {
    if (!labels.some(x => x.name.toLowerCase() === l.name.toLowerCase())) {
      await create('labels', {...l, color: colors[l.name.split(':')[0]] || 'cccccc'});
    }
  }
  for (const m of data.milestones) {
    if (!milMap.get(m.id)) milMap.set(m.id, await create('milestones', {
      title: title(m), description: [marker(m.id), m.description, 'Exit criteria', m.exit_criteria].join('\n\n')
    }));
  }
  for (const i of data.issues) {
    if (issueMap.get(i.id)) continue;
    const created = await create('issues', {title:title(i), body:issueBody(i, repoUrl, ref),
      labels:i.labels, milestone:milMap.get(i.milestone).number});
    if (created.milestone?.number !== milMap.get(i.milestone).number ||
        !i.labels.every(label => created.labels.some(l => l.name.toLowerCase() === label.toLowerCase()))) {
      throw Error(i.id + ' created with missing milestone or labels. Repair the existing issue before resuming.');
    }
    issueMap.set(i.id, created);
  }
  for (const i of data.issues.filter(x => x.depends_on.length)) {
    const path = 'issues/' + issueMap.get(i.id).number + '/dependencies/blocked_by';
    const existing = new Set((await api.list(path)).map(d => d.id));
    for (const prerequisite of i.depends_on) {
      const issueId = issueMap.get(prerequisite).id;
      if (!existing.has(issueId)) await create(path, {issue_id: issueId});
    }
  }
  const drift = [];
  for (const i of data.issues) {
    const remote = issueMap.get(i.id);
    if (remote.milestone?.number !== milMap.get(i.milestone).number) drift.push(i.id + ' milestone differs');
    for (const label of i.labels) {
      if (!remote.labels.some(l => l.name.toLowerCase() === label.toLowerCase())) drift.push(i.id + ' missing ' + label);
    }
  }
  return {writes, drift, issues:Object.fromEntries([...issueMap].map(([id,i]) => [id,i.number]))};
}

function gh(args, input) {
  const p = spawnSync('gh', args, {input, encoding:'utf8', shell:false, windowsHide:true, maxBuffer:64*1024*1024});
  if (p.error) throw p.error;
  if (p.status !== 0) throw Error('GitHub CLI failed: ' + p.stderr.trim());
  return JSON.parse(p.stdout);
}

async function main() {
  const [mode = 'check', target] = process.argv.slice(2);
  const data = loadBacklog();
  if (mode === 'check') {
    console.log(data.milestones.length + ' milestones, ' + data.issues.length + ' issues, ' +
      data.labels.length + ' labels, ' + data.dependencies.length + ' acyclic edges.');
    return;
  }
  if (mode === 'show') {
    const i = data.issues.find(i => i.id === target);
    if (!i) throw Error('Unknown issue ID');
    console.log(JSON.stringify(i, null, 2));
    return;
  }
  if (mode !== 'apply' || !target || !/^[\w.-]+\/[\w.-]+$/.test(target)) {
    throw Error('Usage: node tools/backlog.mjs check | show F01 | apply OWNER/REPO');
  }
  const repo = gh(['repo','view','--json','nameWithOwner,url,defaultBranchRef']);
  if (repo.nameWithOwner.toLowerCase() !== target.toLowerCase() || !repo.defaultBranchRef?.name) {
    throw Error('Target differs from this checkout or has no default branch.');
  }
  const prefix = 'repos/' + target + '/';
  const baseArgs = ['api','--hostname',new URL(repo.url).hostname,'-H','Accept: application/vnd.github+json'];
  const api = {
    async list(path) {
      const sep = path.includes('?') ? '&' : '?';
      return gh([...baseArgs,'--paginate','--slurp', prefix + path + sep + 'per_page=100']).flat();
    },
    async create(path, payload) {
      await pause(1100);
      return gh([...baseArgs,'--method','POST',prefix + path,'--input','-'], JSON.stringify(payload));
    }
  };
  console.log(JSON.stringify(await publish(data, api, repo.url, repo.defaultBranchRef.name), null, 2));
}

if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) {
  main().catch(e => { console.error(e.message); process.exitCode = 1; });
}
