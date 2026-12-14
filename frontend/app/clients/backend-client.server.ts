import { BACKEND_URL, FRONTEND_BACKEND_API_KEY } from "~/utils/runtime-config.server";

class BackendClient {
    public async isOnboarding(): Promise<boolean> {
        const url = BACKEND_URL + "/api/is-onboarding";

        const response = await fetch(url, {
            method: "GET",
            headers: {
                "Content-Type": "application/json",
                "x-api-key": FRONTEND_BACKEND_API_KEY
            }
        });

        if (!response.ok) {
            throw new Error(`Failed to fetch onboarding status: ${(await response.json()).error}`);
        }

        const data = await response.json();
        return data.isOnboarding;
    }

    public async createAccount(username: string, password: string): Promise<boolean> {
        const url = BACKEND_URL + "/api/create-account";

        const response = await fetch(url, {
            method: "POST",
            headers: {
                "x-api-key": FRONTEND_BACKEND_API_KEY
            },
            body: (() => {
                const form = new FormData();
                form.append("username", username);
                form.append("password", password);
                form.append("type", "admin");
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to create account: ${(await response.json()).error}`);
        }

        const data = await response.json();
        return data.status;
    }

    public async authenticate(username: string, password: string): Promise<boolean> {
        const url = BACKEND_URL + "/api/authenticate";

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                form.append("username", username);
                form.append("password", password);
                form.append("type", "admin");
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to authenticate: ${(await response.json()).error}`);
        }

        const data = await response.json();
        return data.authenticated;
    }

    public async getQueue(limit: number, start: number = 0): Promise<QueueResponse> {
        const url = BACKEND_URL + `/api?mode=queue&start=${start}&limit=${limit}`;

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get queue: ${(await response.json()).error}`);
        }

        const data = await response.json();
        return data.queue;
    }

    public async getHistory(
        limit: number,
        start: number = 0,
        category: string | null = null,
        nzoIds: string[] = [],
        options?: { search?: string | null; status?: string | null },
    ): Promise<HistoryResponse> {
        const params = new URLSearchParams({
            mode: "history",
            start: String(start),
            pageSize: String(limit),
        });
        if (category) params.set("category", category);
        if (nzoIds.length > 0) params.set("nzo_ids", nzoIds.join(","));
        const search = options?.search?.trim();
        if (search) params.set("search", search);
        const status = options?.status?.trim();
        if (status && status !== "all") params.set("status", status);
        const url = BACKEND_URL + `/api?${params}`;

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get history: ${(await response.json()).error}`);
        }

        const data = await response.json();
        return data.history;
    }

    public async addNzb(nzbFile: File): Promise<string> {
        var config = await this.getConfig(["api.manual-category"]);
        var category = config.find(item => item.configName === "api.manual-category")?.configValue || "uncategorized";
        const url = BACKEND_URL + `/api?mode=addfile&cat=${category}&priority=0&pp=0`;

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                form.append("nzbFile", nzbFile, nzbFile.name);
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to add nzb file: ${(await response.json()).error}`);
        }
        const data = await response.json();
        if (!data.nzo_ids || data.nzo_ids.length != 1) {
            throw new Error(`Failed to add nzb file: unexpected response format`);
        }
        return data.nzo_ids[0];
    }

    public async searchIndexers(q: string, limit: number = 100): Promise<SearchIndexersResponse> {
        const url = BACKEND_URL + "/api/search-indexers";
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                form.append("q", q);
                form.append("limit", String(limit));
                return form;
            })()
        });
        if (!response.ok) {
            throw new Error(`Failed to search indexers: ${(await response.json()).error}`);
        }
        return await response.json();
    }

    public async addNzbFromUrl(nzbUrl: string, nzbName: string): Promise<string> {
        const config = await this.getConfig(["api.manual-category"]);
        const category = config.find(item => item.configName === "api.manual-category")?.configValue || "uncategorized";
        const params = new URLSearchParams({
            mode: "addurl",
            cat: category,
            priority: "0",
            pp: "0",
            name: nzbUrl,
            nzbname: nzbName,
        });
        const url = BACKEND_URL + `/api?${params.toString()}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "POST", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to add nzb url: ${(await response.json()).error}`);
        }
        const data = await response.json();
        if (!data.nzo_ids || data.nzo_ids.length !== 1) {
            throw new Error("Failed to add nzb url: unexpected response format");
        }
        return data.nzo_ids[0];
    }

    public async listWebdavDirectory(directory: string): Promise<DirectoryItem[]> {
        const url = BACKEND_URL + "/api/list-webdav-directory";

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                form.append("directory", directory);
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to list webdav directory: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.items;
    }

    public async getConfig(keys: string[]): Promise<ConfigItem[]> {
        const url = BACKEND_URL + "/api/get-config";

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                for (const key of keys) {
                    form.append("config-keys", key);
                }
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to get config items: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.configItems || [];
    }

    public async getSettingsMetadata(): Promise<SettingMetadata[]> {
        const response = await fetch(BACKEND_URL + "/api/get-settings-metadata", {
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY },
        });
        if (!response.ok) throw new Error(`Failed to get settings metadata: ${response.status}`);
        const data = await response.json();
        return data.settings || [];
    }

    public async updateConfig(configItems: ConfigItem[]): Promise<boolean> {
        const url = BACKEND_URL + "/api/update-config";

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "POST",
            headers: { "x-api-key": apiKey },
            body: (() => {
                const form = new FormData();
                for (const item of configItems) {
                    form.append(item.configName, item.configValue);
                }
                return form;
            })()
        });

        if (!response.ok) {
            throw new Error(`Failed to update config items: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.status;
    }

