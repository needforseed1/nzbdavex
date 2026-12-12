import { createHash } from 'node:crypto';

// Private to this proxy process. Bind a stable file only after both proxy
// authorization and stream admission, never return a DAV address to a client.
const targets = new Map();
const lifetimeMs = 30_000;
const maxTargets = 256;
let cleanup;
function scheduleCleanup() {
  if (cleanup) return;
  // One timer, even during a burst of parallel seeks. Keep no references to
  // evicted entries in pending callbacks.
  cleanup = setTimeout(() => {
    cleanup = undefined;
    for (const [key, entry] of targets) {
      if (entry.expires <= Date.now()) targets.delete(key);
    }
    if (targets.size) scheduleCleanup();
  }, 1000).unref();
}
const davPath = /^\/\.ids\/(?:[a-f0-9]\/){5}[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/;

export function davRangeSession(req, session, encrypted, initial, base, prefix, marker) {
  const range = /^bytes=(\d+)-(\d*)$/.exec(req.headers.range ?? '');
  if (!range || req.method !== 'GET' || !encrypted || !session?.ok ||
      !session.handle.sessionId || !req.params.encryptedAuthAndData ||
      Object.keys(req.headers).some(name => name.startsWith('if-'))) return;
  try {
    const url = new URL(initial);
    if (url.origin !== new URL(base).origin || !url.pathname.startsWith(prefix) ||
        url.searchParams.get(marker) !== '1') return;
  } catch { return; }

  const key = createHash('sha256').update(JSON.stringify([
    session.handle.sessionId, req.params.encryptedAuthAndData, initial,
  ])).digest('hex');
  const hit = targets.get(key);
  if (hit && hit.expires <= Date.now()) targets.delete(key);
  const active = targets.get(key);

  return {
    target: active?.target,
    valid(response) {
      if (response.statusCode !== 206) return false;
      const m = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(response.headers['content-range'] ?? '');
      if (!m || m[1] !== range[1]) return false;
      const size = Number(m[3]);
      const end = range[2] ? Math.min(Number(range[2]), size - 1) : size - 1;
      return Number.isSafeInteger(size) && end >= Number(range[1]) && Number(m[2]) === end &&
        (!active || active.size === size);
    },
    firstReuse() {
      if (!active || active.used) return false;
      active.used = true;
      return true;
    },
    invalidate() {
      if (targets.get(key) === active) targets.delete(key);
    },
    remember(target, response) {
      if (!target || target.length > 4096 || !this.valid(response)) return;
      const url = URL.parse(target);
      if (!url || !['http:', 'https:'].includes(url.protocol) || url.search || url.hash ||
          !davPath.test(url.pathname)) return;
      if (targets.has(key)) return; // A concurrent range already bound this session.
      if (targets.size >= maxTargets) targets.delete(targets.keys().next().value);
      const entry = { target, size: Number(response.headers['content-range'].split('/')[1]),
        expires: Date.now() + lifetimeMs };
      targets.set(key, entry);
      scheduleCleanup();
    },
  };
}
