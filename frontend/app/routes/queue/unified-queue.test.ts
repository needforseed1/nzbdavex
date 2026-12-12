import assert from "node:assert/strict";
import test from "node:test";
import type { HistorySlot, QueueSlot, WatchdogEntry } from "~/clients/backend-client.server";
import {
    buildUnifiedRows,
    formatRelativeTime,
    formatTook,
    getRowDetailId,
    getRowNzbBlobId,
    getRowNzbDownloadUrl,
    matchesUnifiedFilter,
    selectRowTiming,
} from "./unified-queue";

function makeQueueSlot(overrides: Partial<QueueSlot> = {}): QueueSlot {
    return {
        nzo_id: "q-1",
        priority: "Normal",
        filename: "Active.Release.2026.nzb",
        cat: "movies",
        percentage: "40",
        true_percentage: "40",
        status: "Downloading",
        mb: "1024",
        mbleft: "600",
        ...overrides,
    };
}

function makeHistorySlot(overrides: Partial<HistorySlot> = {}): HistorySlot {
    return {
        nzo_id: "h-1",
        nzb_name: "Done.Release.2026.nzb",
        name: "Done.Release.2026",
        category: "movies",
        display_category: "movies",
        status: "Completed",
        bytes: 50_000_000_000,
        storage: "/content/movies/Done.Release.2026",
        download_time: 8,
        created_at_unix: 1_700_000_100,
        prep_duration_ms: 2500,
        health_duration_ms: 5000,
        health_wait_duration_ms: 1500,
        fail_message: "",
        ...overrides,
    };
}

function makeWatchdogEntry(overrides: Partial<WatchdogEntry> = {}): WatchdogEntry {
    return {
        id: 1,
        clickId: "click-1",
        attemptedAtUnix: 1_700_000_100,
        contentType: "movies",
        requestedTitle: "Done.Release.2026",
        candidateTitle: "Done.Release.2026",
        indexerName: "NZBGeek",
        size: 50_000_000_000,
        rankIndex: 0,
        outcome: "QueueCompleted",
        failReason: null,
        durationMs: 5100,
        prepDurationMs: 2500,
        healthDurationMs: 5000,
        healthWaitDurationMs: 1500,
        isWinner: true,
        queueItemId: "h-1",
        ...overrides,
    };
}

test("buildUnifiedRows attaches matching watchdog group to history row without duplicating", () => {
    const { rows, standaloneWatchdogCount } = buildUnifiedRows({
        queueSlots: [makeQueueSlot()],
        historySlots: [makeHistorySlot()],
        watchdogEntries: [
            makeWatchdogEntry({ id: 1, rankIndex: 0, outcome: "PreVerifyDead", isWinner: false, queueItemId: null }),
            makeWatchdogEntry({ id: 2, rankIndex: 1, outcome: "QueueCompleted", isWinner: true, queueItemId: "h-1" }),
        ],
        includeStandaloneWatchdog: true,
    });

    assert.equal(standaloneWatchdogCount, 0);
    assert.equal(rows.length, 2);
    assert.equal(rows[0].kind, "queue");
    assert.equal(rows[1].kind, "history");
    assert.equal(rows[1].watchdogGroup?.attempts.length, 2);
});

test("buildUnifiedRows interleaves standalone watchdog failures chronologically and pins active ones at top", () => {
    const { rows, standaloneWatchdogCount } = buildUnifiedRows({
        queueSlots: [makeQueueSlot({ nzo_id: "q-live" })],
        historySlots: [
            makeHistorySlot({ nzo_id: "h-new", created_at_unix: 1_700_000_300 }),
            makeHistorySlot({ nzo_id: "h-old", created_at_unix: 1_700_000_100 }),
        ],
        watchdogEntries: [
            makeWatchdogEntry({
                id: 10,
                clickId: "click-dead",
                attemptedAtUnix: 1_700_000_200,
                outcome: "PreVerifyDead",
                isWinner: false,
                queueItemId: null,
            }),
            makeWatchdogEntry({
                id: 11,
                clickId: "click-live",
                attemptedAtUnix: 1_700_000_400,
                outcome: "PreVerifyAvailable",
                isWinner: false,
                queueItemId: null,
            }),
        ],
        includeStandaloneWatchdog: true,
    });

    assert.equal(standaloneWatchdogCount, 2);
    assert.deepEqual(
        rows.map(r => r.key),
        ["q:q-live", "w:click-live", "h:h-new", "w:click-dead", "h:h-old"],
    );
});

