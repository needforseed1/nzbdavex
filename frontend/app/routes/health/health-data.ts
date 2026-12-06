import type {
    HealthCheckHistoryResponse,
    HealthCheckResult,
    HealthCheckUpcomingBucket,
    HealthCheckUpcomingItem,
    HealthCheckUpcomingResponse,
    HealthRecovery,
} from "~/clients/backend-client.server";
import { formatFileSize } from "../../utils/file-size";

export type UpcomingScope = "due" | "24h";

export type HealthSnapshotOptions = {
    issueOffset: number;
    repairedOffset: number;
    upcomingOffset?: number;
    upcomingScope?: UpcomingScope;
    repairedVisible: boolean;
    upcomingVisible?: boolean;
};

type Fetch = typeof fetch;

async function read<T>(url: string, signal: AbortSignal, fetcher: Fetch): Promise<T> {
    const response = await fetcher(url, { signal });
    if (!response.ok) throw new Error(`Could not refresh health status (${response.status}).`);
    return response.json();
}

export async function loadHealthSnapshot(options: HealthSnapshotOptions, signal: AbortSignal, fetcher: Fetch = fetch) {
    const {
        issueOffset,
        repairedOffset,
        upcomingOffset = 0,
        upcomingScope = "24h",
        repairedVisible,
        upcomingVisible = false,
    } = options;
    const upcomingUrl = upcomingVisible
        ? `/api/get-health-check-upcoming?pageSize=30&offset=${upcomingOffset}&scope=${upcomingScope}`
        : `/api/get-health-check-upcoming?summaryOnly=true&scope=${upcomingScope}`;
    const [history, repaired, upcoming] = await Promise.all([
        read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&summaryOnly=true&offset=${issueOffset}`, signal, fetcher),
        read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&repairedOnly=true&summaryOnly=true&includeStats=false&countOnly=${!repairedVisible}&offset=${repairedOffset}`, signal, fetcher),
        read<HealthCheckUpcomingResponse>(upcomingUrl, signal, fetcher),
    ]);
    const itemIds = [...new Set([...history.items, ...repaired.items].map(item => item.davItemId))];
    const recoveries = itemIds.length > 0
        ? (await read<{ items: HealthRecovery[] }>(`/api/health-recoveries?itemIds=${itemIds.join(",")}`, signal, fetcher)).items
        : [];
    return { history, repaired, upcoming, recoveries };
}

export async function loadHealthDetails(resultId: string, repaired: boolean, signal: AbortSignal, fetcher: Fetch = fetch): Promise<HealthCheckResult> {
    const result = await read<HealthCheckHistoryResponse>(
        `/api/get-health-check-history?resultId=${encodeURIComponent(resultId)}&repairedOnly=${repaired}&includeStats=false`, signal, fetcher);
    const item = result.items.find(item => item.id === resultId);
    if (!item) throw new Error("This check is no longer available.");
    return item;
}

export function formatUpcomingBucket(bucket: HealthCheckUpcomingBucket): string {
    if (bucket.nzbCount === 0) return "none";
    const nzbs = `${bucket.nzbCount.toLocaleString()} ${bucket.nzbCount === 1 ? "NZB" : "NZBs"}`;
    const files = `${bucket.fileCount.toLocaleString()} ${bucket.fileCount === 1 ? "file" : "files"}`;
    return `${nzbs} (${files} · ${formatFileSize(bucket.totalBytes)})`;
}

export function formatUpcomingSummary(
    upcoming: Pick<HealthCheckUpcomingResponse, "dueNow" | "next24Hours">,
): string {
    const hasWaiting = upcoming.dueNow.nzbCount > 0;
    const hasNext24h = upcoming.next24Hours.nzbCount > 0;
    if (hasWaiting && hasNext24h)
        return `${formatUpcomingBucket(upcoming.dueNow)} waiting · ${formatUpcomingBucket(upcoming.next24Hours)} in next 24h`;
    if (hasWaiting)
        return `${formatUpcomingBucket(upcoming.dueNow)} waiting`;
    if (hasNext24h)
        return `${formatUpcomingBucket(upcoming.next24Hours)} in next 24h`;
    return "nothing scheduled in next 24h";
}

export function formatUpcomingFiles(item: Pick<HealthCheckUpcomingItem, "fileCount" | "dueFileCount" | "totalBytes">): string {
    const files = `${item.fileCount.toLocaleString()} ${item.fileCount === 1 ? "file" : "files"}`;
    const partialWaiting = item.dueFileCount > 0 && item.dueFileCount < item.fileCount
        ? ` (${item.dueFileCount.toLocaleString()} waiting)`
        : "";
    return `${files}${partialWaiting} · ${formatFileSize(item.totalBytes)}`;
}

export function formatUpcomingWhen(
    item: Pick<HealthCheckUpcomingItem, "status" | "nextCheckAt">,
    nowMs: number = Date.now(),
): string {
    switch (item.status) {
        case "Checking": return "Checking now";
        case "Manual": return "Manual recheck";
        case "Queued": return "Queued ahead";
        case "Initial": return "Initial check";
        case "Due": return "Waiting now";
        case "Upcoming": {
            if (!item.nextCheckAt) return "Next 24h";
            const diffMs = new Date(item.nextCheckAt).getTime() - nowMs;
            if (!Number.isFinite(diffMs) || diffMs <= 60_000) return "Soon";
            if (diffMs < 3_600_000) return `In ${Math.round(diffMs / 60_000)}m`;
            return `In ${Math.round(diffMs / 3_600_000)}h`;
        }
    }
}
