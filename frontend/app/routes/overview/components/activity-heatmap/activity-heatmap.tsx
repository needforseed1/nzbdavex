import { useMemo, useState } from "react";
import styles from "./activity-heatmap.module.css";
import type { HeatmapCell, HeatmapMode } from "~/clients/backend-client.server";
import { formatNumber } from "../../utils/format";

export type ActivityHeatmapProps = {
    maxCell: number,
    mode: HeatmapMode,
    windowStartMs: number,
    windowEndMs: number,
    bucketSizeMs: number,
    cells: HeatmapCell[],
    embedded?: boolean,
}

const ONE_HOUR = 3_600_000;
const ONE_DAY = 86_400_000;
const ONE_WEEK = 7 * ONE_DAY;
const DOW_LABELS = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
const MONTH_LABELS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

type GridCell = {
    bucket: number,
    count: number,
    inRange: boolean,
}

type GridRow = {
    label: string,
    title?: string,
    cells: GridCell[],
}

type GridShape = {
    rows: GridRow[],
    cols: number,
    maxInGrid: number,
    columnLabels?: { index: number, label: string }[],
}

const MODE_CLASS: Partial<Record<HeatmapMode, string>> = {
    day: styles.mode_day,
    month: styles.mode_month,
    year: styles.mode_year,
};

export function ActivityHeatmap({ maxCell, mode, windowStartMs, windowEndMs, bucketSizeMs, cells, embedded }: ActivityHeatmapProps) {
    const [hover, setHover] = useState<GridCell | null>(null);

    const grid = useMemo(
        () => buildGrid(mode, windowStartMs, windowEndMs, cells),
        [mode, windowStartMs, windowEndMs, cells],
    );

    const effectiveMax = grid.maxInGrid > 0 ? grid.maxInGrid : maxCell;
    const empty = grid.maxInGrid === 0;

    const peak = useMemo(() => {
        let best: GridCell | null = null;
        for (const row of grid.rows) {
            for (const c of row.cells) {
                if (!c.inRange) continue;
                if (!best || c.count > best.count) best = c;
            }
        }
        return best;
    }, [grid]);

    const subtitle = subtitleFor(mode);
    const emptyMessage = emptyMessageFor(mode);
    const peakLabel = peak && peak.count > 0 ? formatBucket(peak.bucket, bucketSizeMs) : null;

    return (
        <div className={embedded ? styles.embedded : styles.container}>
            {!embedded && (
                <div className={styles.header}>
                    <div>
                        <h3 className={styles.title}>Activity heatmap</h3>
                        <div className={styles.sub}>{subtitle}</div>
                    </div>
                    {peak && peak.count > 0 && peakLabel && (
                        <div className={styles.peak}>
                            <span className={styles.peakLabel}>Peak</span>
                            <span className={styles.peakValue}>{peakLabel}</span>
                            <span className={styles.peakCount}>{formatNumber(peak.count)} attempts</span>
                        </div>
                    )}
                </div>
            )}

            {empty ? (
                <div className={styles.empty}>{emptyMessage}</div>
            ) : (
                <>
                    <div className={`${styles.grid} ${MODE_CLASS[mode] ?? ""}`}>
                        {grid.rows.map((row, r) => (
                            <div key={r} className={styles.row}>
                                <div className={styles.dayLabel} title={row.title}>{row.label}</div>
                                <div
                                    className={styles.cellRow}
                                    style={{ gridTemplateColumns: `repeat(${grid.cols}, minmax(0, 1fr))` }}>
                                    {row.cells.map((cell, c) => {
                                        if (!cell.inRange) {
                                            return <div key={c} className={styles.cellEmpty} />;
                                        }
                                        const intensity = effectiveMax > 0 ? cell.count / effectiveMax : 0;
                                        return (
                                            <div
                                                key={c}
                                                className={styles.cell}
                                                style={{ backgroundColor: cellColor(intensity) }}
                                                onMouseEnter={() => setHover(cell)}
                                                onMouseLeave={() => setHover(h => (h && h.bucket === cell.bucket ? null : h))}
                                            />
                                        );
                                    })}
                                </div>
                            </div>
                        ))}
                        {grid.columnLabels && grid.columnLabels.length > 0 && (
                            <div className={styles.axisRow}>
                                <div className={styles.dayLabel} aria-hidden />
                                <div
                                    className={styles.axisGrid}
                                    style={{ gridTemplateColumns: `repeat(${grid.cols}, minmax(0, 1fr))` }}>
                                    {grid.columnLabels.map((c, i) => (
                                        <span key={i} className={styles.axisTick} style={{ gridColumnStart: c.index + 1 }}>
                                            {c.label}
                                        </span>
                                    ))}
                                </div>
                            </div>
                        )}
                    </div>

                    <div className={styles.footer}>
                        <div className={styles.tooltip}>
                            {hover ? (
                                <>
                                    {formatBucket(hover.bucket, bucketSizeMs)} &mdash;{" "}
                                    {formatNumber(hover.count)} {hover.count === 1 ? "attempt" : "attempts"}
                                </>
                            ) : peak && peak.count > 0 && peakLabel ? (
                                <>Peak {peakLabel} ({formatNumber(peak.count)}) · hover a cell for details</>
                            ) : (
                                <>Hover a cell for details</>
                            )}
                        </div>
                        <div className={styles.scale}>
                            <span>Less</span>
                            <div className={styles.scaleSwatch} style={{ backgroundColor: cellColor(0) }} />
                            <div className={styles.scaleSwatch} style={{ backgroundColor: cellColor(0.25) }} />
                            <div className={styles.scaleSwatch} style={{ backgroundColor: cellColor(0.5) }} />
                            <div className={styles.scaleSwatch} style={{ backgroundColor: cellColor(0.75) }} />
                            <div className={styles.scaleSwatch} style={{ backgroundColor: cellColor(1) }} />
                            <span>More</span>
                        </div>
                    </div>
                </>
            )}
        </div>
    );
}

