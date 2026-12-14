// F03 CLI status inventory. Run: node tools/qualification/cli-status.mjs <output.json>
// Uses only vendor-supported status commands. Keeps categorical fields only: no email, organization,
// account identifiers, tokens or full status text. Signed-out fixtures point each CLI at a fresh, empty
// configuration home created here; the real configuration and credential stores are never opened by this script.
import { execSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const output = process.argv[2] ?? 'f03-cli-status.json';
const overrideVariables = [
  'ANTHROPIC_API_KEY', 'ANTHROPIC_AUTH_TOKEN', 'ANTHROPIC_BASE_URL', 'ANTHROPIC_MODEL', 'CLAUDE_CODE_USE_BEDROCK',
  'CLAUDE_CODE_USE_VERTEX', 'CLAUDE_CONFIG_DIR', 'OPENAI_API_KEY', 'OPENAI_BASE_URL', 'CODEX_API_KEY', 'CODEX_HOME',
];

// Child environment: the caller's environment minus every provider override, as Forum's launcher must do.
const cleanEnv = Object.fromEntries(Object.entries(process.env).filter(([k]) => !overrideVariables.includes(k.toUpperCase())));

function run(command, args, env = cleanEnv) {
  const started = process.hrtime.bigint();
  const r = spawnSync(command, args, { env, encoding: 'utf8', timeout: 60_000, windowsHide: true });
  return { status: r.status, stdout: r.stdout ?? '', stderr: r.stderr ?? '', ms: Number((process.hrtime.bigint() - started) / 1_000_000n) };
}

// Resolve native executables: Forum launches an approved binary directly, never through a shell or npm shim.
const claudeExe = spawnSync('where.exe', ['claude.exe'], { encoding: 'utf8' }).stdout.split(/\r?\n/).map(s => s.trim()).find(Boolean);
const [codexPackage, codexTriple] = process.arch === 'arm64' ? ['codex-win32-arm64', 'aarch64-pc-windows-msvc'] : ['codex-win32-x64', 'x86_64-pc-windows-msvc'];
const codexExe = join(execSync('npm root -g', { encoding: 'utf8' }).trim(),
  '@openai/codex/node_modules/@openai', codexPackage, 'vendor', codexTriple, 'bin', 'codex.exe');
const codexFound = existsSync(codexExe);

function claudeStatus(env) {
  const r = run(claudeExe, ['auth', 'status', '--json'], env);
  let j = {};
  try { j = JSON.parse(r.stdout); } catch { /* categorical failure below */ }
  const expires = typeof j.loginExpiresAt === 'string' ? Date.parse(j.loginExpiresAt) : NaN;
  return {
    exitCode: r.status,
    ms: r.ms,
    parsed: Object.keys(j).length > 0,
    loggedIn: j.loggedIn ?? null,
    authMethod: j.authMethod ?? null,
    apiProvider: j.apiProvider ?? null,
    subscriptionType: j.subscriptionType ?? null,
    planTier: j.planTier ?? null,
    storedClaudeAiLogin: j.storedClaudeAiLogin ?? null,
    loginExpiry: Number.isNaN(expires) ? null : (expires > Date.now() ? 'future' : 'past'),
  };
}

function codexLoginStatus(env) {
  const r = run(codexExe, ['login', 'status'], env);
  const text = `${r.stdout}\n${r.stderr}`;
  const mode = /Logged in using ChatGPT/i.test(text) ? 'chatgpt'
    : /Logged in using (an )?API key/i.test(text) ? 'api-key'
    : /Not logged in/i.test(text) ? 'not-logged-in' : 'unknown';
  return { exitCode: r.status, ms: r.ms, mode };
}

function codexDoctor() {
  const r = run(codexExe, ['doctor', '--json']);
  const checks = {};
  try {
    (function walk(o) {
      if (o && typeof o === 'object') {
        if (o.id && o.status && o.category) { checks[o.id] = o; return; }
        for (const v of Object.values(o)) walk(v);
      }
    })(JSON.parse(r.stdout).checks);
  } catch { /* reported as unparsed */ }
  const d = (id, key) => checks[id]?.details?.[key] ?? null;
  return {
    exitCode: r.status,
    ms: r.ms,
    parsed: Object.keys(checks).length > 0,
    authMode: d('auth.credentials', 'stored auth mode'),
    authStorageMode: d('auth.credentials', 'auth storage mode'),
    sandboxBackend: d('sandbox.helpers', 'sandbox backend'),
    sandboxProvisioning: d('sandbox.helpers', 'sandbox provisioning'),
    filesystemSandbox: d('sandbox.helpers', 'filesystem sandbox'),
    networkSandbox: d('sandbox.helpers', 'network sandbox'),
    deniedReadRestrictions: d('sandbox.helpers', 'denied-read restrictions'),
    approvalPolicy: d('sandbox.helpers', 'approval policy'),
    configuredMcpServers: d('config.load', 'mcp servers'),
    enabledFeatureFlags: d('config.load', 'feature flags enabled'),
    configScope: d('config.load', 'configuration scope'),
    endpointProtection: checks['security.endpoint']?.status ?? null,
    checkStatuses: Object.fromEntries(Object.entries(checks).map(([id, c]) => [id, c.status])),
  };
}

function codexFeature(name) {
  const r = run(codexExe, ['features', 'list']);
  const line = r.stdout.split(/\r?\n/).find(l => l.trim().startsWith(name + ' '));
  return line ? line.trim().split(/\s{2,}/).slice(1).join(' / ') : 'not-listed';
}

function sha256(path) {
  return 'sha256:' + createHash('sha256').update(readFileSync(path)).digest('hex');
}

function signature(path) {
  const r = run('powershell.exe', ['-NoProfile', '-Command',
    `$s=Get-AuthenticodeSignature '${path.replaceAll("'", "''")}'; "$($s.Status)|$($s.SignerCertificate.GetNameInfo('SimpleName',$false))"`]);
  const [status, signer] = r.stdout.trim().split('|');
  return { status: status || 'unknown', signer: signer || null };
}

const emptyClaude = mkdtempSync(join(tmpdir(), 'forum-f03-claude-'));
const emptyCodex = mkdtempSync(join(tmpdir(), 'forum-f03-codex-'));
try {
  const claudeHelp = claudeExe ? run(claudeExe, ['--help']).stdout : '';
  const codexExecHelp = codexFound ? run(codexExe, ['exec', '--help']).stdout : '';
  const result = {
    probe: 'F03 CLI status',
    version: 1,
    generatedAtUtc: new Date().toISOString().replace(/\.\d+Z$/, 'Z'),
    source: {
      commit: run('git', ['rev-parse', 'HEAD']).stdout.trim(),
      dirtyFiles: run('git', ['status', '--porcelain', '--untracked-files=no']).stdout.split(/\r?\n/).filter(Boolean).length,
    },
    developmentShellOverridesPresent: overrideVariables.filter(v => process.env[v] !== undefined),
    claude: !claudeExe ? { installed: false } : {
      version: run(claudeExe, ['--version']).stdout.trim(),
      install: claudeExe ? (/\\\.local\\bin\\/i.test(claudeExe) ? 'native-installer' : 'other') : 'not-found',
      signature: claudeExe ? signature(claudeExe) : null,
      binarySha256: claudeExe ? sha256(claudeExe) : null,
      signedIn: claudeStatus(cleanEnv),
      signedOutFixture: claudeStatus({ ...cleanEnv, CLAUDE_CONFIG_DIR: emptyClaude }),
      candidateFlags: Object.fromEntries(['--print', '--output-format', '--verbose', '--safe-mode', '--restricted', '--strict-mcp-config',
        '--mcp-config', '--tools', '--no-session-persistence', '--model', '--effort', '--bare', '--setting-sources', '--permission-mode']
        .map(f => [f, claudeHelp.includes(f)])),
    },
    codex: !codexFound ? { installed: false } : {
      version: run(codexExe, ['--version']).stdout.trim(),
      install: /\\npm\\node_modules\\/i.test(codexExe) ? 'npm-global-native-binary' : 'other',
      signature: signature(codexExe),
      binarySha256: sha256(codexExe),
      signedIn: codexLoginStatus(cleanEnv),
      signedOutFixture: codexLoginStatus({ ...cleanEnv, CODEX_HOME: emptyCodex }),
      doctor: codexDoctor(),
      features: Object.fromEntries(['prefer_mxc', 'windows_sandbox_service', 'elevated_windows_sandbox'].map(f => [f, codexFeature(f)])),
      candidateExecFlags: Object.fromEntries(['--json', '--ephemeral', '--output-schema', '--ignore-user-config', '--cd', '--sandbox', '--permission-profile', '--skip-git-repo-check']
        .map(f => [f, codexExecHelp.includes(f)])),
    },
  };
  const text = JSON.stringify(result, null, 2);
  writeFileSync(output, text + '\n');
  console.log(text);
} finally {
  rmSync(emptyClaude, { recursive: true, force: true });
  rmSync(emptyCodex, { recursive: true, force: true });
}
