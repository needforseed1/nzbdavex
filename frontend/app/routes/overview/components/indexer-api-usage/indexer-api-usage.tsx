import { useEffect, useState } from "react";
import styles from "./indexer-api-usage.module.css";
import type { IndexerApiUsageRow } from "~/clients/backend-client.server";
import { formatNumber } from "../../utils/format";

export type IndexerApiUsageProps = {
    rows: IndexerApiUsageRow[],
    embedded?: boolean,
};

export function IndexerApiUsage({ rows, embedded }: IndexerApiUsageProps) {
    const [now, setNow] = useState(() => Date.now());
    useEffect(() => {
        const id = setInterval(() => setNow(Date.now()), 60_000);
        return () => clearInterval(id);
    }, []);

    return (
        <div className={embedded ? styles.embedded : styles.container}>
            {!embedded && (
                <div className={styles.header}>
                    <h3 className={styles.title}>Indexer API usage</h3>
                    <div className={styles.sub}>Hits in the current reset window per indexer</div>
                </div>
            )}

            {rows.length === 0 ? (
                <div className={styles.empty}>No enabled indexers configured.</div>
            ) : (
                <div className={styles.tableWrap}>
                    <table className={styles.table}>
                        <thead>
                            <tr>
                                <th>Indexer</th>
                                <th className={styles.barCol}>API hits</th>
                                <th className={styles.barCol}>Downloads</th>
                                <th className={styles.resetCol}>Window / reset</th>
                            </tr>
                        </thead>
                        <tbody>
                            {rows.map(r => {
                                const reset = formatReset(r.resetAtMs, r.resetHourUtc, r.isRolling, now);
                                return (
                                    <tr key={r.id || r.name}>
                                        <td className={styles.nameCell}>
                                            <span className={styles.nameInner} title={r.name}>{r.name}</span>
                                        </td>
                                        <td className={styles.barCol}>
                                            <UsageBar used={r.apiHits} limit={r.apiHitLimit} />
                                        </td>
                                        <td className={styles.barCol}>
                                            <UsageBar used={r.downloadHits} limit={r.downloadHitLimit} />
                                        </td>
                                        <td className={styles.resetCol} title={reset.title}>
                                            {reset.label}
                                        </td>
                                    </tr>
                                );
                            })}
                        </tbody>
                    </table>
                </div>
            )}
        </div>
    );
}

function UsageBar({ used, limit }: { used: number, limit: number | null | undefined }) {
    if (!limit || limit <= 0) {
        return (
            <div className={styles.usageRow}>
                <div className={styles.usageBar} title="No limit configured">
                    <div className={styles.usageFillInfinite} />
                </div>
                <span className={styles.usageText}>
                    {formatNumber(used)}<span className={styles.usageMuted}> · unlimited</span>
                </span>
            </div>
        );
    }
    const pct = Math.min(100, (used / limit) * 100);
    const near = pct >= 80 && pct < 100;
    const over = pct >= 100;
    const fillClass = over ? styles.usageFillOver : near ? styles.usageFillNear : styles.usageFill;
    return (
        <div className={styles.usageRow}>
            <div className={styles.usageBar}>
                <div className={fillClass} style={{ width: `${pct}%` }} />
            </div>
            <span className={styles.usageText}>
                {formatNumber(used)}<span className={styles.usageMuted}> / {formatNumber(limit)}</span>
            </span>
        </div>
    );
}

function formatReset(
    resetAtMs: number | null | undefined,
    resetHourUtc: number | null | undefined,
    isRolling: boolean,
    nowMs: number,
): { label: string, title?: string } {
    if (isRolling || typeof resetHourUtc !== "number") {
        if (typeof resetAtMs === "number" && resetAtMs > nowMs) {
            const countdown = formatCountdown(resetAtMs - nowMs);
            return {
                label: `Rolling 24h`,
                title: `Hits expire individually 24h after use (oldest expires in ${countdown})`,
            };
        }
        return {
            label: "Rolling 24h",
            title: "Hits expire individually 24h after use",
        };
    }

    if (typeof resetAtMs !== "number" || resetAtMs <= nowMs) {
        return { label: `now (${pad2(resetHourUtc)}:00 UTC)` };
    }
    return {
        label: `in ${formatCountdown(resetAtMs - nowMs)} (${pad2(resetHourUtc)}:00 UTC)`,
    };
}

function formatCountdown(remainingMs: number): string {
    const totalMinutes = Math.floor(remainingMs / 60_000);
    const days = Math.floor(totalMinutes / (24 * 60));
    const hours = Math.floor((totalMinutes % (24 * 60)) / 60);
    const mins = totalMinutes % 60;
    if (days > 0) return `${days}d ${hours}h`;
    if (hours > 0) return `${hours}h ${mins}m`;
    return `${Math.max(1, mins)}m`;
}

function pad2(n: number): string {
    return n < 10 ? `0${n}` : `${n}`;
}