    public async getBlobMigrationRemaining(): Promise<number> {
        const url = BACKEND_URL + "/api/get-blob-migration-status";
        const response = await fetch(url, {
            method: "GET",
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY },
        });
        if (!response.ok) {
            throw new Error(`Failed to get blob migration status: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return Number.isInteger(data.remaining) && data.remaining > 0 ? data.remaining : 0;
    }

    public async getHealthCheckQueue(pageSize?: number): Promise<HealthCheckQueueResponse> {
        let url = BACKEND_URL + "/api/get-health-check-queue";

        if (pageSize !== undefined) {
            url += `?pageSize=${pageSize}`;
        }

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "GET",
            headers: { "x-api-key": apiKey }
        });

        if (!response.ok) {
            throw new Error(`Failed to get health check queue: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data;
    }

    public async getHealthCheckUpcoming(options?: {
        summaryOnly?: boolean;
        scope?: "due" | "24h";
        offset?: number;
        pageSize?: number;
    }): Promise<HealthCheckUpcomingResponse> {
        const params = new URLSearchParams();
        if (options?.summaryOnly) params.set("summaryOnly", "true");
        if (options?.scope) params.set("scope", options.scope);
        if (options?.offset) params.set("offset", String(options.offset));
        if (options?.pageSize !== undefined) params.set("pageSize", String(options.pageSize));
        const qs = params.toString();
        const url = `${BACKEND_URL}/api/get-health-check-upcoming${qs ? `?${qs}` : ""}`;
        const response = await fetch(url, {
            method: "GET",
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY }
        });
        if (!response.ok) {
            throw new Error(`Failed to get upcoming health checks: ${(await response.json()).error}`);
        }
        return response.json();
    }

    public async getWatchdogEntries(limit: number = 200): Promise<WatchdogEntry[]> {
        const url = BACKEND_URL + `/api/get-watchdog-entries?limit=${limit}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "GET", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get watchdog entries: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.entries ?? [];
    }

    public async resolveWatchdogRetry(eventId: number): Promise<WatchdogRetryMatch[]> {
        const form = new FormData();
        form.append("eventId", String(eventId));
        const response = await fetch(BACKEND_URL + "/api/resolve-watchdog-retry", {
            method: "POST",
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY },
            body: form,
        });
        const data = await response.json();
        if (!response.ok) throw new Error(data?.error ?? `Could not resolve saved NZB (${response.status})`);
        return data.matches ?? [];
    }

    public async retryWatchdogNzb(eventId: number, blobId: string): Promise<WatchdogRetryResult> {
        const form = new FormData();
        form.append("eventId", String(eventId));
        form.append("blobId", blobId);
        const response = await fetch(BACKEND_URL + "/api/retry-watchdog-nzb", {
            method: "POST",
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY },
            body: form,
        });
        const data = await response.json();
        if (!response.ok) throw new Error(data?.error ?? `Could not retry saved NZB (${response.status})`);
        return data;
    }

    public async clearWatchdogEntries(clickIds?: string[]): Promise<number> {
        const url = BACKEND_URL + `/api/clear-watchdog-entries`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const headers: Record<string, string> = { "x-api-key": apiKey };
        let body: string | undefined;
        if (clickIds && clickIds.length > 0) {
            headers["Content-Type"] = "application/json";
            body = JSON.stringify({ clickIds });
        }
        const response = await fetch(url, { method: "POST", headers, body });
        if (!response.ok) {
            throw new Error(`Failed to clear watchdog entries: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.deleted ?? 0;
    }

