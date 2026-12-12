import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router";
import type {
    HistoryItemDetail,
    WatchdogEntry,
    WatchdogHealthStats,
    WatchdogOutcome,
    WatchdogPrepStats,
    WatchdogRetryMatch,
} from "~/clients/backend-client.server";
import {
    ProviderSummary,
    type ProviderSummaryItem,
} from "~/components/provider-summary/provider-summary";
import {
    deriveFailurePhase,
    formatPrepFailures,
    selectFailedDetailsAttempt,
} from "~/routes/watchdog/watchdog-failure";
import { missingHealthStatsMessage } from "~/routes/watchdog/watchdog-health-copy";
import { selectHealthSummaryTiming, selectTotalSummaryTiming } from "~/routes/watchdog/watchdog-timing";
import { logsLink } from "~/utils/deep-links";
import { formatFileSize } from "~/utils/file-size";
import { getLeafDirectoryName } from "~/utils/path";
import {
    formatDurationExact,
    formatRelativeTime,
    getQueueSlotProgress,
    getRowCategory,
    getRowDetailId,
    getRowNzbDownloadUrl,
    getRowSizeBytes,
    getRowStatusCategory,
    getRowTitle,
    knownIndexer,
    type UnifiedQueueRow,
} from "../../unified-queue";
import styles from "./item-detail-drawer.module.css";

export type ItemDetailDrawerProps = {
    row: UnifiedQueueRow | null,
    onClose: () => void,
    onRemove: (row: UnifiedQueueRow) => void,
    onWatchdogRefresh: () => Promise<void>,
};

