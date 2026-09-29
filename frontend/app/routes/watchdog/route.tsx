import { redirect } from "react-router";
import type { Route } from "./+types/route";
import { useCallback, useEffect, useMemo, useState } from "react";
import styles from "./route.module.css";
import {
    backendClient,
    type WatchdogEntry,
    type WatchdogHealthStats,
    type WatchdogOutcome,
    type WatchdogPrepStats,
    type WatchdogRetryMatch,
} from "~/clients/backend-client.server";
import {
    ProviderSummary,
    type ProviderSummaryItem,
} from "~/components/provider-summary/provider-summary";
import {
    deriveFailurePhase,
    formatPrepFailures,
    selectFailedDetailsAttempt,
} from "./watchdog-failure";
import { selectHealthSummaryTiming, selectTotalSummaryTiming } from "./watchdog-timing";
import { matchesWatchdogSearch } from "./watchdog-search";
import { missingHealthStatsMessage } from "./watchdog-health-copy";
import { RelatedLinks } from "~/components/related-links/related-links";
import { historyItemLink, logsLink } from "~/utils/deep-links";

const POLL_INTERVAL_MS = 3000;

export async function loader() {
    const [config, entries] = await Promise.all([
        backendClient.getConfig(["play.watchdog-enabled"]),
        backendClient.getWatchdogEntries(200),
    ]);
    const enabledRaw = config.find(x => x.configName === "play.watchdog-enabled")?.configValue ?? "true";
    const isEnabled = enabledRaw.toLowerCase() === "true";
    if (!isEnabled) {
        return redirect("/queue");
    }
    return { entries };
}

type FilterKey = "all" | "live" | "resolved" | "failed" | "excluded";