    public async getPlaybackSessions(
        limit: number = 500,
        options?: { filter?: string, deep?: boolean, cursor?: string },
    ): Promise<PlaybackHistoryPage> {
        const params = new URLSearchParams({ limit: String(limit) });
        if (options?.filter) params.set("filter", options.filter);
        if (options?.deep) params.set("deep", "true");
        if (options?.cursor) params.set("cursor", options.cursor);
        const url = BACKEND_URL + `/api/get-playback-sessions?${params}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "GET", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get playback sessions: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return {
            plays: Array.isArray(data?.plays) ? data.plays : [],
            plexStatus: data?.plexStatus ?? {
                enabled: false,
                connected: false,
            },
            sampledSessions: data?.sampledSessions ?? 0,
            truncated: data?.truncated ?? false,
            limit: data?.limit ?? limit,
            nextCursor: data?.nextCursor ?? null,
        };
    }

    public async getPlaybackSessionDetail(id: string): Promise<PlaybackSessionDetail> {
        const url = BACKEND_URL + `/api/get-playback-session-detail?id=${encodeURIComponent(id)}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "GET", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get playback session: ${(await response.json()).error}`);
        }
        return await response.json();
    }

    public async clearPlaybackSessions(): Promise<number> {
        const url = BACKEND_URL + `/api/clear-playback-sessions`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "POST", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to clear playback sessions: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data.deleted ?? 0;
    }

    public async getHealthCheckHistory(pageSize?: number, repairedOnly = false,
        options: { summaryOnly?: boolean; countOnly?: boolean; includeStats?: boolean } = {}): Promise<HealthCheckHistoryResponse> {
        const params = new URLSearchParams();
        if (pageSize !== undefined) params.set("pageSize", String(pageSize));
        if (repairedOnly) params.set("repairedOnly", "true");
        for (const [key, value] of Object.entries(options)) params.set(key, String(value));
        const url = `${BACKEND_URL}/api/get-health-check-history?${params}`;

        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "GET",
            headers: { "x-api-key": apiKey }
        });

        if (!response.ok) {
            throw new Error(`Failed to get health check history: ${(await response.json()).error}`);
        }
        const data = await response.json();
        return data;
    }

    public async getHealthRecoveries(itemIds: string[]): Promise<HealthRecovery[]> {
        if (itemIds.length === 0) return [];
        const response = await fetch(`${BACKEND_URL}/api/health-recoveries?itemIds=${[...new Set(itemIds)].join(",")}`, {
            headers: { "x-api-key": FRONTEND_BACKEND_API_KEY },
        });
        if (!response.ok) throw new Error("Failed to fetch health recovery status.");
        return (await response.json() as { items: HealthRecovery[] }).items;
    }

    public async getOverviewStats(window: OverviewWindow = "24h"): Promise<OverviewStatsResponse> {
        const url = `${BACKEND_URL}/api/get-overview-stats?window=${window}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, {
            method: "GET",
            headers: { "x-api-key": apiKey }
        });

        if (!response.ok) {
            throw new Error(`Failed to get overview stats: ${(await response.json()).error}`);
        }
        return await response.json();
    }

    public async getLogs(params: GetLogsParams = {}): Promise<GetLogsResponse> {
        const qs = new URLSearchParams();
        if (params.limit !== undefined) qs.set("limit", String(params.limit));
        if (params.levels && params.levels.length > 0) qs.set("levels", params.levels.join(","));
        if (params.source) qs.set("source", params.source);
        if (params.search) qs.set("search", params.search);
        if (params.beforeSequence !== undefined) qs.set("beforeSequence", String(params.beforeSequence));
        const url = `${BACKEND_URL}/api/get-logs${qs.toString() ? `?${qs.toString()}` : ""}`;
        const apiKey = FRONTEND_BACKEND_API_KEY;
        const response = await fetch(url, { method: "GET", headers: { "x-api-key": apiKey } });
        if (!response.ok) {
            throw new Error(`Failed to get logs: ${(await response.json()).error}`);
        }
        return await response.json();
    }

}

export const backendClient = new BackendClient();

export type QueueResponse = {
    slots: QueueSlot[],
    noofslots: number,
}

export type QueueSlot = {
    nzo_id: string,
    priority: string,
    filename: string,
    cat: string,
    percentage: string,
    true_percentage: string,
    health_percentage?: string | null,
    status: string,
    mb: string,
    mbleft: string,
    nzb_blob_id?: string | null,
    indexer?: string | null,
    providers?: ProviderUsage[] | null,
    recovery_notice?: QueueRecoveryNotice | null,
}

export type QueueRecoveryNotice = {
    phase: "prep" | "health",
    count: number,
}

export type ProviderUsage = {
    host: string,
    nickname?: string | null,
    segments: number,
}

export type HistoryResponse = {
    slots: HistorySlot[],
    noofslots: number,
    categories: string[],
}

export type HistorySlot = {
    nzo_id: string,
    nzb_name: string,
    name: string,
    category: string,
    display_category?: string,
    status: string,
    bytes: number,
    storage: string,
    download_time: number,
    created_at_unix?: number,
    prep_duration_ms?: number | null,
    health_duration_ms?: number | null,
    health_wait_duration_ms?: number | null,
    fail_message: string,
    nzb_blob_id?: string,
    indexer?: string | null,
    providers?: ProviderUsage[] | null,
}

