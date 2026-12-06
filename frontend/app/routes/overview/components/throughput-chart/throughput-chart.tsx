import { useMemo, useState, useCallback } from "react";
import styles from "./throughput-chart.module.css";
import type { HeatmapCell, HeatmapMode, OverviewWindow, ThroughputPoint } from "~/clients/backend-client.server";
import { formatBytes, formatNumber } from "../../utils/format";
import { ActivityHeatmap } from "../activity-heatmap/activity-heatmap";

export type ThroughputChartProps = {
    points: ThroughputPoint[],
    totalArticles: number,
    totalErrors: number,
    totalMissing: number,
    totalBytesFetched: number,
    totalBytesServed: number,
    window: OverviewWindow,
    heatmap: {
        maxCell: number,
        mode: HeatmapMode,
        windowStartMs: number,
        windowEndMs: number,
        bucketSizeMs: number,
        cells: HeatmapCell[],
    },
}

type ChartView = "timeline" | "heatmap";
type TimelineSeries = "bytes" | "attempts";

const VB_W = 800;
const VB_H = 160;
const TOP_PAD = 6;
const BOT_PAD = 4;

export function ThroughputChart({
    points,
    totalArticles,
    totalErrors,
    totalMissing,
    totalBytesFetched,
    totalBytesServed,
    window,
    heatmap,
}: ThroughputChartProps) {
    const [view, setView] = useState<ChartView>("timeline");
    const [series, setSeries] = useState<TimelineSeries>("bytes");
    const [hoverIdx, setHoverIdx] = useState<number | null>(null);

    const hasBytesSeries = useMemo(() => points.some(p => p.bytesFetched > 0), [points]);
    const effectiveSeries: TimelineSeries = series === "bytes" && !hasBytesSeries && totalArticles > 0
        ? "attempts"
        : series;

    const { primaryPath, errorsPath, peakValue, xPercent, yPercent } = useMemo(() => {
        if (points.length === 0) {
            return {
                primaryPath: "",
                errorsPath: "",
                peakValue: 0,
                xPercent: (_: number) => 0,
                yPercent: (_: number) => 0,
            };
        }
        const getVal = (p: ThroughputPoint) => effectiveSeries === "bytes" ? p.bytesFetched : p.articles;
        const peak = Math.max(0, ...points.map(getVal));
        const max = Math.max(1, peak);
        const xStep = points.length > 1 ? VB_W / (points.length - 1) : 0;
        const innerH = VB_H - TOP_PAD - BOT_PAD;
        const y = (v: number) => VB_H - BOT_PAD - (v / max) * innerH;

        const primaryPath = points
            .map((p, i) => `${i === 0 ? "M" : "L"}${(i * xStep).toFixed(1)},${y(getVal(p)).toFixed(1)}`)
            .join(" ");
        const errorsPath = effectiveSeries === "attempts"
            ? points
                .map((p, i) => `${i === 0 ? "M" : "L"}${(i * xStep).toFixed(1)},${y(p.errors).toFixed(1)}`)
                .join(" ")
            : "";

        const xPct = (i: number) => points.length > 1 ? (i / (points.length - 1)) * 100 : 50;
        const yPct = (v: number) => 100 - ((v / max) * (1 - (TOP_PAD + BOT_PAD) / VB_H) * 100 + (BOT_PAD / VB_H) * 100);

        return { primaryPath, errorsPath, peakValue: peak, xPercent: xPct, yPercent: yPct };
    }, [points, effectiveSeries]);

    const xTicks = useMemo(() => {
        if (points.length === 0) return [];
        const count = Math.min(5, points.length);
        if (count < 2) return [{ idx: 0, label: formatBucketTime(points[0].bucket, window) }];
        return Array.from({ length: count }, (_, i) => {
            const idx = Math.round((points.length - 1) * (i / (count - 1)));
            return { idx, label: formatBucketTime(points[idx].bucket, window) };
        });
    }, [points, window]);

    const onMove = useCallback((clientX: number, target: HTMLElement) => {
        if (points.length === 0) return;
        const rect = target.getBoundingClientRect();
        const rel = (clientX - rect.left) / rect.width;
        const idx = Math.round(rel * (points.length - 1));
        setHoverIdx(Math.max(0, Math.min(points.length - 1, idx)));
    }, [points.length]);

    const handleMouseMove = (e: React.MouseEvent<HTMLDivElement>) => onMove(e.clientX, e.currentTarget);
    const handleMouseLeave = () => setHoverIdx(null);
    const handleTouchMove = (e: React.TouchEvent<HTMLDivElement>) => {
        const t = e.touches[0];
        if (t) onMove(t.clientX, e.currentTarget);
    };
    const handleTouchStart = (e: React.TouchEvent<HTMLDivElement>) => {
        const t = e.touches[0];
        if (t) onMove(t.clientX, e.currentTarget);
    };

    const hasData = points.some(p => p.articles > 0 || p.bytesFetched > 0);
    const bucketLabel = window === "24h" ? "5 min" : (window === "all" ? "day" : "hour");
    const windowLabel = window === "all" ? "retained history (up to 365 days)" : `last ${window}`;
    const hover = hoverIdx !== null ? points[hoverIdx] : null;
    const formatY = (v: number) => effectiveSeries === "bytes" ? formatBytes(v) : formatNumber(Math.round(v));

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div>
                    <h3 className={styles.title}>Activity</h3>
                    <div className={styles.sub}>
                        {view === "heatmap"
                            ? `Fetch attempts per ${heatmap.mode === "year" ? "day" : "hour"}, ${windowLabel}`
                            : `${effectiveSeries === "bytes" ? "Bytes fetched from Usenet" : "Fetch attempts"} per ${bucketLabel}, ${windowLabel}`}
                    </div>
                </div>
                <div className={styles.headerRight}>
                    <div className={styles.totals}>
                        <Total label="Fetched" value={formatBytes(totalBytesFetched)} title="Bytes pulled from Usenet providers" />
                        <Total label="Served" value={formatBytes(totalBytesServed)} title="Bytes served downstream in completed read sessions" />
                        <Total label="Attempts" value={formatNumber(totalArticles)} />
                        <Total
                            label="Faults"
                            value={formatNumber(totalErrors)}
                            accent={totalErrors > 0 ? "danger" : undefined}
                            title={totalMissing > 0
                                ? `Timeouts, network, auth & corrupt errors (${formatNumber(totalMissing)} 430 Not Found excluded)`
                                : "Timeouts, network, auth & corrupt errors (excludes 430 Not Found)"}
                        />
                    </div>
                    <div className={styles.controls}>
                        {view === "timeline" && (
                            <div className={styles.seg} role="tablist" aria-label="Activity metric">
                                <button
                                    type="button"
                                    role="tab"
                                    aria-selected={effectiveSeries === "bytes"}
                                    className={effectiveSeries === "bytes" ? styles.segActive : styles.segBtn}
                                    onClick={() => setSeries("bytes")}>
                                    Bytes
                                </button>
                                <button
                                    type="button"
                                    role="tab"
                                    aria-selected={effectiveSeries === "attempts"}
                                    className={effectiveSeries === "attempts" ? styles.segActive : styles.segBtn}
                                    onClick={() => setSeries("attempts")}>
                                    Attempts
                                </button>
                            </div>
                        )}
                        <div className={styles.seg} role="tablist" aria-label="Activity view">
                            <button
                                type="button"
                                role="tab"
                                aria-selected={view === "timeline"}
                                className={view === "timeline" ? styles.segActive : styles.segBtn}
                                onClick={() => setView("timeline")}>
                                Timeline
                            </button>
                            <button
                                type="button"
                                role="tab"
                                aria-selected={view === "heatmap"}
                                className={view === "heatmap" ? styles.segActive : styles.segBtn}
                                onClick={() => setView("heatmap")}>
                                Heatmap
                            </button>
                        </div>
                    </div>
                </div>
            </div>

            {view === "heatmap" ? (
                <ActivityHeatmap
                    maxCell={heatmap.maxCell}
                    mode={heatmap.mode}
                    windowStartMs={heatmap.windowStartMs}
                    windowEndMs={heatmap.windowEndMs}
                    bucketSizeMs={heatmap.bucketSizeMs}
                    cells={heatmap.cells}
                    embedded
                />
            ) : hasData ? (
                <>
                    <div className={styles.plot}>
                        <div className={styles.yAxis}>
                            <span>{formatY(peakValue)}</span>
                            <span>{formatY(peakValue / 2)}</span>
                            <span>0</span>
                        </div>
                        <div
                            className={styles.chartArea}
                            onMouseMove={handleMouseMove}
                            onMouseLeave={handleMouseLeave}
                            onTouchStart={handleTouchStart}
                            onTouchMove={handleTouchMove}
                        >
                            <svg viewBox={`0 0 ${VB_W} ${VB_H}`} preserveAspectRatio="none" className={styles.svg}>
                                <line x1="0" y1={(VB_H - BOT_PAD).toFixed(1)} x2={VB_W} y2={(VB_H - BOT_PAD).toFixed(1)} className={styles.gridline} />
                                <line x1="0" y1={(VB_H / 2).toFixed(1)} x2={VB_W} y2={(VB_H / 2).toFixed(1)} className={styles.gridline} />
                                <line x1="0" y1={TOP_PAD.toFixed(1)} x2={VB_W} y2={TOP_PAD.toFixed(1)} className={styles.gridline} />
                                <path d={primaryPath} className={styles.lineArticles} />
                                {effectiveSeries === "attempts" && totalErrors > 0 && (
                                    <path d={errorsPath} className={styles.lineErrors} />
                                )}
                            </svg>

                            {hover && hoverIdx !== null && (
                                <>
                                    <div className={styles.crosshair} style={{ left: `${xPercent(hoverIdx)}%` }} />
                                    <div
                                        className={styles.hoverDot}
                                        style={{
                                            left: `${xPercent(hoverIdx)}%`,
                                            top: `${yPercent(effectiveSeries === "bytes" ? hover.bytesFetched : hover.articles)}%`,
                                        }}
                                    />
                                    {effectiveSeries === "attempts" && totalErrors > 0 && hover.errors > 0 && (
                                        <div
                                            className={`${styles.hoverDot} ${styles.hoverDotErr}`}
                                            style={{
                                                left: `${xPercent(hoverIdx)}%`,
                                                top: `${yPercent(hover.errors)}%`,
                                            }}
                                        />
                                    )}
                                </>
                            )}
                        </div>
                    </div>

                    <div className={styles.xAxis}>
                        {xTicks.map(t => (
                            <span
                                key={t.idx}
                                className={styles.xTick}
                                style={{ left: `${xPercent(t.idx)}%` }}
                            >
                                {t.label}
                            </span>
                        ))}
                    </div>

                    <div className={styles.legend}>
                        <span className={styles.legendItem}>
                            <span className={`${styles.swatch} ${styles.swatchArticles}`} />
                            {effectiveSeries === "bytes" ? "Bytes fetched" : "Fetch attempts"}
                        </span>
                        {effectiveSeries === "attempts" && totalErrors > 0 && (
                            <span className={styles.legendItem}>
                                <span className={`${styles.swatch} ${styles.swatchErrors}`} /> Faults
                            </span>
                        )}
                        <span className={styles.legendRight}>
                            {hover && hoverIdx !== null ? (
                                <>
                                    <strong>{formatBucketTime(hover.bucket, window)}</strong>
                                    {hover.bytesFetched > 0 && <> · {formatBytes(hover.bytesFetched)} fetched</>}
                                    <> · {formatNumber(hover.articles)} attempts</>
                                    {hover.errors > 0 && <> · {formatNumber(hover.errors)} faults</>}
                                    {hover.missing > 0 && <> · {formatNumber(hover.missing)} not found</>}
                                    {hover.bytesServed > 0 && <> · {formatBytes(hover.bytesServed)} served</>}
                                </>
                            ) : (
                                <>Peak {formatY(peakValue)} / {bucketLabel} · hover for details</>
                            )}
                        </span>
                    </div>
                </>
            ) : (
                <div className={styles.empty}>
                    No activity in this window yet.
                    <div className={styles.emptySub}>Usenet fetch activity will appear here.</div>
                </div>
            )}
        </div>
    );
}

function Total({ label, value, accent, title }: { label: string, value: string, accent?: "danger", title?: string }) {
    return (
        <div className={`${styles.total} ${accent === "danger" ? styles.totalDanger : ""}`} title={title}>
            <div className={styles.totalLabel}>{label}</div>
            <div className={styles.totalValue}>{value}</div>
        </div>
    );
}

function formatBucketTime(ms: number, window: OverviewWindow): string {
    const d = new Date(ms);
    if (window === "24h") {
        const hh = String(d.getHours()).padStart(2, "0");
        const mm = String(d.getMinutes()).padStart(2, "0");
        return `${hh}:${mm}`;
    }
    if (window === "7d") {
        const day = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"][d.getDay()];
        const hh = String(d.getHours()).padStart(2, "0");
        return `${day} ${hh}:00`;
    }
    const day = String(d.getDate()).padStart(2, "0");
    const mon = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"][d.getMonth()];
    return `${day} ${mon}`;
}