export default function Watchdog({ loaderData }: Route.ComponentProps) {
    const [attempts, setAttempts] = useState<WatchdogEntry[]>(loaderData.entries);
    const [autoRefresh, setAutoRefresh] = useState(true);
    const [filter, setFilter] = useState<FilterKey>("all");
    const [search, setSearch] = useState("");
    const [refreshing, setRefreshing] = useState(false);
    const [clearing, setClearing] = useState(false);
    const [error, setError] = useState<string | null>(null);

    const refresh = useCallback(async (silent: boolean = false) => {
        if (!silent) setRefreshing(true);
        try {
            const r = await fetch("/settings/watchdog-attempts?limit=200");
            if (!r.ok) throw new Error(`HTTP ${r.status}`);
            const data = await r.json();
            const next: WatchdogEntry[] = data.entries ?? [];
            setAttempts(prev => attemptsEqual(prev, next) ? prev : next);
            setError(null);
        } catch (e: any) {
            setError(e?.message ?? String(e));
        } finally {
            if (!silent) setRefreshing(false);
        }
    }, []);

    const clearAll = useCallback(async () => {
        if (!window.confirm("Permanently delete all watchdog entries? This can't be undone.")) return;
        setClearing(true);
        try {
            const r = await fetch("/settings/watchdog-attempts", { method: "POST" });
            if (!r.ok) throw new Error(`HTTP ${r.status}`);
            setAttempts([]);
            setError(null);
        } catch (e: any) {
            setError(e?.message ?? String(e));
        } finally {
            setClearing(false);
        }
    }, []);

    useEffect(() => {
        if (!autoRefresh) return;
        let cancelled = false;
        let timer: ReturnType<typeof setTimeout> | null = null;
        const loop = async () => {
            if (cancelled) return;
            await refresh(true);
            if (cancelled) return;
            timer = setTimeout(loop, POLL_INTERVAL_MS);
        };
        timer = setTimeout(loop, POLL_INTERVAL_MS);
        return () => {
            cancelled = true;
            if (timer) clearTimeout(timer);
        };
    }, [autoRefresh, refresh]);

    const groups = useMemo(() => groupByClick(attempts), [attempts]);
    const filteredGroups = useMemo(
        () => groups.filter(g => matchesFilter(g, filter) && matchesWatchdogSearch(g.attempts, search)),
        [groups, filter, search]);
    const stats = useMemo(() => computeStats(groups), [groups]);

    return (
        <div className={styles.page}>
            <div className={styles.section}>
                <div className={styles.sectionHeader}>
                    <div>
                        <h2 className={styles.title}>Watchdog</h2>
                        <div className={styles.subtitle}>
                            Live playback resolution log. Persisted across restarts.
                        </div>
                    </div>
                    <div className={styles.controls}>
                        <button
                            type="button"
                            className={`${styles.toolbarBtn} ${styles.liveBtn} ${autoRefresh ? styles.liveBtnOn : ""}`}
                            onClick={() => setAutoRefresh(v => !v)}
                            title={autoRefresh ? "Auto-refresh on. Click to pause." : "Auto-refresh paused. Click to resume."}>
                            <span className={`${styles.liveDot} ${autoRefresh ? styles.liveDotOn : ""}`} />
                            {autoRefresh ? (refreshing ? "Refreshing…" : "Live") : "Paused"}
                        </button>
                        <button
                            type="button"
                            className={styles.toolbarBtn}
                            onClick={() => refresh()}
                            disabled={refreshing || clearing}
                            title="Refresh now.">
                            <svg
                                className={`${styles.toolbarIcon} ${refreshing ? styles.spinning : ""}`}
                                viewBox="0 0 16 16"
                                fill="currentColor"
                                aria-hidden="true">
                                <path d="M8 3a5 5 0 1 0 4.546 2.914.5.5 0 0 1 .908-.417A6 6 0 1 1 8 2v1z" />
                                <path d="M8 4.466V.534a.25.25 0 0 1 .41-.192l2.36 1.966c.12.1.12.284 0 .384L8.41 4.658A.25.25 0 0 1 8 4.466z" />
                            </svg>
                            Refresh
                        </button>
                        <button
                            type="button"
                            className={`${styles.toolbarBtn} ${styles.toolbarBtnDanger}`}
                            onClick={clearAll}
                            disabled={groups.length === 0 || clearing}
                            title="Permanently delete all watchdog entries.">
                            <svg
                                className={styles.toolbarIcon}
                                viewBox="0 0 16 16"
                                fill="currentColor"
                                aria-hidden="true">
                                <path d="M5.5 5.5A.5.5 0 0 1 6 6v6a.5.5 0 0 1-1 0V6a.5.5 0 0 1 .5-.5zm2.5 0a.5.5 0 0 1 .5.5v6a.5.5 0 0 1-1 0V6a.5.5 0 0 1 .5-.5zm3 .5a.5.5 0 0 0-1 0v6a.5.5 0 0 0 1 0V6z" />
                                <path fillRule="evenodd" d="M14.5 3a1 1 0 0 1-1 1H13v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V4h-.5a1 1 0 0 1-1-1V2a1 1 0 0 1 1-1H6a1 1 0 0 1 1-1h2a1 1 0 0 1 1 1h3.5a1 1 0 0 1 1 1v1zM4.118 4 4 4.059V13a1 1 0 0 0 1 1h6a1 1 0 0 0 1-1V4.059L11.882 4H4.118zM2.5 3v-1h11v1h-11z" />
                            </svg>
                            {clearing ? "Clearing…" : "Clear log"}
                        </button>
                    </div>
                </div>

                <div className={styles.filterBar}>
                    <label className={styles.searchBox}>
                        <span className={styles.srOnly}>Search Watchdog events</span>
                        <input
                            type="search"
                            value={search}
                            onChange={event => setSearch(event.target.value)}
                            placeholder="Search title, indexer, or failure…"
                            aria-label="Search Watchdog events"
                        />
                    </label>
                    <FilterChip active={filter === "all"} onClick={() => setFilter("all")} count={groups.length}>All</FilterChip>
                    <FilterChip active={filter === "live"} onClick={() => setFilter("live")} count={stats.inFlight}>Live</FilterChip>
                    <FilterChip active={filter === "resolved"} onClick={() => setFilter("resolved")} count={stats.resolved}>Resolved</FilterChip>
                    <FilterChip active={filter === "failed"} onClick={() => setFilter("failed")} count={stats.failed}>Failed</FilterChip>
                    <FilterChip active={filter === "excluded"} onClick={() => setFilter("excluded")} count={stats.excluded}>Excluded</FilterChip>
                </div>

                {error && <div className={styles.errorBox}>Could not load: {error}</div>}
            </div>

            {filteredGroups.length === 0 ? (
                <div className={styles.emptyState}>
                    {groups.length === 0
                        ? "No watchdog entries recorded yet. Click Play in your client to see live activity here."
                        : "No clicks match this filter and search."}
                </div>
            ) : (
                <div className={styles.clickList}>
                    {filteredGroups.map(g => <ClickCard key={g.clickId} group={g} onRefresh={() => refresh(true)} />)}
                </div>
            )}
        </div>
    );
}

