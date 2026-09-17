import type { HealthCheckHistoryResponse, HealthCheckQueueResponse, HealthCheckResult, HealthRecovery } from "~/clients/backend-client.server";

export type HealthSnapshotOptions = {
    offset: number;
    issueOffset: number;
    repairedOffset: number;
    search: string;
    queueVisible: boolean;
    repairedVisible: boolean;
};

type Fetch = typeof fetch;

async function read<T>(url: string, signal: AbortSignal, fetcher: Fetch): Promise<T> {
    const response = await fetcher(url, { signal });
    if (!response.ok) throw new Error(`Could not refresh health status (${response.status}).`);
    return response.json();
}

export async function loadHealthSnapshot(options: HealthSnapshotOptions, signal: AbortSignal, fetcher: Fetch = fetch) {
    const { offset, issueOffset, repairedOffset, search, queueVisible, repairedVisible } = options;
    const [queue, history, repaired] = await Promise.all([
        queueVisible ? read<HealthCheckQueueResponse>(`/api/get-health-check-queue?pageSize=30&offset=${offset}&search=${encodeURIComponent(search)}`, signal, fetcher) : null,
        read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&summaryOnly=true&offset=${issueOffset}`, signal, fetcher),
        read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&repairedOnly=true&summaryOnly=true&includeStats=false&countOnly=${!repairedVisible}&offset=${repairedOffset}`, signal, fetcher),
    ]);
    const itemIds = [...new Set([...history.items, ...repaired.items].map(item => item.davItemId))];
    const recoveries = itemIds.length > 0
        ? (await read<{ items: HealthRecovery[] }>(`/api/health-recoveries?itemIds=${itemIds.join(",")}`, signal, fetcher)).items
        : [];
    return { queue, history, repaired, recoveries };
}

export async function loadHealthDetails(resultId: string, repaired: boolean, signal: AbortSignal, fetcher: Fetch = fetch): Promise<HealthCheckResult> {
    const result = await read<HealthCheckHistoryResponse>(
        `/api/get-health-check-history?resultId=${encodeURIComponent(resultId)}&repairedOnly=${repaired}&includeStats=false`, signal, fetcher);
    const item = result.items.find(item => item.id === resultId);
    if (!item) throw new Error("This check is no longer available.");
    return item;
}