test("selectRowTiming combines prep + health and formats tooltip cleanly", () => {
    const { rows } = buildUnifiedRows({
        queueSlots: [],
        historySlots: [makeHistorySlot()],
        watchdogEntries: [makeWatchdogEntry({ durationMs: 5100, prepDurationMs: 2500, healthDurationMs: 5000 })],
        includeStandaloneWatchdog: true,
    });
    const timing = selectRowTiming(rows[0]);
    assert.equal(timing.prepMs, 2500);
    assert.equal(timing.healthMs, 5000);
    assert.equal(timing.totalMs, 5100);
    assert.equal(timing.tooltip, "Prep 2.5s · Health 5.0s · Total 5.1s");
});

test("selectRowTiming falls back to history download_time when ms fields are absent", () => {
    const { rows } = buildUnifiedRows({
        queueSlots: [],
        historySlots: [makeHistorySlot({
            prep_duration_ms: null,
            health_duration_ms: null,
            health_wait_duration_ms: null,
            download_time: 87,
        })],
        watchdogEntries: [],
        includeStandaloneWatchdog: true,
    });
    const timing = selectRowTiming(rows[0]);
    assert.equal(timing.totalMs, 87_000);
    assert.equal(formatTook(timing.totalMs), "1m 27s");
});

test("formatTook and formatRelativeTime produce concise human strings", () => {
    assert.equal(formatTook(320), "0.3s");
    assert.equal(formatTook(5100), "5.1s");
    assert.equal(formatTook(13_400), "13s");
    assert.equal(formatTook(87_000), "1m 27s");
    assert.equal(formatTook(120_000), "2m");
    assert.equal(formatTook(null), "—");

    const now = 1_700_000_000 * 1000;
    assert.equal(formatRelativeTime(1_700_000_000 - 10, now), "now");
    assert.equal(formatRelativeTime(1_700_000_000 - 14 * 60, now), "14m ago");
    assert.equal(formatRelativeTime(1_700_000_000 - 11 * 3600, now), "11h ago");
    assert.equal(formatRelativeTime(1_700_000_000 - 26 * 86400, now), "26d ago");
});

test("matchesUnifiedFilter filters by status, category, and search", () => {
    const { rows } = buildUnifiedRows({
        queueSlots: [makeQueueSlot({ filename: "Live.Movie.nzb", cat: "movies" })],
        historySlots: [
            makeHistorySlot({ nzo_id: "h-ok", name: "Practical.Magic.2", status: "Completed", display_category: "uncategorized" }),
            makeHistorySlot({ nzo_id: "h-bad", name: "Broken.Show.S01E01", status: "Failed", fail_message: "Missing articles", display_category: "tv" }),
        ],
        watchdogEntries: [],
        includeStandaloneWatchdog: true,
    });

    assert.equal(matchesUnifiedFilter(rows[0], { search: "", status: "importing", category: null }), true);
    assert.equal(matchesUnifiedFilter(rows[0], { search: "", status: "all", category: "All" }), true);
    assert.equal(matchesUnifiedFilter(rows[1], { search: "", status: "all", category: "All" }), true);
    assert.equal(matchesUnifiedFilter(rows[2], { search: "", status: "all", category: "all" }), true);
    assert.equal(matchesUnifiedFilter(rows[1], { search: "", status: "importing", category: null }), false);
    assert.equal(matchesUnifiedFilter(rows[1], { search: "practical", status: "completed", category: "uncategorized" }), true);
    assert.equal(matchesUnifiedFilter(rows[2], { search: "missing articles", status: "failed", category: "tv" }), true);
    assert.equal(matchesUnifiedFilter(rows[2], { search: "missing articles", status: "failed", category: "movies" }), false);
});