function ClickCard({ group, onRefresh }: { group: ClickGroup, onRefresh: () => Promise<void> }) {
    const [detailsOpen, setDetailsOpen] = useState(false);
    const status: "win" | "loss" | "inflight" =
        group.hasWinner ? "win" : group.allResolved ? "loss" : "inflight";
    const winner = group.attempts.find(a => a.isWinner);
    const failedAttempt = !winner && group.allResolved ? selectFailedDetailsAttempt(group.attempts) : undefined;
    const detailsAttempt = winner ?? failedAttempt;
    const showingFailure = detailsAttempt != null && !detailsAttempt.isWinner;
    const healthSummary = detailsAttempt == null
        ? null
        : selectHealthSummaryTiming(
            detailsAttempt.healthDurationMs,
            detailsAttempt.healthWaitDurationMs,
            detailsAttempt.prepStats?.healthQualificationMs);
    const totalSummaryDurationMs = selectTotalSummaryTiming(
        detailsAttempt?.durationMs,
        detailsAttempt?.prepDurationMs,
        detailsAttempt?.healthDurationMs,
        detailsAttempt?.healthWaitDurationMs);
    const failurePhase = showingFailure
        ? deriveFailurePhase(detailsAttempt?.prepStats)
        : null;
    // Direct queue adds carry no indexer (recorded as a literal em dash), so the
    // "via <indexer>" clause and the Indexer column are pure noise for them.
    const detailsIndexer = knownIndexer(detailsAttempt?.indexerName);
    // A single-attempt group has nothing to compare, so the attempt table only
    // repeats the header title plus facts the summary line already carries.
    const collapsed = detailsAttempt != null && group.attempts.length === 1;
    const showReasonColumn = group.attempts.some(a => a.failReason);
    const showIndexerColumn = group.attempts.some(a => knownIndexer(a.indexerName));
    const displaySize = detailsAttempt?.size || group.attempts.find(a => a.size > 0)?.size || 0;
    // Only a saved-NZB retry records the queue item, which keeps its id in history.
    const retryItemId = group.attempts.find(a => a.retryQueueItemId)?.retryQueueItemId;
    const logSearch = detailsAttempt?.candidateTitle?.trim() || group.requestedTitle;

    return (
        <div className={styles.clickCard}>
            <div className={styles.clickHeader}>
                <div className={styles.clickHeaderMain}>
                    <StatusPill status={status} />
                    <div className={styles.clickTitle} title={group.requestedTitle}>{group.requestedTitle}</div>
                </div>
                <div className={styles.clickHeaderMeta}>
                    {/* Size describes the release, so it belongs with the other
                        release facts rather than among the run timings. */}
                    {displaySize > 0 && <span className={styles.metaBadge}>{formatBytes(displaySize)}</span>}
                    <span className={styles.metaBadge}>{group.contentType}</span>
                    <span className={styles.metaBadge}>{group.attempts.length} attempt{group.attempts.length === 1 ? "" : "s"}</span>
                    <span className={styles.timestamp} title={new Date(group.firstAt * 1000).toLocaleString()}>
                        {formatAge(group.firstAt)}
                    </span>
                </div>
            </div>

            {detailsAttempt && (
                <>
                <button
                    type="button"
                    className={`${styles.winnerLine} ${detailsOpen ? styles.winnerLineOpen : ""}`}
                    onClick={() => setDetailsOpen(open => !open)}
                    aria-expanded={detailsOpen}
                    aria-controls={`watchdog-stats-${group.clickId}`}
                    aria-label={detailsOpen ? "Hide run statistics" : "Show run statistics"}
                    title={detailsOpen ? "Hide run statistics" : "Show run statistics"}>
                    {/* The header pill already states resolved/failed. */}
                    {detailsIndexer &&
                        <span className={styles.winnerVia}>via <span className={styles.winnerIndexer}>{detailsIndexer}</span></span>
                    }
                    <span className={styles.timingBoxes}>
                        {detailsAttempt.prepDurationMs != null &&
                            <TimingBox label="Prep" value={formatDuration(detailsAttempt.prepDurationMs)} />
                        }
                        {healthSummary &&
                            <TimingBox
                                label={healthSummary.label}
                                value={formatDuration(healthSummary.durationMs)}
                            />
                        }
                        {totalSummaryDurationMs != null &&
                            <TimingBox label="Total" value={formatDuration(totalSummaryDurationMs)} />
                        }
                    </span>
                    <span className={styles.detailsHint} aria-hidden="true">
                        <span className={styles.detailsHintLabel}>Stats</span>
                        <span className={styles.detailsToggle}>
                            <svg className={`${styles.detailsChevron} ${detailsOpen ? styles.detailsChevronOpen : ""}`} viewBox="0 0 16 16" aria-hidden="true">
                                <path d="m4 6 4 4 4-4" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />
                            </svg>
                        </span>
                    </span>
                </button>
                {showingFailure && (
                    <section className={styles.failureReasonBox}>
                        <div className={styles.failureReasonHeader}>
                            <span>Failure</span>
                            {failurePhase && <span>{failurePhase}</span>}
                        </div>
                        <div className={styles.failureReasonLine}>
                            {detailsAttempt.failReason &&
                                <span className={styles.failureReasonRaw}>{detailsAttempt.failReason}</span>
                            }
                            <WatchdogRetryAction attempt={detailsAttempt} onRefresh={onRefresh} />
                        </div>
                    </section>
                )}
                {detailsOpen && (
                    <RunStats
                        id={`watchdog-stats-${group.clickId}`}
                        prepStats={detailsAttempt.prepStats}
                        healthStats={detailsAttempt.healthStats}
                        healthDurationMs={detailsAttempt.healthDurationMs}
                        healthWaitDurationMs={detailsAttempt.healthWaitDurationMs}
                        failed={showingFailure}
                        providerHost={detailsAttempt.providerHost}
                        providerNickname={detailsAttempt.providerNickname}
                    />
                )}
                </>
            )}

            <RelatedLinks className={styles.relatedLinks} links={[
                { label: "History", to: historyItemLink(retryItemId), title: "The queued retry of this play" },
                { label: "Logs", to: logsLink(logSearch), title: "Log entries that mention this release" },
            ]} />

            {!collapsed && (
            <div className={styles.attemptTableWrap}>
                <table className={styles.attemptTable}>
                    <thead>
                        <tr>
                            <th className={styles.colRank}>#</th>
                            <th className={styles.colCandidate}>Candidate</th>
                            {showIndexerColumn && <th className={styles.colIndexer}>Indexer</th>}
                            <th className={styles.colProvider}>Provider</th>
                            <th className={styles.colSize}>Size</th>
                            <th className={styles.colOutcome}>Outcome</th>
                            {showReasonColumn && <th className={styles.colReason}>Reason</th>}
                            <th className={styles.colDuration}>Took</th>
                        </tr>
                    </thead>
                    <tbody>
                        {group.attempts.map((a, i) => (
                            <tr key={i} className={a.isWinner ? styles.winnerRow : undefined}>
                                <td className={styles.colRank}>{a.rankIndex + 1}</td>
                                <td className={styles.colCandidate} title={a.candidateTitle}>
                                    {candidateCellText(a.candidateTitle, group.requestedTitle)}
                                </td>
                                {showIndexerColumn &&
                                    <td className={styles.colIndexer}>{knownIndexer(a.indexerName) ?? "—"}</td>
                                }
                                <td className={styles.colProvider}>
                                    <WatchdogProviderSummary
                                        providerHost={a.providerHost}
                                        providerNickname={a.providerNickname}
                                        inlineShares={false}
                                    />
                                </td>
                                <td className={styles.colSize}>{formatBytes(a.size)}</td>
                                <td className={styles.colOutcome}>
                                    <OutcomeBadge outcome={a.outcome} />
                                </td>
                                {showReasonColumn &&
                                    <td className={styles.colReason} title={a.failReason ?? undefined}>{a.failReason ?? "—"}</td>
                                }
                                <td className={styles.colDuration}>{formatDuration(a.durationMs)}</td>
                            </tr>
                        ))}
                    </tbody>
                </table>

                <div className={styles.attemptCards}>
                    {group.attempts.map((a, i) => (
                        <div key={i} className={`${styles.attemptCard} ${a.isWinner ? styles.attemptCardWinner : ""}`}>
                            <div className={styles.attemptCardTop}>
                                <span className={styles.attemptRank}>#{a.rankIndex + 1}</span>
                                <span className={styles.attemptIndexer} title={a.indexerName}>
                                    {knownIndexer(a.indexerName) ?? "—"}
                                </span>
                                <OutcomeBadge outcome={a.outcome} />
                            </div>
                            <div className={styles.attemptCardTitle} title={a.candidateTitle}>
                                {candidateCellText(a.candidateTitle, group.requestedTitle)}
                            </div>
                            <div className={styles.attemptCardMeta}>
                                <span className={styles.attemptCardProvider}>
                                    <WatchdogProviderSummary
                                        providerHost={a.providerHost}
                                        providerNickname={a.providerNickname}
                                        inlineShares={false}
                                    />
                                </span>
                                <span className={styles.attemptCardMetaDot}>·</span>
                                <span>{formatBytes(a.size)}</span>
                                <span className={styles.attemptCardMetaDot}>·</span>
                                <span>{formatDuration(a.durationMs)}</span>
                            </div>
                            {a.failReason && <div className={styles.attemptCardReason}>{a.failReason}</div>}
                        </div>
                    ))}
                </div>
            </div>
            )}
        </div>
    );
}

