import { useSearchParams } from "react-router";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { HISTORY_ITEM_PARAM, isHistoryItemId } from "~/utils/deep-links";
import type { Route } from "./+types/route";
import styles from "./route.module.css";
import {
    backendClient,
    type HistorySlot,
    type QueueSlot,
    type WatchdogEntry,
} from "~/clients/backend-client.server";
import { useHistoryEvents, useQueueEvents } from "./controllers/events-controller";
import { initializeQueueHistoryWebsocket } from "./controllers/websocket-controller";
import { initializeUploadController } from "./controllers/nzb-upload-controller";
import { useQueueDropzone } from "./controllers/dropzone-controller";
import {
    ALL_CATEGORIES_OPTION,
    HISTORY_CATEGORY_PARAM,
    historyCategoryOptions,
    normalizeHistoryCategory,
    normalizeQueueSearch,
    normalizeQueueStatus,
    QUEUE_SEARCH_PARAM,
    QUEUE_STATUS_PARAM,
    queueCategoryOptions,
    queueFilterSearchParams,
    resolveUploadCategory,
    STREAMING_HISTORY_CATEGORIES,
} from "./history-category-filter";
import { Pagination } from "./components/pagination/pagination";
import { SimpleDropdown } from "./components/simple-dropdown/simple-dropdown";
import { ConfirmModal } from "~/components/confirm-modal/confirm-modal";
import { formatFileSize } from "~/utils/file-size";
import { presentQueueRecoveryNotice } from "./components/status-badge/queue-recovery-notice";
import {
    buildUnifiedRows,
    formatRelativeTime,
    formatTook,
    getQueueSlotProgress,
    getRowCategory,
    getRowNzbDownloadUrl,
    getRowSizeBytes,
    getRowStatusCategory,
    getRowTitle,
    matchesUnifiedFilter,
    selectRowTiming,
    type UnifiedQueueRow,
    type UnifiedStatusFilter,
} from "./unified-queue";
import { ItemDetailDrawer } from "./components/item-detail-drawer/item-detail-drawer";

const pageSize = 100;
const WATCHDOG_POLL_MS = 5000;
const SEARCH_DEBOUNCE_MS = 250;

function parsePage(value: string | null): number {
    const page = parseInt(value ?? "1", 10);
    return Number.isFinite(page) && page > 0 ? page : 1;
}

export async function loader({ request }: Route.LoaderArgs) {
    const url = new URL(request.url);
    const historyPage = parsePage(url.searchParams.get("hp"));
    const historyCategory = normalizeHistoryCategory(url.searchParams.get(HISTORY_CATEGORY_PARAM));
    const search = normalizeQueueSearch(url.searchParams.get(QUEUE_SEARCH_PARAM));
    const statusFilter = normalizeQueueStatus(url.searchParams.get(QUEUE_STATUS_PARAM));
    const rawHistoryItemId = url.searchParams.get(HISTORY_ITEM_PARAM);
    const historyItemId = isHistoryItemId(rawHistoryItemId) ? rawHistoryItemId : null;

    const [queue, history, config] = await Promise.all([
        backendClient.getQueue(pageSize, 0),
        historyItemId
            ? backendClient.getHistory(1, 0, null, [historyItemId])
            : backendClient.getHistory(
                pageSize,
                (historyPage - 1) * pageSize,
                historyCategory,
                [],
                { search, status: statusFilter === "all" ? null : statusFilter },
            ),
        backendClient.getConfig(["api.categories", "api.manual-category", "play.watchdog-enabled"]),
    ]);

    const watchdogEnabledRaw = config.find(x => x.configName === "play.watchdog-enabled")?.configValue ?? "true";
    const isWatchdogEnabled = watchdogEnabledRaw.toLowerCase() === "true";

    let watchdogEntries: WatchdogEntry[] = [];
    if (isWatchdogEnabled) {
        try {
            watchdogEntries = await backendClient.getWatchdogEntries(200);
        } catch {
            watchdogEntries = [];
        }
    }

    const categoriesValue = config
        .find(x => x.configName === "api.categories")
        ?.configValue ?? "uncategorized,audio,software,tv,movies";
    const manualCategory = config
        .find(x => x.configName === "api.manual-category")
        ?.configValue ?? "uncategorized";
    let categories = categoriesValue.split(",").map(x => x.trim()).filter(Boolean);
    if (!categories.includes(manualCategory)) {
        categories = [manualCategory, ...categories];
    }

    const historyFilterCategories = historyCategoryOptions(
        [
            ...categories,
            ...STREAMING_HISTORY_CATEGORIES,
            ...(history?.categories ?? []),
        ],
        historyCategory,
    );

    return {
        queueSlots: queue?.slots || [],
        historySlots: history?.slots || [],
        watchdogEntries,
        isWatchdogEnabled,
        totalQueueCount: queue?.noofslots || 0,
        totalHistoryCount: history?.noofslots || 0,
        categories,
        historyFilterCategories,
        manualCategory,
        historyCategory,
        search,
        statusFilter,
        historyItemId,
        historyPage,
        pageSize,
    };
}

