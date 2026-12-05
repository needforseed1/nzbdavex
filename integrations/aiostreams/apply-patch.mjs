import { readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { stripTypeScriptTypes } from 'node:module';

const here = dirname(fileURLToPath(import.meta.url));

/** Exact, fail-closed seams in upstream's shared adapter; all behavior is nzbdav-only. */
export function patchAdapter(original, typescript = false) {
  let text = original;
  function replaceOnce(old, replacement) {
    const count = text.split(old).length - 1;
    if (count !== 1) throw new Error(`Upstream drift: expected one anchor (${count} found): ${old.slice(0, 100)}`);
    text = text.replace(old, replacement);
  }
  const indent = typescript ? '  ' : '    ';
  const inner = indent.repeat(2);
  text = `import { readNzbdavManifest } from './nzbdav-manifest.js';\n` + text.replace(/^\uFEFF/, '');
  replaceOnce("  nzo_id: z.string(),".replace(/^  /, indent),
    `${indent}nzbdav_manifest: z.unknown().optional(),\n${indent}nzo_id: z.string(),`);
  replaceOnce(`${indent}bytes: slot.bytes,`, `${indent}bytes: slot.bytes,\n${indent}nzbdavManifest: slot.nzbdav_manifest,`);
  replaceOnce(`${inner}${indent}category: params.category,`, `${inner}${indent}category: params.category,\n${inner}${indent}nzbdav_manifest: this.serviceName === 'nzbdav' && params.nzoIds?.length === 1 ? 1 : undefined,`);
  replaceOnce(`${inner}let alreadyExists = false;`,
    `${inner}let completedManifest${typescript ? ': unknown' : ''};\n${inner}let alreadyExists = false;`);
  replaceOnce('// Use slot.storage as source of truth for the content path',
    `// The manifest is only consumed after waitForHistorySlot has confirmed Completed.\n${inner}${indent}completedManifest = slot.nzbdavManifest;\n\n${inner}${indent}// Use slot.storage as source of truth for the content path`);
  const marker = '// Get list of all files in the content folder recursively, stopping when we find video files';
  const listing = 'const { files: allFiles, depth } = await this.collectFiles(contentPath);';
  const start = text.indexOf(marker);
  if (start === -1 || text.indexOf(marker, start + 1) !== -1) throw new Error('Upstream drift: listing marker');
  const at = text.indexOf(listing, start);
  if (at === -1 || at - start > 500) throw new Error('Upstream drift: listing seam');
  const replacement = `// Explicit positional indexes retain upstream DAV ordering.\n${inner}const manifestFiles = this.serviceName === 'nzbdav' && playbackInfo.fileIndex === undefined\n${inner}${indent}? readNzbdavManifest(completedManifest) : undefined;\n${inner}const { files: allFiles, depth } = manifestFiles\n${inner}${indent}? { files: manifestFiles, depth: 0 }\n${inner}${indent}: await this.collectFiles(contentPath);\n${inner}if (manifestFiles) this.serviceLogger.info({ count: manifestFiles.length }, 'using completed nzbdav manifest; skipped WebDAV discovery');`;
  text = text.slice(0, at) + replacement + text.slice(at + listing.length);
  return text;
}

/**
 * Upstream's proxy route skips the pipe when the client left before upstream
 * headers arrived, but never destroys the unread body. With bodyTimeout 0 that
 * upstream response then stays open, stalled, until the process restarts.
 */
export function patchProxyRoute(original) {
  const anchor = /^([ \t]*)\/\/ Ends this request only; the session idles out on its own\.$/m;
  const matches = original.match(new RegExp(anchor.source, 'gm')) ?? [];
  if (matches.length !== 1) throw new Error(`Upstream drift: expected one proxy finally anchor (${matches.length} found)`);
  return original.replace(anchor, (line, pad) => [
    `${pad}// nzbdavex: release an upstream body no pipe consumed (client left before headers).`,
    `${pad}if (upstreamResponse?.body && !upstreamResponse.body.destroyed) {`,
    `${pad}  upstreamResponse.body.on('error', () => {});`,
    `${pad}  upstreamResponse.body.destroy();`,
    `${pad}}`,
    line,
  ].join('\n'));
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const [mode, target] = process.argv.slice(2);
  if (mode === '--proxy-source' || mode === '--proxy-dist') {
    if (!target) throw new Error('Usage: apply-patch.mjs --proxy-source|--proxy-dist /path/to/routes/api/proxy.ts|js');
    const original = readFileSync(target, 'utf8');
    if (original.includes('nzbdavex: release an upstream body')) throw new Error('Already patched; use a fresh upstream file');
    writeFileSync(target, patchProxyRoute(original));
    console.log('Applied nzbdavex proxy upstream cleanup (' + mode.slice(8) + ')');
    process.exit(0);
  }
  if (!['--source', '--dist'].includes(mode) || !target) throw new Error('Usage: apply-patch.mjs --source|--dist /path/to/usenet-stream-base.ts|js');
  const typescript = mode === '--source';
  const original = readFileSync(target, 'utf8');
  if (original.includes('readNzbdavManifest')) throw new Error('Already patched; use a fresh upstream file');
  const patched = patchAdapter(original, typescript);
  // Validate every anchor before writing either file.
  const helper = readFileSync(join(here, 'nzbdav-manifest.ts'), 'utf8');
  const output = typescript ? helper : stripTypeScriptTypes(helper);
  writeFileSync(join(dirname(target), `nzbdav-manifest.${typescript ? 'ts' : 'js'}`), output);
  writeFileSync(target, patched);
  console.log('Applied nzbdav completion-manifest integration (' + mode.slice(2) + ')');
}