function WatchdogRetryAction({ attempt, onRefresh }: {
    attempt: WatchdogEntry,
    onRefresh: () => Promise<void>,
}) {
    const [matches, setMatches] = useState<WatchdogRetryMatch[] | null>(null);
    const [selected, setSelected] = useState<string>("");
    const [state, setState] = useState<"idle" | "resolving" | "retrying" | "success" | "error">("idle");
    const [message, setMessage] = useState<string | null>(null);

    const enqueueRetry = async (match: WatchdogRetryMatch) => {
        setState("retrying");
        setMessage(null);
        try {
            const form = new FormData();
            form.append("intent", "retry");
            form.append("eventId", String(attempt.id));
            form.append("blobId", match.blobId);
            const response = await fetch("/settings/watchdog-attempts", { method: "POST", body: form });
            const data = await response.json().catch(() => ({}));
            if (!response.ok) throw new Error(data?.error ?? `Retry failed (${response.status})`);
            setState("success");
            setMessage(data.retry?.existing ? "Retry was already queued." : "Saved NZB added to Queue.");
            await onRefresh();
        } catch (error: any) {
            setState("error");
            setMessage(error?.message ?? String(error));
        }
    };

    const resolve = async () => {
        setState("resolving");
        setMessage(null);
        try {
            const form = new FormData();
            form.append("intent", "resolve-retry");
            form.append("eventId", String(attempt.id));
            const response = await fetch("/settings/watchdog-attempts", { method: "POST", body: form });
            const data = await response.json().catch(() => ({}));
            if (!response.ok) throw new Error(data?.error ?? `Could not check saved NZBs (${response.status})`);
            const next: WatchdogRetryMatch[] = data.matches ?? [];
            if (next.length === 1 && next[0].confidence === "exact") {
                await enqueueRetry(next[0]);
                return;
            }
            setMatches(next);
            if (next.length === 1) setSelected(next[0].blobId);
            setState("idle");
        } catch (error: any) {
            setState("error");
            setMessage(error?.message ?? String(error));
        }
    };

    const retrySelected = async () => {
        const match = matches?.find(item => item.blobId === selected);
        if (match) await enqueueRetry(match);
    };

    if (attempt.retryQueueItemId) {
        return <div className={styles.retryStatus} role="status">Retry queued · {attempt.retryQueueItemId}</div>;
    }

    return (
        <div className={styles.retryPanel} aria-label={`Retry ${attempt.candidateTitle}`}>
            {matches == null && (
                <button type="button" className={styles.retryButton} onClick={resolve} disabled={state === "resolving"}>
                    {state === "resolving" ? "Checking…" : "Retry"}
                </button>
            )}
            {matches?.length === 0 && (
                <div className={styles.retryUnavailable}>Unavailable — never saved or already cleaned up.</div>
            )}
            {matches && matches.length > 0 && (
                <div className={styles.retryChoices}>
                    {matches.map(match => (
                        <label key={match.blobId} className={styles.retryChoice}>
                            <input
                                type="radio"
                                name={`retry-${attempt.id}`}
                                value={match.blobId}
                                checked={selected === match.blobId}
                                onChange={() => setSelected(match.blobId)}
                            />
                            <span>
                                <strong>{match.title}</strong>
                                <small>{match.sourceStatus} · {match.indexer || "unknown indexer"} · {formatAge(match.createdAtUnix)} · {match.confidence}</small>
                            </span>
                        </label>
                    ))}
                    <div className={styles.retryActions}>
                        <button type="button" className={styles.retryButton} onClick={retrySelected}
                            disabled={!selected || state === "retrying"}>
                            {state === "retrying" ? "Adding…" : "Confirm retry"}
                        </button>
                        <button type="button" className={styles.retryCancel} onClick={() => { setMatches(null); setSelected(""); setMessage(null); }}>
                            Cancel
                        </button>
                    </div>
                </div>
            )}
            {message && <div className={state === "error" ? styles.retryError : styles.retryStatus} role="status">{message}</div>}
        </div>
    );
}

