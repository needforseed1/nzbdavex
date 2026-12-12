import type { HistorySlot, QueueSlot, WatchdogEntry, WatchdogOutcome } from "../../clients/backend-client.server";
import { selectFailedDetailsAttempt } from "../watchdog/watchdog-failure";
import { selectHealthSummaryTiming, selectTotalSummaryTiming } from "../watchdog/watchdog-timing";
import { matchesWatchdogSearch } from "../watchdog/watchdog-search";
import { normalizeHistoryCategory } from "./history-category-filter";
import type { PresentationHistorySlot, PresentationQueueSlot } from "./route";

export type UnifiedStatusFilter = "all" | "importing" | "completed" | "failed" | "excluded";

export type WatchdogClickGroup = {
    clickId: string,
    firstAt: number,
    requestedTitle: string,
    contentType: string,
    hasWinner: boolean,
    allResolved: boolean,
    hasExclusion: boolean,
    attempts: WatchdogEntry[],
    detailsAttempt?: WatchdogEntry,
    queueItemIds: string[],
};

export type UnifiedQueueRow =
    | {
        kind: "queue",
        key: string,
        slot: PresentationQueueSlot,
        watchdogGroup?: WatchdogClickGroup,
    }
    | {
        kind: "history",
        key: string,
        slot: PresentationHistorySlot,
        watchdogGroup?: WatchdogClickGroup,
        timestampUnix: number,
    }
    | {
        kind: "watchdog",
        key: string,
        group: WatchdogClickGroup,
        isActive: boolean,
        timestampUnix: number,
    };

export type RowTimingSummary = {
    prepMs: number | null,
    healthMs: number | null,
    totalMs: number | null,
    tooltip: string | null,
};

export function groupWatchdogEntries(entries: WatchdogEntry[]): WatchdogClickGroup[] {
    const byClick = new Map<string, WatchdogClickGroup>();
    for (const entry of entries) {
        const existing = byClick.get(entry.clickId);
        if (existing) {
            existing.attempts.push(entry);
            if (entry.attemptedAtUnix > existing.firstAt) existing.firstAt = entry.attemptedAtUnix;
            if (entry.isWinner) existing.hasWinner = true;
            if (entry.outcome === "ExcludedByPattern") existing.hasExclusion = true;
            if (entry.queueItemId && !existing.queueItemIds.includes(entry.queueItemId)) {
                existing.queueItemIds.push(entry.queueItemId);
            }
        } else {
            byClick.set(entry.clickId, {
                clickId: entry.clickId,
                firstAt: entry.attemptedAtUnix,
                requestedTitle: entry.requestedTitle,
                contentType: entry.contentType,
                hasWinner: entry.isWinner,
                allResolved: false,
                hasExclusion: entry.outcome === "ExcludedByPattern",
                attempts: [entry],
                queueItemIds: entry.queueItemId ? [entry.queueItemId] : [],
            });
        }
    }

    const groups = Array.from(byClick.values());
    for (const group of groups) {
        group.attempts.sort((a, b) => a.rankIndex - b.rankIndex);
        group.allResolved = group.attempts.every(isTerminalWatchdogAttempt);
        const winner = group.attempts.find(a => a.isWinner);
        group.detailsAttempt = winner ?? (group.allResolved ? selectFailedDetailsAttempt(group.attempts) : undefined);
    }
    groups.sort((a, b) => b.firstAt - a.firstAt);
    return groups;
}

