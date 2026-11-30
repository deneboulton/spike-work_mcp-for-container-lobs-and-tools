// One command to bring the whole demo up.
//
//   npm run up           → websocket mode: bridge (kernel topology, dev WS hub) + all four
//                          Vite dev servers, then opens the kernel/router/desk pages in the
//                          default browser (the kernel topology needs those pages OPEN — a
//                          dev-browser page IS the window).
//   npm run up:openfin   → container mode: Vite servers first, then the five OpenFin
//                          manifests (kernel platform → router → desks → gallery), then the
//                          bridge on the provider's bus hub (--Bridge:Transport=openfin), with
//                          the bus key the script asks you to paste from the router window. The manifests
//                          carry a placeholder licenseKey and a shared --security-realm so
//                          the demo runs isolated from any other OpenFin runtime on the
//                          desktop — both are dev-safe, no OpenFin key required.
//
// Sequencing is the whole reason this is a script and not a `concurrently` line: OpenFin
// windows must not launch until their Vite URL serves, and the bridge readiness check is
// what turns "processes spawned" into "demo actually up".
import { spawn, exec } from 'node:child_process';
import { setTimeout as delay } from 'node:timers/promises';
import { createInterface } from 'node:readline/promises';

const openfin = process.argv.includes('--openfin');
const children = [];

const COLORS = { bridge: '\x1b[33m', trader: '\x1b[36m', sales: '\x1b[32m', services: '\x1b[35m', gallery: '\x1b[34m', openfin: '\x1b[91m' };
const RESET = '\x1b[0m';

function run(name, command, args) {
  const child = spawn(command, args, { shell: true, stdio: ['ignore', 'pipe', 'pipe'] });
  const prefix = `${COLORS[name] ?? ''}[${name}]${RESET} `;
  const pipe = (stream) => stream.on('data', (d) => {
    for (const line of d.toString().split(/\r?\n/)) if (line.trim()) console.log(prefix + line);
  });
  pipe(child.stdout);
  pipe(child.stderr);
  child.on('exit', (code) => console.log(`${prefix}exited (${code})`));
  children.push(child);
  return child;
}

async function waitFor(url, label, timeoutMs = 90_000) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    try {
      const res = await fetch(url);
      if (res.ok) return;
    } catch { /* not up yet */ }
    await delay(1_000);
  }
  throw new Error(`${label} did not become ready at ${url} within ${timeoutMs / 1000}s`);
}

function openInBrowser(url) {
  // `start` needs an empty title argument when the target is quoted.
  exec(`start "" "${url}"`);
}

process.on('SIGINT', () => {
  console.log('\nshutting down…');
  // With shell:true the tracked children are cmd.exe wrappers; the grandchildren
  // (vite, dotnet) actually die via the console's CTRL_C_EVENT broadcast — kill()
  // here is belt-and-braces. If this ever runs detached from a console, the bridge
  // on :7346 would survive and lock DLLs; keep it console-attached.
  for (const c of children) c.kill();
  process.exit(0);
});

// --- Vite dev servers (both modes: OpenFin windows load from these URLs too) -----------
run('trader', 'npm', ['run', 'dev', '-w', 'fx-trader']);
run('sales', 'npm', ['run', 'dev', '-w', 'fx-sales']);
run('services', 'npm', ['run', 'dev', '-w', 'platform-services']);
run('gallery', 'npm', ['run', 'dev', '-w', 'gallery']);

await Promise.all([
  waitFor('http://localhost:5173', 'fx-trader'),
  waitFor('http://localhost:5174', 'fx-sales'),
  waitFor('http://localhost:5175/kernel.html', 'platform-services'),
  waitFor('http://localhost:5176', 'gallery'),
]);
console.log('all dev servers up');

if (openfin) {
  // Kernel platform first (it owns the interop broker the others attach to), then the
  // router (the delivery seat), then the apps. openfin-cli blocks while an app runs, so
  // each launch is fire-and-forget; the RVM shares one realm-scoped runtime across all.
  for (const manifest of ['platform-kernel', 'interop-router', 'fx-trader', 'fx-sales', 'gallery']) {
    run('openfin', 'npx', ['openfin-cli', '--launch', '--config', `manifests/${manifest}.manifest.json`]);
    await delay(manifest === 'platform-kernel' ? 8_000 : 3_000); // broker must exist before attachers boot
  }
  // The bridge joins the container bus with the key the platform provider just minted, which
  // only the router window shows (it changes on every provider start, so it cannot be configured
  // ahead of time). Ask the operator for it rather than start a bridge the hub will refuse.
  const rl = createInterface({ input: process.stdin, output: process.stdout });
  const busKey = (await rl.question('\nPaste the bus key from the Interop Router window (Bus key → Copy): ')).trim();
  rl.close();
  run('bridge', 'dotnet', [
    'run', '--project', 'dotnet/src/Platform.Server', '--',
    '--Bridge:Topology=kernel', '--Bridge:Transport=openfin', `--Bridge:BusKey=${busKey}`,
  ]);
} else {
  run('bridge', 'dotnet', ['run', '--project', 'dotnet/src/Platform.Server', '--', '--Bridge:Topology=kernel']);
}

await waitFor('http://localhost:7346/readyz', 'bridge', 120_000);

if (!openfin) {
  // The kernel topology is only live once its seats exist — in dev, a browser page is a seat.
  for (const url of [
    'http://localhost:5175/kernel.html',
    'http://localhost:5175/router.html',
    'http://localhost:5173',
    'http://localhost:5174',
    'http://localhost:5176',
  ]) {
    openInBrowser(url);
    await delay(400);
  }
}

await delay(3_000); // give registrations a beat before reporting
const ready = await fetch('http://localhost:7346/readyz').then((r) => r.json());
console.log('\n=== demo up ===');
console.log(`mode:      ${openfin ? 'openfin (security realm mcp-demo)' : 'websocket (dev)'}`);
console.log(`topology:  ${ready.topology} · transport: ${ready.transport}`);
console.log(`apps:      ${ready.apps.map((a) => `${a.appId} (${a.tools} tools, ${a.resources} res)`).join(' · ') || '(none yet — open/focus the app windows)'}`);
console.log('mcp:       http://localhost:7346/mcp   (streamable HTTP)');
console.log('press Ctrl+C to stop everything\n');