function RunStats({
    id,
    prepStats,
    healthStats,
    healthDurationMs,
    healthWaitDurationMs,
    failed,
    providerHost,
    providerNickname,
}: {
    id: string,
    prepStats?: WatchdogPrepStats | null,
    healthStats?: WatchdogHealthStats | null,
    healthDurationMs?: number | null,
    healthWaitDurationMs?: number | null,
    failed: boolean,
    providerHost?: string | null,
    providerNickname?: string | null,
}) {
    const firstSegments = prepStats?.providers.reduce((sum, provider) => sum + provider.articles, 0) ?? 0;
    const workShares = allocateWholePercentShares(
        healthStats?.providers.map(provider => ({ key: provider.providerId, value: provider.found })) ?? []);
    const foundArticles = healthStats?.foundArticles;
    const missingArticles = healthStats?.missingArticles;
    const outcomeKnown = foundArticles != null && missingArticles != null;
    const healthRate = outcomeKnown && healthDurationMs != null && healthDurationMs > 0
        ? Math.round(foundArticles * 1000 / healthDurationMs)
        : null;
    const healthQualificationMs = prepStats?.healthQualificationMs ?? 0;
    const hasPrepRouting = prepStats != null && prepStats.providers.length > 0;

    return (
        <div id={id} className={styles.winnerDetails}>
            {failed && !healthStats && !hasPrepRouting && providerHost && (
                <section className={styles.detailsSection}>
                    <div className={styles.detailsSectionHeader}>
                        <span className={styles.detailsSectionTitle}>Provider activity</span>
                        <span className={styles.detailsSectionMeta}>Detailed routing was not captured</span>
                    </div>
                    <WatchdogProviderSummary
                        providerHost={providerHost}
                        providerNickname={providerNickname}
                    />
                </section>
            )}
            {prepStats && prepStats.providers.length > 0 && (
                <section className={styles.detailsSection}>
                    <div className={styles.detailsSectionHeader}>
                        <span className={styles.detailsSectionTitle}>First-segment routing</span>
                        <MetaList items={[
                            `${formatCount(prepStats.fileCount)} files`,
                            `${formatCount(prepStats.connections)} connections`,
                            prepStats.firstSegmentFallbacks > 0
                                ? `${formatCount(prepStats.firstSegmentFallbacks)} fallbacks`
                                : "no fallbacks",
                        ]} />
                    </div>
                    <div className={styles.prepProviderList}>
                        <div className={styles.prepProviderHeader}>
                            <span>First-segment provider</span>
                            <span>Downloaded</span>
                            <span>Attempts</span>
                            <span>Failed</span>
                            <span>Work</span>
                            <span>Data</span>
                            <span>Share</span>
                        </div>
                        {prepStats.providers.map(provider => {
                            const share = firstSegments > 0
                                ? Math.round(provider.articles * 100 / firstSegments)
                                : 0;
                            const label = provider.nickname?.trim() || stripHost(provider.host);
                            return (
                                <div className={styles.prepProviderRow} key={provider.providerId}>
                                    <span className={styles.healthProviderIdentity}>
                                        <span className={styles.healthProviderName}>{label}</span>
                                        <span className={styles.healthProviderHost}>{provider.host}</span>
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Downloaded">
                                        {formatCount(provider.articles)}
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Attempts">
                                        {formatCount(provider.attempts)}
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Failed">
                                        {formatPrepFailures(provider)}
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Work">
                                        {formatDuration(provider.workMs)}
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Data">
                                        {formatBytes(provider.bytes)}
                                    </span>
                                    <span className={styles.prepProviderCell} data-label="Share">{share}%</span>
                                </div>
                            );
                        })}
                    </div>
                </section>
            )}

            <section className={styles.detailsSection}>
                <div className={styles.detailsSectionHeader}>
                    <span className={styles.detailsSectionTitle}>Health routing</span>
                    {(healthStats || healthQualificationMs > 0) && (
                        <MetaList items={[
                            healthStats && outcomeKnown
                                ? `${formatCount(foundArticles)} / ${formatCount(healthStats.totalArticles)} available`
                                : healthStats && missingArticles != null && missingArticles > 0
                                    ? `At least ${formatCount(missingArticles)} unavailable`
                                    : healthStats
                                        ? `${formatCount(healthStats.totalArticles)} articles targeted`
                                        : null,
                            healthStats && !outcomeKnown && missingArticles != null && missingArticles > 0
                                ? "stopped early"
                                : null,
                            healthStats && outcomeKnown
                                ? (missingArticles === 0 ? "complete" : `${formatCount(missingArticles)} unavailable`)
                                : null,
                            healthQualificationMs > 0
                                ? `${formatDuration(healthQualificationMs)} probe`
                                : null,
                            healthDurationMs != null ? `${formatDuration(healthDurationMs)} bulk` : null,
                            healthWaitDurationMs != null
                                ? `${formatDuration(healthWaitDurationMs)} after prep`
                                : null,
                            healthRate != null ? `${formatCount(healthRate)}/s` : null,
                        ]} />
                    )}
                </div>
                {!healthStats ? (
                    <div className={styles.detailsEmpty}>
                        {missingHealthStatsMessage({
                            failed,
                            hasPrepStats: prepStats != null,
                            healthDurationMs,
                            healthQualificationMs,
                        })}
                    </div>
                ) : healthStats.providers.length === 0 ? (
                    <div className={styles.detailsEmpty}>No provider-level bulk routing results were captured.</div>
                ) : (
                    <div className={styles.healthProviderList}>
                        <div className={styles.healthProviderHeader}>
                            <span>Provider</span>
                            <span>Probe</span>
                            <span>Found</span>
                            <span>Provider misses</span>
                            <span>Share</span>
                            <span title="Articles received by this provider per second of its own bulk-routing work time.">
                                Rate
                            </span>
                        </div>
                        {healthStats.providers.map(provider => {
                            const share = provider.found === 0
                                ? "—"
                                : `${workShares.get(provider.providerId) ?? 0}%`;
                            const probe = formatProbeResult(
                                provider.probeStatus, provider.probeFound, provider.probeReceived);
                            const label = provider.nickname?.trim() || stripHost(provider.host);
                            return (
                                <div className={styles.healthProviderRow} key={provider.providerId}>
                                    <span className={styles.healthProviderIdentity}>
                                        <span className={styles.healthProviderName}>{label}</span>
                                        <span className={styles.healthProviderHost}>{provider.host}</span>
                                    </span>
                                    <span className={styles.healthProviderCell} data-label="Probe">
                                        {probe}
                                    </span>
                                    <span className={styles.healthProviderCell} data-label="Found">
                                        {formatCount(provider.found)}
                                    </span>
                                    <span className={styles.healthProviderCell} data-label="Provider misses"
                                        title="Responses this provider could not supply. Another provider may still make the overall check available.">
                                        {formatCount(provider.missing)}
                                        {provider.failures > 0 && (
                                            <span className={styles.healthProviderWarning}>
                                                {formatCount(provider.failures)} failed batch{provider.failures === 1 ? "" : "es"}
                                            </span>
                                        )}
                                    </span>
                                    <span className={styles.healthProviderCell} data-label="Share">{share}</span>
                                    <span
                                        className={styles.healthProviderCell}
                                        data-label="Rate"
                                        title="Articles received by this provider per second of its own bulk-routing work time."
                                    >
                                        {provider.rate > 0 ? `${formatCount(provider.rate)}/s` : "—"}
                                    </span>
                                </div>
                            );
                        })}
                    </div>
                )}
            </section>
        </div>
    );
}