export function ItemDetailDrawer({
    row,
    onClose,
    onRemove,
    onWatchdogRefresh,
}: ItemDetailDrawerProps) {
    const [detail, setDetail] = useState<HistoryItemDetail | null>(null);
    const [detailLoading, setDetailLoading] = useState(false);
    const [detailError, setDetailError] = useState<string | null>(null);
    const [copiedLink, setCopiedLink] = useState(false);
    const [recheckState, setRecheckState] = useState<"idle" | "submitting" | "queued" | "error">("idle");
    const [recheckError, setRecheckError] = useState<string | null>(null);
    const [filesExpanded, setFilesExpanded] = useState(false);

    const detailLookupId = row ? getRowDetailId(row) : null;
    const isWatchdogRow = row?.kind === "watchdog";

    useEffect(() => {
        setCopiedLink(false);
        setRecheckState("idle");
        setRecheckError(null);
        setFilesExpanded(false);
        if (!detailLookupId) {
            setDetail(null);
            setDetailLoading(false);
            setDetailError(null);
            return;
        }
        const controller = new AbortController();
        setDetail(null);
        setDetailLoading(true);
        setDetailError(null);
        (async () => {
            try {
                const resp = await fetch(`/api/get-history-item-detail?id=${encodeURIComponent(detailLookupId)}`, {
                    signal: controller.signal,
                });
                const data = await resp.json().catch(() => ({}));
                if (controller.signal.aborted) return;
                if (resp.status === 404 && isWatchdogRow) {
                    setDetail(null);
                    return;
                }
                if (!resp.ok || data.status !== true || !data.item) {
                    throw new Error(data.error || `Failed to load details (${resp.status})`);
                }
                setDetail(data.item as HistoryItemDetail);
            } catch (e: unknown) {
                if (controller.signal.aborted) return;
                setDetailError(e instanceof Error ? e.message : "Could not load item details.");
            } finally {
                if (!controller.signal.aborted) setDetailLoading(false);
            }
        })();
        return () => controller.abort();
    }, [detailLookupId, isWatchdogRow]);

    useEffect(() => {
        if (!row) return;
        const onKeyDown = (e: KeyboardEvent) => {
            if (e.key === "Escape") {
                e.preventDefault();
                onClose();
            }
        };
        window.addEventListener("keydown", onKeyDown);
        return () => window.removeEventListener("keydown", onKeyDown);
    }, [row, onClose]);

    const handleCopyStreamLink = useCallback(async (streamUrl: string) => {
        try {
            const fullUrl = new URL(streamUrl, window.location.origin).toString();
            await navigator.clipboard.writeText(fullUrl);
            setCopiedLink(true);
            setTimeout(() => setCopiedLink(false), 1800);
        } catch {
            // Clipboard unavailable in insecure context; ignore silently.
        }
    }, []);

    const handleRecheck = useCallback(async (itemIds: string[]) => {
        if (itemIds.length === 0) return;
        setRecheckState("submitting");
        setRecheckError(null);
        try {
            for (let offset = 0; offset < itemIds.length; offset += 100) {
                const resp = await fetch("/api/health-rechecks", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ action: "enqueue", itemIds: itemIds.slice(offset, offset + 100) }),
                });
                const data = await resp.json().catch(() => ({}));
                if (!resp.ok || data.status !== true) {
                    throw new Error(data.error || "Could not enqueue health recheck.");
                }
            }
            setRecheckState("queued");
        } catch (e: unknown) {
            setRecheckState("error");
            setRecheckError(e instanceof Error ? e.message : "Could not enqueue health recheck.");
        }
    }, []);

    if (!row) return null;

    const title = getRowTitle(row);
    const category = getRowCategory(row);
    const sizeBytes = detail?.sizeBytes || getRowSizeBytes(row);
    const statusCategory = getRowStatusCategory(row);

    // Combine watchdog attempts: prefer the authoritative detail fetch for history
    // rows (works on older pages too), falling back to the live list snapshot.
    const watchdogAttempts: WatchdogEntry[] = detail?.watchdogAttempts?.length
        ? detail.watchdogAttempts
        : row.kind === "watchdog"
            ? row.group.attempts
            : row.watchdogGroup?.attempts ?? [];

    const winnerAttempt = watchdogAttempts.find(a => a.isWinner);
    const allResolved = watchdogAttempts.length > 0 && watchdogAttempts.every(isTerminalOutcome);
    const failedAttempt = !winnerAttempt && allResolved
        ? selectFailedDetailsAttempt(watchdogAttempts)
        : undefined;
    const detailsAttempt = winnerAttempt ?? failedAttempt ?? watchdogAttempts[0];
    const showingFailure = statusCategory === "failed" || (detailsAttempt != null && !detailsAttempt.isWinner && allResolved);

    const prepDurationMs = detailsAttempt?.prepDurationMs
        ?? detail?.prepDurationMs
        ?? (row.kind === "history" ? row.slot.prep_duration_ms ?? null : null);
    const healthDurationMs = detailsAttempt?.healthDurationMs
        ?? detail?.healthDurationMs
        ?? (row.kind === "history" ? row.slot.health_duration_ms ?? null : null);
    const healthWaitDurationMs = detailsAttempt?.healthWaitDurationMs
        ?? detail?.healthWaitDurationMs
        ?? (row.kind === "history" ? row.slot.health_wait_duration_ms ?? null : null);
    const healthSummary = selectHealthSummaryTiming(
        healthDurationMs,
        healthWaitDurationMs,
        detailsAttempt?.prepStats?.healthQualificationMs,
    );
    let totalDurationMs = selectTotalSummaryTiming(
        detailsAttempt?.durationMs,
        prepDurationMs,
        healthDurationMs,
        healthWaitDurationMs,
    );
    if (totalDurationMs == null && row.kind === "history" && row.slot.download_time > 0) {
        totalDurationMs = row.slot.download_time * 1000;
    }

    const failurePhase = showingFailure ? deriveFailurePhase(detailsAttempt?.prepStats) : null;
    const failureMessage = (row.kind === "history" ? row.slot.fail_message : null)
        || (row.kind === "queue" ? row.slot.error : null)
        || detailsAttempt?.failReason
        || detail?.failMessage
        || null;

    const indexer = knownIndexer(detail?.indexer)
        ?? knownIndexer(row.kind === "history" ? row.slot.indexer : row.kind === "queue" ? row.slot.indexer : null)
        ?? knownIndexer(detailsAttempt?.indexerName);

    const nzbDownloadUrl = getRowNzbDownloadUrl(row, detail?.nzbBlobId);

    // Derive Files link even before detail fetch resolves for instant action availability.
    let explorePath = detail?.explorePath ?? null;
    if (!explorePath && row.kind === "history" && row.slot.storage && !row.slot.fail_message) {
        const folder = getLeafDirectoryName(row.slot.storage);
        if (folder) {
            explorePath = `/explore/content/${encodeURIComponent(row.slot.category)}/${encodeURIComponent(folder)}`;
        }
    }

    const primaryFile = detail && detail.files.length === 1 ? detail.files[0] : null;
    const primaryStreamUrl = primaryFile?.streamUrl ?? null;
    const primaryDownloadUrl = primaryStreamUrl ? `${primaryStreamUrl}&download=true` : null;

    const mountPath = detail?.mountPath ?? (row.kind === "history" && row.slot.storage ? row.slot.storage : null);
    const createdAtUnix = detail?.createdAtUnix
        ?? (row.kind === "history" ? row.timestampUnix : row.kind === "watchdog" ? row.timestampUnix : null);

    const canRemove = row.kind === "history"
        || (row.kind === "queue" && !(row.slot.isUploading && row.slot.status === "uploading"));

    const hasTimingSection = row.kind !== "queue" && (
        prepDurationMs != null
        || healthSummary != null
        || totalDurationMs != null
        || detailsAttempt?.prepStats != null
        || detailsAttempt?.healthStats != null
    );

    const queueProgress = row.kind === "queue" ? getQueueSlotProgress(row.slot) : null;

    return (
        <div className={styles.backdrop} onClick={onClose} role="presentation">
            <aside
                className={styles.drawer}
                role="dialog"
                aria-modal="true"
                aria-label={`Details for ${title}`}
                onClick={e => e.stopPropagation()}
            >
                <header className={styles.header}>
                    <div className={styles.headerText}>
                        <h2 className={styles.title}>{title}</h2>
                        {mountPath && <div className={styles.path} title={mountPath}>{mountPath}</div>}
                    </div>
                    <button
                        type="button"
                        className={styles.closeBtn}
                        onClick={onClose}
                        aria-label="Close details"
                        title="Close (Esc)"
                    >
                        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round">
                            <path d="M4 4l8 8M12 4l-8 8" />
                        </svg>
                    </button>
                </header>

                <div className={styles.body}>
                    {/* Context-aware actions bar */}
                    <div className={styles.actionsBar}>
                        {explorePath && (
                            <Link to={explorePath} className={`${styles.actionBtn} ${styles.actionBtnPrimary}`}>
                                <FolderIcon />
                                Open in Files
                            </Link>
                        )}
                        {primaryDownloadUrl && (
                            <a href={primaryDownloadUrl} className={styles.actionBtn}>
                                <DownloadIcon />
                                Download
                            </a>
                        )}
                        {primaryStreamUrl && (
                            <button
                                type="button"
                                className={styles.actionBtn}
                                onClick={() => void handleCopyStreamLink(primaryStreamUrl)}
                            >
                                <LinkIcon />
                                {copiedLink ? "Copied" : "Copy stream link"}
                            </button>
                        )}
                        {nzbDownloadUrl && (
                            <a href={nzbDownloadUrl} className={styles.actionBtn}>
                                <NzbIcon />
                                Export NZB
                            </a>
                        )}
                        {detail?.health && detail.health.recheckItemIds.length > 0 && (
                            <button
                                type="button"
                                className={styles.actionBtn}
                                disabled={recheckState === "submitting" || recheckState === "queued"}
                                onClick={() => void handleRecheck(detail.health!.recheckItemIds)}
                            >
                                <HealthIcon />
                                {recheckState === "submitting"
                                    ? "Queueing…"
                                    : recheckState === "queued"
                                        ? "Recheck queued"
                                        : "Re-check"}
                            </button>
                        )}
                        <Link to={logsLink(title)} className={styles.actionBtn}>
                            <LogsIcon />
                            Logs
                        </Link>
                        {canRemove && (
                            <button
                                type="button"
                                className={`${styles.actionBtn} ${styles.actionBtnDanger}`}
                                onClick={() => onRemove(row)}
                            >
                                <TrashIcon />
                                Remove
                            </button>
                        )}
                    </div>

                    {recheckError && <div className={styles.inlineError}>{recheckError}</div>}

                    {/* Active queue live progress */}
                    {row.kind === "queue" && queueProgress && (
                        <section className={styles.cardSection}>
                            <div className={styles.sectionHeader}>
                                <span className={styles.sectionTitle}>Live progress</span>
                                <span className={styles.sectionMeta}>{queueProgress.label}</span>
                            </div>
                            {queueProgress.percent != null && (
                                <div className={styles.progressTrack}>
                                    <div
                                        className={`${styles.progressFill} ${queueProgress.isHealthPhase ? styles.progressFillHealth : ""}`}
                                        style={{ width: `${queueProgress.percent}%` }}
                                    />
                                </div>
                            )}
                            {row.slot.providers && row.slot.providers.length > 0 && (
                                <div className={styles.liveProviders}>
                                    {row.slot.providers.map(p => (
                                        <span key={p.host} className={styles.liveProviderChip}>
                                            <strong>{p.nickname || stripHost(p.host)}</strong>
                                            <span>{p.segments.toLocaleString()} seg</span>
                                        </span>
                                    ))}
                                </div>
                            )}
                        </section>
                    )}

                    {/* Failure callout + Retry */}
                    {showingFailure && (failureMessage || detailsAttempt) && (
                        <section className={styles.failureBox}>
                            <div className={styles.failureHeader}>
                                <span>Failure</span>
                                {failurePhase && <span>{failurePhase}</span>}
                            </div>
                            {failureMessage && <div className={styles.failureMessage}>{failureMessage}</div>}
                            {detailsAttempt && !detailsAttempt.isWinner && (
                                <WatchdogRetryAction attempt={detailsAttempt} onRefresh={onWatchdogRefresh} />
                            )}
                        </section>
                    )}

                    {/* Timing + Provider Routing (davex Watchdog superpower) */}
                    {hasTimingSection && (
                        <section className={styles.cardSection}>
                            <div className={styles.sectionHeader}>
                                <span className={styles.sectionTitle}>Import timing &amp; routing</span>
                                <div className={styles.timingRow}>
                                    {prepDurationMs != null && (
                                        <TimingChip label="Prep" value={formatDurationExact(prepDurationMs)} />
                                    )}
                                    {healthSummary && (
                                        <TimingChip label={healthSummary.label} value={formatDurationExact(healthSummary.durationMs)} />
                                    )}
                                    {totalDurationMs != null && (
                                        <TimingChip label="Total" value={formatDurationExact(totalDurationMs)} emphasize />
                                    )}
                                </div>
                            </div>

                            {(detailsAttempt?.prepStats || detailsAttempt?.healthStats || (showingFailure && detailsAttempt?.providerHost)) ? (
                                <RunStats
                                    prepStats={detailsAttempt?.prepStats}
                                    healthStats={detailsAttempt?.healthStats}
                                    healthDurationMs={healthDurationMs}
                                    healthWaitDurationMs={healthWaitDurationMs}
                                    failed={showingFailure}
                                    providerHost={detailsAttempt?.providerHost}
                                    providerNickname={detailsAttempt?.providerNickname}
                                />
                            ) : row.kind === "history" && row.slot.providers && row.slot.providers.length > 0 ? (
                                <div className={styles.liveProviders}>
                                    {row.slot.providers.map(p => (
                                        <span key={p.host} className={styles.liveProviderChip}>
                                            <strong>{p.nickname || stripHost(p.host)}</strong>
                                            <span>{p.segments.toLocaleString()} seg</span>
                                        </span>
                                    ))}
                                </div>
                            ) : null}
                        </section>
                    )}

                    {/* Multi-candidate failover table (only when > 1 candidate) */}
                    {watchdogAttempts.length > 1 && (
                        <section className={styles.cardSection}>
                            <div className={styles.sectionHeader}>
                                <span className={styles.sectionTitle}>Failover attempts</span>
                                <span className={styles.sectionMeta}>{watchdogAttempts.length} candidates tried</span>
                            </div>
                            <AttemptsTable attempts={watchdogAttempts} requestedTitle={title} />
                        </section>
                    )}

                    {/* High-signal metadata grid */}
                    <section className={styles.metaSection}>
                        <dl className={styles.metaGrid}>
                            <dt>Status</dt>
                            <dd>
                                <StatusDotLabel status={statusCategory} rawLabel={row.kind === "queue" ? queueProgress?.label : undefined} />
                            </dd>

                            {sizeBytes > 0 && (
                                <>
                                    <dt>Size</dt>
                                    <dd>{formatFileSize(sizeBytes)}</dd>
                                </>
                            )}

                            <dt>Category</dt>
                            <dd>{category || "uncategorized"}</dd>

                            {indexer && (
                                <>
                                    <dt>Indexer</dt>
                                    <dd>{indexer}</dd>
                                </>
                            )}

                            {createdAtUnix ? (
                                <>
                                    <dt>Added</dt>
                                    <dd title={formatRelativeTime(createdAtUnix)}>
                                        {new Date(createdAtUnix * 1000).toLocaleString()}
                                    </dd>
                                </>
                            ) : null}

                            {detail?.health && (
                                <>
                                    <dt>Health</dt>
                                    <dd className={styles.healthValue}>
                                        <HealthBadge status={detail.health.status} />
                                        {detail.health.status === "Unhealthy" && (
                                            <Link to="/health" className={styles.inlineLink}>View in Health</Link>
                                        )}
                                    </dd>
                                </>
                            )}

                            {detail?.health?.lastCheckUnix ? (
                                <>
                                    <dt>Last check</dt>
                                    <dd>{new Date(detail.health.lastCheckUnix * 1000).toLocaleString()}</dd>
                                </>
                            ) : null}

                            {detail?.health?.nextCheckUnix ? (
                                <>
                                    <dt>Next check</dt>
                                    <dd>{new Date(detail.health.nextCheckUnix * 1000).toLocaleString()}</dd>
                                </>
                            ) : null}

                            {detail?.reads && (
                                <>
                                    <dt>Reads</dt>
                                    <dd>
                                        {detail.reads.count === 0 ? (
                                            <span className={styles.mutedValue}>Not read in the last 90 days</span>
                                        ) : (
                                            <>
                                                {detail.reads.count} {detail.reads.count === 1 ? "read" : "reads"}
                                                {detail.reads.lastReadAtUnix ? ` · last ${formatRelativeTime(detail.reads.lastReadAtUnix)}` : ""}
                                                {detail.reads.lastClient ? ` · ${detail.reads.lastClient}` : ""}
                                            </>
                                        )}
                                    </dd>
                                </>
                            )}

                            {detail && detail.totalFileCount > 0 && (
                                <>
                                    <dt>Files</dt>
                                    <dd>
                                        {detail.totalFileCount === 1
                                            ? detail.files[0].name
                                            : (
                                                <button
                                                    type="button"
                                                    className={styles.filesToggle}
                                                    onClick={() => setFilesExpanded(v => !v)}
                                                >
                                                    {detail.totalFileCount} mounted files ({formatFileSize(detail.totalMountedSizeBytes)})
                                                    <span>{filesExpanded ? "Hide" : "Show"}</span>
                                                </button>
                                            )}
                                    </dd>
                                </>
                            )}

                            {detail?.fileName && detail.fileName !== title && (
                                <>
                                    <dt>NZB</dt>
                                    <dd className={styles.monoValue}>{detail.fileName}</dd>
                                </>
                            )}

                            <dt>ID</dt>
                            <dd className={styles.monoValue}>
                                {row.kind === "history"
                                    ? row.slot.nzo_id
                                    : row.kind === "queue"
                                        ? row.slot.nzo_id
                                        : row.group.clickId}
                            </dd>
                        </dl>

                        {detailLoading && (
                            <div className={styles.loadingNote}>Loading mounted files &amp; health status…</div>
                        )}
                        {detailError && (
                            <div className={styles.inlineError}>{detailError}</div>
                        )}

                        {filesExpanded && detail && detail.files.length > 1 && (
                            <div className={styles.filesList}>
                                {detail.files.map(file => (
                                    <div key={file.id} className={styles.fileRow}>
                                        <span className={styles.fileRowName} title={file.path}>{file.name}</span>
                                        <span className={styles.fileRowSize}>{formatFileSize(file.sizeBytes)}</span>
                                        {file.streamUrl && (
                                            <a
                                                href={`${file.streamUrl}&download=true`}
                                                className={styles.fileRowAction}
                                                title="Download file"
                                            >
                                                Download
                                            </a>
                                        )}
                                    </div>
                                ))}
                                {detail.totalFileCount > detail.files.length && (
                                    <div className={styles.filesMore}>
                                        Showing first {detail.files.length} of {detail.totalFileCount} files.
                                    </div>
                                )}
                            </div>
                        )}
                    </section>
                </div>
            </aside>
        </div>
    );
}