export default function Queue(props: Route.ComponentProps) {
    const {
        pageSize,
        historyPage,
        totalHistoryCount,
        historyCategory,
        search: loaderSearch,
        statusFilter,
        historyItemId,
        isWatchdogEnabled,
    } = props.loaderData;

    const [queueSlots, setQueueSlots] = useState<PresentationQueueSlot[]>(props.loaderData.queueSlots);
    const [historySlots, setHistorySlots] = useState<PresentationHistorySlot[]>(props.loaderData.historySlots);
    const [watchdogEntries, setWatchdogEntries] = useState<WatchdogEntry[]>(props.loaderData.watchdogEntries);
    const [uploadingFiles, setUploadingFiles] = useState<UploadingFile[]>([]);
    const [search, setSearch] = useState(loaderSearch);
    const [selectedRowKey, setSelectedRowKey] = useState<string | null>(
        historyItemId ? `h:${historyItemId}` : null,
    );
    const [pendingRemoval, setPendingRemoval] = useState<RemovalTarget | null>(null);
    const [selectedWatchdogIds, setSelectedWatchdogIds] = useState<Set<string>>(() => new Set());
    const [removingWatchdogIds, setRemovingWatchdogIds] = useState<Set<string>>(() => new Set());
    const [clearingWatchdog, setClearingWatchdog] = useState(false);
    const [nowMs, setNowMs] = useState(() => Date.now());
    const [healthUpdate, setHealthUpdate] = useState<{ itemId: string, seq: number } | null>(null);

    const uploadCategory = resolveUploadCategory(
        historyCategory,
        props.loaderData.categories,
        props.loaderData.manualCategory,
    );
    const uploadQueueRef = useRef<UploadingFile[]>([]);
    const manualCategoryRef = useRef<string>(uploadCategory);
    const isUploadingRef = useRef(false);
    const [, setSearchParams] = useSearchParams();

    useEffect(() => {
        manualCategoryRef.current = uploadCategory;
    }, [uploadCategory]);

    useEffect(() => { setQueueSlots(props.loaderData.queueSlots); }, [props.loaderData.queueSlots]);
    useEffect(() => { setHistorySlots(props.loaderData.historySlots); }, [props.loaderData.historySlots]);
    useEffect(() => { setWatchdogEntries(props.loaderData.watchdogEntries); }, [props.loaderData.watchdogEntries]);
    useEffect(() => { setSearch(loaderSearch); }, [loaderSearch]);
    useEffect(() => {
        if (historyItemId) setSelectedRowKey(`h:${historyItemId}`);
    }, [historyItemId]);

    // Debounce server-side history search across all pages while keeping
    // instant client-side filtering as the user types.
    useEffect(() => {
        if (normalizeQueueSearch(search) === loaderSearch) return;
        const timer = setTimeout(() => {
            setSearchParams(prev => {
                const next = queueFilterSearchParams(prev, { search });
                next.delete(HISTORY_ITEM_PARAM);
                return next;
            }, { replace: true, preventScrollReset: true });
        }, SEARCH_DEBOUNCE_MS);
        return () => clearTimeout(timer);
    }, [search, loaderSearch, setSearchParams]);

    // Periodically tick relative timestamps ("now" -> "1m ago").
    useEffect(() => {
        const id = setInterval(() => setNowMs(Date.now()), 30_000);
        return () => clearInterval(id);
    }, []);

    const refreshWatchdog = useCallback(async () => {
        if (!isWatchdogEnabled) return;
        try {
            const resp = await fetch("/settings/watchdog-attempts?limit=200");
            if (!resp.ok) return;
            const data = await resp.json();
            const next: WatchdogEntry[] = data.entries ?? [];
            setWatchdogEntries(prev => watchdogEntriesEqual(prev, next) ? prev : next);
        } catch {
            // Keep existing snapshot until next poll.
        }
    }, [isWatchdogEnabled]);

    useEffect(() => {
        if (!isWatchdogEnabled) return;
        let cancelled = false;
        let timer: ReturnType<typeof setTimeout> | null = null;
        const loop = async () => {
            if (cancelled) return;
            if (typeof document === "undefined" || document.visibilityState !== "hidden") {
                await refreshWatchdog();
            }
            if (cancelled) return;
            timer = setTimeout(loop, WATCHDOG_POLL_MS);
        };
        timer = setTimeout(loop, WATCHDOG_POLL_MS);
        return () => {
            cancelled = true;
            if (timer) clearTimeout(timer);
        };
    }, [isWatchdogEnabled, refreshWatchdog]);

    const historyTotalPages = Math.max(1, Math.ceil(totalHistoryCount / pageSize));
    const isQueueLive = true;
    const isHistoryLive = historyPage === 1 && !historyItemId;

    const onHistoryPageSelected = useCallback((page: number) => {
        setSearchParams(prev => {
            const next = new URLSearchParams(prev);
            next.set("hp", String(page));
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);

    const onHistoryCategoryChanged = useCallback((category: string) => {
        setSearchParams(prev => {
            const next = queueFilterSearchParams(prev, { category: normalizeHistoryCategory(category) });
            next.delete(HISTORY_ITEM_PARAM);
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);

    const onStatusFilterChanged = useCallback((status: UnifiedStatusFilter) => {
        setSearchParams(prev => {
            const next = queueFilterSearchParams(prev, { status });
            next.delete(HISTORY_ITEM_PARAM);
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);

    const onResetFilters = useCallback(() => {
        setSearch("");
        setSearchParams(prev => {
            const next = queueFilterSearchParams(prev, { category: null, search: "", status: "all" });
            next.delete(HISTORY_ITEM_PARAM);
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);

    const onFilesAdded = useCallback((category: string) => {
        if (historyCategory !== null && historyCategory !== category) {
            onHistoryCategoryChanged(ALL_CATEGORIES_OPTION);
        }
    }, [historyCategory, onHistoryCategoryChanged]);

    const onShowAllHistory = useCallback(() => {
        setSearchParams(prev => {
            const next = new URLSearchParams(prev);
            next.delete(HISTORY_ITEM_PARAM);
            return next;
        }, { preventScrollReset: true });
        setSelectedRowKey(null);
    }, [setSearchParams]);

    const combinedQueueSlots = useMemo(
        () => [...uploadingFiles.map(file => file.queueSlot), ...queueSlots],
        [uploadingFiles, queueSlots],
    );

    const queueEvents = useQueueEvents(setUploadingFiles, setQueueSlots, uploadQueueRef, pageSize);
    const baseHistoryEvents = useHistoryEvents(setHistorySlots, pageSize, historyCategory);

    // When a history item finishes over WebSocket, briefly re-fetch watchdog
    // entries so the new row picks up its persisted prep/health routing stats.
    const historyEvents = useMemo(() => ({
        ...baseHistoryEvents,
        onAddHistorySlot: (slot: HistorySlot) => {
            baseHistoryEvents.onAddHistorySlot(slot);
            if (isWatchdogEnabled) {
                setTimeout(() => void refreshWatchdog(), 400);
            }
        },
    }), [baseHistoryEvents, isWatchdogEnabled, refreshWatchdog]);

    const onHealthItemStatus = useCallback((itemId: string) => {
        setHealthUpdate(prev => ({ itemId, seq: (prev?.seq ?? 0) + 1 }));
    }, []);

    initializeQueueHistoryWebsocket(queueEvents, historyEvents, isQueueLive, isHistoryLive, onHealthItemStatus);

    const dropzone = useQueueDropzone(setUploadingFiles, uploadQueueRef, manualCategoryRef, onFilesAdded);
    initializeUploadController(isUploadingRef, uploadQueueRef, uploadingFiles, setUploadingFiles);

    const categoryDropdownOptions = useMemo(
        () => queueCategoryOptions(props.loaderData.historyFilterCategories, historyCategory),
        [props.loaderData.historyFilterCategories, historyCategory],
    );

    const { rows: allRows, standaloneWatchdogCount } = useMemo(() => buildUnifiedRows({
        queueSlots: combinedQueueSlots,
        historySlots,
        watchdogEntries,
        includeStandaloneWatchdog: isWatchdogEnabled && isHistoryLive,
    }), [combinedQueueSlots, historySlots, watchdogEntries, isWatchdogEnabled, isHistoryLive]);

    const visibleRows = useMemo(() => allRows.filter(row => matchesUnifiedFilter(row, {
        search,
        status: statusFilter,
        category: historyCategory,
    })), [allRows, search, statusFilter, historyCategory]);

    const activeRow = useMemo(
        () => (selectedRowKey ? allRows.find(r => r.key === selectedRowKey) ?? null : null),
        [allRows, selectedRowKey],
    );

    // Selection state (applies to all visible queue, history, and watchdog rows)
    const selectableRows = visibleRows;
    const selectedQueueIds = useMemo(
        () => new Set(
            selectableRows
                .filter((r): r is Extract<UnifiedQueueRow, { kind: "queue" }> => r.kind === "queue" && !!r.slot.isSelected)
                .map(r => r.slot.nzo_id),
        ),
        [selectableRows],
    );
    const selectedHistoryIds = useMemo(
        () => new Set(
            selectableRows
                .filter((r): r is Extract<UnifiedQueueRow, { kind: "history" }> => r.kind === "history" && !!r.slot.isSelected)
                .map(r => r.slot.nzo_id),
        ),
        [selectableRows],
    );
    const selectedVisibleWatchdogIds = useMemo(
        () => new Set(
            selectableRows
                .filter((r): r is Extract<UnifiedQueueRow, { kind: "watchdog" }> =>
                    r.kind === "watchdog" && selectedWatchdogIds.has(r.group.clickId))
                .map(r => r.group.clickId),
        ),
        [selectableRows, selectedWatchdogIds],
    );
    const selectedCount = selectedQueueIds.size + selectedHistoryIds.size + selectedVisibleWatchdogIds.size;
    const headerCheckboxState: "all" | "some" | "none" =
        selectedCount === 0 ? "none"
            : selectedCount === selectableRows.length && selectableRows.length > 0 ? "all"
                : "some";
    const headerCheckboxRef = useRef<HTMLInputElement>(null);
    useEffect(() => {
        if (headerCheckboxRef.current) {
            headerCheckboxRef.current.indeterminate = headerCheckboxState === "some";
        }
    }, [headerCheckboxState]);

    const onSelectAll = useCallback((isSelected: boolean) => {
        const qIds = new Set<string>();
        const hIds = new Set<string>();
        const wIds = new Set<string>();
        for (const r of selectableRows) {
            if (r.kind === "queue") qIds.add(r.slot.nzo_id);
            else if (r.kind === "history") hIds.add(r.slot.nzo_id);
            else wIds.add(r.group.clickId);
        }
        if (qIds.size > 0) queueEvents.onSelectQueueSlots(qIds, isSelected);
        if (hIds.size > 0) historyEvents.onSelectHistorySlots(hIds, isSelected);
        if (wIds.size > 0) {
            setSelectedWatchdogIds(prev => {
                const next = new Set(prev);
                for (const id of wIds) {
                    if (isSelected) next.add(id);
                    else next.delete(id);
                }
                return next;
            });
        }
    }, [selectableRows, queueEvents, historyEvents]);

    const deleteWatchdogClickIds = useCallback(async (clickIds: string[]): Promise<boolean> => {
        if (clickIds.length === 0) return true;
        const form = new FormData();
        form.append("intent", "delete");
        for (const id of clickIds) form.append("clickId", id);
        try {
            const resp = await fetch("/settings/watchdog-attempts", { method: "POST", body: form });
            if (!resp.ok) return false;
            const idSet = new Set(clickIds);
            setWatchdogEntries(prev => prev.filter(e => !idSet.has(e.clickId) && !(e.queueItemId && idSet.has(e.queueItemId))));
            setSelectedWatchdogIds(prev => {
                const next = new Set(prev);
                for (const id of idSet) next.delete(id);
                return next;
            });
            return true;
        } catch {
            return false;
        }
    }, []);

    const requestRowRemoval = useCallback((row: UnifiedQueueRow) => {
        if (row.kind === "queue") {
            if (row.slot.isUploading) {
                queueEvents.onRemoveQueueSlots(new Set([row.slot.nzo_id]));
                if (selectedRowKey === row.key) setSelectedRowKey(null);
                return;
            }
            setPendingRemoval({
                kind: "single-queue",
                id: row.slot.nzo_id,
                rowKey: row.key,
                title: row.slot.filename,
            });
        } else if (row.kind === "history") {
            setPendingRemoval({
                kind: "single-history",
                id: row.slot.nzo_id,
                watchdogClickId: row.watchdogGroup?.clickId,
                rowKey: row.key,
                title: row.slot.nzb_name || row.slot.name,
                hasError: !!row.slot.fail_message,
                errorMessage: row.slot.fail_message || undefined,
            });
        } else {
            setPendingRemoval({
                kind: "single-watchdog",
                clickId: row.group.clickId,
                rowKey: row.key,
                title: row.group.requestedTitle,
                errorMessage: row.group.detailsAttempt?.failReason || undefined,
            });
        }
    }, [queueEvents, selectedRowKey]);

    const requestBulkRemoval = useCallback(() => {
        if (selectedCount === 0) return;
        const watchdogClickIds = new Set(selectedVisibleWatchdogIds);
        const linkedHistoryWatchdogIds = new Set<string>();
        for (const r of selectableRows) {
            if (r.kind === "history" && selectedHistoryIds.has(r.slot.nzo_id) && r.watchdogGroup?.clickId) {
                linkedHistoryWatchdogIds.add(r.watchdogGroup.clickId);
            }
        }
        setPendingRemoval({
            kind: "bulk",
            queueIds: new Set(selectedQueueIds),
            historyIds: new Set(selectedHistoryIds),
            watchdogClickIds,
            linkedHistoryWatchdogIds,
            count: selectedCount,
        });
    }, [selectedCount, selectedQueueIds, selectedHistoryIds, selectedVisibleWatchdogIds, selectableRows]);

    const executeRemoval = useCallback(async (deleteCompletedFiles?: boolean) => {
        const target = pendingRemoval;
        setPendingRemoval(null);
        if (!target) return;

        if (target.kind === "single-queue") {
            const ids = new Set([target.id]);
            queueEvents.onRemovingQueueSlots(ids, true);
            try {
                const resp = await fetch(`/api?mode=queue&name=delete&value=${encodeURIComponent(target.id)}`);
                if (resp.ok) {
                    const data = await resp.json();
                    if (data.status === true) {
                        queueEvents.onRemoveQueueSlots(ids);
                        if (selectedRowKey === target.rowKey) setSelectedRowKey(null);
                        return;
                    }
                }
            } catch { /* revert below */ }
            queueEvents.onRemovingQueueSlots(ids, false);
            return;
        }

        if (target.kind === "single-history") {
            const ids = new Set([target.id]);
            historyEvents.onRemovingHistorySlots(ids, true);
            try {
                const url = `/api?mode=history&name=delete&value=${encodeURIComponent(target.id)}&del_completed_files=${deleteCompletedFiles ? 1 : 0}`;
                const resp = await fetch(url);
                if (resp.ok) {
                    const data = await resp.json();
                    if (data.status === true) {
                        historyEvents.onRemoveHistorySlots(ids);
                        if (target.watchdogClickId) {
                            await deleteWatchdogClickIds([target.watchdogClickId]);
                        }
                        if (selectedRowKey === target.rowKey) setSelectedRowKey(null);
                        return;
                    }
                }
            } catch { /* revert below */ }
            historyEvents.onRemovingHistorySlots(ids, false);
            return;
        }

        if (target.kind === "single-watchdog") {
            setRemovingWatchdogIds(prev => new Set(prev).add(target.clickId));
            const ok = await deleteWatchdogClickIds([target.clickId]);
            setRemovingWatchdogIds(prev => {
                const next = new Set(prev);
                next.delete(target.clickId);
                return next;
            });
            if (ok && selectedRowKey === target.rowKey) setSelectedRowKey(null);
            return;
        }

        // Bulk removal across queue + history + watchdog
        if (target.queueIds.size > 0) {
            const uploadingIds = new Set(
                combinedQueueSlots
                    .filter(s => s.isUploading && target.queueIds.has(s.nzo_id))
                    .map(s => s.nzo_id),
            );
            if (uploadingIds.size > 0) queueEvents.onRemoveQueueSlots(uploadingIds);

            const serverQueueIds = new Set(
                Array.from(target.queueIds).filter(id => !uploadingIds.has(id)),
            );
            if (serverQueueIds.size > 0) {
                queueEvents.onRemovingQueueSlots(serverQueueIds, true);
                try {
                    const resp = await fetch("/api?mode=queue&name=delete", {
                        method: "POST",
                        headers: { "Content-Type": "application/json;charset=UTF-8" },
                        body: JSON.stringify({ nzo_ids: Array.from(serverQueueIds) }),
                    });
                    if (resp.ok && (await resp.json()).status === true) {
                        queueEvents.onRemoveQueueSlots(serverQueueIds);
                    } else {
                        queueEvents.onRemovingQueueSlots(serverQueueIds, false);
                    }
                } catch {
                    queueEvents.onRemovingQueueSlots(serverQueueIds, false);
                }
            }
        }

        const watchdogIdsToDelete = new Set(target.watchdogClickIds);
        if (target.historyIds.size > 0) {
            historyEvents.onRemovingHistorySlots(target.historyIds, true);
            try {
                const url = `/api?mode=history&name=delete&del_completed_files=${deleteCompletedFiles ? 1 : 0}`;
                const resp = await fetch(url, {
                    method: "POST",
                    headers: { "Content-Type": "application/json;charset=UTF-8" },
                    body: JSON.stringify({ nzo_ids: Array.from(target.historyIds) }),
                });
                if (resp.ok && (await resp.json()).status === true) {
                    historyEvents.onRemoveHistorySlots(target.historyIds);
                    for (const cid of target.linkedHistoryWatchdogIds) watchdogIdsToDelete.add(cid);
                } else {
                    historyEvents.onRemovingHistorySlots(target.historyIds, false);
                }
            } catch {
                historyEvents.onRemovingHistorySlots(target.historyIds, false);
            }
        }

        if (watchdogIdsToDelete.size > 0) {
            const list = Array.from(watchdogIdsToDelete);
            setRemovingWatchdogIds(prev => {
                const next = new Set(prev);
                for (const id of list) next.add(id);
                return next;
            });
            await deleteWatchdogClickIds(list);
            setRemovingWatchdogIds(prev => {
                const next = new Set(prev);
                for (const id of list) next.delete(id);
                return next;
            });
        }

        if (selectedRowKey) {
            const keyId = selectedRowKey.slice(2);
            if (target.queueIds.has(keyId) || target.historyIds.has(keyId) || watchdogIdsToDelete.has(keyId)) {
                setSelectedRowKey(null);
            }
        }
    }, [pendingRemoval, queueEvents, historyEvents, combinedQueueSlots, selectedRowKey, deleteWatchdogClickIds]);

    const clearWatchdog = useCallback(async () => {
        if (!window.confirm("Clear all watchdog attempt logs? Queue and history items are kept.")) return;
        setClearingWatchdog(true);
        try {
            const resp = await fetch("/settings/watchdog-attempts", { method: "POST" });
            if (resp.ok) {
                setWatchdogEntries([]);
                setSelectedWatchdogIds(new Set());
                if (selectedRowKey?.startsWith("w:")) setSelectedRowKey(null);
            }
        } finally {
            setClearingWatchdog(false);
        }
    }, [selectedRowKey]);

    const hasActiveFilters = search.trim().length > 0 || statusFilter !== "all" || historyCategory !== null;

    return (
        <div className={styles.container} {...dropzone.getRootProps()}>
            <input {...dropzone.getInputProps()} />
            {dropzone.isDragActive && (
                <div className={styles.dropOverlay}>
                    <div className={styles.dropOverlayCard}>Drop .nzb files to add to Queue</div>
                </div>
            )}

            <header className={styles.header}>
                <div>
                    <h1 className={styles.pageTitle}>Queue</h1>
                    <p className={styles.pageSubtitle}>
                        Active imports first, then finished imports, newest first. Click any row for routing &amp; file details.
                    </p>
                </div>

                <div className={styles.topActions}>
                    <div
                        className={styles.categoryControl}
                        title="Filter queue by category (defaults to All; manual uploads use this category or your configured manual upload category when All is selected)"
                    >
                        <span className={styles.categoryLabel}>Category</span>
                        <SimpleDropdown
                            options={categoryDropdownOptions}
                            value={historyCategory ?? ALL_CATEGORIES_OPTION}
                            onChange={onHistoryCategoryChanged}
                            ariaLabel="Category"
                        />
                    </div>
                    <button type="button" className={styles.addBtn} onClick={dropzone.open}>
                        <UploadIcon />
                        Add NZBs
                    </button>
                    {standaloneWatchdogCount > 0 && (
                        <button
                            type="button"
                            className={styles.secondaryBtn}
                            onClick={() => void clearWatchdog()}
                            disabled={clearingWatchdog}
                            title="Clear persisted watchdog attempt entries (keeps queue & history)"
                        >
                            {clearingWatchdog ? "Clearing…" : "Clear watchdog"}
                        </button>
                    )}
                </div>
            </header>

            {/* Filter bar */}
            <div className={styles.filterBar}>
                <div className={styles.searchWrap}>
                    <SearchIcon />
                    <input
                        type="search"
                        className={styles.searchInput}
                        value={search}
                        onChange={e => setSearch(e.target.value)}
                        placeholder="Search names, indexers, or failures…"
                        aria-label="Search queue"
                    />
                </div>

                <select
                    className={styles.filterSelect}
                    aria-label="Filter by status"
                    value={statusFilter}
                    onChange={e => onStatusFilterChanged(e.target.value as UnifiedStatusFilter)}
                >
                    <option value="all">Any status</option>
                    <option value="importing">Importing</option>
                    <option value="completed">Completed</option>
                    <option value="failed">Failed</option>
                    {isWatchdogEnabled && <option value="excluded">Excluded</option>}
                </select>

                {historyItemId && (
                    <div className={styles.focusNotice}>
                        Showing one linked item.
                        <button type="button" className={styles.focusShowAll} onClick={onShowAllHistory}>
                            Show all
                        </button>
                    </div>
                )}

                {selectedCount > 0 && (
                    <div className={styles.bulkBar}>
                        <span>{selectedCount} selected</span>
                        <button type="button" className={styles.bulkDeleteBtn} onClick={requestBulkRemoval}>
                            Remove
                        </button>
                        <button type="button" className={styles.bulkClearBtn} onClick={() => onSelectAll(false)}>
                            Clear
                        </button>
                    </div>
                )}
            </div>

            {/* Unified table */}
            <div className={styles.tableCard}>
                {visibleRows.length === 0 ? (
                    <div className={styles.emptyState}>
                        {historyItemId ? (
                            <p>This history item no longer exists. It may have been removed.</p>
                        ) : hasActiveFilters ? (
                            <>
                                <p>No items match your current filters.</p>
                                <button
                                    type="button"
                                    className={styles.secondaryBtn}
                                    onClick={onResetFilters}
                                >
                                    Reset filters
                                </button>
                            </>
                        ) : (
                            <>
                                <p>Queue is empty. Drop an .nzb file here or click <strong>Add NZBs</strong> to start.</p>
                                <button type="button" className={styles.addBtn} onClick={dropzone.open}>
                                    <UploadIcon />
                                    Add NZBs
                                </button>
                            </>
                        )}
                    </div>
                ) : (
                    <div className={styles.tableScroll}>
                        <table className={styles.table}>
                            <thead>
                                <tr>
                                    <th className={styles.colCheck}>
                                        {selectableRows.length > 0 && (
                                            <input
                                                ref={headerCheckboxRef}
                                                type="checkbox"
                                                className={styles.checkbox}
                                                checked={headerCheckboxState === "all"}
                                                onChange={e => onSelectAll(e.target.checked)}
                                                aria-label="Select all visible items"
                                            />
                                        )}
                                    </th>
                                    <th className={styles.colName}>Name</th>
                                    <th className={styles.colCategory}>Category</th>
                                    <th className={styles.colSize}>Size</th>
                                    <th className={styles.colStatus}>Status</th>
                                    <th className={styles.colTook}>
                                        <span
                                            className={styles.tookHeader}
                                            title="Total import time (prep + health check). Hover a value for the split, or click a row for full provider routing."
                                        >
                                            Took
                                            <InfoIcon />
                                        </span>
                                    </th>
                                    <th className={styles.colTime}>Time</th>
                                    <th className={styles.colActions} aria-label="Actions" />
                                </tr>
                            </thead>
                            <tbody>
                                {visibleRows.map(row => (
                                    <UnifiedRow
                                        key={row.key}
                                        row={row}
                                        isActiveDetail={selectedRowKey === row.key}
                                        isWatchdogSelected={row.kind === "watchdog" && selectedWatchdogIds.has(row.group.clickId)}
                                        isWatchdogRemoving={row.kind === "watchdog" && removingWatchdogIds.has(row.group.clickId)}
                                        nowMs={nowMs}
                                        onOpenDetails={() => setSelectedRowKey(row.key)}
                                        onToggleSelect={isSelected => {
                                            if (row.kind === "queue") {
                                                queueEvents.onSelectQueueSlots(new Set([row.slot.nzo_id]), isSelected);
                                            } else if (row.kind === "history") {
                                                historyEvents.onSelectHistorySlots(new Set([row.slot.nzo_id]), isSelected);
                                            } else {
                                                setSelectedWatchdogIds(prev => {
                                                    const next = new Set(prev);
                                                    if (isSelected) next.add(row.group.clickId);
                                                    else next.delete(row.group.clickId);
                                                    return next;
                                                });
                                            }
                                        }}
                                        onRemove={() => requestRowRemoval(row)}
                                    />
                                ))}
                            </tbody>
                        </table>
                    </div>
                )}

                {!historyItemId && historyTotalPages > 1 && (
                    <div className={styles.tableFooter}>
                        {!isHistoryLive && (
                            <span className={styles.pausedNote}>
                                Live history updates pause on older pages. Go to page 1 for live updates.
                            </span>
                        )}
                        <Pagination
                            pageNumber={historyPage}
                            totalPages={historyTotalPages}
                            onPageSelected={onHistoryPageSelected}
                        />
                    </div>
                )}
            </div>

            {/* Slide-over Details Drawer */}
            <ItemDetailDrawer
                row={activeRow}
                healthUpdate={healthUpdate}
                onClose={() => setSelectedRowKey(null)}
                onRemove={requestRowRemoval}
                onWatchdogRefresh={refreshWatchdog}
            />

            {/* Confirm Removal Modal */}
            <ConfirmModal
                show={pendingRemoval !== null}
                title={
                    pendingRemoval?.kind === "single-queue"
                        ? "Remove from Queue?"
                        : pendingRemoval?.kind === "single-history"
                            ? "Remove from History?"
                            : pendingRemoval?.kind === "single-watchdog"
                                ? "Remove from Queue?"
                                : "Remove selected items?"
                }
                message={
                    pendingRemoval?.kind === "single-queue" || pendingRemoval?.kind === "single-history"
                        ? pendingRemoval.title
                        : pendingRemoval?.kind === "single-watchdog"
                            ? `${pendingRemoval.title} (removes log entry; mounted files are kept)`
                            : pendingRemoval
                                ? `${pendingRemoval.count} selected item(s) will be removed`
                                : ""
                }
                checkboxMessage={
                    pendingRemoval?.kind === "single-history" && !pendingRemoval.hasError
                        ? "Delete mounted files"
                        : pendingRemoval?.kind === "bulk" && pendingRemoval.historyIds.size > 0
                            ? "Delete mounted files for completed history items"
                            : undefined
                }
                errorMessage={
                    pendingRemoval?.kind === "single-history" || pendingRemoval?.kind === "single-watchdog"
                        ? pendingRemoval.errorMessage
                        : undefined
                }
                onConfirm={executeRemoval}
                onCancel={() => setPendingRemoval(null)}
            />
        </div>
    );
}

function UnifiedRow({
    row,
    isActiveDetail,
    isWatchdogSelected,
    isWatchdogRemoving,
    nowMs,
    onOpenDetails,
    onToggleSelect,
    onRemove,
}: {
    row: UnifiedQueueRow,
    isActiveDetail: boolean,
    isWatchdogSelected: boolean,
    isWatchdogRemoving: boolean,
    nowMs: number,
    onOpenDetails: () => void,
    onToggleSelect: (selected: boolean) => void,
    onRemove: () => void,
}) {
    const title = getRowTitle(row);
    const category = getRowCategory(row);
    const sizeBytes = getRowSizeBytes(row);
    const statusCat = getRowStatusCategory(row);
    const timing = selectRowTiming(row);

    const isSelected = row.kind === "queue"
        ? !!row.slot.isSelected
        : row.kind === "history"
            ? !!row.slot.isSelected
            : isWatchdogSelected;
    const isRemoving = row.kind === "queue"
        ? !!row.slot.isRemoving
        : row.kind === "history"
            ? !!row.slot.isRemoving
            : isWatchdogRemoving;

    const attemptsCount = row.kind === "watchdog"
        ? row.group.attempts.length
        : row.watchdogGroup?.attempts.length ?? 0;

    const recoveryNotice = row.kind === "queue" && row.slot.recovery_notice
        ? presentQueueRecoveryNotice(row.slot.recovery_notice)
        : null;

    const queueProgress = row.kind === "queue" ? getQueueSlotProgress(row.slot) : null;

    const statusLabel = row.kind === "queue"
        ? (queueProgress?.label ?? row.slot.status)
        : row.kind === "watchdog" && row.isActive
            ? "Resolving"
            : statusCat === "completed"
                ? "Completed"
                : statusCat === "excluded"
                    ? "Excluded"
                    : "Failed";

    const failTooltip = row.kind === "history"
        ? row.slot.fail_message || undefined
        : row.kind === "queue"
            ? row.slot.error || undefined
            : row.group.detailsAttempt?.failReason || undefined;

    const timestampUnix = row.kind === "history"
        ? row.timestampUnix
        : row.kind === "watchdog"
            ? row.timestampUnix
            : null;

    const nzbDownloadUrl = getRowNzbDownloadUrl(row);

    const canRemove = row.kind === "history"
        || row.kind === "watchdog"
        || (row.kind === "queue" && !(row.slot.isUploading && row.slot.status === "uploading"));

    const rowClass = [
        styles.row,
        isActiveDetail ? styles.rowSelected : "",
        isRemoving ? styles.rowRemoving : "",
    ].filter(Boolean).join(" ");

    return (
        <tr
            className={rowClass}
            onClick={onOpenDetails}
            tabIndex={0}
            onKeyDown={e => {
                if (e.key === "Enter" || e.key === " ") {
                    e.preventDefault();
                    onOpenDetails();
                }
            }}
        >
            <td className={styles.colCheck} onClick={e => e.stopPropagation()}>
                <input
                    type="checkbox"
                    className={styles.checkbox}
                    checked={isSelected}
                    onChange={e => onToggleSelect(e.target.checked)}
                    aria-label={`Select ${title}`}
                />
            </td>

            <td className={styles.colName}>
                <div className={styles.nameWrap}>
                    <div className={styles.nameCell}>
                        <span className={styles.nameText} title={title}>{title}</span>
                        {attemptsCount > 1 && (
                            <span className={styles.attemptsPill} title={`${attemptsCount} candidates tried`}>
                                {attemptsCount} attempts
                            </span>
                        )}
                        {recoveryNotice && (
                            <span className={styles.recoveryPill} title={recoveryNotice.title}>
                                {recoveryNotice.text}
                            </span>
                        )}
                    </div>
                    <div className={styles.subMeta}>
                        <span className={styles.subMetaCompactOnly}>
                            <span className={`${styles.statusDot} ${statusDotClass(statusCat)}`} />
                            <span>{statusLabel}</span>
                            {timing.totalMs != null && <span>· {formatTook(timing.totalMs)}</span>}
                            {sizeBytes > 0 && <span>· {formatFileSize(sizeBytes)}</span>}
                            <span>·</span>
                        </span>
                        <span>{category || "uncategorized"}</span>
                        <span>· {row.kind === "queue" ? "now" : formatRelativeTime(timestampUnix, nowMs)}</span>
                    </div>
                </div>
            </td>

            <td className={styles.colCategory}>
                <span className={styles.mutedCell} title={category}>{category || "uncategorized"}</span>
            </td>

            <td className={styles.colSize}>
                <span className={styles.numCell}>{sizeBytes > 0 ? formatFileSize(sizeBytes) : "—"}</span>
            </td>

            <td className={styles.colStatus} title={failTooltip}>
                <div className={styles.statusCell}>
                    <span className={`${styles.statusDot} ${statusDotClass(statusCat)}`} />
                    <span className={styles.statusText}>{statusLabel}</span>
                </div>
                {queueProgress && queueProgress.percent != null && (
                    <div className={styles.miniProgressTrack}>
                        <div
                            className={`${styles.miniProgressFill} ${queueProgress.isHealthPhase ? styles.miniProgressHealth : ""}`}
                            style={{ width: `${queueProgress.percent}%` }}
                        />
                    </div>
                )}
            </td>

            <td className={styles.colTook} title={timing.tooltip ?? undefined}>
                <span className={styles.numCell}>{formatTook(timing.totalMs)}</span>
            </td>

            <td
                className={styles.colTime}
                title={timestampUnix ? new Date(timestampUnix * 1000).toLocaleString() : undefined}
            >
                <span className={styles.mutedCell}>
                    {row.kind === "queue" ? "now" : formatRelativeTime(timestampUnix, nowMs)}
                </span>
            </td>

            <td className={styles.colActions} onClick={e => e.stopPropagation()}>
                <div className={styles.rowActions}>
                    {nzbDownloadUrl && (
                        <a
                            href={nzbDownloadUrl}
                            className={styles.iconBtn}
                            title="Export NZB"
                            aria-label={`Export NZB for ${title}`}
                        >
                            <DownloadIcon />
                        </a>
                    )}
                    {canRemove && (
                        <button
                            type="button"
                            className={`${styles.iconBtn} ${styles.iconBtnDanger}`}
                            disabled={isRemoving}
                            onClick={onRemove}
                            title="Remove"
                            aria-label={`Remove ${title}`}
                        >
                            <TrashIcon />
                        </button>
                    )}
                </div>
            </td>
        </tr>
    );
}

function statusDotClass(status: Exclude<UnifiedStatusFilter, "all">): string {
    switch (status) {
        case "completed": return styles.dotOk;
        case "failed": return styles.dotBad;
        case "excluded": return styles.dotWarn;
        case "importing": return styles.dotLive;
    }
}

function watchdogEntriesEqual(a: WatchdogEntry[], b: WatchdogEntry[]): boolean {
    if (a === b) return true;
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) {
        const x = a[i];
        const y = b[i];
        if (x.id !== y.id
            || x.outcome !== y.outcome
            || x.isWinner !== y.isWinner
            || x.durationMs !== y.durationMs
            || x.prepDurationMs !== y.prepDurationMs
            || x.healthDurationMs !== y.healthDurationMs
            || x.nzbBlobId !== y.nzbBlobId
            || x.retryQueueItemId !== y.retryQueueItemId
            || x.failReason !== y.failReason) {
            return false;
        }
    }
    return true;
}

type RemovalTarget =
    | { kind: "single-queue", id: string, rowKey: string, title: string }
    | { kind: "single-history", id: string, watchdogClickId?: string, rowKey: string, title: string, hasError: boolean, errorMessage?: string }
    | { kind: "single-watchdog", clickId: string, rowKey: string, title: string, errorMessage?: string }
    | { kind: "bulk", queueIds: Set<string>, historyIds: Set<string>, watchdogClickIds: Set<string>, linkedHistoryWatchdogIds: Set<string>, count: number };

export type PresentationHistorySlot = HistorySlot & {
    isSelected?: boolean,
    isRemoving?: boolean,
};

export type PresentationQueueSlot = QueueSlot & {
    isUploading?: boolean,
    isSelected?: boolean,
    isRemoving?: boolean,
    error?: string,
};

export type UploadingFile = {
    file: File,
    queueSlot: PresentationQueueSlot,
};

function UploadIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M8 10.5V2.5m0 0-3 3m3-3 3 3M2.5 11v1.5a1 1 0 0 0 1 1h9a1 1 0 0 0 1-1V11" />
        </svg>
    );
}

function SearchIcon() {
    return (
        <svg className={styles.searchIcon} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <circle cx="7" cy="7" r="4.5" />
            <path d="m13.5 13.5-3.2-3.2" />
        </svg>
    );
}

function InfoIcon() {
    return (
        <svg className={styles.infoIcon} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <circle cx="8" cy="8" r="6" />
            <path d="M8 7.2v3.5M8 5.2h.01" />
        </svg>
    );
}

function DownloadIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M8 2.5v7.5m0 0-3-3m3 3 3-3M2.5 12.5h11" />
        </svg>
    );
}

function TrashIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M2.5 4.5h11M6 4.5V3a1 1 0 0 1 1-1h2a1 1 0 0 1 1 1v1.5M4.5 4.5l.5 8.5a1 1 0 0 0 1 1h4a1 1 0 0 0 1-1l.5-8.5" />
        </svg>
    );
}
