import test from 'node:test';
import assert from 'node:assert/strict';
import {loadBacklog, publish, validate} from './backlog.mjs';

const data = loadBacklog();
const url = 'https://github.com/example/Forum';
function fixture() {
  const state = {labels:[], milestones:[], issues:[], edges:new Map()};
  let next = 80;
  const api = {
    async list(path) {
      if (path === 'labels') return [...state.labels];
      if (path === 'milestones?state=all') return [...state.milestones];
      if (path === 'issues?state=all') return [...state.issues];
      return (state.edges.get(path) || []).map(id => ({id}));
    },
    async create(path, item) {
      if (path.includes('/dependencies/')) {
        const blockers = state.edges.get(path) || [];
        assert(!blockers.includes(item.issue_id));
        blockers.push(item.issue_id);
        state.edges.set(path, blockers);
        return {};
      }
      const obj = {...item, number:next++, id:10000 + next};
      if (path === 'issues') {
        obj.labels = item.labels.map(name => ({name}));
        obj.milestone = {number:item.milestone};
      }
      state[path].push(obj);
      return obj;
    }
  };
  return {api, state};
}

test('approved manifest has complete metadata and an acyclic, consistent edge projection', () => {
  assert.deepEqual([data.milestones.length,data.issues.length,data.labels.length,data.dependencies.length],[8,29,27,65]);
  const cycle = structuredClone(data);
  cycle.issues[0].depends_on.push('F02');
  cycle.dependencies.push({prerequisite:'F02',dependent:'F01'});
  assert.throws(() => validate(cycle), /cycle/);
  const mismatch = structuredClone(data);
  mismatch.dependencies.pop();
  assert.throws(() => validate(mismatch), /mismatch/);
});

test('second publication is read-only and preserves closed work and later status', async () => {
  const {api,state} = fixture();
  const first = await publish(data,api,url,'main');
  assert.equal(first.writes,129);
  state.issues[0].state='closed';
  state.issues[0].body += '\nReviewer evidence on the integrated revision.';
  const preserved = JSON.stringify(state.issues);
  const again = await publish(data,api,url,'main');
  assert.equal(again.writes,0);
  assert.deepEqual(again.drift,[]);
  assert.deepEqual(again.issues,first.issues);
  assert.equal(JSON.stringify(state.issues),preserved);
  for (const edge of data.dependencies) {
    const blocker = state.issues.find(i => i.number === first.issues[edge.prerequisite]);
    assert(state.edges.get('issues/' + first.issues[edge.dependent] + '/dependencies/blocked_by').includes(blocker.id));
  }
});

test('changed milestone or label is reported without replacing existing issue work', async () => {
  const {api,state} = fixture();
  await publish(data,api,url,'main');
  state.issues[0].milestone = null;
  state.issues[0].labels = [];
  const report = await publish(data,api,url,'main');
  assert.equal(report.writes,0);
  assert(report.drift.includes('F01 milestone differs'));
  assert(report.drift.includes('F01 missing area:architecture'));
  assert.equal(state.issues[0].milestone,null);
});

test('resume after a committed write with a lost response at each phase', async () => {
  for (const stop of [1,28,36,65,129]) {
    const {api,state} = fixture();
    let count=0;
    const interrupted = {...api, async create(path,payload) {
      const result = await api.create(path,payload);
      if (++count === stop) throw Error('lost acknowledgement');
      return result;
    }};
    await assert.rejects(publish(data,interrupted,url,'main'), /lost acknowledgement/);
    const rest = await publish(data,api,url,'main');
    assert.equal(rest.writes,129-stop);
    assert.deepEqual([state.labels.length,state.milestones.length,state.issues.length],[27,8,29]);
    assert.equal((await publish(data,api,url,'main')).writes,0);
  }
});

test('an ambiguous issue or duplicate marker stops before new writes', async () => {
  const {api,state} = fixture();
  state.issues.push({title:'F01 · existing work',body:'',number:1});
  await assert.rejects(publish(data,api,url,'main'),/Ambiguous/);
  assert.equal(state.labels.length,0);
  state.issues[0].body='<!-- forum-backlog:F01 -->';
  state.issues.push({...state.issues[0],number:2});
  await assert.rejects(publish(data,api,url,'main'),/Ambiguous/);
  assert.equal(state.labels.length,0);
});
