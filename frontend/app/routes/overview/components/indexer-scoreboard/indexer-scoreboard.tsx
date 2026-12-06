import { useState } from "react";
import styles from "./indexer-scoreboard.module.css";
import type { IndexerApiUsageRow, IndexerRow, OverviewWindow } from "~/clients/backend-client.server";
import { formatBytes, formatNumber, formatPercent } from "../../utils/format";
import { IndexerApiUsage } from "../indexer-api-usage/indexer-api-usage";

export type IndexerScoreboardProps = {
    indexers: IndexerRow[],
    apiUsage: IndexerApiUsageRow[],
    window: OverviewWindow,
}

type IndexerTab = "imports" | "quota";

export function IndexerScoreboard({ indexers, apiUsage, window }: IndexerScoreboardProps) {
    const [tab, setTab] = useState<IndexerTab>(() =>
        indexers.length === 0 && apiUsage.length > 0 ? "quota" : "imports"
    );

    const nearOrOverCount = apiUsage.filter(r =>
        (r.apiHitLimit && r.apiHitLimit > 0 && r.apiHits / r.apiHitLimit >= 0.8) ||
        (r.downloadHitLimit && r.downloadHitLimit > 0 && r.downloadHits / r.downloadHitLimit >= 0.8)
    ).length;

    const windowLabel = window === "all" ? "all retained history" : `last ${window}`;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div>
                    <h3 className={styles.title}>Indexers</h3>
                    <div className={styles.sub}>
                        {tab === "imports"
                            ? `NZB imports per indexer, ${windowLabel}`
                            : "Current API & download hit limits per configured indexer"}
                    </div>
                </div>
                <div className={styles.seg} role="tablist" aria-label="Indexer view">
                    <button
                        type="button"
                        role="tab"
                        aria-selected={tab === "imports"}
                        className={tab === "imports" ? styles.segActive : styles.segBtn}
                        onClick={() => setTab("imports")}>
                        Imports
                    </button>
                    <button
                        type="button"
                        role="tab"
                        aria-selected={tab === "quota"}
                        className={tab === "quota" ? styles.segActive : styles.segBtn}
                        onClick={() => setTab("quota")}>
                        API quota
                        {nearOrOverCount > 0 && (
                            <span className={styles.tabBadge} title={`${nearOrOverCount} indexer(s) at or above 80% quota`}>
                                {nearOrOverCount}
                            </span>
                        )}
                    </button>
                </div>
            </div>

            {tab === "quota" ? (
                <IndexerApiUsage rows={apiUsage} embedded />
            ) : indexers.length === 0 ? (
                <div className={styles.empty}>No imports recorded in this window.</div>
            ) : (
                <div className={styles.tableWrap}>
                    <table className={styles.table}>
                        <thead>
                            <tr>
                                <th>Indexer</th>
                                <th className={styles.numCol}>Imported</th>
                                <th className={styles.numCol}>Failed</th>
                                <th className={styles.numCol}>Success</th>
                                <th className={styles.numCol} title="Nominal NZB library size across completed imports">NZB size</th>
                                <th className={styles.numCol} title="Average queue preparation & verification time">Avg prep</th>
                            </tr>
                        </thead>
                        <tbody>
                            {indexers.map(i => (
                                <tr key={i.name}>
                                    <td className={styles.nameCell}>
                                        <span className={styles.nameInner} title={i.name}>{i.name}</span>
                                    </td>
                                    <td className={styles.numCol}>{formatNumber(i.completed)}</td>
                                    <td className={`${styles.numCol} ${i.failed > 0 ? styles.fail : ""}`}>{formatNumber(i.failed)}</td>
                                    <td className={styles.numCol}>
                                        <div className={styles.successBar}>
                                            <div className={styles.successFill} style={{ width: `${(i.successRate * 100).toFixed(1)}%` }} />
                                            <span className={styles.successText}>{formatPercent(i.successRate * 100, 0)}</span>
                                        </div>
                                    </td>
                                    <td className={styles.numCol}>{formatBytes(i.bytesCompleted)}</td>
                                    <td className={styles.numCol}>{formatSeconds(i.avgSeconds)}</td>
                                </tr>
                            ))}
                        </tbody>
                    </table>
                </div>
            )}
        </div>
    );
}

function formatSeconds(s: number): string {
    if (s < 60) return `${s}s`;
    if (s < 3600) return `${(s / 60).toFixed(1)}m`;
    return `${(s / 3600).toFixed(1)}h`;
}