function allocateWholePercentShares(items: { key: string, value: number }[]): Map<string, number> {
    const positive = items.filter(item => item.value > 0);
    const total = positive.reduce((sum, item) => sum + item.value, 0);
    if (total === 0) return new Map();

    const allocations = positive.map((item, index) => {
        const exact = item.value * 100 / total;
        const whole = Math.floor(exact);
        return { ...item, index, whole, remainder: exact - whole };
    });
    const pointsLeft = 100 - allocations.reduce((sum, item) => sum + item.whole, 0);
    const byRemainder = [...allocations].sort((a, b) =>
        b.remainder - a.remainder || b.value - a.value || a.index - b.index);
    for (let index = 0; index < pointsLeft; index++)
        byRemainder[index].whole++;

    return new Map(allocations.map(item => [item.key, item.whole]));
}

function formatProbeResult(status: string | null | undefined, found: number, received: number): string {
    if (status === "timeout") return received > 0 ? `${found}/${received} · timed out` : "Timed out";
    if (status === "failed") return received > 0 ? `${found}/${received} · failed` : "Failed";
    if (received > 0) return `${found}/${received}`;
    return status === "ok" ? "0/0" : "Not recorded";
}

/**
 * Section meta as discrete pieces rather than one dot-joined string, so narrow
 * screens wrap it into readable chips instead of a run-on sentence.
 */
function MetaList({ items }: { items: (string | null)[] }) {
    const present = items.filter((item): item is string => item != null);
    if (present.length === 0) return null;
    return (
        <span className={styles.detailsSectionMeta}>
            {present.map(item => <span key={item} className={styles.detailsMetaItem}>{item}</span>)}
        </span>
    );
}