export function buildUnifiedRows(input: {
    queueSlots: PresentationQueueSlot[],
    historySlots: PresentationHistorySlot[],
    watchdogEntries: WatchdogEntry[],
    includeStandaloneWatchdog: boolean,
}): {
    rows: UnifiedQueueRow[],
    standaloneWatchdogCount: number,
} {
    const groups = groupWatchdogEntries(input.watchdogEntries);
    const groupByQueueId = new Map<string, WatchdogClickGroup>();
    for (const group of groups) {
        for (const queueItemId of group.queueItemIds) {
            if (!groupByQueueId.has(queueItemId)) groupByQueueId.set(queueItemId, group);
        }
        if (!groupByQueueId.has(group.clickId)) {
            groupByQueueId.set(group.clickId, group);
        }
    }

    const matchedClickIds = new Set<string>();

    const activeQueueRows: UnifiedQueueRow[] = input.queueSlots.map(slot => {
        const group = groupByQueueId.get(slot.nzo_id);
        if (group) matchedClickIds.add(group.clickId);
        return {
            kind: "queue",
            key: `q:${slot.nzo_id}`,
            slot,
            watchdogGroup: group,
        };
    });

    const historyRows: Array<Extract<UnifiedQueueRow, { kind: "history" }>> = input.historySlots.map(slot => {
        const group = groupByQueueId.get(slot.nzo_id);
        if (group) matchedClickIds.add(group.clickId);
        const timestampUnix = slot.created_at_unix ?? group?.firstAt ?? 0;
        return {
            kind: "history",
            key: `h:${slot.nzo_id}`,
            slot,
            watchdogGroup: group,
            timestampUnix,
        };
    });

    const standaloneGroups = groups.filter(group => !matchedClickIds.has(group.clickId));
    const activeWatchdogRows: UnifiedQueueRow[] = [];
    const finishedWatchdogRows: Array<Extract<UnifiedQueueRow, { kind: "watchdog" }>> = [];

    if (input.includeStandaloneWatchdog) {
        for (const group of standaloneGroups) {
            const isActive = !group.hasWinner && !group.allResolved;
            const row: Extract<UnifiedQueueRow, { kind: "watchdog" }> = {
                kind: "watchdog",
                key: `w:${group.clickId}`,
                group,
                isActive,
                timestampUnix: group.firstAt,
            };
            if (isActive) activeWatchdogRows.push(row);
            else finishedWatchdogRows.push(row);
        }
    }

    // Merge finished history + standalone watchdog rows newest-first while
    // preserving relative order when timestamps are equal or absent.
    const finishedRows: Array<
        Extract<UnifiedQueueRow, { kind: "history" }> | Extract<UnifiedQueueRow, { kind: "watchdog" }>
    > = [];
    let hi = 0;
    let wi = 0;
    while (hi < historyRows.length && wi < finishedWatchdogRows.length) {
        const h = historyRows[hi];
        const w = finishedWatchdogRows[wi];
        if (w.timestampUnix > h.timestampUnix) {
            finishedRows.push(w);
            wi++;
        } else {
            finishedRows.push(h);
            hi++;
        }
    }
    while (hi < historyRows.length) finishedRows.push(historyRows[hi++]);
    while (wi < finishedWatchdogRows.length) finishedRows.push(finishedWatchdogRows[wi++]);

    return {
        rows: [...activeQueueRows, ...activeWatchdogRows, ...finishedRows],
        standaloneWatchdogCount: standaloneGroups.length,
    };
}

export function getRowTitle(row: UnifiedQueueRow): string {
    switch (row.kind) {
        case "queue": return row.slot.filename;
        case "history": return row.slot.name;
        case "watchdog": return row.group.requestedTitle;
    }
}

export function getRowCategory(row: UnifiedQueueRow): string {
    switch (row.kind) {
        case "queue": return row.slot.cat;
        case "history": return row.slot.display_category ?? row.slot.category;
        case "watchdog": return row.group.contentType;
    }
}

function pickWatchdogGroupNzbBlobId(group?: WatchdogClickGroup): string | null {
    if (!group) return null;
    if (group.detailsAttempt?.nzbBlobId) return group.detailsAttempt.nzbBlobId;
    const winner = group.attempts.find(a => a.isWinner && a.nzbBlobId);
    if (winner?.nzbBlobId) return winner.nzbBlobId;
    for (let i = group.attempts.length - 1; i >= 0; i--) {
        if (group.attempts[i].nzbBlobId) return group.attempts[i].nzbBlobId!;
    }
    return null;
}

export function getRowNzbBlobId(row: UnifiedQueueRow, overrideBlobId?: string | null): string | null {
    if (overrideBlobId) return overrideBlobId;
    switch (row.kind) {
        case "queue":
            if (row.slot.isUploading) return null;
            return row.slot.nzb_blob_id ?? row.slot.nzo_id ?? null;
        case "history":
            return row.slot.nzb_blob_id ?? pickWatchdogGroupNzbBlobId(row.watchdogGroup);
        case "watchdog":
            return pickWatchdogGroupNzbBlobId(row.group);
    }
}

export function getRowNzbDownloadUrl(row: UnifiedQueueRow, overrideBlobId?: string | null): string | null {
    const blobId = getRowNzbBlobId(row, overrideBlobId);
    return blobId ? `/api/download-nzb?nzbBlobId=${encodeURIComponent(blobId)}` : null;
}

export function getRowDetailId(row: UnifiedQueueRow): string | null {
    switch (row.kind) {
        case "history":
            return row.slot.nzo_id;
        case "watchdog": {
            const preferred = row.group.detailsAttempt?.queueItemId ?? row.group.detailsAttempt?.nzbBlobId;
            if (preferred) return preferred;
            const winner = row.group.attempts.find(a => a.isWinner && (a.queueItemId || a.nzbBlobId));
            if (winner) return winner.queueItemId ?? winner.nzbBlobId ?? null;
            return row.group.queueItemIds[0] ?? pickWatchdogGroupNzbBlobId(row.group);
        }
        case "queue":
            return null;
    }
}