export type HistoryItemDetail = {
    id: string,
    jobName: string,
    fileName: string,
    category: string,
    displayCategory: string,
    status: string,
    sizeBytes: number,
    createdAtUnix: number,
    downloadTimeSeconds: number,
    prepDurationMs?: number | null,
    healthDurationMs?: number | null,
    healthWaitDurationMs?: number | null,
    failMessage?: string | null,
    indexer?: string | null,
    nzbBlobId?: string | null,
    lastPlayedAtUnix?: number | null,
    kind?: string | null,
    encrypted?: boolean | null,
    segmentCount?: number | null,
    releaseDateUnix?: number | null,
    mountPath?: string | null,
    mountPaths?: string[],
    explorePath?: string | null,
    health?: HistoryItemDetailHealth | null,
    files: HistoryItemDetailFile[],
    totalFileCount: number,
    totalMountedSizeBytes: number,
    reads?: HistoryItemDetailReads | null,
    watchdogClickId?: string | null,
    watchdogAttempts: WatchdogEntry[],
}

export type HistoryItemDetailHealth = {
    status: "Healthy" | "Unhealthy" | "Unverified" | "Unchecked" | string,
    scope?: "full" | "sampled" | "partial" | string | null,
    checkedArticles?: number | null,
    totalArticles?: number | null,
    lastCheckUnix?: number | null,
    nextCheckUnix?: number | null,
    unhealthyFileCount: number,
    recheckItemIds: string[],
    repairResultId?: string | null,
    canRepairViaArr?: boolean,
    history?: HistoryItemDetailHealthHistoryEntry[],
}

export type HistoryItemDetailHealthHistoryEntry = {
    id: string,
    createdAtUnix: number,
    result: "Healthy" | "Unhealthy" | "Unverified" | string,
    repairStatus: string,
    message?: string | null,
    durationMs?: number | null,
    checkedSegments?: number | null,
    totalSegments?: number | null,
    manual: boolean,
}

export type HistoryItemDetailFile = {
    id: string,
    name: string,
    path: string,
    sizeBytes: number,
    subType: string,
    segmentCount?: number | null,
    encrypted?: boolean | null,
    idPath?: string | null,
    lastHealthCheckUnix?: number | null,
    nextHealthCheckUnix?: number | null,
    streamUrl?: string | null,
}

export type HistoryItemDetailReads = {
    count: number,
    lastReadAtUnix?: number | null,
    totalBytesServed: number,
    lastClient?: string | null,
    medianFirstByteMs?: number | null,
    recent?: HistoryItemDetailReadEntry[],
}

export type HistoryItemDetailReadEntry = {
    id: string,
    endedAtUnix: number,
    source: string,
    bytesServed: number,
    firstByteMs?: number | null,
    durationMs: number,
    endReason: string,
}

export type WatchdogOutcome =
    | "PreVerifyAvailable"
    | "PreVerifyDead"
    | "PreVerifyTimeout"
    | "Cancelled"
    | "EnqueueFailed"
    | "QueueFailed"
    | "QueueCompleted"
    | "BudgetTimeout"
    | "ExcludedByPattern";

export type WatchdogEntry = {
    id: number,
    clickId: string,
    attemptedAtUnix: number,
    contentType: string,
    requestedTitle: string,
    candidateTitle: string,
    indexerName: string,
    size: number,
    rankIndex: number,
    outcome: WatchdogOutcome,
    failReason: string | null,
    durationMs: number,
    prepDurationMs?: number | null,
    healthDurationMs?: number | null,
    healthWaitDurationMs?: number | null,
    prepStats?: WatchdogPrepStats | null,
    healthStats?: WatchdogHealthStats | null,
    isWinner: boolean,
    providerHost?: string | null,
    providerNickname?: string | null,
    queueItemId?: string | null,
    nzbBlobId?: string | null,
    retryQueueItemId?: string | null,
}

export type WatchdogRetryMatch = {
    blobId: string,
    confidence: "exact" | "strong" | "plausible",
    sourceStatus: string,
    title: string,
    indexer?: string | null,
    category: string,
    size: number,
    createdAtUnix: number,
}

export type WatchdogRetryResult = {
    status: boolean,
    queueItemId: string,
    existing: boolean,
}

export type WatchdogPrepStats = {
    fileCount: number,
    connections: number,
    queueWaitMs: number,
    firstSegmentsMs: number,
    par2Ms: number,
    rarMs: number,
    processorsMs: number,
    healthQualificationMs?: number,
    lazyRarMounted: boolean,
    firstSegmentFallbacks: number,
    lastStage?: string | null,
    providers: WatchdogPrepProvider[],
}

