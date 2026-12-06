import { useMemo, useState } from "react";
import styles from "./failover-saves.module.css";
import type { FailoverBlock, OverviewWindow } from "~/clients/backend-client.server";
import { formatNumber } from "../../utils/format";

export type FailoverSavesProps = {
    failover: FailoverBlock,
    window: OverviewWindow,
}

export function FailoverSaves({ failover, window }: FailoverSavesProps) {
    const {
        articlesRecovered, previousArticlesRecovered, segmentsCovered,
        readsSaved, readSessions, totalArticles,
        rescuedBy, rescuedFrom, reasons, buckets, bucketSizeMs,
    } = failover;

    const maxSaves = useMemo(() => Math.max(1, ...rescuedBy.map(p => p.saves)), [rescuedBy]);
    const maxMisses = useMemo(() => Math.max(1, ...rescuedFrom.map(p => p.misses)), [rescuedFrom]);

    const bucketTotals = useMemo(
        () => buckets.map(b => ({ bucket: b.bucket, total: b.counts.reduce((s, c) => s + c, 0) })),
        [buckets]
    );
    const peak = useMemo(() => {
        let best: { bucket: number, total: number } | null = null;
        for (const b of bucketTotals) if (!best || b.total > best.total) best = b;
        return best;
    }, [bucketTotals]);

    const reasonTotal = useMemo(() => reasons.reduce((s, r) => s + r.count, 0), [reasons]);
    const momentum = useMemo(
        () => computeMomentum(articlesRecovered, previousArticlesRecovered),
        [articlesRecovered, previousArticlesRecovered]
    );

    const hasData = articlesRecovered > 0 && rescuedBy.length > 0;
    const sinceLabel = window === "all" ? "fetch history up to 365 days; sessions up to 90 days" : `last ${window}`;
    const saveRate = totalArticles > 0 ? articlesRecovered / totalArticles : 0;
    const sessionSaveRate = readSessions > 0 ? readsSaved / readSessions : 0;
    const topHero = rescuedBy[0];
    const topVillain = rescuedFrom[0];
    const hasContrast = Boolean(topHero && topVillain);
    const multiProvider = rescuedBy.length >= 2;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Failover rescues</h3>
                <div className={styles.sub}>Articles recovered by another provider after an earlier provider missed or failed ({sinceLabel})</div>
            </div>

            {hasData ? (
                <>
                    <div className={styles.hero}>
                        <span className={styles.heroNum}>{formatNumber(articlesRecovered)}</span>
                        <div className={styles.heroText}>
                            <div className={styles.heroLabel}>articles rescued via failover</div>
                            <div className={styles.heroSub}>
                                {totalArticles > 0 ? (
                                    <><strong>{formatSmallPercent(saveRate)}</strong> of all fetch attempts</>
                                ) : (
                                    <>recovered cleanly across providers</>
                                )}
                            </div>
                        </div>
                        {momentum && (
                            <div
                                className={`${styles.momentum} ${momentum.neutral ? styles.momentumNeutral : momentum.good ? styles.momentumGood : styles.momentumBad}`}
                                title={`Failover load ${momentum.label} vs the previous ${window}`}>
                                <span className={styles.momentumArrow}>{momentum.arrow}</span>
                                <span className={styles.momentumPct}>{momentum.text}</span>
                                <span className={styles.momentumWhen}>vs prev {window}</span>
                            </div>
                        )}
                    </div>

                    {readsSaved > 0 && readSessions > 0 && (
                        <div className={styles.reads}>
                            <strong>{formatSmallPercent(sessionSaveRate)}</strong> of Usenet read sessions needed failover
                            <span className={styles.readsMuted}>
                                {" "}· {formatNumber(readsSaved)} of {formatNumber(readSessions)} sessions
                            </span>
                        </div>
                    )}

                    {hasContrast && (
                        <div className={styles.cards}>
                            {topHero && (
                                <div className={styles.card}>
                                    <div className={styles.cardKicker}>Most rescues</div>
                                    <div className={styles.cardName} title={topHero.host || topHero.provider}>
                                        {topHero.nickname?.trim() || topHero.host || topHero.provider}
                                    </div>
                                    <div className={`${styles.cardStat} ${styles.cardStatGood}`}>
                                        {formatNumber(topHero.saves)} <span>rescues</span>
                                    </div>
                                </div>
                            )}
                            {topVillain && (
                                <div className={styles.card}>
                                    <div className={styles.cardKicker}>Most misses</div>
                                    <div className={styles.cardName} title={topVillain.host || topVillain.provider}>
                                        {topVillain.nickname?.trim() || topVillain.host || topVillain.provider}
                                    </div>
                                    <div className={`${styles.cardStat} ${styles.cardStatBad}`}>
                                        {formatNumber(topVillain.misses)} <span>misses</span>
                                    </div>
                                </div>
                            )}
                        </div>
                    )}

                    {reasons.length > 0 && (
                        <div className={styles.reasons}>
                            <div className={styles.sectionHead}>Why failover triggered</div>
                            <div className={styles.reasonBar}>
                                {reasons.map(r => {
                                    const meta = reasonMeta(r.status);
                                    const width = reasonTotal > 0 ? (r.count / reasonTotal) * 100 : 0;
                                    return (
                                        <span
                                            key={r.status}
                                            className={`${styles.reasonSeg} ${meta.cls}`}
                                            style={{ width: `${width.toFixed(1)}%` }}
                                            title={`${meta.label}: ${formatNumber(r.count)} (${width.toFixed(0)}%)`}
                                        />
                                    );
                                })}
                            </div>
                            <div className={styles.reasonLegend}>
                                {reasons.map(r => {
                                    const meta = reasonMeta(r.status);
                                    return (
                                        <span key={r.status} className={styles.reasonChip}>
                                            <span className={`${styles.dot} ${meta.cls}`} />
                                            {meta.label} <strong>{formatNumber(r.count)}</strong>
                                        </span>
                                    );
                                })}
                            </div>
                        </div>
                    )}

                    {rescuedFrom.length > 0 && (
                        <>
                            <div className={styles.rankHead}>
                                <span>Needed rescuing</span>
                                <span>misses</span>
                            </div>
                            <div className={styles.bars}>
                                {rescuedFrom.map(p => {
                                    const width = (p.misses / maxMisses) * 100;
                                    const share = segmentsCovered > 0 ? (p.misses / segmentsCovered) * 100 : 0;
                                    const hostLabel = p.host || p.provider;
                                    return (
                                        <div key={p.provider} className={styles.row} title={hostLabel}>
                                            <span className={styles.name}>{p.nickname?.trim() || hostLabel}</span>
                                            <span className={styles.barTrack}>
                                                <span className={`${styles.barFill} ${styles.barFillBad}`} style={{ width: `${width.toFixed(1)}%` }} />
                                            </span>
                                            <span className={styles.count}>{formatNumber(p.misses)}</span>
                                            <span className={styles.share}>{share.toFixed(0)}%</span>
                                        </div>
                                    );
                                })}
                            </div>
                        </>
                    )}

                    {multiProvider ? (
                        <>
                            <div className={styles.rankHead}>
                                <span>Rescued by</span>
                                <span>rescues</span>
                            </div>
                            <div className={styles.bars}>
                                {rescuedBy.map(p => {
                                    const width = (p.saves / maxSaves) * 100;
                                    const share = articlesRecovered > 0 ? (p.saves / articlesRecovered) * 100 : 0;
                                    const hostLabel = p.host || p.provider;
                                    return (
                                        <div key={p.provider} className={styles.row} title={hostLabel}>
                                            <span className={styles.name}>{p.nickname?.trim() || hostLabel}</span>
                                            <span className={styles.barTrack}>
                                                <span className={styles.barFill} style={{ width: `${width.toFixed(1)}%` }} />
                                            </span>
                                            <span className={styles.count}>{formatNumber(p.saves)}</span>
                                            <span className={styles.share}>{share.toFixed(0)}%</span>
                                        </div>
                                    );
                                })}
                            </div>
                        </>
                    ) : (!hasContrast && topHero) ? (
                        <div className={styles.solo}>
                            Every rescue came through <strong>{topHero.nickname?.trim() || topHero.host || topHero.provider}</strong>
                        </div>
                    ) : null}

                    {bucketTotals.length >= 2 && (
                        <SavesTimeline bucketTotals={bucketTotals} bucketSizeMs={bucketSizeMs} />
                    )}

                    {peak && peak.total > 0 && (
                        <div className={styles.footnote}>
                            <span>Peak {formatBucket(peak.bucket, bucketSizeMs)} ({formatNumber(peak.total)} rescues)</span>
                        </div>
                    )}
                </>
            ) : (
                <div className={styles.empty}>
                    No failover rescues in this window.
                    <div className={styles.emptySub}>
                        Every article was served on the first provider attempt. When a provider misses or fails and another covers it, you&rsquo;ll see who missed, who covered, and why here.
                    </div>
                </div>
            )}
        </div>
    );
}

