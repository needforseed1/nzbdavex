export type RecheckRun = { davItemId: string; runId: string; state: string };

export type RecheckProgress = {
    automaticEnabled: boolean; connections: number; windowEnabled: boolean;
    windowStart: string; windowEnd: string; timezone: string; nextOpening: string | null;
    schedulerState: string;
    activeJob: {
        davItemId: string; runId: string; path: string; statusText: string;
        checkedSegments: number; totalSegments: number;
    } | null;
    jobs: RecheckRun[];
};

export async function loadRecheckProgress(runs: RecheckRun[], signal: AbortSignal, fetcher: typeof fetch = fetch) {
    const requestedRunIds = [...new Set(runs.map(run => run.runId))];
    const batches: string[][] = [];
    for (let offset = 0; offset < requestedRunIds.length; offset += 100)
        batches.push(requestedRunIds.slice(offset, offset + 100));
    if (batches.length === 0) batches.push([]);
    const snapshots = await Promise.all(batches.map(async ids => {
        const itemIds = runs.filter(run => ids.includes(run.runId)).map(run => run.davItemId);
        const query = ids.length > 0 ? `&runIds=${ids.join(",")}&itemIds=${itemIds.join(",")}` : "";
        const response = await fetcher(`/api/health-rechecks?progressOnly=true${query}`, { signal });
        if (!response.ok) throw new Error("Progress unavailable");
        return response.json() as Promise<RecheckProgress>;
    }));
    return { progress: snapshots[0], requestedRunIds, jobs: snapshots.flatMap(snapshot => snapshot.jobs) };
}

export function mergePendingRechecks(current: RecheckRun[], incoming: RecheckRun[]): RecheckRun[] {
    const byFile = new Map(current.map(run => [run.davItemId, run]));
    for (const run of incoming) {
        if (run.state === "Pending") byFile.set(run.davItemId, run);
    }
    return [...byFile.values()];
}

export function reconcilePendingRechecks(current: RecheckRun[], requestedRunIds: string[], jobs: RecheckRun[]): RecheckRun[] {
    const requested = new Set(requestedRunIds);
    const pending = new Set(jobs.filter(job => job.state === "Pending").map(job => job.runId));
    // An absent run was removed or superseded. An older response must not clear a newer request.
    const remaining = current.filter(run => !requested.has(run.runId) || pending.has(run.runId));
    return remaining.length === current.length ? current : remaining;
}
