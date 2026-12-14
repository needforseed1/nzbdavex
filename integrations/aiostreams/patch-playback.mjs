import { readFileSync, writeFileSync } from 'node:fs';

const root = '/app/packages/';
function patch(file, changes, imports = '') {
  const path = root + file;
  let text = readFileSync(path, 'utf8');
  for (const [anchor, replacement] of changes) {
    if (text.split(anchor).length !== 2) throw Error(file + ' changed: ' + anchor);
    text = text.replace(anchor, () => replacement);
  }
  writeFileSync(path, imports + text);
}

const imports = "import { playbackKeys, playbackKeysLive } from './playback-cache.js';\n";
patch('core/dist/main/resources.js', [
  ["Cache.getInstance('pipeline-result',", "Cache.getInstance('pipeline-result-links-v1',"],
  ['const { streams: proxiedStreams, error } =', 'const keys = playbackKeys(finalStreams);\n    const { streams: proxiedStreams, error } ='],
  ['streams: finalStreams,\n        errors,', 'streams: finalStreams,\n        keys,\n        errors,'],
  ['if (cached !== undefined) {', 'if (cached !== undefined && await playbackKeysLive(cached.keys)) {'],
  ["'pipeline result cache hit');\n            return cached;", "'pipeline result cache hit');\n            return cached.response;"],
  ['pipelineResultCache.set(pipelineCacheKey, response, pipelineTtl)', 'pipelineResultCache.set(pipelineCacheKey, { response, keys: processResults.keys }, pipelineTtl)'],
], imports);
patch('core/dist/main/wrapper.js', [
  ['cached = await cacher.get(cacheKey);', "cached = await cacher.get(cacheKey);\n            if (resourceName === 'stream' && !await playbackKeysLive(playbackKeys(cached))) cached = null;"],
  ['if (cached) {', "if (cached && (resourceName !== 'stream' || await playbackKeysLive(playbackKeys(cached)))) {"],
], imports);
patch('server/dist/routes/api/debrid.js', [
  ["next(new APIError(constants.ErrorCode.BAD_REQUEST, undefined, 'Failed to parse file info and not found in store.'));",
   `if (storedFileInfo(fileInfoRaw)) {
                res.set('Cache-Control', 'no-store').status(410).json({
                    success: false, error: { code: 'PLAYBACK_LINK_EXPIRED',
                        message: 'Playback link expired. Refresh the stream list.', acquisitionStarted: false }
                });
                return;
            }
            next(new APIError(constants.ErrorCode.BAD_REQUEST, undefined, 'Malformed playback file info.'));`],
], "import { storedFileInfo } from '/app/packages/core/dist/main/playback-cache.js';\n");