const VB_W = 800;
const VB_H = 110;
const TOP_PAD = 8;
const BOT_PAD = 2;

function SavesTimeline({ bucketTotals, bucketSizeMs }: { bucketTotals: { bucket: number, total: number }[], bucketSizeMs: number }) {
    const [hoverIdx, setHoverIdx] = useState<number | null>(null);

    const maxBucket = useMemo(
        () => bucketTotals.reduce((m, b) => Math.max(m, b.total), 0),
        [bucketTotals]
    );

    const xTicks = useMemo(() => {
        const n = bucketTotals.length;
        if (n === 0) return [];
        const count = Math.min(4, n);
        return Array.from({ length: count }, (_, i) => {
            const idx = count < 2 ? 0 : Math.round((n - 1) * (i / (count - 1)));
            return { idx, label: formatBucket(bucketTotals[idx].bucket, bucketSizeMs) };
        });
    }, [bucketTotals, bucketSizeMs]);

    const onMove = (clientX: number, target: HTMLElement) => {
        const n = bucketTotals.length;
        if (n === 0) return;
        const rect = target.getBoundingClientRect();
        const rel = (clientX - rect.left) / rect.width;
        const idx = Math.floor(rel * n);
        setHoverIdx(Math.max(0, Math.min(n - 1, idx)));
    };

    if (maxBucket === 0) return null;
    const hover = hoverIdx !== null ? bucketTotals[hoverIdx] : null;
    const n = bucketTotals.length;
    const innerH = VB_H - TOP_PAD - BOT_PAD;
    const baseline = VB_H - BOT_PAD;
    const midY = (TOP_PAD + baseline) / 2;
    const slotW = VB_W / n;
    const barW = Math.max(2, slotW * 0.72);
    const xPercent = (idx: number) => ((idx + 0.5) / n) * 100;

    return (
        <div className={styles.trend}>
            <div className={styles.trendHead}>
                <span className={styles.sectionHead}>Rescues over time</span>
                <span className={styles.trendReadout}>
                    {hover ? (
                        <>
                            <strong>{formatBucket(hover.bucket, bucketSizeMs)}</strong>
                            &nbsp;·&nbsp;{formatNumber(hover.total)} {hover.total === 1 ? "rescue" : "rescues"}
                        </>
                    ) : (
                        <>per {bucketUnit(bucketSizeMs)} · hover for detail</>
                    )}
                </span>
            </div>
            <div className={styles.trendPlot}>
                <div className={styles.trendYAxis}>
                    <span>{formatNumber(maxBucket)}</span>
                    <span>{formatNumber(Math.round(maxBucket / 2))}</span>
                    <span>0</span>
                </div>
                <div
                    className={styles.trendArea}
                    onMouseMove={e => onMove(e.clientX, e.currentTarget)}
                    onMouseLeave={() => setHoverIdx(null)}
                    onTouchStart={e => { const t = e.touches[0]; if (t) onMove(t.clientX, e.currentTarget); }}
                    onTouchMove={e => { const t = e.touches[0]; if (t) onMove(t.clientX, e.currentTarget); }}
                >
                    <svg viewBox={`0 0 ${VB_W} ${VB_H}`} preserveAspectRatio="none" className={styles.trendSvg}>
                        <line x1="0" y1={baseline.toFixed(1)} x2={VB_W} y2={baseline.toFixed(1)} className={styles.trendGrid} />
                        <line x1="0" y1={midY.toFixed(1)} x2={VB_W} y2={midY.toFixed(1)} className={styles.trendGrid} />
                        <line x1="0" y1={TOP_PAD.toFixed(1)} x2={VB_W} y2={TOP_PAD.toFixed(1)} className={styles.trendGrid} />
                        {bucketTotals.map((b, i) => {
                            if (b.total <= 0) return null;
                            const h = Math.max(2, (b.total / maxBucket) * innerH);
                            const x = i * slotW + (slotW - barW) / 2;
                            const y = baseline - h;
                            return (
                                <rect
                                    key={b.bucket}
                                    x={x.toFixed(1)}
                                    y={y.toFixed(1)}
                                    width={barW.toFixed(1)}
                                    height={h.toFixed(1)}
                                    rx="1.5"
                                    className={hoverIdx === i ? styles.trendBarActive : styles.trendBar}
                                />
                            );
                        })}
                    </svg>
                    {hover && hoverIdx !== null && (
                        <div className={styles.trendCrosshair} style={{ left: `${xPercent(hoverIdx)}%` }} />
                    )}
                </div>
            </div>
            <div className={styles.trendXAxis}>
                {xTicks.map(t => (
                    <span key={t.idx} className={styles.trendXTick} style={{ left: `${xPercent(t.idx)}%` }}>{t.label}</span>
                ))}
            </div>
        </div>
    );
}