test("getRowNzbDownloadUrl resolves NZB downloads across active queue, history, and watchdog items in any category", () => {
    const { rows } = buildUnifiedRows({
        queueSlots: [
            makeQueueSlot({ nzo_id: "q-tv", cat: "tv-dav", nzb_blob_id: "q-tv" }),
            { ...makeQueueSlot({ nzo_id: "upload-123", cat: "uncategorized" }), isUploading: true },
        ],
        historySlots: [
            makeHistorySlot({ nzo_id: "h-dvd", category: "dvd", display_category: "dvd", nzb_blob_id: "blob-dvd" }),
            makeHistorySlot({ nzo_id: "h-manual", category: "uncategorized", display_category: "uncategorized", nzb_blob_id: "blob-manual" }),
            makeHistorySlot({ nzo_id: "h-legacy", category: "tv", display_category: "tv", nzb_blob_id: undefined }),
        ],
        watchdogEntries: [
            // Standalone Arr TV item whose HistoryItem was removed after import, NZB still saved
            makeWatchdogEntry({
                id: 20,
                clickId: "w-arr-tv",
                contentType: "tv-dav",
                outcome: "QueueCompleted",
                isWinner: true,
                queueItemId: "blob-arr-tv",
                nzbBlobId: "blob-arr-tv",
            }),
            // Multi-attempt streaming failover where attempt 0 died in pre-verify and attempt 1 succeeded
            makeWatchdogEntry({
                id: 21,
                clickId: "w-stream",
                contentType: "streaming-movie",
                rankIndex: 0,
                outcome: "PreVerifyDead",
                isWinner: false,
                queueItemId: null,
                nzbBlobId: null,
            }),
            makeWatchdogEntry({
                id: 22,
                clickId: "w-stream",
                contentType: "streaming-movie",
                rankIndex: 1,
                outcome: "QueueCompleted",
                isWinner: true,
                queueItemId: "blob-stream",
                nzbBlobId: "blob-stream",
            }),
            // Pre-verify dead item that never saved an NZB blob
            makeWatchdogEntry({
                id: 23,
                clickId: "w-dead",
                contentType: "movies",
                outcome: "PreVerifyDead",
                isWinner: false,
                queueItemId: null,
                nzbBlobId: null,
            }),
        ],
        includeStandaloneWatchdog: true,
    });

    const byKey = new Map(rows.map(r => [r.key, r]));

    assert.equal(getRowNzbDownloadUrl(byKey.get("q:q-tv")!), "/api/download-nzb?nzbBlobId=q-tv");
    assert.equal(getRowNzbBlobId(byKey.get("q:upload-123")!), null);
    assert.equal(getRowNzbDownloadUrl(byKey.get("h:h-dvd")!), "/api/download-nzb?nzbBlobId=blob-dvd");
    assert.equal(getRowNzbDownloadUrl(byKey.get("h:h-manual")!), "/api/download-nzb?nzbBlobId=blob-manual");
    assert.equal(getRowNzbDownloadUrl(byKey.get("h:h-legacy")!), null);
    assert.equal(getRowNzbDownloadUrl(byKey.get("h:h-legacy")!, "blob-from-detail"), "/api/download-nzb?nzbBlobId=blob-from-detail");
    assert.equal(getRowNzbDownloadUrl(byKey.get("w:w-arr-tv")!), "/api/download-nzb?nzbBlobId=blob-arr-tv");
    assert.equal(getRowNzbDownloadUrl(byKey.get("w:w-stream")!), "/api/download-nzb?nzbBlobId=blob-stream");
    assert.equal(getRowNzbDownloadUrl(byKey.get("w:w-dead")!), null);

    // Detail lookup IDs work for history rows and post-import watchdog rows, not active queue or pre-verify dead rows
    assert.equal(getRowDetailId(byKey.get("q:q-tv")!), null);
    assert.equal(getRowDetailId(byKey.get("h:h-dvd")!), "h-dvd");
    assert.equal(getRowDetailId(byKey.get("w:w-arr-tv")!), "blob-arr-tv");
    assert.equal(getRowDetailId(byKey.get("w:w-stream")!), "blob-stream");
    assert.equal(getRowDetailId(byKey.get("w:w-dead")!), null);
});