export type WatchdogPrepProvider = {
    providerId: string,
    host: string,
    nickname?: string | null,
    articles: number,
    bytes: number,
    attempts: number,
    missing: number,
    timeouts: number,
    errors: number,
    workMs: number,
}

export type WatchdogHealthStats = {
    totalArticles: number,
    foundArticles?: number | null,
    missingArticles?: number | null,
    providers: WatchdogHealthProvider[],
}

export type WatchdogHealthProvider = {
    providerId: string,
    host: string,
    nickname?: string | null,
    preferred: boolean,
    probeFound: number,
    probeReceived: number,
    probeStatus?: string | null,
    batches: number,
    attempted: number,
    received: number,
    found: number,
    missing: number,
    failures: number,
    workMs: number,
    rate: number,
}

/**
 * Plays are grouped after the raw session rows are sampled, so the page has to
 * know how deep the sample went: "3 with issues" out of the last 500 reads is a
 * different statement from "3 with issues, ever".
 */
export type PlaybackHistoryPage = {
    nextCursor?: string | null,
    plays: PlaybackPlay[],
    plexStatus: PlexStatus,
    sampledSessions: number,
    truncated: boolean,
    limit: number,
}

/** One grouped access to one file by one client, classified by observable evidence. */
export type PlaybackPlay = {
    key: string,
    title: string,
    nzbName?: string | null,
    category?: string | null,
    /** Application that originally submitted the NZB; not necessarily the current reader. */
    submissionSource?: "sonarr" | "radarr" | "streaming" | string | null,
    path: string,
    davItemId?: string | null,
    historyItemId?: string | null,
    clientIp?: string | null,
    clientUserAgent?: string | null,
    startedAtUnix: number,
    endedAtUnix: number,
    watchedMs: number,
    spanMs: number,
    fileSize?: number | null,
    maxOffset: number,
    reachedPct?: number | null,
    bytesServed: number,
    bytesFetched: number,
    avgBytesPerSecond: number,
    /** What usenet delivered, against what the client took (avgBytesPerSecond). */
    sourceBytesPerSecond: number,
    firstByteMs?: number | null,
    /** Time-weighted bytes queued ahead of the article currently being read. */
    averageReadAheadBytes?: number | null,
    /** Lowest queued bytes sustained for one second after the read-ahead target was reached. */
    minimumReadAheadBytes?: number | null,
    endReason: PlaybackEndReason,
    errorNote?: string | null,
    hasDiagnostics: boolean,
    /** A tiny successful read, commonly a header or metadata probe; exact intent is unknown. */
    isProbe: boolean,
    /** The WebDAV client was rclone; the process or container behind its shared mount is unknown. */
    isRcloneActivity: boolean,
    /** A substantial direct read whose transfer behavior looks like playback. */
    isReliablePlayback: boolean,
    /** Strong access-pattern evidence of background activity through the shared mount. */
    isLikelyBackgroundActivity: boolean,
    /** Specific mount-side purpose inferred without knowing the process behind rclone. */
    mountPurpose?: "symlink-resolution" | "import-inspection" | "analysis-probe" | string | null,
    mountRelatedFileCount?: number | null,
    mountCompletedAtUnix?: number | null,
    /** Plex purpose observed for this existing NzbDAVex read. */
    plexPurpose?: string | null,
    /** Exact media path or explicitly weaker time-only evidence. */
    plexConfidence?: "exact-path" | "time-only" | string | null,
    plexProduct?: string | null,
    plexPlayer?: string | null,
    plexPlatform?: string | null,
    plexRatingKey?: string | null,
    plexDetail?: string | null,
    plexIsTranscode?: boolean | null,
    /** Compact Plex/source correlation; raw offsets and timelines are not stored. */
    plexPlaybackImpact?: "buffering-observed" | "progress-stalled" | "progress-continued" | string | null,
    /** Exact or uniquely correlated time-only Plex playing read; not watch progress. */
    isPlexPlayback?: boolean,
    issues: string[],
    counters: PlaybackCounters,
    providers: PlaybackProvider[],
    sessions: PlaybackSession[],
}

export type PlexStatus = {
    enabled: boolean,
    connected: boolean,
    lastSuccessfulPollAtUnix?: number | null,
    lastError?: string | null,
    activitiesConnected?: boolean | null,
    activitiesError?: string | null,
    serverName?: string | null,
    serverVersion?: string | null,
}

export type PlaybackEndReason = "completed" | "aborted" | "timeout" | "error";

