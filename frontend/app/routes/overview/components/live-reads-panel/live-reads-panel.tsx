import { connectWebsocket } from "~/utils/websocket-util";
import { useEffect, useState } from "react";
import { Link } from "react-router";
import styles from "./live-reads-panel.module.css";
import type { ActiveRead, ActiveReadsMessage } from "~/clients/backend-client.server";
import { formatBytes } from "../../utils/format";

const TOPIC_ACTIVE_READS = "ar";
const SUBSCRIPTION = { [TOPIC_ACTIVE_READS]: "state" };

/**
 * Live "right now" panel — reads cards refreshed via the ActiveReads WS topic.
 * Hidden when no reads are active so the page collapses cleanly.
 */
export function LiveReadsPanel() {
    const [reads, setReads] = useState<ActiveRead[]>([]);

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = (event) => {
                try {
                    const parsed = JSON.parse(event.data);
                    if (parsed.Topic !== TOPIC_ACTIVE_READS) return;
                    const payload: ActiveReadsMessage = JSON.parse(parsed.Message);
                    setReads(payload.reads ?? []);
                } catch { /* ignore */ }
            };
            ws.onopen = () => { ws.send(JSON.stringify(SUBSCRIPTION)); };
            ws.onclose = () => setReads([]);
        });
    }, []);

    if (reads.length === 0) return null;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <div className={styles.titleWrap}>
                    <span className={styles.livePulse} />
                    <h3 className={styles.title}>Right now</h3>
                    <Link to="/playback" className={styles.count}>
                        {reads.length} active · view playback →
                    </Link>
                </div>
            </div>
            <div className={styles.grid}>
                {reads.map(r => {
                    const pct = r.fileSize && r.fileSize > 0
                        ? Math.min(100, (r.currentOffset / r.fileSize) * 100)
                        : null;
                    const hasDamage = r.zeroFilledSegments > 0;
                    const hasStall = r.upstreamWaitsInProgress > 0 || r.upstreamStalls > 0;
                    return (
                        <Link key={r.id} to="/playback" className={styles.card}>
                            <div className={styles.cardTop}>
                                <div className={styles.fileName} title={r.path}>
                                    {r.fileName || lastSegment(r.path)}
                                </div>
                                <div className={styles.badges}>
                                    {r.isLikelyPlayback && (
                                        <span className={styles.badgePlayback}>Playback</span>
                                    )}
                                    {hasDamage ? (
                                        <span className={styles.badgeDanger} title={`${r.zeroFilledSegments} zero-filled segments`}>
                                            Damaged
                                        </span>
                                    ) : hasStall ? (
                                        <span className={styles.badgeWarn} title={`${r.upstreamStalls} upstream stall${r.upstreamStalls === 1 ? "" : "s"}`}>
                                            {r.upstreamWaitsInProgress > 0 ? "Waiting" : `${r.upstreamStalls} stall${r.upstreamStalls === 1 ? "" : "s"}`}
                                        </span>
                                    ) : null}
                                </div>
                            </div>
                            <div className={styles.progressWrap}>
                                <div
                                    className={pct !== null ? styles.progressFill : styles.progressIndeterminate}
                                    style={pct !== null ? { width: `${pct.toFixed(1)}%` } : undefined}
                                />
                            </div>
                            <div className={styles.stats}>
                                <span className={styles.bytes}>
                                    {r.fileSize
                                        ? <>at {formatBytes(r.currentOffset)} <span className={styles.bytesTotal}>/ {formatBytes(r.fileSize)}</span></>
                                        : <>at {formatBytes(r.currentOffset)}</>
                                    }
                                </span>
                                <span className={styles.rate}>{formatBytes(r.bytesPerSecond)}/s</span>
                            </div>
                            {r.providers.length > 0 && (
                                <div className={styles.providerStrip}>
                                    {r.providers.slice(0, 6).map((p, i) => {
                                        const label = p.nickname?.trim() || p.host;
                                        return (
                                            <span
                                                key={p.host}
                                                className={`${styles.providerChip} ${i === 0 ? styles.providerChipPrimary : ""}`}
                                                title={`${label} (${p.host}): ${p.segments} segments`}
                                            >
                                                <span className={styles.providerChipHost}>{label}</span>
                                                <span className={styles.providerChipCount}>{p.segments}</span>
                                            </span>
                                        );
                                    })}
                                </div>
                            )}
                        </Link>
                    );
                })}
            </div>
        </div>
    );
}

function lastSegment(path: string): string {
    const idx = path.lastIndexOf("/");
    return idx >= 0 ? path.slice(idx + 1) : path;
}
