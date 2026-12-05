// Runs inside the stock image against upstream's real proxy route.
// The upstream is a local fake stream; nothing leaves the container.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import http from 'node:http';
import { once } from 'node:events';
import { createRequire } from 'node:module';

await import('/app/packages/core/dist/index.js');
const { settingsStore } = await import('/app/packages/core/dist/config/index.js');
const { SettingsRepository } = await import('/app/packages/core/dist/db/repositories/settings.js');
SettingsRepository.getAll = async () => [];
SettingsRepository.getVersion = async () => 0;
await settingsStore.initialise();
const express = createRequire('/app/packages/server/package.json')('express');
const { default: proxyRouter } = await import('/app/packages/server/dist/routes/api/proxy.js');

const [username, password] = process.env.AIOSTREAMS_AUTH.split(':');
const b64 = (value) => Buffer.from(JSON.stringify(value)).toString('base64url');

/** A slow, endless stream: headers after `headerDelayMs`, then 64 KiB chunks under backpressure. */
async function startUpstream(headerDelayMs) {
  const sockets = [];
  const server = http.createServer((req, res) => {
    // A reset is a close too; once() would reject on its 'error'.
    req.socket.on('error', () => {});
    const closed = new Promise((resolve) => req.socket.on('close', resolve));
    sockets.push({ closed, socket: req.socket });
    setTimeout(() => {
      if (req.socket.destroyed) return;
      res.writeHead(200, { 'content-type': 'video/x-matroska' });
      const chunk = Buffer.alloc(64 * 1024);
      const pump = () => { while (!res.destroyed && res.write(chunk)); };
      res.on('drain', pump);
      pump();
    }, headerDelayMs);
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return { server, sockets, url: `http://127.0.0.1:${server.address().port}/file.mkv` };
}

async function startProxy() {
  const app = express();
  app.use('/proxy', proxyRouter);
  const server = app.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return server;
}

function proxyPath(target) {
  return `/proxy/u.${b64({ username, password })}.${b64({ url: target, type: 'stream' })}/file.mkv`;
}

async function closesWithin(closed, ms) {
  return Promise.race([closed.then(() => true), new Promise((r) => setTimeout(() => r(false), ms).unref())]);
}

test('client gone before upstream headers: upstream connection is closed', async (t) => {
  const upstream = await startUpstream(300);
  const proxy = await startProxy();
  t.after(() => { upstream.server.closeAllConnections(); upstream.server.close(); proxy.closeAllConnections(); proxy.close(); });

  const req = http.get({ port: proxy.address().port, host: '127.0.0.1', path: proxyPath(upstream.url) });
  req.on('error', () => {});
  while (upstream.sockets.length === 0) await new Promise((r) => setTimeout(r, 10));
  req.destroy();

  assert.equal(await closesWithin(upstream.sockets[0].closed, 3000), true,
    'upstream socket left open after the client disconnected');
});

test('client gone mid-body: upstream connection is closed', async (t) => {
  const upstream = await startUpstream(0);
  const proxy = await startProxy();
  t.after(() => { upstream.server.closeAllConnections(); upstream.server.close(); proxy.closeAllConnections(); proxy.close(); });

  const req = http.get({ port: proxy.address().port, host: '127.0.0.1', path: proxyPath(upstream.url) });
  req.on('error', () => {});
  const [res] = await once(req, 'response');
  assert.equal(res.statusCode, 200);
  await once(res, 'data');
  req.destroy();

  assert.equal(await closesWithin(upstream.sockets[0].closed, 3000), true,
    'upstream socket left open after the client disconnected');
});