export type PlaybackSession = {
    id: string,
    path: string,
    fileName?: string | null,
    davItemId?: string | null,
    historyItemId?: string | null,
    clientIp?: string | null,
    clientUserAgent?: string | null,
    startedAtUnix: number,
    endedAtUnix: number,
    startedAtMs: number,
    endedAtMs: number,
    durationMs: number,
    requestCount: number,
    bytesServed: number,
    bytesFetched: number,
    fileSize?: number | null,
    maxOffset: number,
    firstByteMs?: number | null,
    averageReadAheadBytes?: number | null,
    minimumReadAheadBytes?: number | null,
    endReason: PlaybackEndReason,
    errorNote?: string | null,
    hasDiagnostics: boolean,
    plexPurpose?: string | null,
    plexConfidence?: "exact-path" | "time-only" | string | null,
    plexProduct?: string | null,
    plexPlayer?: string | null,
    plexPlatform?: string | null,
    plexRatingKey?: string | null,
    plexDetail?: string | null,
    plexIsTranscode?: boolean | null,
    plexPlaybackImpact?: "buffering-observed" | "progress-stalled" | "progress-continued" | string | null,
    issues: string[],
    counters: PlaybackCounters,
    providers: PlaybackProvider[],
}

export type PlaybackCounters = {
    upstreamStalls: number,
    maxUpstreamStallMs: number,
    totalUpstreamStallMs: number,
    /** Non-overlapping wall-clock time with one or more upstream waits. */
    upstreamWaitWallMs: number,
    maxUpstreamWaitWallMs: number,
    /** Waits where ready segments sat behind one slow article. */
    headOfLineStalls: number,
    totalHeadOfLineStallMs: number,
    downstreamStalls: number,
    maxDownstreamStallMs: number,
    totalDownstreamStallMs: number,
    fallbackRescues: number,
    providerRotations: number,
    fallbackBudgetExhaustions: number,
    cacheHits: number,
    cacheMisses: number,
    connectionPermitWaits: number,
    maxConnectionPermitWaitMs: number,
    providerPoolWaits: number,
    maxProviderPoolWaitMs: number,
    failoverSaves: number,
    /** Articles served to the player as zeros. Wrong data, not late data. */
    zeroFilledSegments: number,
    zeroFilledBytes: number,
    /** Bodies that went silent mid-transfer and had to be fetched again. */
    bodyStallRecoveries: number,
}

export type PlaybackProvider = {
    providerId: string,
    host: string,
    nickname?: string | null,
    segments: number,
    bytes: number,
    attempts: number,
    rescued: number,
    missing: number,
    timeouts: number,
    errors: number,
    isBackup: boolean,
}

export type PlaybackSessionDetail = {
    session: PlaybackSession,
    title?: string | null,
    nzbName?: string | null,
    category?: string | null,
    articleDetailAvailable: boolean,
    /** Whether "no article rows" is explained by retention having expired. */
    articleDetailExpired: boolean,
    articleRetentionHours: number,
    articles: PlaybackArticleFetch[],
    articleCounts: PlaybackArticleCount[],
}

export type PlaybackArticleFetch = {
    atUnix: number,
    atMs: number,
    providerId: string,
    host: string,
    nickname?: string | null,
    status: PlaybackArticleStatus,
    durationMs: number,
    retries: number,
    bytes: number,
}

export type PlaybackArticleCount = {
    providerId: string,
    host: string,
    nickname?: string | null,
    status: PlaybackArticleStatus,
    count: number,
    avgDurationMs: number,
    maxDurationMs: number,
}

export type PlaybackArticleStatus =
    "Ok" | "Missing" | "Timeout" | "Corrupt" | "Auth" | "Network" | "Other";

export type DirectoryItem = {
    name: string,
    isDirectory: boolean,
    size: number | null | undefined,
    nzbBlobId?: string,
}

export type ConfigItem = {
    configName: string,
    configValue: string,
}

export type SettingMetadata = {
    key: string,
    effectiveValue: string,
}

export type SearchIndexersResponse = {
    status: boolean,
    error?: string,
    results: SearchIndexerResult[],
    indexers: IndexerStatus[],
}

export type SearchIndexerResult = {
    indexer: string,
    title: string,
    nzbUrl: string,
    size: number,
    posted: string | null,
}

export type IndexerStatus = {
    name: string,
    ok: boolean,
    resultCount: number,
    error: string | null,
    elapsedMs: number,
}

export type TestUsenetConnectionRequest = {
    host: string,
    port: string,
    useSsl: string,
    user: string,
    pass: string
}

export type HealthCheckQueueResponse = {
    totalCount: number,
    uncheckedCount: number,
    items: HealthCheckQueueItem[]
}

export type HealthCheckUpcomingBucket = {
    nzbCount: number,
    fileCount: number,
    totalBytes: number,
}

export type HealthCheckUpcomingItem = {
    groupKey: string,
    path: string,
    fileCount: number,
    dueFileCount: number,
    totalBytes: number,
    status: "Checking" | "Manual" | "Queued" | "Initial" | "Due" | "Upcoming",
    nextCheckAt: string | null,
}

