import styles from "./health-stats.module.css";
import type { HealthCheckStats } from "~/clients/backend-client.server";

export type HealthStatsProps = {
    stats: HealthCheckStats[];
    resolvedCount?: number | null;
}

enum HealthResult {
    Healthy = 0,
    Unhealthy = 1,
    Unverified = 2,
}

enum RepairAction {
    None = 0,
    Repaired = 1,
    Deleted = 2,
    ActionNeeded = 3,
}

export function HealthStats({ stats, resolvedCount = null }: HealthStatsProps) {
    // Calculate totals from HealthCheckStats array
    const totalChecked = stats
        .reduce((sum, stat) => sum + stat.count, 0);
    const healthy = stats
        .filter(stat => stat.result === HealthResult.Healthy)
        .reduce((sum, stat) => sum + stat.count, 0);
    const unverified = stats
        .filter(stat => stat.result === HealthResult.Unverified)
        .reduce((sum, stat) => sum + stat.count, 0);
    const attention = stats.filter(stat => stat.repairStatus === RepairAction.ActionNeeded)
        .reduce((sum, stat) => sum + stat.count, 0);

    const getPercentage = (count: number) => {
        return totalChecked > 0 ? Math.round((count / totalChecked) * 100) : 0;
    };

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Overview</h3>
                <div className={styles.statusIndicator}>
                    <span className={styles.statusLabel}>Last 30 Days</span>
                </div>
            </div>

            <div className={styles.statsGrid}>
                <div className={styles.statCard}>
                    <div className={styles.statNumber}>{totalChecked}</div>
                    <div className={styles.statLabel}>File checks</div>
                </div>

                <div className={styles.statCard}>
                    <div className={styles.statNumber}>{healthy}</div>
                    <div className={styles.statLabel}>
                        <span className={`${styles.dot} ${styles.dotHealthy}`} />
                        Available ({getPercentage(healthy)}%)
                    </div>
                </div>

                <div className={styles.statCard}>
                    <div className={styles.statNumber}>{unverified}</div>
                    <div className={styles.statLabel}>Incomplete ({getPercentage(unverified)}%)</div>
                </div>
                <div className={styles.statCard}>
                    <div className={styles.statNumber}>{attention}</div>
                    <div className={styles.statLabel}>Needs attention</div>
                </div>

                <div className={styles.statCard} title="NZBs confirmed fixed">
                    {/* Supplied by future fix tracking; legacy searches are not confirmed fixes. */}
                    <div className={styles.statNumber}>{resolvedCount ?? "—"}</div>
                    <div className={styles.statLabel}>Resolved</div>
                </div>
            </div>
        </div>
    );
}