export function getRowSizeBytes(row: UnifiedQueueRow): number {
    switch (row.kind) {
        case "queue": {
            const mb = Number(row.slot.mb);
            return Number.isFinite(mb) && mb > 0 ? mb * 1024 * 1024 : 0;
        }
        case "history": return row.slot.bytes || 0;
        case "watchdog": {
            const attempt = row.group.detailsAttempt ?? row.group.attempts.find(a => a.size > 0);
            return attempt?.size ?? 0;
        }
    }
}

export function getRowStatusCategory(row: UnifiedQueueRow): Exclude<UnifiedStatusFilter, "all"> {
    switch (row.kind) {
        case "queue": {
            const s = row.slot.status.toLowerCase();
            if (s === "upload failed" || s === "failed") return "failed";
            return "importing";
        }
        case "history": {
            const s = row.slot.status.toLowerCase();
            return s === "completed" ? "completed" : "failed";
        }
        case "watchdog": {
            if (row.isActive) return "importing";
            if (row.group.hasWinner) return "completed";
            if (row.group.attempts.length > 0 && row.group.attempts.every(a => a.outcome === "ExcludedByPattern")) {
                return "excluded";
            }
            return "failed";
        }
    }
}

export function selectRowTiming(row: UnifiedQueueRow): RowTimingSummary {
    if (row.kind === "queue") {
        return { prepMs: null, healthMs: null, totalMs: null, tooltip: null };
    }

    const attempt = row.kind === "watchdog"
        ? row.group.detailsAttempt
        : row.watchdogGroup?.detailsAttempt;

    const prepMs = attempt?.prepDurationMs
        ?? (row.kind === "history" ? row.slot.prep_duration_ms ?? null : null);
    const healthDurationMs = attempt?.healthDurationMs
        ?? (row.kind === "history" ? row.slot.health_duration_ms ?? null : null);
    const healthWaitDurationMs = attempt?.healthWaitDurationMs
        ?? (row.kind === "history" ? row.slot.health_wait_duration_ms ?? null : null);
    const healthQualificationMs = attempt?.prepStats?.healthQualificationMs ?? null;

    const healthSummary = selectHealthSummaryTiming(
        healthDurationMs,
        healthWaitDurationMs,
        healthQualificationMs,
    );
    const healthMs = healthSummary?.durationMs ?? null;

    let totalMs = selectTotalSummaryTiming(
        attempt?.durationMs,
        prepMs,
        healthDurationMs,
        healthWaitDurationMs,
    );
    if (totalMs == null && row.kind === "history" && row.slot.download_time > 0) {
        totalMs = row.slot.download_time * 1000;
    }
    if (totalMs == null && prepMs != null) {
        totalMs = prepMs;
    }

    const parts: string[] = [];
    if (prepMs != null) parts.push(`Prep ${formatDurationExact(prepMs)}`);
    if (healthMs != null) parts.push(`Health ${formatDurationExact(healthMs)}`);
    if (totalMs != null && parts.length > 0) parts.push(`Total ${formatDurationExact(totalMs)}`);

    return {
        prepMs,
        healthMs,
        totalMs,
        tooltip: parts.length > 0 ? parts.join(" · ") : null,
    };
}

export function matchesUnifiedFilter(
    row: UnifiedQueueRow,
    filter: {
        search: string,
        status: UnifiedStatusFilter,
        category: string | null,
    },
): boolean {
    if (filter.status !== "all") {
        const rowStatus = getRowStatusCategory(row);
        if (filter.status === "excluded") {
            const hasExclusion = row.kind === "watchdog"
                ? row.group.hasExclusion
                : row.watchdogGroup?.hasExclusion ?? false;
            if (rowStatus !== "excluded" && !hasExclusion) return false;
        } else if (rowStatus !== filter.status) {
            return false;
        }
    }

    const normalizedCategory = normalizeHistoryCategory(filter.category);
    if (normalizedCategory) {
        // Queue rows and standalone watchdog rows are filtered client-side too
        // when a category filter is selected.
        const cat = getRowCategory(row);
        if (cat !== normalizedCategory) return false;
    }

    const q = filter.search.trim().toLowerCase();
    if (!q) return true;

    const title = getRowTitle(row).toLowerCase();
    if (title.includes(q)) return true;
    if (getRowCategory(row).toLowerCase().includes(q)) return true;

    if (row.kind === "queue") {
        if (row.slot.indexer?.toLowerCase().includes(q)) return true;
        if (row.slot.error?.toLowerCase().includes(q)) return true;
    } else if (row.kind === "history") {
        if (row.slot.indexer?.toLowerCase().includes(q)) return true;
        if (row.slot.fail_message?.toLowerCase().includes(q)) return true;
        if (row.slot.nzb_name?.toLowerCase().includes(q)) return true;
    }

    const group = row.kind === "watchdog" ? row.group : row.watchdogGroup;
    if (group && matchesWatchdogSearch(group.attempts, q)) return true;

    return false;
}