export type HealthCheckUpcomingResponse = {
    automaticEnabled: boolean,
    dueNow: HealthCheckUpcomingBucket,
    next24Hours: HealthCheckUpcomingBucket,
    totalCount: number,
    items: HealthCheckUpcomingItem[],
}

export type HealthCheckQueueItem = {
    id: string,
    name: string,
    path: string,
    releaseDate: string | null,
    lastHealthCheck: string | null,
    nextHealthCheck: string | null,
    progress: number,
}

export type HealthCheckHistoryResponse = {
    totalCount: number,
    stats: HealthCheckStats[],
    items: HealthCheckResult[]
}

export type HealthCheckStats = {
    result: HealthResult,
    repairStatus: RepairAction,
    count: number
}

export type HealthRecovery = {
    davItemId: string; resultId: string; runId: string; state: string; message: string;
    releaseTitle: string | null; canRetry: boolean; canDismiss: boolean; scope: string; sourceNzbId: string | null;
};

export type HealthCheckObservation = {
    id: string,
    createdAt: string,
    result: HealthResult,
    message: string | null,
    details: HealthCheckDetails | null,
}

export type HealthCheckResult = HealthCheckObservation & {
    latestCheck?: HealthCheckObservation | null,
    davItemId: string,
    path: string,
    repairStatus: RepairAction,
    nzbBlobId: string | null,
    nzbName: string | null,
    issueGroup?: {
        confirmedMissingArticles: number | null,
        fileIds: string[],
        newRecoveryResultId: string | null,
        // Streaming (AIOStreams) history job; no Arr knows these files.
        streamedJobId?: string | null,
        recordedFailedChecks: number | null,
        files: { davItemId: string, path: string, message: string | null, missingArticleIds: string[], recordedFailedChecks: number }[],
    } | null,
}

export type HealthCheckDetails = {
    durationMs: number,
    checkedSegments: number,
    totalSegments: number,
    connectionLimit: number,
    manual: boolean,
    resumedFrom: number,
    missingArticleId: string | null,
    missingArticleIds?: string[],
    scanComplete?: boolean,
    stoppedAtDamageThreshold?: boolean,
    errorType: string | null,
    providers: HealthCheckProviderDetails[],
}

export type HealthCheckProviderDetails = {
    providerId: string,
    host: string,
    attempted: number,
    received: number,
    found: number,
    missing: number,
    failures: number,
    workMs: number,
}

export enum HealthResult {
    Healthy = 0,
    Unhealthy = 1,
    Unverified = 2,
}

export enum RepairAction {
    None = 0,
    Repaired = 1,
    Deleted = 2,
    ActionNeeded = 3,
    Replaced = 4,
}

export type OverviewWindow = "24h" | "7d" | "30d" | "all";

export type OverviewStatsResponse = {
    window: OverviewWindow,
    tiles: {
        activeReads: number,
        articlesPerMinute: number,
        errorsPerMinute: number,
        missingPerMinute: number,
        bytesServedPerMinute: number,
        bytesFetchedPerMinute: number,
    },
    throughput: ThroughputPoint[],
    totalArticles: number,
    totalErrors: number,
    totalMissing: number,
    totalBytesFetched: number,
    providers: ProviderRow[],
    catalogue: {
        fileCount: number,
        totalBytes: number,
        largestFileBytes: number,
        addedLast7Days: number,
    },
    sessions: SessionsStats,
    heatmap: {
        maxCell: number,
        mode: HeatmapMode,
        windowStartMs: number,
        windowEndMs: number,
        bucketSizeMs: number,
        cells: HeatmapCell[],
    },
    latency: {
        p50Ms: number,
        p95Ms: number,
        p99Ms: number,
        samples: number,
        buckets: LatencyBucket[],
    },
    errors: ErrorSlice[],
    indexers: IndexerRow[],
    indexerApiUsage: IndexerApiUsageRow[],
    lifetime: {
        bytesFetched: number,
        bytesRead: number,
        articles: number,
        readSessions: number,
        readSeconds: number,
        firstSeenAt: number | null,
    },
    records: {
        bestDayBytes: number,
        bestDayAt: number | null,
        bestHourBytes: number,
        bestHourAt: number | null,
    },
    failover: FailoverBlock,
    health: OverviewHealthBlock,
    queue: OverviewQueueBlock,
    pipeline: OverviewPipelineBlock,
}

export type SessionsStats = {
    count: number,
    playbackCount: number,
    probeCount: number,
    totalBytesServed: number,
    totalBytesFetched: number,
    avgDurationMs: number,
    longestDurationMs: number,
    playbackAvgDurationMs: number,
    playbackLongestDurationMs: number,
    biggestReadBytes: number,
    stalledSessions: number,
    zeroFilledSessions: number,
    cacheHits: number,
    cacheMisses: number,
}

