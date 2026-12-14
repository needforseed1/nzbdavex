// generatePlaybackUrl replaces long file info with a SHA-256 store key.
export function storedFileInfo(value) {
    return /^[a-f0-9]{64}$/.test(value);
}
// Collect keys before the proxy replaces the original playback URLs.
export function playbackKeys(streams) {
    const keys = new Set();
    const prefix = '/api/v1/debrid/playback/';
    function add(url) {
        if (typeof url !== 'string')
            return;
        const start = url.indexOf(prefix);
        if (start < 0)
            return;
        const parts = url
            .slice(start + prefix.length)
            .split(/[?#]/, 1)[0]
            .split('/');
        const key = parts.length === 4 ? parts[1] : parts[2];
        if (key && storedFileInfo(key))
            keys.add(key);
    }
    if (Array.isArray(streams)) {
        for (const stream of streams) {
            add(stream?.url);
            if (Array.isArray(stream?.failoverVariants)) {
                for (const variant of stream.failoverVariants)
                    add(variant?.url);
            }
        }
    }
    return [...keys];
}
// Validate at read time. A cache fill can itself receive old links, and
// restarting a memory-backed file store can invalidate them early.
export async function playbackKeysLive(keys, store) {
    if (!keys.length)
        return true;
    try {
        store ??= (await import('../debrid/utils.js')).fileInfoStore();
        if (!store)
            return false;
        if (store.getMany) {
            for (let i = 0; i < keys.length; i += 128) {
                const batch = keys.slice(i, i + 128);
                const records = await store.getMany(batch);
                if (records.length !== batch.length || !records.every(Boolean))
                    return false;
            }
        }
        else {
            for (let i = 0; i < keys.length; i += 16) {
                const ttl = await Promise.all(keys.slice(i, i + 16).map((k) => store.getTTL(k)));
                if (!ttl.every((seconds) => seconds > 0))
                    return false;
            }
        }
        return true;
    }
    catch {
        return false;
    }
}