function TimingChip({ label, value, emphasize }: { label: string, value: string, emphasize?: boolean }) {
    return (
        <span className={`${styles.timingChip} ${emphasize ? styles.timingChipTotal : ""}`}>
            <span className={styles.timingChipLabel}>{label}</span>
            <span className={styles.timingChipValue}>{value}</span>
        </span>
    );
}

function StatusDotLabel({
    status,
    rawLabel,
}: {
    status: "importing" | "completed" | "failed" | "excluded",
    rawLabel?: string,
}) {
    const label = rawLabel
        ?? (status === "completed" ? "Completed"
            : status === "failed" ? "Failed"
                : status === "excluded" ? "Excluded"
                    : "Importing");
    const cls = status === "completed" ? styles.dotOk
        : status === "failed" ? styles.dotBad
            : status === "excluded" ? styles.dotWarn
                : styles.dotLive;
    return (
        <span className={styles.statusInline}>
            <span className={`${styles.dot} ${cls}`} />
            {label}
        </span>
    );
}

function HealthBadge({ status }: { status: string }) {
    const lower = status.toLowerCase();
    const cls = lower === "healthy" ? styles.dotOk
        : lower === "unhealthy" ? styles.dotBad
            : lower === "unverified" ? styles.dotWarn
                : styles.dotMuted;
    return (
        <span className={styles.statusInline}>
            <span className={`${styles.dot} ${cls}`} />
            {status}
        </span>
    );
}