function TimingBox({ label, value }: { label: string, value: string }) {
    return (
        <span className={styles.timingBox}>
            <span className={styles.timingLabel}>{label}</span>
            <span className={styles.timingValue}>{value}</span>
        </span>
    );
}

function FilterChip({ active, onClick, count, children }: { active: boolean, onClick: () => void, count: number, children: React.ReactNode }) {
    return (
        <button
            type="button"
            className={`${styles.filterChip} ${active ? styles.filterChipActive : ""}`}
            onClick={onClick}>
            <span>{children}</span>
            <span className={styles.filterChipCount}>{count}</span>
        </button>
    );
}

function StatusPill({ status }: { status: "win" | "loss" | "inflight" }) {
    if (status === "inflight") {
        // Still running, so there is no verdict glyph to show yet.
        return <span className={`${styles.statusPill} ${styles.pillLive}`}>Live</span>;
    }
    const resolved = status === "win";
    return (
        <span
            className={`${styles.statusPill} ${styles.statusPillIcon} ${resolved ? styles.pillOk : styles.pillBad}`}
            role="img"
            aria-label={resolved ? "Resolved" : "Failed"}
            title={resolved ? "Resolved" : "Failed"}>
            <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="2.2"
                strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                {resolved
                    ? <path d="m3 8.5 3.2 3.2L13 5" />
                    : <path d="M4 4l8 8M12 4l-8 8" />
                }
            </svg>
        </span>
    );
}

function OutcomeBadge({ outcome }: { outcome: WatchdogOutcome }) {
    const tone = outcomeToTone(outcome);
    const cls = tone === "ok" ? styles.outcomeOk
        : tone === "warn" ? styles.outcomeWarn
        : styles.outcomeBad;
    return <span className={`${styles.outcomeBadge} ${cls}`}>{shortOutcome(outcome)}</span>;
}

function outcomeToTone(o: WatchdogOutcome): "ok" | "warn" | "bad" {
    switch (o) {
        case "QueueCompleted":
        case "PreVerifyAvailable":
            return "ok";
        case "BudgetTimeout":
        case "Cancelled":
        case "ExcludedByPattern":
            return "warn";
        default:
            return "bad";
    }
}

function shortOutcome(o: WatchdogOutcome): string {
    switch (o) {
        case "QueueCompleted": return "completed";
        case "QueueFailed": return "queue failed";
        case "EnqueueFailed": return "enqueue failed";
        case "PreVerifyDead": return "verify: dead";
        case "PreVerifyTimeout": return "verify: timeout";
        case "PreVerifyAvailable": return "verify: ok";
        case "BudgetTimeout": return "budget timeout";
        case "Cancelled": return "cancelled";
        case "ExcludedByPattern": return "excluded";
        default: return o;
    }
}

type ClickGroup = {
    clickId: string,
    firstAt: number,
    requestedTitle: string,
    contentType: string,
    hasWinner: boolean,
    allResolved: boolean,
    attempts: WatchdogEntry[],
};

function attemptsEqual(a: WatchdogEntry[], b: WatchdogEntry[]): boolean {
    if (a === b) return true;
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) {
        const x = a[i], y = b[i];
        if (x.clickId !== y.clickId) return false;
        if (x.rankIndex !== y.rankIndex) return false;
        if (x.outcome !== y.outcome) return false;
        if (x.isWinner !== y.isWinner) return false;
        if (x.attemptedAtUnix !== y.attemptedAtUnix) return false;
        if (x.durationMs !== y.durationMs) return false;
        if (x.prepDurationMs !== y.prepDurationMs) return false;
        if (x.healthDurationMs !== y.healthDurationMs) return false;
        if (x.healthWaitDurationMs !== y.healthWaitDurationMs) return false;
        if (x.retryQueueItemId !== y.retryQueueItemId) return false;
        if (x.providerHost !== y.providerHost) return false;
        if (x.providerNickname !== y.providerNickname) return false;
        if (JSON.stringify(x.prepStats) !== JSON.stringify(y.prepStats)) return false;
        if (JSON.stringify(x.healthStats) !== JSON.stringify(y.healthStats)) return false;
        if (x.size !== y.size) return false;
        if (x.failReason !== y.failReason) return false;
    }
    return true;
}

/** Queue-origin entries store the indexer as a literal em dash. */
function knownIndexer(indexerName?: string | null): string | null {
    const trimmed = indexerName?.trim();
    if (!trimmed || trimmed === "—" || trimmed === "-") return null;
    return trimmed;
}

/**
 * The card header already prints the requested title, which for the primary
 * candidate is character-for-character the same release name.
 */
function candidateCellText(candidateTitle: string, requestedTitle: string): string {
    if (!candidateTitle) return "—";
    return candidateTitle === requestedTitle ? "—" : candidateTitle;
}

function formatCount(value: number): string {
    return Math.max(0, value).toLocaleString();
}

