import styles from "./provider-scoreboard.module.css";
import type { OverviewWindow, ProviderRow } from "~/clients/backend-client.server";
import { formatBytes, formatNumber, formatPercent } from "../../utils/format";
import { Link } from "react-router";
import { logsLink, PROBLEM_LOG_LEVELS, settingsLink } from "~/utils/deep-links";

export type ProviderScoreboardProps = {
    providers: ProviderRow[],
    window: OverviewWindow,
}

const ROLE_LABELS: Partial<Record<NonNullable<ProviderRow["role"]>, string>> = {
    backup: "Backup",
    health: "Health checks",
    disabled: "Disabled",
};

export function ProviderScoreboard({ providers, window }: ProviderScoreboardProps) {
    const total = providers.reduce((s, p) => s + p.articles, 0);
    const hasBackups = providers.some(p => p.role === "backup");

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Providers</h3>
                <div className={styles.sub}>Per-provider fetch attempts, {window === "all" ? "retained history (up to 365 days)" : `last ${window}`}</div>
            </div>

            {providers.length === 0 ? (
                <div className={styles.empty}>No fetches yet.</div>
            ) : (
                <div className={styles.tableWrap}>
                <table className={styles.table}>
                    <thead>
                        <tr>
                            <th>Provider</th>
                            <th className={styles.sparkCol}>Activity</th>
                            <th className={styles.numCol}>Attempts</th>
                            <th className={styles.numCol}>Fetched</th>
                            <th className={styles.numCol}>Share</th>
                            <th className={`${styles.numCol} ${styles.hint}`} title="The provider answered that it does not have the article. Not a fault: the next provider is tried.">Not found</th>
                            <th className={`${styles.numCol} ${styles.hint}`} title="Timeouts, connection, login and corrupt-data failures.">Errors</th>
                            <th className={`${styles.numCol} ${styles.hint}`} title="Articles this provider delivered after an earlier provider missed or failed.">Rescued</th>
                            <th className={styles.numCol}>Avg ms</th>
                        </tr>
                    </thead>
                    <tbody>
                        {providers.map(p => {
                            const share = total > 0 ? (p.articles / total) * 100 : 0;
                            const roleLabel = p.role ? ROLE_LABELS[p.role] : undefined;
                            return (
                                <tr key={p.provider}>
                                    <td>
                                        <div className={styles.providerCell} title={p.provider}>
                                            <span className={styles.dot} />
                                            <Link to={settingsLink("usenet")} className={`${styles.providerName} ${styles.cellLink}`}
                                                title={`${p.provider} — open provider settings`}>
                                                {p.nickname?.trim() || p.provider}
                                            </Link>
                                            {roleLabel && <span className={styles.role}>{roleLabel}</span>}
                                        </div>
                                    </td>
                                    <td className={styles.sparkCol}>
                                        <Sparkline values={p.spark} />
                                    </td>
                                    <td className={styles.numCol}>{formatNumber(p.articles)}</td>
                                    <td className={styles.numCol}>{formatBytes(p.bytesFetched)}</td>
                                    <td className={styles.numCol}>
                                        <div className={styles.shareBar}>
                                            <div className={styles.shareFill} style={{ width: `${share.toFixed(1)}%` }} />
                                            <span className={styles.shareText}>{formatPercent(share, 0)}</span>
                                        </div>
                                    </td>
                                    <td className={`${styles.numCol} ${styles.muted}`}>
                                        {formatNumber(p.missing)}
                                        {p.missingRate > 0 && <span className={styles.rate}> ({formatPercent(p.missingRate * 100, 1)})</span>}
                                    </td>
                                    <td className={`${styles.numCol} ${p.errorRate > 0.05 ? styles.warn : ""}`}>
                                        {p.errors > 0
                                            ? <Link to={logsLink(p.provider, { levels: PROBLEM_LOG_LEVELS })} className={styles.cellLink}
                                                title="Show warnings and errors that mention this provider">
                                                {formatNumber(p.errors)}
                                            </Link>
                                            : formatNumber(p.errors)}
                                        {p.errorRate > 0 && <span className={styles.rate}> ({formatPercent(p.errorRate * 100, 1)})</span>}
                                    </td>
                                    <td className={styles.numCol}>{formatNumber(p.rescued)}</td>
                                    <td className={styles.numCol}>{p.avgDurationMs.toFixed(0)}</td>
                                </tr>
                            );
                        })}
                    </tbody>
                </table>
                </div>
            )}
            {hasBackups && (
                <p className={styles.note}>
                    Backups are only asked for articles an earlier provider could not supply, and many of those
                    articles are gone everywhere. A high Not found rate on a backup is normal; Rescued shows what it recovered.
                </p>
            )}
        </div>
    );
}

function Sparkline({ values }: { values: number[] }) {
    if (values.length === 0) return <div className={styles.sparkEmpty} />;
    const w = 110;
    const h = 22;
    const max = Math.max(1, ...values);
    const step = values.length > 1 ? w / (values.length - 1) : 0;
    const y = (v: number) => h - (v / max) * (h - 4) - 2;
    const path = values
        .map((v, i) => `${i === 0 ? "M" : "L"}${(i * step).toFixed(1)},${y(v).toFixed(1)}`)
        .join(" ");
    const area = `${path} L${((values.length - 1) * step).toFixed(1)},${h} L0,${h} Z`;
    return (
        <svg viewBox={`0 0 ${w} ${h}`} className={styles.spark} preserveAspectRatio="none">
            <path d={area} className={styles.sparkArea} />
            <path d={path} className={styles.sparkLine} />
        </svg>
    );
}
