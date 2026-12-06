import { Link } from "react-router";
import styles from "./sessions-block.module.css";
import type { OverviewWindow, SessionsStats } from "~/clients/backend-client.server";
import { formatBytes, formatNumber, formatPercent } from "../../utils/format";

export type SessionsBlockProps = {
    sessions: SessionsStats,
    window: OverviewWindow,
    wide?: boolean,
}

export function SessionsBlock({ sessions, window, wide }: SessionsBlockProps) {
    const cacheTotal = sessions.cacheHits + sessions.cacheMisses;
    const cacheHitPct = cacheTotal > 0 ? (sessions.cacheHits / cacheTotal) * 100 : null;
    const hasIssues = sessions.stalledSessions > 0 || sessions.zeroFilledSessions > 0;
    const qualityValue = !hasIssues
        ? "Smooth"
        : sessions.zeroFilledSessions > 0
            ? `${formatNumber(sessions.zeroFilledSessions)} damaged`
            : `${formatNumber(sessions.stalledSessions)} stalled`;
    const qualitySub = sessions.zeroFilledSessions > 0 && sessions.stalledSessions > sessions.zeroFilledSessions
        ? `${formatNumber(sessions.stalledSessions)} total with stalls or errors`
        : hasIssues
            ? `of ${formatNumber(sessions.count)} reads`
            : `0 stalls · 0 damaged`;

    const avgMs = sessions.playbackCount > 0 ? sessions.playbackAvgDurationMs : sessions.avgDurationMs;
    const avgLabel = sessions.playbackCount > 0 ? "Avg playback" : "Avg read";
    const longestMs = sessions.playbackCount > 0 ? sessions.playbackLongestDurationMs : sessions.longestDurationMs;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div>
                    <h3 className={styles.title}>Playback &amp; reads</h3>
                    <div className={styles.sub}>
                        {window === "all" ? "Completed reads, retained up to 90 days" : `Completed reads, last ${window}`}
                    </div>
                </div>
                <Link to="/playback" className={styles.headerLink}>View playback →</Link>
            </div>

            {sessions.count === 0 ? (
                <div className={styles.empty}>No completed read sessions yet.</div>
            ) : (
                <div className={`${styles.grid} ${wide ? styles.gridWide : ""}`}>
                    <Cell
                        label="Playback"
                        value={formatNumber(sessions.playbackCount)}
                        sub={sessions.probeCount > 0 ? `+ ${formatNumber(sessions.probeCount)} mount probes` : "no probes"}
                    />
                    <Cell
                        label="Quality"
                        value={qualityValue}
                        sub={qualitySub}
                        accent={sessions.zeroFilledSessions > 0 ? "danger" : sessions.stalledSessions > 0 ? "warn" : "good"}
                    />
                    <Cell
                        label="Served"
                        value={formatBytes(sessions.totalBytesServed)}
                        sub={sessions.totalBytesFetched > 0 ? `${formatBytes(sessions.totalBytesFetched)} fetched` : undefined}
                    />
                    {cacheHitPct !== null ? (
                        <Cell
                            label="Cache hit rate"
                            value={formatPercent(cacheHitPct, 0)}
                            sub={`${formatNumber(sessions.cacheHits)} / ${formatNumber(cacheTotal)} segments`}
                        />
                    ) : (
                        <Cell
                            label={avgLabel}
                            value={formatDuration(avgMs)}
                            sub={`longest ${formatDuration(longestMs)}`}
                        />
                    )}
                    <Cell
                        label="Biggest read"
                        value={formatBytes(sessions.biggestReadBytes)}
                        sub={cacheHitPct !== null ? `${avgLabel.toLowerCase()} ${formatDuration(avgMs)} · max ${formatDuration(longestMs)}` : undefined}
                        fullWidth={!wide}
                    />
                </div>
            )}
        </div>
    );
}

function Cell({ label, value, sub, accent, fullWidth }: {
    label: string,
    value: string,
    sub?: string,
    accent?: "good" | "warn" | "danger",
    fullWidth?: boolean,
}) {
    const accentCls = accent === "danger"
        ? styles.danger
        : accent === "warn"
            ? styles.warn
            : accent === "good"
                ? styles.good
                : "";
    return (
        <div className={`${styles.cell} ${accentCls} ${fullWidth ? styles.full : ""}`}>
            <div className={styles.label}>{label}</div>
            <div className={styles.value}>{value}</div>
            {sub && <div className={styles.cellSub}>{sub}</div>}
        </div>
    );
}

function formatDuration(ms: number): string {
    if (ms < 1000) return `${ms} ms`;
    const s = ms / 1000;
    if (s < 60) return `${s.toFixed(1)} s`;
    const m = s / 60;
    if (m < 60) return `${m.toFixed(1)} m`;
    return `${(m / 60).toFixed(1)} h`;
}
