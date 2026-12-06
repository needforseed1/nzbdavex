import { useMemo, useState } from "react";
import styles from "./error-donut.module.css";
import type { ErrorSlice } from "~/clients/backend-client.server";
import { formatNumber, formatPercent } from "../../utils/format";

export type ErrorDonutProps = {
    errors: ErrorSlice[],
}

// Severity-aware muted palette. Missing (430 Not Found) is informational and kept
// visually separate from real provider/transport faults.
const COLORS: Record<string, string> = {
    Missing: "#71717a",  // zinc-500 — info / normal failover trigger
    Other:   "#52525b",  // zinc-600 — unknown
    Timeout: "#ca8a04",  // amber-600 — warning
    Corrupt: "#9333ea",  // purple-600 — distinct
    Network: "#dc2626",  // red-600 — real network issue
    Auth:    "#0284c7",  // sky-600 — blocking / config
};
const LABELS: Record<string, string> = {
    Missing: "Not found (430)",
    Timeout: "Timeout",
    Network: "Network",
    Corrupt: "Corrupt",
    Auth: "Auth",
    Other: "Other",
};
const DEFAULT_COLOR = "#525252";

export function ErrorBreakdown({ errors }: ErrorDonutProps) {
    const [hover, setHover] = useState<string | null>(null);

    const { total, faults, missing, segments } = useMemo(() => {
        const total = errors.reduce((s, e) => s + e.count, 0);
        const missing = errors.find(e => e.status === "Missing")?.count ?? 0;
        const faults = Math.max(0, total - missing);
        const segments = errors.map(e => ({
            ...e,
            label: LABELS[e.status] ?? e.status,
            fraction: total > 0 ? e.count / total : 0,
            color: COLORS[e.status] ?? DEFAULT_COLOR,
        }));
        return { total, faults, missing, segments };
    }, [errors]);

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Non-OK fetch responses</h3>
                <div className={styles.sub}>Last 24h · faults vs 430 Not Found</div>
            </div>

            {total === 0 ? (
                <div className={styles.allClear}>
                    <div className={styles.allClearDot} />
                    <div>
                        <div className={styles.allClearTitle}>All clear</div>
                        <div className={styles.allClearSub}>No fetch faults or misses in the last 24h.</div>
                    </div>
                </div>
            ) : (
                <>
                    <div className={styles.headline}>
                        <span className={`${styles.headlineCount} ${faults > 0 ? styles.headlineDanger : ""}`}>
                            {formatNumber(faults)}
                        </span>
                        <span className={styles.headlineLabel}>
                            {faults === 1 ? "fault" : "faults"}
                        </span>
                        {missing > 0 && (
                            <span className={styles.headlineMuted}>
                                · {formatNumber(missing)} not found
                            </span>
                        )}
                    </div>

                    <div
                        className={styles.stack}
                        onMouseLeave={() => setHover(null)}
                        role="img"
                        aria-label={`${total} non-OK fetch responses broken down by type`}
                    >
                        {segments.map(s => (
                            <div
                                key={s.status}
                                className={`${styles.stackSeg} ${hover && hover !== s.status ? styles.stackSegDim : ""}`}
                                style={{
                                    flex: s.count,
                                    background: s.color,
                                }}
                                onMouseEnter={() => setHover(s.status)}
                                title={`${s.label}: ${formatNumber(s.count)} (${formatPercent(s.fraction * 100, 1)})`}
                            />
                        ))}
                    </div>

                    <ul className={styles.legend}>
                        {segments.map(s => (
                            <li
                                key={s.status}
                                className={`${styles.legendItem} ${hover === s.status ? styles.legendActive : ""}`}
                                onMouseEnter={() => setHover(s.status)}
                                onMouseLeave={() => setHover(null)}
                            >
                                <span className={styles.swatch} style={{ background: s.color }} />
                                <span className={styles.legendLabel}>{s.label}</span>
                                <span className={styles.legendCount}>{formatNumber(s.count)}</span>
                                <span className={styles.legendPct}>{formatPercent(s.fraction * 100, 0)}</span>
                            </li>
                        ))}
                    </ul>
                </>
            )}
        </div>
    );
}

// Backwards-compatible export so the existing import name keeps working.
export { ErrorBreakdown as ErrorDonut };