function bucketUnit(ms: number): string {
    if (ms <= 3_600_000) return "hour";
    if (ms >= 7 * 86_400_000) return "week";
    return "day";
}

function formatSmallPercent(fraction: number): string {
    const pct = fraction * 100;
    if (pct <= 0) return "0%";
    if (pct >= 1) return `${pct.toFixed(1)}%`;
    if (pct >= 0.01) return `${pct.toFixed(2)}%`;
    return "<0.01%";
}

type Momentum = { arrow: string, text: string, label: string, good: boolean, neutral?: boolean };

function computeMomentum(current: number, previous: number | null): Momentum | null {
    if (previous === null) return null;
    if (previous === 0 && current === 0) return null;
    if (previous === 0) return { arrow: "↑", text: "new", label: "up from none", good: false, neutral: true };
    const delta = ((current - previous) / previous) * 100;
    if (Math.abs(delta) < 3) return { arrow: "→", text: "flat", label: "holding flat", good: true };
    const up = delta > 0;
    const pct = `${Math.abs(delta).toFixed(0)}%`;
    return { arrow: up ? "↑" : "↓", text: pct, label: `${up ? "up" : "down"} ${pct}`, good: !up };
}

function reasonMeta(status: string): { label: string, cls: string } {
    switch (status) {
        case "Missing": return { label: "not found", cls: styles.rMissing };
        case "Timeout": return { label: "timed out", cls: styles.rTimeout };
        case "Auth": return { label: "auth", cls: styles.rAuth };
        case "Network": return { label: "network", cls: styles.rNetwork };
        case "Corrupt": return { label: "corrupt", cls: styles.rCorrupt };
        default: return { label: status.toLowerCase(), cls: styles.rOther };
    }
}

const DAYS = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

function formatBucket(ms: number, bucketSizeMs: number): string {
    const d = new Date(ms);
    const day = DAYS[d.getDay()];
    const dd = String(d.getDate()).padStart(2, "0");
    const mon = MONTHS[d.getMonth()];
    if (bucketSizeMs <= 3_600_000) {
        const hh = String(d.getHours()).padStart(2, "0");
        return `${day} ${hh}:00`;
    }
    if (bucketSizeMs >= 7 * 86_400_000) {
        return `week of ${dd} ${mon}`;
    }
    return `${day} ${dd} ${mon}`;
}