function RunStats({
    prepStats,
    healthStats,
    healthDurationMs,
    healthWaitDurationMs,
    failed,
    providerHost,
    providerNickname,
}: {
    prepStats?: WatchdogPrepStats | null,
    healthStats?: WatchdogHealthStats | null,
    healthDurationMs?: number | null,
    healthWaitDurationMs?: number | null,
    failed: boolean,
    providerHost?: string | null,
    providerNickname?: string | null,
}) {
    const firstSegments = prepStats?.providers.reduce((sum, p) => sum + p.articles, 0) ?? 0;
    const workShares = allocateWholePercentShares(
        healthStats?.providers.map(p => ({ key: p.providerId, value: p.found })) ?? [],
    );
    const foundArticles = healthStats?.foundArticles;
    const missingArticles = healthStats?.missingArticles;
    const outcomeKnown = foundArticles != null && missingArticles != null;
    const healthRate = outcomeKnown && healthDurationMs != null && healthDurationMs > 0
        ? Math.round(foundArticles * 1000 / healthDurationMs)
        : null;
    const healthQualificationMs = prepStats?.healthQualificationMs ?? 0;
    const hasPrepRouting = prepStats != null && prepStats.providers.length > 0;

    return (
        <div className={styles.routingStack}>
            {failed && !healthStats && !hasPrepRouting && providerHost && (
                <div className={styles.routingBlock}>
                    <div className={styles.routingHeader}>
                        <span className={styles.routingTitle}>Provider activity</span>
                        <span className={styles.routingMeta}>Detailed routing was not captured</span>
                    </div>
                    <ProviderSummary
                        items={parseWatchdogProviders(providerHost, providerNickname)}
                        inlineShares={false}
                    />
                </div>
            )}

            {hasPrepRouting && prepStats && (
                <div className={styles.routingBlock}>
                    <div className={styles.routingHeader}>
                        <span className={styles.routingTitle}>First-segment routing</span>
                        <span className={styles.routingMeta}>
                            {[
                                `${formatCount(prepStats.fileCount)} files`,
                                `${formatCount(prepStats.connections)} conn`,
                                prepStats.firstSegmentFallbacks > 0
                                    ? `${formatCount(prepStats.firstSegmentFallbacks)} fallbacks`
                                    : "no fallbacks",
                                prepStats.lazyRarMounted ? "lazy RAR" : null,
                            ].filter(Boolean).join(" · ")}
                        </span>
                    </div>
                    <div className={styles.tableWrap}>
                        <table className={styles.routingTable}>
                            <thead>
                                <tr>
                                    <th>Provider</th>
                                    <th className={styles.numCol}>Down</th>
                                    <th className={styles.numCol}>Att</th>
                                    <th className={styles.numCol}>Failed</th>
                                    <th className={styles.numCol}>Work</th>
                                    <th className={styles.numCol}>Data</th>
                                    <th className={styles.numCol}>Share</th>
                                </tr>
                            </thead>
                            <tbody>
                                {prepStats.providers.map(provider => {
                                    const share = firstSegments > 0
                                        ? Math.round(provider.articles * 100 / firstSegments)
                                        : 0;
                                    const label = provider.nickname?.trim() || stripHost(provider.host);
                                    return (
                                        <tr key={provider.providerId}>
                                            <td>
                                                <div className={styles.providerName}>{label}</div>
                                                <div className={styles.providerHost}>{provider.host}</div>
                                            </td>
                                            <td className={styles.numCol}>{formatCount(provider.articles)}</td>
                                            <td className={styles.numCol}>{formatCount(provider.attempts)}</td>
                                            <td className={styles.numCol}>{formatPrepFailures(provider)}</td>
                                            <td className={styles.numCol}>{formatDurationExact(provider.workMs)}</td>
                                            <td className={styles.numCol}>{formatFileSize(provider.bytes)}</td>
                                            <td className={styles.numCol}>{share}%</td>
                                        </tr>
                                    );
                                })}
                            </tbody>
                        </table>
                    </div>
                </div>
            )}

            <div className={styles.routingBlock}>
                <div className={styles.routingHeader}>
                    <span className={styles.routingTitle}>Health routing</span>
                    {(healthStats || healthQualificationMs > 0) && (
                        <span className={styles.routingMeta}>
                            {[
                                healthStats && outcomeKnown
                                    ? `${formatCount(foundArticles)} / ${formatCount(healthStats.totalArticles)} available`
                                    : healthStats && missingArticles != null && missingArticles > 0
                                        ? `At least ${formatCount(missingArticles)} unavailable`
                                        : healthStats
                                            ? `${formatCount(healthStats.totalArticles)} targeted`
                                            : null,
                                healthStats && !outcomeKnown && missingArticles != null && missingArticles > 0
                                    ? "stopped early"
                                    : null,
                                healthStats && outcomeKnown
                                    ? (missingArticles === 0 ? "complete" : `${formatCount(missingArticles)} unavailable`)
                                    : null,
                                healthQualificationMs > 0 ? `${formatDurationExact(healthQualificationMs)} probe` : null,
                                healthDurationMs != null ? `${formatDurationExact(healthDurationMs)} bulk` : null,
                                healthWaitDurationMs != null ? `${formatDurationExact(healthWaitDurationMs)} after prep` : null,
                                healthRate != null ? `${formatCount(healthRate)}/s` : null,
                            ].filter(Boolean).join(" · ")}
                        </span>
                    )}
                </div>
                {!healthStats ? (
                    <div className={styles.routingEmpty}>
                        {missingHealthStatsMessage({
                            failed,
                            hasPrepStats: prepStats != null,
                            healthDurationMs,
                            healthQualificationMs,
                        })}
                    </div>
                ) : healthStats.providers.length === 0 ? (
                    <div className={styles.routingEmpty}>No provider-level bulk routing results were captured.</div>
                ) : (
                    <div className={styles.tableWrap}>
                        <table className={styles.routingTable}>
                            <thead>
                                <tr>
                                    <th>Provider</th>
                                    <th className={styles.numCol}>Probe</th>
                                    <th className={styles.numCol}>Found</th>
                                    <th className={styles.numCol}>Misses</th>
                                    <th className={styles.numCol}>Share</th>
                                    <th className={styles.numCol}>Rate</th>
                                </tr>
                            </thead>
                            <tbody>
                                {healthStats.providers.map(provider => {
                                    const share = provider.found === 0
                                        ? "—"
                                        : `${workShares.get(provider.providerId) ?? 0}%`;
                                    const probe = formatProbeResult(
                                        provider.probeStatus,
                                        provider.probeFound,
                                        provider.probeReceived,
                                    );
                                    const label = provider.nickname?.trim() || stripHost(provider.host);
                                    return (
                                        <tr key={provider.providerId}>
                                            <td>
                                                <div className={styles.providerName}>{label}</div>
                                                <div className={styles.providerHost}>{provider.host}</div>
                                            </td>
                                            <td className={styles.numCol}>{probe}</td>
                                            <td className={styles.numCol}>{formatCount(provider.found)}</td>
                                            <td className={styles.numCol}>
                                                {formatCount(provider.missing)}
                                                {provider.failures > 0 && (
                                                    <div className={styles.providerWarn}>
                                                        {formatCount(provider.failures)} err
                                                    </div>
                                                )}
                                            </td>
                                            <td className={styles.numCol}>{share}</td>
                                            <td className={styles.numCol}>
                                                {provider.rate > 0 ? `${formatCount(provider.rate)}/s` : "—"}
                                            </td>
                                        </tr>
                                    );
                                })}
                            </tbody>
                        </table>
                    </div>
                )}
            </div>
        </div>
    );
}