export type OverviewHealthBlock = {
    attentionCount: number,
    resolvedCount: number,
    checkedLast30Days: number,
    healthyLast30Days: number,
    unhealthyLast30Days: number,
    unverifiedLast30Days: number,
}

export type OverviewQueueBlock = {
    queuedCount: number,
    inProgressName?: string | null,
    inProgressPercent?: number | null,
    completedInWindow: number,
    failedInWindow: number,
}

export type OverviewPipelineBlock = {
    droppedTotal: number,
    droppedFetches: number,
    droppedSessions: number,
    droppedFailoverMisses: number,
    lastFlushLagMs: number,
}

export type FailoverBlock = {
    articlesRecovered: number,
    previousArticlesRecovered: number | null,
    segmentsCovered: number,
    readsSaved: number,
    readSessions: number,
    totalArticles: number,
    bucketSizeMs: number,
    rescuedBy: FailoverProvider[],
    rescuedFrom: FailoverFrom[],
    reasons: FailoverReason[],
    buckets: FailoverBucket[],
}

export type FailoverProvider = {
    provider: string,
    host?: string | null,
    nickname?: string | null,
    saves: number,
}

export type FailoverFrom = {
    provider: string,
    host?: string | null,
    nickname?: string | null,
    misses: number,
}

export type FailoverReason = {
    status: string,
    count: number,
}

export type FailoverBucket = {
    bucket: number,
    counts: number[],
}

export type ThroughputPoint = {
    bucket: number,
    articles: number,
    errors: number,
    missing: number,
    bytesFetched: number,
    bytesServed: number,
}

export type ProviderRow = {
    provider: string,
    host?: string | null,
    nickname?: string | null,
    role?: "primary" | "backup" | "health" | "disabled" | null,
    articles: number,
    bytesFetched: number,
    missing: number,
    errors: number,
    rescued: number,
    avgDurationMs: number,
    missingRate: number,
    errorRate: number,
    spark: number[],
    bytesUsed?: number | null,
    byteLimit?: number | null,
    overLimit?: boolean,
    daysRemaining?: number | null,
    maxConnections?: number | null,
    statUntrusted?: boolean,
    statLieRate?: number | null,
    statCorrelatedSamples?: number | null,
}

export type HeatmapMode = "day" | "week" | "month" | "year";

export type HeatmapCell = {
    bucket: number,
    count: number,
}

export type LatencyBucket = {
    loMs: number,
    hiMs: number,
    count: number,
}

export type ErrorSlice = {
    status: string,
    count: number,
}

export type IndexerRow = {
    name: string,
    completed: number,
    failed: number,
    bytesCompleted: number,
    avgSeconds: number,
    successRate: number,
}

export type IndexerApiUsageRow = {
    id: string,
    name: string,
    apiHits: number,
    apiHitLimit: number | null,
    downloadHits: number,
    downloadHitLimit: number | null,
    resetAtMs: number | null,
    resetHourUtc: number | null,
    isRolling: boolean,
}

export type ActiveReadsMessage = {
    reads: ActiveRead[],
}

export type ActiveRead = {
    id: string,
    fileName: string,
    path: string,
    clientUserAgent?: string | null,
    isLikelyPlayback: boolean,
    isRcloneActivity: boolean,
    startedAt: number,
    lastActivityAt: number,
    bytesRead: number,
    bytesPerSecond: number,
    currentOffset: number,
    fileSize: number | null,
    upstreamStalls: number,
    totalUpstreamStallMs: number,
    upstreamWaitsInProgress: number,
    downstreamStalls: number,
    zeroFilledSegments: number,
    bodyStallRecoveries: number,
    providers: { host: string, nickname?: string | null, segments: number }[],
}

export type LiveStatsMessage = {
    activeReads: number,
    articlesPerMinute: number,
    errorsPerMinute: number,
    missingPerMinute?: number,
    bytesServedPerMinute: number,
    bytesFetchedPerMinute?: number,
    ts: number,
}

export type LogLevel = "Verbose" | "Debug" | "Information" | "Warning" | "Error" | "Fatal";

export type LogEntry = {
    seq: number,
    ts: number,
    level: LogLevel,
    msg: string,
    source: string | null,
    exception: string | null,
}

export type GetLogsParams = {
    limit?: number,
    levels?: LogLevel[],
    source?: string,
    search?: string,
    beforeSequence?: number,
}

export type GetLogsResponse = {
    status: boolean,
    error?: string,
    entries: LogEntry[],
    countsByLevel: Record<string, number>,
    oldestSequence: number,
    newestSequence: number,
    capacity: number,
    // When the oldest entry still in the buffer was logged; null while empty.
    oldestTimestampUnixMs?: number | null,
}

export type LogBroadcastMessage = {
    entries: LogEntry[],
}
