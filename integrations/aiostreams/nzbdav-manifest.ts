import type { FileStat } from 'webdav';

/** Optional extension: any unsupported or incomplete payload uses ordinary DAV discovery. */
export function readNzbdavManifest(value: unknown): FileStat[] | undefined {
  if (!value || typeof value !== 'object') return undefined;
  const manifest = value as Record<string, unknown>;
  if (manifest.version !== 1 || manifest.complete !== true ||
      !Array.isArray(manifest.files) || manifest.files.length === 0 || manifest.files.length > 1024) {
    return undefined;
  }
  const ids = new Set<string>();
  const names = new Set<string>();
  const files: FileStat[] = [];
  for (const entry of manifest.files) {
    if (!entry || typeof entry !== 'object') return undefined;
    const { id, name, size, webdav_path: path } = entry;
    if (typeof id !== 'string' || !/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(id) ||
        typeof name !== 'string' || name.length > 4096 || name.includes('\\') || /[\x00-\x1f\x7f]/.test(name) ||
        name.split('/').some(part => part === '' || part === '.' || part === '..') ||
        !Number.isSafeInteger(size) || size < 0 ||
        path !== `/.ids/${id.slice(0, 5).split('').join('/')}/${id}` || ids.has(id) || names.has(name)) {
      return undefined;
    }
    ids.add(id);
    names.add(name);
    files.push({ filename: path, basename: name.split('/').at(-1)!, size,
      type: 'file', lastmod: '', etag: null });
  }
  return files;
}