function AttemptsTable({ attempts, requestedTitle }: { attempts: WatchdogEntry[], requestedTitle: string }) {
    const showIndexer = attempts.some(a => knownIndexer(a.indexerName));
    const showReason = attempts.some(a => a.failReason);
    return (
        <div className={styles.tableWrap}>
            <table className={styles.routingTable}>
                <thead>
                    <tr>
                        <th>#</th>
                        <th>Candidate</th>
                        {showIndexer && <th>Indexer</th>}
                        <th>Outcome</th>
                        {showReason && <th>Reason</th>}
                        <th className={styles.numCol}>Took</th>
                    </tr>
                </thead>
                <tbody>
                    {attempts.map((a, idx) => (
                        <tr key={`${a.id}-${idx}`} className={a.isWinner ? styles.winnerAttemptRow : undefined}>
                            <td className={styles.numCol}>{a.rankIndex + 1}</td>
                            <td className={styles.candidateCell} title={a.candidateTitle}>
                                {a.candidateTitle === requestedTitle ? "Primary release" : a.candidateTitle || "—"}
                            </td>
                            {showIndexer && <td>{knownIndexer(a.indexerName) ?? "—"}</td>}
                            <td>
                                <span className={`${styles.outcomeTag} ${outcomeToneClass(a.outcome)}`}>
                                    {shortOutcome(a.outcome)}
                                </span>
                            </td>
                            {showReason && <td className={styles.reasonCell} title={a.failReason ?? undefined}>{a.failReason ?? "—"}</td>}
                            <td className={styles.numCol}>{formatDurationExact(a.durationMs)}</td>
                        </tr>
                    ))}
                </tbody>
            </table>
        </div>
    );
}

