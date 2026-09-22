import styles from "./health-stats.module.css";
import type { HealthCheckStats } from "~/clients/backend-client.server";

export type HealthStatsProps = {
    stats: HealthCheckStats[];
    attentionCount: number;
    resolvedCount: number;
}

enum HealthResult {
    Healthy = 0,
    Unhealthy = 1,
    Unverified = 2,
}

export function HealthStats({ stats, attentionCount, resolvedCount }: HealthStatsProps) {
    // Calculate totals from HealthCheckStats array
    const totalChecked = stats
        .reduce((sum, stat) => sum + stat.count, 0);
    const healthy = stats
        .filter(stat => stat.result === HealthResult.Healthy)
        .reduce((sum, stat) => sum + stat.count, 0);
    const unverified = stats
        .filter(stat => stat.result === HealthResult.Unverified)
        .reduce((sum, stat) => sum + stat.count, 0);

    const getPercentage = (count: number) => {
        const percentage = totalChecked > 0 ? Math.round((count / totalChecked) * 100) : 0;
        return count > 0 && percentage === 0 ? "<1" : percentage.toString();
    };

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Overview</h3>
                <div className={styles.statusIndicator}>
                    <span className={styles.statusLabel} title="Today in UTC and the previous 29 days">Checks: last 30 days (UTC)</span>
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

                <div className={styles.statCard} title="File checks that could not finish in the last 30 days; not a count of damaged NZBs">
                    <div className={styles.statNumber}>{unverified}</div>
                    <div className={styles.statLabel}>Incomplete checks ({getPercentage(unverified)}%)</div>
                </div>
                <div className={styles.statCard} title="NZBs currently listed under Health issues">
                    <div className={styles.statNumber}>{attentionCount}</div>
                    <div className={styles.statLabel}>Needs attention</div>
                </div>

                <div className={styles.statCard} title="Confirmed replacement outcomes, matching the Repaired / replaced list">
                    <div className={styles.statNumber}>{resolvedCount}</div>
                    <div className={styles.statLabel}>Confirmed replacements</div>
                </div>
            </div>
        </div>
    );
}