export function formatTook(milliseconds: number | null | undefined): string {
    if (milliseconds == null || !Number.isFinite(milliseconds) || milliseconds < 0) return "—";
    const totalSeconds = milliseconds / 1000;
    if (totalSeconds < 10) return `${totalSeconds.toFixed(1)}s`;
    const rounded = Math.round(totalSeconds);
    if (rounded < 60) return `${rounded}s`;
    const minutes = Math.floor(rounded / 60);
    const seconds = rounded % 60;
    if (minutes < 60) return seconds > 0 ? `${minutes}m ${seconds}s` : `${minutes}m`;
    const hours = Math.floor(minutes / 60);
    const remMinutes = minutes % 60;
    return remMinutes > 0 ? `${hours}h ${remMinutes}m` : `${hours}h`;
}

export function formatDurationExact(milliseconds: number | null | undefined): string {
    if (milliseconds == null || !Number.isFinite(milliseconds)) return "—";
    return `${(Math.max(0, milliseconds) / 1000).toFixed(1)}s`;
}

export function formatRelativeTime(unixSeconds: number | null | undefined, nowMs: number = Date.now()): string {
    if (!unixSeconds || !Number.isFinite(unixSeconds)) return "—";
    const age = Math.max(0, Math.floor(nowMs / 1000 - unixSeconds));
    if (age < 45) return "now";
    if (age < 3600) return `${Math.floor(age / 60)}m ago`;
    if (age < 86400) return `${Math.floor(age / 3600)}h ago`;
    return `${Math.floor(age / 86400)}d ago`;
}

export function knownIndexer(indexerName?: string | null): string | null {
    const trimmed = indexerName?.trim();
    if (!trimmed || trimmed === "—" || trimmed === "-") return null;
    return trimmed;
}

function isTerminalWatchdogAttempt(attempt: WatchdogEntry): boolean {
    const outcome: WatchdogOutcome = attempt.outcome;
    switch (outcome) {
        case "QueueCompleted":
        case "QueueFailed":
        case "EnqueueFailed":
        case "PreVerifyDead":
        case "PreVerifyTimeout":
        case "Cancelled":
        case "BudgetTimeout":
        case "ExcludedByPattern":
            return true;
        case "PreVerifyAvailable":
            return false;
        default:
            return false;
    }
}

export function isHistorySlotFailure(slot: HistorySlot): boolean {
    return slot.status.toLowerCase() !== "completed";
}

export function getQueueSlotProgress(slot: QueueSlot): {
    label: string,
    percent: number | null,
    isHealthPhase: boolean,
    isProbing: boolean,
} {
    const statusLower = slot.status.toLowerCase();
    if (statusLower === "uploading") {
        const pct = Number(slot.true_percentage);
        return {
            label: Number.isFinite(pct) ? `Uploading ${Math.round(pct)}%` : "Uploading",
            percent: Number.isFinite(pct) ? Math.min(100, Math.max(0, pct)) : null,
            isHealthPhase: false,
            isProbing: false,
        };
    }
    if (statusLower === "pending") {
        return { label: "Pending", percent: null, isHealthPhase: false, isProbing: false };
    }
    if (statusLower === "queued") {
        return { label: "Queued", percent: null, isHealthPhase: false, isProbing: false };
    }
    if (statusLower === "upload failed" || statusLower === "failed") {
        return { label: "Failed", percent: null, isHealthPhase: false, isProbing: false };
    }
    if (statusLower === "downloading") {
        const healthPct = slot.health_percentage != null && slot.health_percentage !== ""
            ? Number(slot.health_percentage)
            : null;
        if (healthPct != null && Number.isFinite(healthPct)) {
            if (healthPct < 0) {
                return { label: "Probing", percent: null, isHealthPhase: true, isProbing: true };
            }
            const clamped = Math.min(100, Math.max(0, Math.round(healthPct)));
            return { label: `Checking ${clamped}%`, percent: clamped, isHealthPhase: true, isProbing: false };
        }
        const pct = Number(slot.true_percentage);
        if (Number.isFinite(pct)) {
            if (pct > 100) {
                const clamped = Math.min(100, Math.max(0, Math.round(pct - 100)));
                return { label: `Checking ${clamped}%`, percent: clamped, isHealthPhase: true, isProbing: false };
            }
            const clamped = Math.min(100, Math.max(0, Math.round(pct)));
            return { label: `Importing ${clamped}%`, percent: clamped, isHealthPhase: false, isProbing: false };
        }
        return { label: "Importing", percent: null, isHealthPhase: false, isProbing: false };
    }
    return { label: slot.status, percent: null, isHealthPhase: false, isProbing: false };
}