function WatchdogRetryAction({
    attempt,
    onRefresh,
}: {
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
        } catch (error: unknown) {
            setState("error");
            setMessage(error instanceof Error ? error.message : String(error));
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
        } catch (error: unknown) {
            setState("error");
            setMessage(error instanceof Error ? error.message : String(error));
        }
    };

    const retrySelected = async () => {
        const match = matches?.find(item => item.blobId === selected);
        if (match) await enqueueRetry(match);
    };

    if (attempt.retryQueueItemId) {
        return <div className={styles.retryNote}>Retry queued · {attempt.retryQueueItemId}</div>;
    }

    return (
        <div className={styles.retryWrap}>
            {matches == null && (
                <button
                    type="button"
                    className={styles.retryBtn}
                    onClick={() => void resolve()}
                    disabled={state === "resolving"}
                >
                    {state === "resolving" ? "Checking saved NZB…" : "Retry saved NZB"}
                </button>
            )}
            {matches?.length === 0 && (
                <div className={styles.retryNote}>No saved NZB available for retry.</div>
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
                                <small>{match.sourceStatus} · {match.indexer || "unknown indexer"} · {formatRelativeTime(match.createdAtUnix)}</small>
                            </span>
                        </label>
                    ))}
                    <div className={styles.retryActions}>
                        <button
                            type="button"
                            className={styles.retryBtn}
                            onClick={() => void retrySelected()}
                            disabled={!selected || state === "retrying"}
                        >
                            {state === "retrying" ? "Adding…" : "Confirm retry"}
                        </button>
                        <button
                            type="button"
                            className={styles.retryCancel}
                            onClick={() => { setMatches(null); setSelected(""); setMessage(null); }}
                        >
                            Cancel
                        </button>
                    </div>
                </div>
            )}
            {message && (
                <div className={state === "error" ? styles.inlineError : styles.retryNote}>{message}</div>
            )}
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
    for (let index = 0; index < pointsLeft; index++) {
        byRemainder[index].whole++;
    }
    return new Map(allocations.map(item => [item.key, item.whole]));
}