function buildGrid(
    mode: HeatmapMode,
    windowStartMs: number,
    windowEndMs: number,
    cells: HeatmapCell[],
): GridShape {
    let maxInGrid = 0;

    if (mode === "day") {
        const byBucket = new Map<number, number>();
        for (const c of cells) byBucket.set(c.bucket, c.count);
        const row: GridCell[] = [];
        for (let h = 0; h < 24; h++) {
            const bucket = windowStartMs + h * ONE_HOUR;
            const count = byBucket.get(bucket) ?? 0;
            const inRange = bucket <= windowEndMs;
            if (inRange && count > maxInGrid) maxInGrid = count;
            row.push({ bucket, count, inRange });
        }
        return { rows: [{ label: "Hours", cells: row }], cols: 24, maxInGrid, columnLabels: rollingHourLabels(row) };
    }

    if (mode === "week" || mode === "month") {
        const counts = new Map<string, number>();
        for (const c of cells) {
            const key = `${startOfLocalDay(c.bucket)}:${new Date(c.bucket).getHours()}`;
            counts.set(key, (counts.get(key) ?? 0) + c.count);
        }

        // Always render exactly 7 local days (week) or 30 local days (month) ending today,
        // avoiding an extra 8th/31st partial row caused by UTC-to-local day offset.
        const targetDays = mode === "week" ? 7 : 30;
        const lastDay = startOfLocalDay(windowEndMs);
        const firstDay = addLocalDays(lastDay, -(targetDays - 1));

        const rows: GridRow[] = [];
        for (let d = 0; d < targetDays; d++) {
            const dayStart = addLocalDays(firstDay, d);
            const cellsRow: GridCell[] = [];
            for (let h = 0; h < 24; h++) {
                const instant = localHourInstant(dayStart, h);
                const inRange = instant <= windowEndMs;
                const count = inRange ? (counts.get(`${dayStart}:${h}`) ?? 0) : 0;
                if (inRange && count > maxInGrid) maxInGrid = count;
                cellsRow.push({ bucket: instant, count, inRange });
            }
            rows.push({
                label: rowDateLabel(dayStart, mode),
                title: formatBucket(dayStart, ONE_DAY),
                cells: cellsRow,
            });
        }
        return { rows, cols: 24, maxInGrid, columnLabels: hourAxisLabels() };
    }

    const lastDay = startOfLocalDay(windowEndMs);
    const firstMonday = addLocalDays(startOfLocalWeek(lastDay), -52 * 7);
    const counts = new Map<string, number>();
    for (const c of cells) {
        const day = startOfLocalDay(c.bucket);
        const week = Math.round((startOfLocalWeek(day) - firstMonday) / ONE_WEEK);
        if (week < 0) continue;
        counts.set(`${localDow(day)}:${week}`, (counts.get(`${localDow(day)}:${week}`) ?? 0) + c.count);
    }

    const weekCount = Math.round((startOfLocalWeek(lastDay) - firstMonday) / ONE_WEEK) + 1;
    const rows: GridRow[] = [];
    for (let dow = 0; dow < 7; dow++) {
        const cellsRow: GridCell[] = [];
        for (let w = 0; w < weekCount; w++) {
            const dayStart = addLocalDays(firstMonday, w * 7 + dow);
            const inRange = dayStart <= lastDay;
            const count = inRange ? (counts.get(`${dow}:${w}`) ?? 0) : 0;
            if (inRange && count > maxInGrid) maxInGrid = count;
            cellsRow.push({ bucket: dayStart, count, inRange });
        }
        rows.push({ label: DOW_LABELS[dow], cells: cellsRow });
    }
    return { rows, cols: weekCount, maxInGrid, columnLabels: monthAxisLabels(firstMonday, weekCount) };
}