function groupByClick(list: WatchdogEntry[]): ClickGroup[] {
    const map = new Map<string, ClickGroup>();
    for (const a of list) {
        const g = map.get(a.clickId);
        if (g) {
            g.attempts.push(a);
            if (a.attemptedAtUnix > g.firstAt) g.firstAt = a.attemptedAtUnix;
            if (a.isWinner) g.hasWinner = true;
        } else {
            map.set(a.clickId, {
                clickId: a.clickId,
                firstAt: a.attemptedAtUnix,
                requestedTitle: a.requestedTitle,
                contentType: a.contentType,
                hasWinner: a.isWinner,
                allResolved: false,
                attempts: [a],
            });
        }
    }
    const arr = Array.from(map.values());
    for (const g of arr) {
        g.attempts.sort((x, y) => x.rankIndex - y.rankIndex);
        g.allResolved = g.attempts.every(isTerminal);
    }
    arr.sort((x, y) => y.firstAt - x.firstAt);
    return arr;
}

function isTerminal(a: WatchdogEntry): boolean {
    switch (a.outcome) {
        case "QueueCompleted":
        case "QueueFailed":
        case "EnqueueFailed":
        case "PreVerifyDead":
        case "PreVerifyTimeout":
        case "Cancelled":
        case "BudgetTimeout":
        case "ExcludedByPattern":
            return true;
        case "PreVerifyAvailable":
            return false;
        default:
            return false;
    }
}

function hasExclusion(g: ClickGroup): boolean {
    return g.attempts.some(a => a.outcome === "ExcludedByPattern");
}

function matchesFilter(g: ClickGroup, f: FilterKey): boolean {
    switch (f) {
        case "all": return true;
        case "live": return !g.hasWinner && !g.allResolved;
        case "resolved": return g.hasWinner;
        case "failed": return !g.hasWinner && g.allResolved;
        case "excluded": return hasExclusion(g);
    }
}

function computeStats(groups: ClickGroup[]) {
    let resolved = 0, failed = 0, inFlight = 0, excluded = 0;
    for (const g of groups) {
        if (g.hasWinner) resolved++;
        else if (g.allResolved) failed++;
        else inFlight++;
        if (hasExclusion(g)) excluded++;
    }
    return { resolved, failed, inFlight, excluded };
}

function WatchdogProviderSummary({
    providerHost,
    providerNickname,
    inlineShares,
}: {
    providerHost?: string | null,
    providerNickname?: string | null,
    inlineShares?: boolean,
}) {
    const items = parseWatchdogProviders(providerHost, providerNickname);
    if (items.length === 0) return <span className={styles.emptyProvider}>—</span>;

    return (
        <ProviderSummary
            items={items}
            meta={`${items.length} provider${items.length === 1 ? "" : "s"}`}
            inlineShares={inlineShares}
        />
    );
}

function parseWatchdogProviders(
    providerHost?: string | null,
    providerNickname?: string | null,
): ProviderSummaryItem[] {
    if (!providerHost?.trim()) return [];

    const hosts = providerHost.split(",").map(part => parseProviderPart(part));
    const nicknames = providerNickname
        ?.split(",")
        .map(part => parseProviderPart(part)) ?? [];

    return hosts.map((host, index) => {
        const nickname = nicknames[index];
        const label = nickname?.value || stripHost(host.value) || host.value;
        const percentage = host.percentage ?? nickname?.percentage;
        return {
            key: `${host.value}-${index}`,
            label,
            host: host.value,
            share: percentage == null ? undefined : `${percentage}%`,
        };
    });
}

function parseProviderPart(raw: string): { value: string, percentage?: number } {
    const trimmed = raw.trim();
    const match = trimmed.match(/\s*\((\d+)%\)\s*$/);
    if (!match || match.index == null) return { value: trimmed };
    return {
        value: trimmed.slice(0, match.index).trim(),
        percentage: Number(match[1]),
    };
}

const GENERIC_HOST_PREFIXES = new Set(["news", "reader", "premium", "secure", "ssl", "nntp", "usenet", "block"]);

function stripHost(host: string): string {
    if (!host) return "";
    const cleanHost = host.replace(/\s*\(\d+%\)\s*$/, "").replace(/:\d+$/, "");
    const labels = cleanHost.split(".").filter(Boolean);
    if (labels.length === 0) return host;
    if (labels.length === 1) return labels[0];
    const identifying = labels.find(label => !GENERIC_HOST_PREFIXES.has(label.toLowerCase()));
    if (identifying) return identifying;
    return labels[0].length >= labels[1].length ? labels[0] : labels[1];
}

function formatDuration(milliseconds: number | null | undefined): string {
    if (milliseconds == null) return "—";
    return `${(Math.max(0, milliseconds) / 1000).toFixed(1)}s`;
}

function formatBytes(bytes: number): string {
    if (bytes <= 0) return "—";
    const u = ["B", "KB", "MB", "GB", "TB"];
    let i = 0;
    let v = bytes;
    while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
    return `${v.toFixed(v >= 100 ? 0 : v >= 10 ? 1 : 2)} ${u[i]}`;
}

function formatAge(unixSeconds: number): string {
    const age = Math.max(0, Math.floor(Date.now() / 1000 - unixSeconds));
    if (age < 5) return "just now";
    if (age < 60) return `${age}s ago`;
    if (age < 3600) return `${Math.floor(age / 60)}m ago`;
    if (age < 86400) return `${Math.floor(age / 3600)}h ago`;
    return `${Math.floor(age / 86400)}d ago`;
}
