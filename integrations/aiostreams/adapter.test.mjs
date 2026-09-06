// Runs inside the stock image with the patched adapter and real upstream deps.
// All network/NNTP work is replaced with deterministic fake SAB/DAV responses.
import { test } from 'node:test';
import assert from 'node:assert/strict';
// Use upstream's entrypoint order: importing a leaf first triggers existing ESM cycles.
await import('/app/packages/core/dist/index.js');
const { SABnzbdApi, UsenetStreamService } = await import('/app/packages/core/dist/debrid/usenet-stream-base.js');
const { DebridFailureCache } = await import('/app/packages/core/dist/debrid/base.js');
const { SettingsRepository } = await import('/app/packages/core/dist/db/repositories/settings.js');
const { settingsStore } = await import('/app/packages/core/dist/config/index.js');
SettingsRepository.getAll = async () => [];
SettingsRepository.getVersion = async () => 0;
await settingsStore.initialise();

const id = '12345678-1234-1234-1234-123456789abc';
const entry = { id, name: 'movie.mkv', size: 1234, webdav_path: `/.ids/1/2/3/4/5/${id}` };
const manifest = { version: 1, complete: true, files: [entry] };
const logger = { debug() {}, info() {}, warn() {}, error() {} };
UsenetStreamService.resolveCache = { async get() {}, async set() {} };
DebridFailureCache.check = async () => {};
DebridFailureCache.mark = async () => {};

class FakeApi extends SABnzbdApi {
  constructor(service, statuses = ['Completed'], payload = manifest) {
    super('http://unused.invalid/api', 'test-key', service, logger);
    this.statuses = [...statuses]; this.payload = payload; this.requests = [];
  }
  async request(params, schema) {
    this.requests.push(params);
    const response = { history: { slots: [{ nzo_id: 'job', status: this.statuses.shift() ?? 'Completed',
      name: 'release', category: 'Movies', storage: '/storage/Movies/release',
      nzbdav_manifest: this.payload, fail_message: 'health verification failed' }] } };
    return { data: schema.parse(response), statusCode: 200, statusText: 'OK', headers: {} };
  }
  async addUrl() { return { nzoId: 'job' }; }
}

class FakeService extends UsenetStreamService {
  constructor(service, api, exists = false) {
    super({ token: 'fixture-token' }, { webdavUrl: 'http://private.invalid/',
      publicWebdavUrl: 'https://public.example/', webdavUser: 'test-user', webdavPassword: 'test-pass',
      apiUrl: 'http://unused.invalid/api', apiKey: 'test-key' }, service);
    this.serviceName = service; this.serviceLogger = logger; this.api = api; this.listings = 0;
    this.webdavClient = { async stat() { if (exists) return { type: 'directory' }; throw { status: 404 }; } };
    this.pollInterval = 1;
  }
  getContentPathPrefix() { return '/content'; }
  getExpectedFolderName() { return 'release'; }
  async collectFiles() {
    this.listings++;
    return { depth: 0, files: [{ filename: '/content/Movies/release/fallback.mkv',
      basename: 'fallback.mkv', size: 1234, type: 'file' }] };
  }
  run(extra = {}) { return this._resolve({ type: 'usenet', nzb: 'https://indexer.invalid/test.nzb',
    filename: 'release', hash: 'fixture', ...extra }, 'release'); }
}

test('targeted nzbdav request opts in, ordinary history and other services do not', async () => {
  const api = new FakeApi('nzbdav');
  await api.history({ nzoIds: ['job'] });
  assert.equal(api.requests.at(-1).nzbdav_manifest, 1);
  await api.history();
  assert.equal(api.requests.at(-1).nzbdav_manifest, undefined);
  await api.history({ nzoIds: ['one', 'two'] });
  assert.equal(api.requests.at(-1).nzbdav_manifest, undefined);
  const other = new FakeApi('altmount');
  await other.history({ nzoIds: ['job'] });
  assert.equal(other.requests.at(-1).nzbdav_manifest, undefined);
});

test('does not consume a manifest before completion; then skips discovery and preserves public URL/auth', async () => {
  const api = new FakeApi('nzbdav', ['Checking', 'Completed']);
  const service = new FakeService('nzbdav', api);
  const url = new URL(await service.run());
  assert.equal(api.requests.length, 2);
  assert.equal(service.listings, 0);
  assert.equal(url.origin, 'https://public.example');
  assert.equal(url.pathname, entry.webdav_path);
  assert.equal(url.username, 'test-user');
  assert.equal(url.password, 'test-pass');
});

test('failed health never selects a file or starts playback even if a manifest is present', async () => {
  const service = new FakeService('nzbdav', new FakeApi('nzbdav', ['Failed']));
  await assert.rejects(service.run(), /health verification failed/);
  assert.equal(service.listings, 0);
});

test('old servers, malformed manifests, other services, existing mounts and positional indexes retain DAV fallback', async () => {
  for (const payload of [undefined, null, { ...manifest, version: 9 }, { ...manifest, files: [] }]) {
    const api = new FakeApi('nzbdav'); api.payload = payload;
    const service = new FakeService('nzbdav', api);
    assert.match(await service.run(), /fallback\.mkv$/);
    assert.equal(service.listings, 1);
  }
  for (const [name, exists, extra] of [['altmount', false, {}], ['nzbdav', true, {}], ['nzbdav', false, { fileIndex: 0 }]]) {
    const service = new FakeService(name, new FakeApi(name), exists);
    assert.match(await service.run(extra), /fallback\.mkv$/);
    assert.equal(service.listings, 1);
  }
});

test('season pack retains upstream episode matching rather than choosing the first entry', async () => {
  const secondId = 'abcdef12-1234-1234-1234-123456789abc';
  const files = [{ ...entry, name: 'Season 1/Example.Show.S01E01.mkv' },
    { ...entry, id: secondId, name: 'Season 1/Example.Show.S01E02.mkv',
      webdav_path: `/.ids/a/b/c/d/e/${secondId}` }];
  const service = new FakeService('nzbdav', new FakeApi('nzbdav', ['Completed'], { ...manifest, files }));
  const url = await service.run({ metadata: { type: 'series', title: 'Example Show', season: 1, episode: 2 } });
  assert.equal(new URL(url).pathname, files[1].webdav_path);
  assert.equal(service.listings, 0);
});