function startOfLocalDay(ms: number): number {
    const d = new Date(ms);
    d.setHours(0, 0, 0, 0);
    return d.getTime();
}

function addLocalDays(dayStartMs: number, days: number): number {
    const d = new Date(dayStartMs);
    d.setDate(d.getDate() + days);
    d.setHours(0, 0, 0, 0);
    return d.getTime();
}

function localHourInstant(dayStartMs: number, hour: number): number {
    const d = new Date(dayStartMs);
    d.setHours(hour, 0, 0, 0);
    return d.getTime();
}

function startOfLocalWeek(ms: number): number {
    const day = startOfLocalDay(ms);
    return addLocalDays(day, -localDow(day));
}

function localDow(ms: number): number {
    return (new Date(ms).getDay() + 6) % 7;
}

function hourAxisLabels(): { index: number, label: string }[] {
    return [0, 6, 12, 18, 23].map(h => ({ index: h, label: String(h).padStart(2, "0") }));
}

function rollingHourLabels(cells: GridCell[]): { index: number, label: string }[] {
    const labels: { index: number, label: string }[] = [];
    for (let i = 0; i < cells.length; i++) {
        const hour = new Date(cells[i].bucket).getHours();
        if (hour % 6 === 0) labels.push({ index: i, label: String(hour).padStart(2, "0") });
    }
    return labels;
}

function monthAxisLabels(firstMonday: number, weekCount: number): { index: number, label: string }[] {
    const labels: { index: number, label: string }[] = [];
    let lastMonth = -1;
    for (let w = 0; w < weekCount; w++) {
        const m = new Date(addLocalDays(firstMonday, w * 7)).getMonth();
        if (m !== lastMonth) {
            labels.push({ index: w, label: MONTH_LABELS[m] });
            lastMonth = m;
        }
    }
    return labels;
}

function rowDateLabel(dayStartMs: number, mode: HeatmapMode): string {
    const d = new Date(dayStartMs);
    const month = MONTH_LABELS[d.getMonth()];
    const day = d.getDate();
    if (mode === "week") {
        return `${DOW_LABELS[(d.getDay() + 6) % 7]} ${day}`;
    }
    return `${month} ${day}`;
}

function formatBucket(bucketMs: number, bucketSizeMs: number): string {
    const d = new Date(bucketMs);
    const month = MONTH_LABELS[d.getMonth()];
    const day = d.getDate();
    const dow = DOW_LABELS[(d.getDay() + 6) % 7];
    const year = d.getFullYear();
    const yearNow = new Date().getFullYear();
    const yearSuffix = year === yearNow ? "" : ` ${year}`;
    if (bucketSizeMs >= ONE_DAY) {
        return `${dow} ${month} ${day}${yearSuffix}`;
    }
    const hour = String(d.getHours()).padStart(2, "0");
    return `${dow} ${month} ${day}${yearSuffix} ${hour}:00`;
}

function subtitleFor(mode: HeatmapMode): string {
    switch (mode) {
        case "day": return "Fetch attempts per hour, last 24 hours";
        case "week": return "Fetch attempts per hour, last 7 days";
        case "month": return "Fetch attempts per hour, last 30 days";
        case "year": return "Fetch attempts per day, last year";
    }
}

function emptyMessageFor(mode: HeatmapMode): string {
    switch (mode) {
        case "day": return "No activity in the last 24 hours yet.";
        case "week": return "No activity in the last 7 days yet.";
        case "month": return "No activity in the last 30 days yet.";
        case "year": return "No activity in the last year yet.";
    }
}

function cellColor(intensity: number): string {
    if (intensity <= 0) return "rgba(255,255,255,0.04)";
    const eased = Math.pow(Math.min(1, intensity), 0.6);
    const alpha = 0.15 + eased * 0.75;
    return `rgba(52, 211, 153, ${alpha.toFixed(3)})`;
}
