// Regenerates the protocol v1 golden vectors: `node generate-vectors.mjs` from this directory.
// Valid vectors are canonical bytes (compact JSON, declaration order). Digests are computed here,
// independently of the C# implementation, and the tests require both to agree.
import { createHash } from 'node:crypto';
import { mkdirSync, rmSync, writeFileSync } from 'node:fs';

const sha = text => 'sha256:' + createHash('sha256').update(text, 'utf8').digest('hex');
const write = (dir, name, text) => writeFileSync(`${dir}/${name}`, text);

const sessionRenewal = {
  schemaVersion: '1.0',
  taskId: 't-74',
  revision: 2,
  category: 'component-change',
  objective: 'Reject session renewal at the absolute deadline.',
  authorizedPurpose: 'Maintain the tenant-scoped session component in the approved fixture.',
  constraints: [
    "Use the caller's trusted tenant context and injected UTC clock.",
    'Preserve the existing public result type and persistence schema.',
  ],
  requirements: [
    { id: 'Q1', kind: 'functional', statement: 'At or beyond the idle or absolute deadline, renewal returns Expired and stores nothing.' },
    { id: 'Q2', kind: 'functional', statement: 'Otherwise persist min(now + 30 minutes, created + 8 hours) using compare-and-swap on the store version.' },
  ],
  interfaces: [
    { name: 'ISessionStore', version: '1', source: 'Contracts/ISessionStore.cs' },
    { name: 'RenewResult', version: '1', source: 'Contracts/RenewResult.cs' },
  ],
  dependencyInputs: [{ name: 'session-contract', digest: sha('session-contract v1') }],
  inputFiles: [
    { path: 'Contracts/ISessionStore.cs', size: 412, digest: sha('ISessionStore') },
    { path: 'Contracts/RenewResult.cs', size: 198, digest: sha('RenewResult') },
    { path: 'Sessions/Renewal.cs', size: 1730, digest: sha('Renewal') },
  ],
  permittedChanges: [
    { path: 'Sessions/Renewal.cs', operation: 'modify' },
    { path: 'Tests/ExpiryTests.cs', operation: 'create' },
  ],
  criteria: [
    { id: 'A1', given: "A session belonging to the caller's tenant and a clock at its absolute deadline", when: 'Renewal is requested', then: 'Return Expired and perform zero store updates.', evidence: ['boundary-unit-test', 'independent-consumer-test'] },
    { id: 'A2', given: 'A frozen clock one tick before, at and one tick after each deadline', when: 'Renewal is requested', then: 'Only the before-deadline case renews, to min(now + 30 minutes, created + 8 hours).', evidence: ['boundary-unit-test'] },
  ],
  expectedArtifacts: ['scoped-file-delta', 'criterion-report'],
  buildRecipeId: 'session-fixture-net10-v1',
  completion: 'Return a candidate and report against A1 and A2 for independent verification.',
  destination: { agent: 'claude-code', mode: 'packet-only' },
  budgets: { maxResultBytes: 262144, maxResultFiles: 4, maxDurationSeconds: 1800 },
  expiresAt: '2026-12-15T12:00:00Z',
};

const minimal = {
  ...sessionRenewal,
  taskId: 'docs-1', revision: 1, category: 'documentation',
  objective: 'Add a README for the fixture.', authorizedPurpose: 'Document the approved synthetic fixture.',
  constraints: [], requirements: [], interfaces: [], dependencyInputs: [], inputFiles: [],
  permittedChanges: [{ path: 'README.md', operation: 'create' }],
  criteria: [{ id: 'A1', given: 'The fixture', when: 'A reader opens README.md', then: 'It states the build command.', evidence: ['review'] }],
  expectedArtifacts: ['scoped-file-delta'], buildRecipeId: 'docs-v1', completion: 'Return the file.',
  destination: { agent: 'codex', mode: 'confined-tools' },
};

const unicode = {
  ...minimal, taskId: 'docs-2',
  objective: 'Document the café → bistro rename in Ελληνικά and 日本語 with an emoji 🙂.',
};

const valid = { 'session-renewal': sessionRenewal, minimal, 'unicode-prose': unicode };

