import { useEffect, useState } from "react";
import styles from "./provider-scoreboard.module.css";
import type { OverviewWindow, ProviderRow } from "~/clients/backend-client.server";
import { formatBytes, formatNumber, formatPercent } from "../../utils/format";
import { Link } from "react-router";
import { logsLink, PROBLEM_LOG_LEVELS, settingsLink } from "~/utils/deep-links";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";

export type ProviderScoreboardProps = {
    providers: ProviderRow[],
    window: OverviewWindow,
}

const ROLE_LABELS: Partial<Record<NonNullable<ProviderRow["role"]>, string>> = {
    backup: "Backup",
    health: "Health checks",
    disabled: "Disabled",
};

const TOPIC_CONNECTIONS = "cxs";
const CONNECTIONS_SUB = { [TOPIC_CONNECTIONS]: "state" };

export function ProviderScoreboard({ providers, window }: ProviderScoreboardProps) {
    const [connections, setConnections] = useState<Record<string, { live: number, idle: number }>>({});

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage((topic, message) => {
                if (topic !== TOPIC_CONNECTIONS) return;
                const parts = message.split("|");
                if (parts.length < 3) return;
                const id = parts[0];
                const live = Number(parts[1]);
                const idle = Number(parts[2]);
                if (!id || !Number.isFinite(live) || !Number.isFinite(idle)) return;
                setConnections(prev => {
                    const existing = prev[id];
                    if (existing && existing.live === live && existing.idle === idle) return prev;
                    return { ...prev, [id]: { live, idle } };
                });
            });
            ws.onopen = () => { ws.send(JSON.stringify(CONNECTIONS_SUB)); };
        });
    }, []);

    const total = providers.reduce((s, p) => s + p.articles, 0);
    const hasBackups = providers.some(p => p.role === "backup");
    const hasCaps = providers.some(p => typeof p.byteLimit === "number" && p.byteLimit > 0);
    const hasConns = providers.some(p => typeof p.maxConnections === "number" && p.maxConnections > 0);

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
                            {hasConns && <th className={styles.numCol}>Conns</th>}
                            <th className={styles.numCol}>Attempts</th>
                            <th className={styles.numCol}>Fetched</th>
                            <th className={styles.numCol}>Share</th>
                            {hasCaps && <th className={styles.capCol}>Data cap</th>}
                            <th className={`${styles.numCol} ${styles.hint}`} title="The provider answered that it does not have the article. Not a fault: the next provider is tried.">Not found</th>
                            <th className={`${styles.numCol} ${styles.hint}`} title="Timeouts, connection, login and corrupt-data failures.">Faults</th>
                            <th className={`${styles.numCol} ${styles.hint}`} title="Articles this provider delivered after an earlier provider missed or failed.">Rescued</th>
                            <th
                                className={`${styles.numCol} ${styles.hint}`}
                                title={window === "24h"
                                    ? "Average response time across successful (OK) NNTP fetches."
                                    : "Average response time across rolled-up NNTP fetches."}
                            >Avg ms</th>
                        </tr>
                    </thead>
                    <tbody>
                        {providers.map(p => {
                            const share = total > 0 ? (p.articles / total) * 100 : 0;
                            const roleLabel = p.role ? ROLE_LABELS[p.role] : undefined;
                            const hostLabel = p.host?.trim() || p.provider;
                            const displayName = p.nickname?.trim() || hostLabel;
                            const conn = connections[p.provider];
                            const activeConns = conn ? Math.max(0, conn.live - conn.idle) : null;
                            return (
                                <tr key={p.provider}>
                                    <td>
                                        <div className={styles.providerCell} title={hostLabel}>
                                            <span className={`${styles.dot} ${p.overLimit || p.statUntrusted ? styles.dotDanger : ""}`} />
                                            <Link to={settingsLink("usenet")} className={`${styles.providerName} ${styles.cellLink}`}
                                                title={`${hostLabel} — open provider settings`}>
                                                {displayName}
                                            </Link>
                                            {roleLabel && <span className={styles.role}>{roleLabel}</span>}
                                            {p.overLimit && <span className={styles.overLimit}>Cap reached</span>}
                                            {p.statUntrusted && (
                                                <span
                                                    className={styles.overLimit}
                                                    title={p.statLieRate != null && p.statCorrelatedSamples != null
                                                        ? `STAT answered present but BODY returned 430 on ${formatPercent(p.statLieRate * 100, 0)} of ${p.statCorrelatedSamples} correlated articles. Demoted from STAT-only routing until recovery.`
                                                        : "STAT responses frequently disagreed with BODY fetches; demoted from STAT-only routing until recovery."}
                                                >
                                                    STAT untrusted
                                                </span>
                                            )}
                                        </div>
                                    </td>
                                    <td className={styles.sparkCol}>
                                        <Sparkline values={p.spark} />
                                    </td>
                                    {hasConns && (
                                        <td className={`${styles.numCol} ${styles.muted}`} title={conn ? `${activeConns} active · ${conn.idle} idle · ${p.maxConnections} max` : undefined}>
                                            {p.maxConnections
                                                ? (conn ? `${conn.live} / ${p.maxConnections}` : `— / ${p.maxConnections}`)
                                                : "—"}
                                        </td>
                                    )}
                                    <td className={styles.numCol}>{formatNumber(p.articles)}</td>
                                    <td className={styles.numCol}>{formatBytes(p.bytesFetched)}</td>
                                    <td className={styles.numCol}>
                                        <div className={styles.shareBar}>
                                            <div className={styles.shareFill} style={{ width: `${share.toFixed(1)}%` }} />
                                            <span className={styles.shareText}>{formatPercent(share, 0)}</span>
                                        </div>
                                    </td>
                                    {hasCaps && (
                                        <td className={styles.capCol}>
                                            {p.byteLimit && p.byteLimit > 0 ? (
                                                <CapGauge
                                                    used={p.bytesUsed ?? 0}
                                                    limit={p.byteLimit}
                                                    overLimit={Boolean(p.overLimit)}
                                                    daysRemaining={p.daysRemaining}
                                                />
                                            ) : (
                                                <span className={styles.rate}>Unlimited</span>
                                            )}
                                        </td>
                                    )}
                                    <td className={`${styles.numCol} ${styles.muted}`}>
                                        {formatNumber(p.missing)}
                                        {p.missingRate > 0 && <span className={styles.rate}> ({formatPercent(p.missingRate * 100, 1)})</span>}
                                    </td>
                                    <td className={`${styles.numCol} ${p.errorRate > 0.05 ? styles.warn : ""}`}>
                                        {p.errors > 0
                                            ? <Link to={logsLink(hostLabel, { levels: PROBLEM_LOG_LEVELS })} className={styles.cellLink}
                                                title={`Show warnings and errors that mention ${hostLabel}`}>
                                                {formatNumber(p.errors)}
                                            </Link>
                                            : formatNumber(p.errors)}
                                        {p.errorRate > 0 && <span className={styles.rate}> ({formatPercent(p.errorRate * 100, 1)})</span>}
                                    </td>
                                    <td className={styles.numCol}>{formatNumber(p.rescued)}</td>
                                    <td className={styles.numCol}>{p.avgDurationMs > 0 ? p.avgDurationMs.toFixed(0) : "—"}</td>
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

function CapGauge({ used, limit, overLimit, daysRemaining }: {
    used: number,
    limit: number,
    overLimit: boolean,
    daysRemaining?: number | null,
}) {
    const pct = Math.min(100, (used / limit) * 100);
    const near = !overLimit && pct >= 80;
    const fillCls = overLimit ? styles.capFillOver : near ? styles.capFillNear : styles.capFill;
    const eta = typeof daysRemaining === "number" && Number.isFinite(daysRemaining) && daysRemaining > 0
        ? (daysRemaining < 1 ? "<1d left" : daysRemaining < 365 ? `~${Math.round(daysRemaining)}d left` : "365d+ left")
        : null;
    return (
        <div className={styles.capCell} title={`${formatBytes(used)} of ${formatBytes(limit)} used (${formatPercent(pct, 1)})`}>
            <div className={styles.capBar}>
                <div className={fillCls} style={{ width: `${pct.toFixed(1)}%` }} />
            </div>
            <div className={styles.capMeta}>
                <span>{formatBytes(used)} / {formatBytes(limit)}</span>
                {eta && <span className={styles.rate}> · {eta}</span>}
            </div>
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