function formatProbeResult(status: string | null | undefined, found: number, received: number): string {
    if (status === "timeout") return received > 0 ? `${found}/${received} · timeout` : "Timeout";
    if (status === "failed") return received > 0 ? `${found}/${received} · failed` : "Failed";
    if (received > 0) return `${found}/${received}`;
    return status === "ok" ? "0/0" : "—";
}

function formatCount(value: number): string {
    return Math.max(0, value).toLocaleString();
}

function isTerminalOutcome(a: WatchdogEntry): boolean {
    return a.outcome !== "PreVerifyAvailable";
}

function outcomeToneClass(o: WatchdogOutcome): string {
    switch (o) {
        case "QueueCompleted":
        case "PreVerifyAvailable":
            return styles.outcomeOk;
        case "BudgetTimeout":
        case "Cancelled":
        case "ExcludedByPattern":
            return styles.outcomeWarn;
        default:
            return styles.outcomeBad;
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

function parseWatchdogProviders(
    providerHost?: string | null,
    providerNickname?: string | null,
): ProviderSummaryItem[] {
    if (!providerHost?.trim()) return [];
    const hosts = providerHost.split(",").map(parseProviderPart);
    const nicknames = providerNickname?.split(",").map(parseProviderPart) ?? [];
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
    if (labels.length <= 1) return labels[0] ?? host;
    const identifying = labels.find(label => !GENERIC_HOST_PREFIXES.has(label.toLowerCase()));
    if (identifying) return identifying;
    return labels[0].length >= labels[1].length ? labels[0] : labels[1];
}

function FolderIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M2 4.5A1.5 1.5 0 0 1 3.5 3h3l1.4 1.5h4.6A1.5 1.5 0 0 1 14 6v5.5a1.5 1.5 0 0 1-1.5 1.5h-9A1.5 1.5 0 0 1 2 11.5v-7Z" />
        </svg>
    );
}

function DownloadIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M8 2.5v7.5m0 0-3-3m3 3 3-3M2.5 12.5h11" />
        </svg>
    );
}

function LinkIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M6.5 9.5 9.5 6.5M5 7.5 3.5 9a2.5 2.5 0 1 0 3.5 3.5L8.5 11M11 8.5l1.5-1.5A2.5 2.5 0 1 0 9 3.5L7.5 5" />
        </svg>
    );
}

function NzbIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M4 2.5h5l3 3v8a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1v-10a1 1 0 0 1 1-1Z" />
            <path d="M9 2.5v3h3" />
        </svg>
    );
}

function HealthIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M2 8h2.5l1.5-4 2.5 8 1.8-4H14" />
        </svg>
    );
}

function LogsIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M3 4h10M3 8h10M3 12h6" />
        </svg>
    );
}

function TrashIcon() {
    return (
        <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M2.5 4.5h11M6 4.5V3a1 1 0 0 1 1-1h2a1 1 0 0 1 1 1v1.5M4.5 4.5l.5 8.5a1 1 0 0 0 1 1h4a1 1 0 0 0 1-1l.5-8.5" />
        </svg>
    );
}
