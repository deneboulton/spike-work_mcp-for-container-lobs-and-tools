// Static file server + log collector for the channel-lifecycle spike.
// The OpenFin views POST their observations here so the whole run is observable
// from one terminal (and from outside the container) with wall-clock ordering.
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = dirname(fileURLToPath(import.meta.url));
const PORT = 5199;
const MIME = { '.html': 'text/html', '.mjs': 'text/javascript', '.js': 'text/javascript', '.json': 'application/json' };

/** @type {{ t: string, source: string, msg: string }[]} */
const log = [];

// One-shot command queue: the orchestrating terminal POSTs a command, the
// platform window polls it — the only way to drive entity-level operations
// (View.destroy etc.) from outside the container without UI automation.
/** @type {string[]} */
const commands = [];

createServer(async (req, res) => {
  const url = new URL(req.url ?? '/', `http://localhost:${PORT}`);
  if (req.method === 'POST' && url.pathname === '/log') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      try {
        const entry = { t: new Date().toISOString(), ...JSON.parse(body) };
        log.push(entry);
        console.log(`${entry.t} [${entry.source}] ${entry.msg}`);
      } catch {
        console.log('bad log payload:', body.slice(0, 200));
      }
      res.writeHead(204).end();
    });
    return;
  }
  if (url.pathname === '/log') {
    res.writeHead(200, { 'content-type': 'application/json' }).end(JSON.stringify(log, null, 2));
    return;
  }
  if (url.pathname === '/clear') {
    log.length = 0;
    res.writeHead(204).end();
    return;
  }
  if (req.method === 'POST' && url.pathname === '/cmd') {
    let body = '';
    req.on('data', (c) => (body += c));
    req.on('end', () => {
      commands.push(body.trim());
      console.log(`command queued: ${body.trim()}`);
      res.writeHead(204).end();
    });
    return;
  }
  if (url.pathname === '/cmd') {
    res.writeHead(200, { 'content-type': 'text/plain' }).end(commands.shift() ?? '');
    return;
  }
  const file = url.pathname === '/' ? '/provider.html' : url.pathname;
  try {
    const data = await readFile(join(root, file));
    res.writeHead(200, { 'content-type': MIME[extname(file)] ?? 'application/octet-stream' }).end(data);
  } catch {
    res.writeHead(404).end('not found');
  }
}).listen(PORT, () => console.log(`spike server on http://localhost:${PORT}`));
