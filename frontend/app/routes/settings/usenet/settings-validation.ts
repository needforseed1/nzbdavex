export const MAX_INT32 = 2_147_483_647;
export const MAX_READ_AHEAD_MIB = 1024;
// Largest whole GiB value whose byte count fits the backend's signed Int64.
export const MAX_SEGMENT_CACHE_GIB = 8_589_934_591;

export function isIntegerInRange(value: string | undefined, min: number, max: number): boolean {
    const text = value?.trim() ?? "";
    if (!/^[+-]?\d+$/.test(text)) return false;
    const number = Number(text);
    return Number.isSafeInteger(number) && number >= min && number <= max;
}

export function normalizeOptionalIntegerInput(value: string): string {
    return value.trim() === "" ? "" : value;
}

export function isOptionalIntegerInRange(value: string | undefined, min: number, max: number): boolean {
    return (value?.trim() ?? "") === "" || isIntegerInRange(value, min, max);
}

export function isPositiveInteger(value: string | undefined): boolean {
    return isIntegerInRange(value, 1, Number.MAX_SAFE_INTEGER);
}

export function isValidMaxDownloadConnections(value: string | undefined): boolean {
    return isIntegerInRange(value, 1, MAX_INT32);
}

export function isValidMaxQueueConnections(value: string | undefined, pooledConnections: number): boolean {
    return isOptionalIntegerInRange(value, 1, Math.min(MAX_INT32, pooledConnections));
}

export function isValidStreamingPriority(value: string | undefined): boolean {
    return isIntegerInRange(value, 0, 100);
}

export function isValidReadAheadMiB(value: string | undefined): boolean {
    return isIntegerInRange(value, 1, MAX_READ_AHEAD_MIB);
}

export function isValidSegmentCacheSize(value: string | undefined): boolean {
    return isIntegerInRange(value, 1, MAX_SEGMENT_CACHE_GIB);
}

export function getSettingsDisclosureState(
    saved: Record<string, string>,
    draft: Record<string, string>,
    keys: readonly string[],
    invalidKeys: ReadonlySet<string>,
): { dirty: boolean; invalid: boolean } {
    return {
        dirty: keys.some(key => saved[key] !== draft[key]),
        invalid: keys.some(key => invalidKeys.has(key)),
    };
}
