import { Link } from "react-router";
import styles from "./system-status.module.css";
import type { OverviewHealthBlock, OverviewQueueBlock, OverviewWindow } from "~/clients/backend-client.server";
import { formatNumber } from "../../utils/format";

export function HealthCard({ health }: { health: OverviewHealthBlock }) {
    const availPct = health.checkedLast30Days > 0
        ? Math.round((health.healthyLast30Days / health.checkedLast30Days) * 100)
        : null;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div>
                    <h3 className={styles.title}>Library health</h3>
                    <div className={styles.sub}>Current issues · checks over last 30 days (UTC)</div>
                </div>
                <Link to="/health" className={styles.link}>View health →</Link>
            </div>

            <div className={styles.grid}>
                <StatCell
                    label="Needs attention"
                    value={formatNumber(health.attentionCount)}
                    sub={health.attentionCount > 0 ? "NZBs with active issues" : "No active health issues"}
                    accent={health.attentionCount > 0 ? "danger" : "good"}
                />
                <StatCell
                    label="Available (30d)"
                    value={availPct !== null ? `${availPct}%` : "—"}
                    sub={health.checkedLast30Days > 0
                        ? `${formatNumber(health.healthyLast30Days)} of ${formatNumber(health.checkedLast30Days)} checks`
                        : "No checks recorded"}
                />
                <StatCell
                    label="Incomplete checks"
                    value={formatNumber(health.unverifiedLast30Days)}
                    sub="last 30 days"
                    accent={health.unverifiedLast30Days > 0 ? "warn" : undefined}
                />
                <StatCell
                    label="Confirmed repairs"
                    value={formatNumber(health.resolvedCount)}
                    sub="replaced NZBs"
                />
            </div>
        </div>
    );
}

export function QueueCard({ queue, window }: { queue: OverviewQueueBlock, window: OverviewWindow }) {
    const windowLabel = window === "all" ? "all history" : `last ${window}`;
    const activeSub = queue.inProgressName
        ? `${queue.inProgressPercent ?? 0}% · ${queue.inProgressName}`
        : queue.queuedCount > 0
            ? "waiting in queue"
            : "queue idle";

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div>
                    <h3 className={styles.title}>Queue &amp; imports</h3>
                    <div className={styles.sub}>Live queue · import results ({windowLabel})</div>
                </div>
                <Link to="/queue" className={styles.link}>View queue →</Link>
            </div>

            <div className={styles.gridThree}>
                <StatCell
                    label="In queue"
                    value={formatNumber(queue.queuedCount)}
                    sub={activeSub}
                    accent={queue.queuedCount > 0 ? "live" : undefined}
                    subTitle={queue.inProgressName ?? undefined}
                />
                <StatCell
                    label="Imported"
                    value={formatNumber(queue.completedInWindow)}
                    sub={windowLabel}
                    accent={queue.completedInWindow > 0 ? "good" : undefined}
                />
                <StatCell
                    label="Failed"
                    value={formatNumber(queue.failedInWindow)}
                    sub={windowLabel}
                    accent={queue.failedInWindow > 0 ? "danger" : undefined}
                />
            </div>
        </div>
    );
}

function StatCell({ label, value, sub, subTitle, accent }: {
    label: string,
    value: string,
    sub?: string,
    subTitle?: string,
    accent?: "good" | "live" | "warn" | "danger",
}) {
    const cls = accent === "danger"
        ? styles.danger
        : accent === "warn"
            ? styles.warn
            : accent === "good" || accent === "live"
                ? styles.good
                : "";
    return (
        <div className={`${styles.cell} ${cls}`}>
            <div className={styles.label}>{label}</div>
            <div className={styles.value}>{value}</div>
            {sub && <div className={styles.cellSub} title={subTitle}>{sub}</div>}
        </div>
    );
}
