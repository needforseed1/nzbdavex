import type { Route } from "./+types/route";
import styles from "./route.module.css";
import { backendClient, type LiveStatsMessage, type OverviewStatsResponse, type OverviewWindow } from "~/clients/backend-client.server";
import { useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { DndContext, PointerSensor, KeyboardSensor, useSensor, useSensors, closestCenter, type DragEndEvent } from "@dnd-kit/core";
import { SortableContext, arrayMove, verticalListSortingStrategy, sortableKeyboardCoordinates } from "@dnd-kit/sortable";
import { LiveTiles } from "./components/live-tiles/live-tiles";
import { LiveReadsPanel } from "./components/live-reads-panel/live-reads-panel";
import { ThroughputChart } from "./components/throughput-chart/throughput-chart";
import { LatencyHistogram } from "./components/latency-histogram/latency-histogram";
import { ErrorDonut } from "./components/error-donut/error-donut";
import { ProviderScoreboard } from "./components/provider-scoreboard/provider-scoreboard";
import { IndexerScoreboard } from "./components/indexer-scoreboard/indexer-scoreboard";
import { SessionsBlock } from "./components/sessions-block/sessions-block";
import { CatalogueBlock } from "./components/catalogue-block/catalogue-block";
import { RecordsBlock } from "./components/records-block/records-block";
import { FailoverSaves } from "./components/failover-saves/failover-saves";
import { HealthCard, QueueCard } from "./components/system-status/system-status";
import { SortableRow } from "./components/sortable-row/sortable-row";
import { useRowOrder } from "./utils/use-row-order";
import { formatNumber } from "./utils/format";

const topicNames = {
    liveStats: 'ls',
};
const topicSubscriptions = {
    [topicNames.liveStats]: 'state',
};

const WINDOWS: { value: OverviewWindow, label: string }[] = [
    { value: "24h", label: "24h" },
    { value: "7d", label: "7d" },
    { value: "30d", label: "30d" },
    { value: "all", label: "Retained" },
];

const DEFAULT_ROW_ORDER = [
    "liveTiles",
    "liveReads",
    "systemStatus",
    "throughput",
    "latency",
    "errorsSessions",
    "providers",
    "failover",
    "indexers",
    "recordsCatalogue",
] as const;

export async function loader() {
    const stats = await backendClient.getOverviewStats("24h");
    return { stats };
}

export default function Overview({ loaderData }: Route.ComponentProps) {
    const [stats, setStats] = useState<OverviewStatsResponse>(loaderData.stats);
    const [window, setWindow] = useState<OverviewWindow>("24h");
    const [loadingWindow, setLoadingWindow] = useState(false);
    const [editMode, setEditMode] = useState(false);
    const { order, save, reset } = useRowOrder(DEFAULT_ROW_ORDER);

    const liveTiles = stats.tiles;
    const displayWindow = stats.window;
    const isLongWindow = displayWindow === "7d" || displayWindow === "30d" || displayWindow === "all";

    useEffect(() => {
        let cancelled = false;
        const refetch = async (isWindowSwitch: boolean) => {
            if (typeof document !== "undefined" && document.hidden) return;
            if (isWindowSwitch) setLoadingWindow(true);
            try {
                const res = await fetch(`/api/get-overview-stats?window=${window}`);
                if (!res.ok || cancelled) return;
                const data: OverviewStatsResponse = await res.json();
                if (!cancelled) setStats(data);
            } catch { /* network blip, retry next tick */ }
            finally {
                if (!cancelled && isWindowSwitch) setLoadingWindow(false);
            }
        };
        refetch(stats.window !== window);
        const interval = setInterval(() => refetch(false), 30_000);
        const onVisible = () => { if (!document.hidden) refetch(false); };
        document.addEventListener("visibilitychange", onVisible);
        return () => {
            cancelled = true;
            clearInterval(interval);
            document.removeEventListener("visibilitychange", onVisible);
        };
    }, [window]);

    const onWsMessage = useCallback((topic: string, message: string) => {
        if (topic !== topicNames.liveStats) return;
        try {
            const live: LiveStatsMessage = JSON.parse(message);
            setStats(s => ({
                ...s,
                tiles: {
                    activeReads: live.activeReads,
                    articlesPerMinute: live.articlesPerMinute,
                    errorsPerMinute: live.errorsPerMinute,
                    missingPerMinute: live.missingPerMinute ?? s.tiles.missingPerMinute,
                    bytesServedPerMinute: live.bytesServedPerMinute,
                    bytesFetchedPerMinute: live.bytesFetchedPerMinute ?? s.tiles.bytesFetchedPerMinute,
                }
            }));
        } catch { /* ignore */ }
    }, []);

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage(onWsMessage);
            ws.onopen = () => { ws.send(JSON.stringify(topicSubscriptions)); };
        });
    }, [onWsMessage]);

    const rowContent = useMemo<Record<string, ReactNode>>(() => ({
        liveTiles: <LiveTiles tiles={liveTiles} />,
        liveReads: <LiveReadsPanel />,
        systemStatus: (
            <div className={styles.twoCol}>
                <HealthCard health={stats.health} />
                <QueueCard queue={stats.queue} window={displayWindow} />
            </div>
        ),
        throughput: (
            <ThroughputChart
                points={stats.throughput}
                totalArticles={stats.totalArticles}
                totalErrors={stats.totalErrors}
                totalMissing={stats.totalMissing}
                totalBytesFetched={stats.totalBytesFetched}
                totalBytesServed={stats.sessions.totalBytesServed}
                window={displayWindow}
                heatmap={stats.heatmap}
            />
        ),
        latency: !isLongWindow
            ? (
                <LatencyHistogram
                    p50Ms={stats.latency.p50Ms}
                    p95Ms={stats.latency.p95Ms}
                    p99Ms={stats.latency.p99Ms}
                    samples={stats.latency.samples}
                    buckets={stats.latency.buckets}
                />
            )
            : null,
        errorsSessions: isLongWindow
            ? <SessionsBlock sessions={stats.sessions} window={displayWindow} wide />
            : (
                <div className={styles.twoCol}>
                    <ErrorDonut errors={stats.errors} />
                    <SessionsBlock sessions={stats.sessions} window={displayWindow} />
                </div>
            ),
        providers: <ProviderScoreboard providers={stats.providers} window={displayWindow} />,
        failover: <FailoverSaves failover={stats.failover} window={displayWindow} />,
        indexers: (
            <IndexerScoreboard
                indexers={stats.indexers}
                apiUsage={stats.indexerApiUsage}
                window={displayWindow}
            />
        ),
        recordsCatalogue: (
            <div className={styles.twoCol}>
                <CatalogueBlock catalogue={stats.catalogue} />
                <RecordsBlock records={stats.records} lifetime={stats.lifetime} />
            </div>
        ),
    }), [liveTiles, stats, displayWindow, isLongWindow]);

    const sensors = useSensors(
        useSensor(PointerSensor, { activationConstraint: { distance: 4 } }),
        useSensor(KeyboardSensor, { coordinateGetter: sortableKeyboardCoordinates }),
    );

    const onDragEnd = (event: DragEndEvent) => {
        const { active, over } = event;
        if (!over || active.id === over.id) return;
        const oldIndex = order.indexOf(String(active.id));
        const newIndex = order.indexOf(String(over.id));
        if (oldIndex < 0 || newIndex < 0) return;
        save(arrayMove(order, oldIndex, newIndex));
    };

    const droppedMetrics = stats.pipeline?.droppedTotal ?? 0;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h2 className={styles.title}>Overview</h2>
                <div className={styles.headerActions}>
                    {editMode && (
                        <button
                            type="button"
                            className={styles.resetBtn}
                            onClick={reset}
                            title="Restore default order">
                            Reset
                        </button>
                    )}
                    <button
                        type="button"
                        className={editMode ? styles.editBtnActive : styles.editBtn}
                        onClick={() => setEditMode(v => !v)}
                        aria-pressed={editMode}
                        title={editMode ? "Done editing layout" : "Reorder widgets"}>
                        {editMode ? "Done" : "Edit layout"}
                    </button>
                    <div
                        className={`${styles.windowToggle} ${loadingWindow ? styles.windowLoading : ""}`}
                        role="tablist"
                        aria-label="Overview time window"
                    >
                        {WINDOWS.map(w => (
                            <button
                                key={w.value}
                                role="tab"
                                aria-selected={window === w.value}
                                className={window === w.value ? styles.windowActive : styles.windowOption}
                                onClick={() => setWindow(w.value)}>{w.label}</button>
                        ))}
                    </div>
                </div>
            </div>

            {droppedMetrics > 0 && (
                <div className={styles.pipelineWarn} role="status">
                    <strong>Metrics queue dropped {formatNumber(droppedMetrics)} events</strong> since startup
                    ({formatNumber(stats.pipeline.droppedFetches)} fetches, {formatNumber(stats.pipeline.droppedSessions)} sessions).
                    Last flush took {stats.pipeline.lastFlushLagMs} ms.
                </div>
            )}

            <DndContext sensors={sensors} collisionDetection={closestCenter} onDragEnd={onDragEnd}>
                <SortableContext items={order} strategy={verticalListSortingStrategy}>
                    {order.map(id => {
                        const content = rowContent[id];
                        if (!content) return null;
                        return (
                            <SortableRow key={id} id={id} editMode={editMode}>
                                {content}
                            </SortableRow>
                        );
                    })}
                </SortableContext>
            </DndContext>
        </div>
    );
}
