import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { stripTypeScriptTypes } from 'node:module';
import { patchAdapter } from './apply-patch.mjs';

const helper = stripTypeScriptTypes(readFileSync(new URL('./nzbdav-manifest.ts', import.meta.url), 'utf8'));
const { readNzbdavManifest } = await import('data:text/javascript;base64,' + Buffer.from(helper).toString('base64'));
const id = '12345678-1234-1234-1234-123456789abc';
const file = { id, name: 'Season 1/Show.S01E02 #?.mkv', size: 1234,
  webdav_path: `/.ids/1/2/3/4/5/${id}` };
const manifest = { version: 1, complete: true, files: [file] };

test('valid nested file retains title, size and stable same-server path', () => {
  assert.deepEqual(readNzbdavManifest(manifest), [{ filename: file.webdav_path,
    basename: 'Show.S01E02 #?.mkv', size: 1234, type: 'file', lastmod: '', etag: null }]);
});

test('missing, unsupported, partial, empty and oversized manifests fall back', () => {
  for (const bad of [null, undefined, '', [], {}, { ...manifest, version: 2 },
    { ...manifest, complete: false }, { ...manifest, files: [] },
    { ...manifest, files: Array(1025).fill(file) }]) assert.equal(readNzbdavManifest(bad), undefined);
});

test('malformed files invalidate the entire manifest rather than hiding episodes', () => {
  for (const change of [{ size: -1 }, { size: Number.MAX_SAFE_INTEGER + 1 }, { size: '1234' },
    { name: '../escape.mkv' }, { name: '/absolute.mkv' }, { name: 'a\\b.mkv' },
    { name: 'a//b.mkv' }, { name: 'a\u0000b.mkv' }, { id: 'invalid' },
    { webdav_path: 'https://other.example/video' }, { webdav_path: '//other.example/video' },
    { webdav_path: '/content/unrelated/movie.mkv' }, { webdav_path: file.webdav_path + '?token=evil' }]) {
    assert.equal(readNzbdavManifest({ ...manifest, files: [{ ...file, ...change }] }), undefined);
  }
  assert.equal(readNzbdavManifest({ ...manifest, files: [file, file] }), undefined);
  assert.equal(readNzbdavManifest({ ...manifest, files: [file, null] }), undefined);
});

test('patcher fails closed against an unrelated or already patched adapter', () => {
  assert.throws(() => patchAdapter('export class ChangedUpstream {}'), /Upstream drift/);
});