const clone = o => structuredClone(o);
const mutate = f => { const p = clone(sessionRenewal); f(p); return JSON.stringify(p); };
const base = JSON.stringify(sessionRenewal);
const invalid = {
  'unknown-field': [mutate(p => { p.priority = 'high'; }), 'UNKNOWN_FIELD'],
  'private-field-conversation': [mutate(p => { p.conversation = ['user: build it']; }), 'PRIVATE_FIELD'],
  'private-field-nested': [mutate(p => { p.criteria[0].sourceSpan = { start: 4, length: 12 }; }), 'PRIVATE_FIELD'],
  'private-field-reasoning': [mutate(p => { p.reasoning = 'internal'; }), 'PRIVATE_FIELD'],
  'duplicate-field': [base.replace('"objective":', '"objective":"Smuggled.","objective":'), 'DUPLICATE_FIELD'],
  'missing-field': [mutate(p => { delete p.completion; }), 'MISSING_FIELD'],
  'null-field': [mutate(p => { p.objective = null; }), 'INVALID_TYPE'],
  'string-revision': [base.replace('"revision":2', '"revision":"2"'), 'INVALID_TYPE'],
  'fractional-revision': [base.replace('"revision":2', '"revision":2.0'), 'INVALID_TYPE'],
  'zero-revision': [mutate(p => { p.revision = 0; }), 'INVALID_VALUE'],
  'unknown-category': [mutate(p => { p.category = 'anything'; }), 'INVALID_VALUE'],
  'unsupported-version': [mutate(p => { p.schemaVersion = '2.0'; }), 'UNSUPPORTED_VERSION'],
  'objective-too-long': [mutate(p => { p.objective = 'x'.repeat(501); }), 'TOO_LONG'],
  'too-many-constraints': [mutate(p => { p.constraints = Array.from({ length: 33 }, (_, i) => 'Constraint ' + i); }), 'TOO_MANY_ITEMS'],
  'no-criteria': [mutate(p => { p.criteria = []; }), 'EMPTY_COLLECTION'],
  'depth-exceeded': [mutate(p => { p.criteria[0].evidence = [['boundary-unit-test']]; }), 'DEPTH_EXCEEDED'],
  'path-traversal': [mutate(p => { p.permittedChanges[1].path = '../Secrets/key.txt'; }), 'INVALID_PATH'],
  'absolute-path': [mutate(p => { p.permittedChanges[1].path = 'C:/Users/owner/notes.txt'; }), 'INVALID_PATH'],
  'device-path': [mutate(p => { p.permittedChanges[1].path = 'Tests/NUL.cs'; }), 'INVALID_PATH'],
  'backslash-path': [mutate(p => { p.permittedChanges[1].path = 'Tests\\ExpiryTests.cs'; }), 'INVALID_PATH'],
  'unsorted-manifest': [mutate(p => { p.inputFiles.reverse(); }), 'MANIFEST_ORDER'],
  'case-collision': [mutate(p => { p.inputFiles.splice(0, 0, { ...p.inputFiles[0], path: 'CONTRACTS/ISessionStore.cs' }); }), 'DUPLICATE_ENTRY'],
  'contract-missing': [mutate(p => { p.inputFiles.splice(1, 1); }), 'CONTRACT_MISSING'],
  'modify-without-preimage': [mutate(p => { p.permittedChanges[0].path = 'Sessions/Other.cs'; }), 'CHANGE_CONFLICT'],
  'create-existing': [mutate(p => { p.permittedChanges[1].path = 'Contracts/RenewResult.cs'; }), 'CHANGE_CONFLICT'],
  'bad-digest': [mutate(p => { p.inputFiles[0].digest = 'md5:abc'; }), 'INVALID_VALUE'],
  'bidi-override': [mutate(p => { p.objective = 'Reject renewal \u202Eenil daed\u202C at the deadline.'; }), 'UNSAFE_TEXT'],
  'control-character': [mutate(p => { p.constraints[0] = 'Line one\nline two'; }), 'UNSAFE_TEXT'],
  'budget-exceeded': [mutate(p => { p.budgets.maxResultBytes = 33554433; }), 'BUDGET_EXCEEDED'],
  'bad-expiry': [mutate(p => { p.expiresAt = '2026-12-15 12:00:00Z'; }), 'INVALID_VALUE'],
  'expiry-too-long': [mutate(p => { p.expiresAt = '2026-12-15T12:00:00+01:00'; }), 'TOO_LONG'],
  'lone-surrogate': [base.replace('Reject session', 'Reject \\ud800session'), 'UNSAFE_TEXT'],
  'non-canonical-whitespace': [JSON.stringify(sessionRenewal, null, 2), 'NON_CANONICAL'],
  'non-canonical-escape': [base.replace('Reject session', 'Reject \\u0073ession'), 'NON_CANONICAL'],
  'trailing-newline-task-id': [mutate(p => { p.taskId = 't-74\n'; }), 'INVALID_VALUE'],
  'trailing-newline-criterion-id': [mutate(p => { p.criteria[1].id = 'A1\n'; }), 'INVALID_VALUE'],
  'trailing-newline-path': [mutate(p => { p.permittedChanges[1].path = 'Tests/ExpiryTests.cs\n'; }), 'INVALID_PATH'],
  'trailing-newline-create-over-input': [mutate(p => { p.permittedChanges[1].path = 'Sessions/Renewal.cs\n'; }), 'INVALID_PATH'],
  'trailing-newline-digest': [mutate(p => { p.inputFiles[0].digest = 'sha256:' + 'a'.repeat(63) + '\n'; }), 'INVALID_VALUE'],
  'unicode-tag-characters': [mutate(p => { p.objective = 'Reject \u{E0041}\u{E0042}session renewal at the deadline.'; }), 'UNSAFE_TEXT'],
  'word-joiner': [mutate(p => { p.objective = 'Reject session\u2060renewal at the deadline.'; }), 'UNSAFE_TEXT'],
  'soft-hyphen': [mutate(p => { p.constraints[0] = 'Use the trusted ten\u00ADant context.'; }), 'UNSAFE_TEXT'],
  'arabic-letter-mark': [mutate(p => { p.objective = 'Reject \u061Csession renewal.'; }), 'UNSAFE_TEXT'],
  'variation-selector': [mutate(p => { p.objective = 'Reject s\uFE01ession renewal.'; }), 'UNSAFE_TEXT'],
  'private-use': [mutate(p => { p.objective = 'Reject \uE000session renewal.'; }), 'UNSAFE_TEXT'],
  'case-mismatched-preimage': [mutate(p => { p.permittedChanges[0].path = 'sessions/renewal.cs'; }), 'CHANGE_CONFLICT'],
  'case-mismatched-contract': [mutate(p => { p.interfaces[1].source = 'contracts/renewresult.cs'; }), 'CONTRACT_MISSING'],
  'create-over-input-other-case': [mutate(p => { p.permittedChanges[1].path = 'SESSIONS/RENEWAL.CS'; }), 'CHANGE_CONFLICT'],
  'file-directory-collision': [mutate(p => { p.permittedChanges[1].path = 'Sessions/Renewal.cs/Extra.cs'; }), 'INVALID_PATH'],
  'dash-segment': [mutate(p => { p.permittedChanges[1].path = 'Tests/-rf.cs'; }), 'INVALID_PATH'],
  'device-name-space-extension': [mutate(p => { p.permittedChanges[1].path = 'Tests/NUL .cs'; }), 'INVALID_PATH'],
  'device-name-com0': [mutate(p => { p.permittedChanges[1].path = 'Tests/com0.cs'; }), 'INVALID_PATH'],
  'malformed': [base.slice(0, -1), 'MALFORMED_JSON'],
  'not-an-object': ['[]', 'INVALID_TYPE'],
};

for (const dir of ['valid', 'invalid']) { rmSync(dir, { recursive: true, force: true }); mkdirSync(dir); }
const expected = { valid: {}, invalid: {} };
for (const [name, packet] of Object.entries(valid)) {
  const text = JSON.stringify(packet);
  write('valid', name + '.json', text);
  expected.valid[name] = sha(text);
}
for (const [name, [text, code]] of Object.entries(invalid)) {
  write('invalid', name + '.json', text);
  expected.invalid[name] = code;
}
writeFileSync('expected.json', JSON.stringify(expected, null, 2) + '\n');
console.log(Object.keys(valid).length + ' valid, ' + Object.keys(invalid).length + ' invalid vectors');
