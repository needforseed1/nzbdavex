import { readFileSync, writeFileSync } from 'node:fs';

export function patchRange(original) {
  if (original.includes('davRangeSession')) throw new Error('Already patched');
  let text = original;
  function replaceOnce(anchor, replacement) {
    if (text.split(anchor).length !== 2) throw new Error('Proxy route changed: ' + anchor);
    text = text.replace(anchor, () => replacement);
  }
  replaceOnce('let redirectCount = 0;', `const originalUrl = currentUrl;
        const binding = davRangeSession(req, session, encrypted, originalUrl,
            appConfig.bootstrap.baseUrl, PLAYBACK_PATH_PREFIX, constants.INTERNAL_PROXY_MARKER);
        let saved = binding?.target;
        if (saved) currentUrl = saved;
        let firstHop;
        let redirectCount = 0;`);
  replaceOnce('upstreamResponse = await request(currentUrl, {', `try {
            upstreamResponse = await request(currentUrl, {`);
  replaceOnce('const hop = getRedirectHop(', `} catch (error) {
                if (!saved || req.aborted || res.destroyed) throw error;
                binding.invalidate();
                saved = undefined;
                currentUrl = originalUrl;
                continue;
            }
            if (saved && !binding.valid(upstreamResponse)) {
                binding.invalidate();
                upstreamResponse.body.on('error', () => {});
                upstreamResponse.body.destroy();
                saved = undefined;
                currentUrl = originalUrl;
                continue;
            }
            if (saved && binding.firstReuse()) logger.info('reused nzbdav range target');
            const hop = getRedirectHop(`);
  replaceOnce('redirectCount++;', `if (binding && !redirectCount && upstreamResponse.statusCode === 307) firstHop = hop.location;
            redirectCount++;`);
  replaceOnce('const upstreamDuration = getTimeTakenSincePoint(upstreamStartTime);', `if (firstHop && redirectCount === 1) binding.remember(firstHop, upstreamResponse);
        const upstreamDuration = getTimeTakenSincePoint(upstreamStartTime);`);
  return "import { davRangeSession } from './dav-range.mjs';\n" + text;
}

if (process.argv[1] && process.argv[1] === import.meta.filename && process.argv[2]) {
  const file = process.argv[2];
  writeFileSync(file, patchRange(readFileSync(file, 'utf8')));
}
