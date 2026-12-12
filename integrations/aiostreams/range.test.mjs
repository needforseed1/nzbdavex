// Runs inside the stock image against upstream's real proxy route.
// The upstream is a local fake stream; nothing leaves the container.
import { test } from 'node:test';
import assert from 'node:assert/strict';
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

const { createProxy, PLAYBACK_PATH_PREFIX, constants } = await import('/app/packages/core/dist/index.js');
const { davRangeSession } = await import('/app/packages/server/dist/routes/api/dav-range.mjs');
const base = process.env.BASE_URL;
const path = '/.ids/1/2/3/4/5/12345678-1234-1234-1234-123456789abc';
const play = PLAYBACK_PATH_PREFIX + 'test?' + constants.INTERNAL_PROXY_MARKER + '=1';

test('encrypted proxy ranges pin the file, use fresh headers and re-resolve on failure', async t => {
  let resolves = 0;
  const reads = [];
  let stale = false;
  const app = express();
  app.use('/proxy', proxyRouter);
  app.get(PLAYBACK_PATH_PREFIX + 'test', (_req, res) => {
    resolves++;
    res.redirect(307, base + path);
  });
  app.get(path, (req, res) => {
    reads.push(req.headers.range);
    if (stale) {
      stale = false;
      return res.sendStatus(404);
    }
    const [, start, end] = /bytes=(\d+)-(\d+)/.exec(req.headers.range);
    res.status(206).set('Content-Range', 'bytes ' + start + '-' + end + '/10')
      .send(Buffer.from('0123456789'.slice(Number(start), Number(end) + 1)));
  });
  const server = app.listen(3000, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => { server.closeAllConnections(); server.close(); });
  const proxy = createProxy({ id: 'builtin', enabled: true, credentials: process.env.AIOSTREAMS_AUTH });
  const [link] = await proxy.generateUrls([{url: base + play, filename:'test.mkv'}]);
  const target = base + '/proxy/' + link.split(constants.BUILTIN_PROXY_PATH_PREFIX)[1];
  async function read(range) {
    const response = await fetch(target, {headers: {range}});
    assert.equal(response.status, 206);
    return response.text();
  }
  assert.equal(await read('bytes=0-0'), '0');
  assert.equal(await read('bytes=8-9'), '89');
  // One initial probe, a seek and a burst of independent parallel reads.
  const ranges = Array.from({length: 21}, (_, i) => 'bytes=' + i % 10 + '-' + i % 10);
  const chunks = await Promise.all(ranges.map(read));
  assert.equal(chunks.join(''), '012345678901234567890');
  assert.equal(reads.length, 23);
  assert.equal(resolves, 1);
  stale = true;
  assert.equal(await read('bytes=1-3'), '123');
  assert.equal(resolves, 2);
  assert.deepEqual(reads.slice(-2), ['bytes=1-3', 'bytes=1-3']);
});

test('only the same admitted encrypted session may reuse a validated DAV range', () => {
  const req = {method:'GET', headers:{range:'bytes=1-2'}, params:{encryptedAuthAndData:'one'}};
  function open(id='x', encrypted=true, src=base+play) {
    return davRangeSession(req, {ok:true,handle:{sessionId:id}}, encrypted, src, base,
      PLAYBACK_PATH_PREFIX, constants.INTERNAL_PROXY_MARKER);
  }
  const good = {statusCode:206, headers:{'content-range':'bytes 1-2/10'}};
  open().remember(base + '/other', good);
  open().remember(base + path, {statusCode:206,headers:{'content-range':'bytes 1-2/1'}});
  assert.equal(open().target, undefined);
  open().remember(base + path, good);
  assert.equal(open().target, base + path);
  assert.equal(open().valid({statusCode:206,headers:{'content-range':'bytes 1-2/11'}}), false);
  assert.equal(open().firstReuse(), true);
  assert.equal(open().firstReuse(), false);
  assert.equal(open('y').target, undefined);
  assert.equal(open('x', false), undefined);
  assert.equal(open('x', true, 'https://other.invalid'+play), undefined);
  req.params.encryptedAuthAndData = 'two';
  assert.equal(open().target, undefined);
});

test('an expired binding cannot be reused by the same player', t => {
  t.mock.timers.enable({apis:['Date'], now: 10000});
  const req = {method:'GET', headers:{range:'bytes=1-'}, params:{encryptedAuthAndData:'expiry'}};
  const open = () => davRangeSession(req, {ok:true,handle:{sessionId:'expiry'}}, true, base+play,
    base, PLAYBACK_PATH_PREFIX, constants.INTERNAL_PROXY_MARKER);
  open().remember(base + path, {statusCode:206, headers:{'content-range':'bytes 1-9/10'}});
  assert.equal(open().target, base + path);
  t.mock.timers.tick(30001);
  assert.equal(open().target, undefined);
});
