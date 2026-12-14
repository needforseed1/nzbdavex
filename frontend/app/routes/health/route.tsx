import type { Route } from "./+types/route";
import styles from "./route.module.css";
import { backendClient, type HealthCheckHistoryResponse, type HealthCheckResult, type HealthCheckUpcomingResponse } from "~/clients/backend-client.server";
import { HealthStats } from "./components/health-stats/health-stats";
import { recoveryLabel, type Recovery } from "./components/health-result-details";
import { HealthResultExpansion } from "./components/health-result-expansion";
import { formatUpcomingFiles, formatUpcomingSummary, formatUpcomingWhen, loadHealthSnapshot, type UpcomingScope } from "./health-data";
import { loadRecheckProgress, mergePendingRechecks, reconcilePendingRechecks,
    type RecheckProgress, type RecheckRun } from "./recheck-data";
import { RecoveryModal } from "./components/recovery-modal";
import { RecoveryActions } from "./components/recovery-actions";
import { recoveryRequest, type RecoveryPreview } from "./recovery-selection";
import { useCallback, useEffect, useRef, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { Alert, Button, ProgressBar, Table } from "react-bootstrap";
import { mountedNzbName } from "~/utils/deep-links";

export async function loader() {
    const [history, repaired, upcoming] = await Promise.all([
        backendClient.getHealthCheckHistory(50, false, { summaryOnly: true }),
        backendClient.getHealthCheckHistory(50, true, { countOnly: true, includeStats: false }),
        backendClient.getHealthCheckUpcoming({ summaryOnly: true, scope: "24h" }),
    ]);
    const recoveries = await backendClient.getHealthRecoveries(history.items.map(item => item.davItemId));
    return { history, repaired, upcoming, recoveries };
}

const date = (value: string | null) => value ? new Date(value).toLocaleString() : "Never";
function NzbName({ path }: { path: string }) {
    return <span title={path}>{mountedNzbName(path)}</span>;
}

function HealthResultRow({ item, busy, recheck, recheckPending, recovery, recover, relatedRecoveries = [], retryRecovery, dismissRecovery, removeStreamed, revision }: {
    item: HealthCheckResult; busy: boolean; revision: number; recheck: () => void; recheckPending: boolean;
    recovery?: Recovery; recover: (resultId: string) => void;
    relatedRecoveries?: Recovery[]; retryRecovery?: (resultId: string) => void;
    dismissRecovery?: (resultId: string, runId: string) => void;
    removeStreamed?: (jobId: string) => void;
}) {
    const [expanded, setExpanded] = useState(false);
    const detailsId = `health-details-${item.id}`;
    const group = item.issueGroup;
    const latest = item.latestCheck ?? item;
    const newRecoveryResultId = group ? group.newRecoveryResultId
        : !recovery && item.result === 1 ? item.id : null;
    // Saved deletion targets pin the group result; preflight failures use the latest verdict.
    const retryRecoveryTarget = recovery && { resultId: item.id, canRetry: recovery.canRetry && item.result === 1 };
    const hasRecheckFiles = group === undefined || group === null || group.fileIds.length > 0;
    const replaced = recovery?.state === "Replaced" || item.repairStatus === 4;
    const streamedJobId = group?.streamedJobId ?? null;
    const otherRecoveries = relatedRecoveries.filter(job => job.runId !== recovery?.runId);
    const statusLabel = streamedJobId ? "Streamed download"
        : relatedRecoveries.length > 1
        ? `${relatedRecoveries.length} episode repairs · ${relatedRecoveries.filter(job => job.state === "Replaced").length} repaired · ${relatedRecoveries.filter(job => job.canRetry || job.state === "Attention").length} need attention`
        : recovery ? recoveryLabel(recovery.state)
        : relatedRecoveries.length === 1 ? recoveryLabel(relatedRecoveries[0].state)
        : replaced ? "Repaired" : "Details";
    return <>
        <tr className={styles.issueRow}>
            <td className={styles.issueName}>{recovery?.scope === "Episode"
                ? <span title={item.path}>{item.path.split("/").at(-1)}</span> : <NzbName path={item.path} />}</td>
            <td className={styles.issueStatus}>
                {!replaced && <div className={styles.reasonSummary}>
                    {latest.result === 0 ? "Latest check healthy" : latest.result === 2 ? "Unverified" : "Missing articles"}
                </div>}
                <button type="button" className={styles.detailsToggle}
                    aria-label={`${statusLabel} — ${expanded ? "Hide details" : "Show details"}`}
                    aria-expanded={expanded} aria-controls={detailsId}
                    onClick={() => setExpanded(value => !value)}>
                    {statusLabel}
                    <svg className={`${styles.detailsChevron} ${expanded ? styles.detailsChevronOpen : ""}`}
                        viewBox="0 0 16 16" aria-hidden="true">
                        <path d="m4 6 4 4 4-4" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />
                    </svg>
                </button>
            </td>
            <td className={styles.issueActions}><div className={styles.rowActions}>
                {!replaced && <>
                    <Button size="sm" variant="secondary" className={styles.actionButton}
                        title={!hasRecheckFiles ? "No mounted files remain to recheck"
                            : recheckPending ? "Health recheck queued or running" : "Check every article in all files in this NZB"}
                        disabled={busy || recheckPending || !hasRecheckFiles || item.repairStatus === 1 || item.repairStatus === 2} onClick={recheck}>
                        {recheckPending ? "Queued" : "Recheck"}
                    </Button>
                    {streamedJobId ? <Button size="sm" variant="secondary" className={styles.actionButton}
                        title="No Arr knows this file. Remove the download so the next play fetches it again."
                        disabled={busy || !removeStreamed} onClick={() => removeStreamed?.(streamedJobId)}>
                        Remove
                    </Button> : <RecoveryActions newRecoveryResultId={newRecoveryResultId} recovery={retryRecoveryTarget}
                        busy={busy} onRecover={recover} className={styles.actionButton} />}
                </>}
                {recovery?.canDismiss && dismissRecovery && <Button size="sm" variant="secondary"
                    className={styles.actionButton} disabled={busy}
                    title="Keep the file and health result. Stop monitoring this attempt and disable automatic repair for this selection."
                    onClick={() => dismissRecovery(recovery.resultId, recovery.runId)}>
                    Stop tracking
                </Button>}
            </div></td>
        </tr>
        {expanded && <tr className={styles.detailsRow}><td colSpan={3}>
            <HealthResultExpansion id={detailsId} item={item} recovery={recovery} revision={revision}
                otherRecoveries={otherRecoveries} replaced={replaced} busy={busy} retryRecovery={retryRecovery}
                dismissRecovery={dismissRecovery} />
        </td></tr>}
    </>;
}

export default function Health({ loaderData }: Route.ComponentProps) {
    const [history, setHistory] = useState<HealthCheckHistoryResponse>(loaderData.history);
    const [repaired, setRepaired] = useState<HealthCheckHistoryResponse>(loaderData.repaired);
    const [upcoming, setUpcoming] = useState<HealthCheckUpcomingResponse>(loaderData.upcoming);
    const [repairedOffset, setRepairedOffset] = useState(0);
    const [issueOffset, setIssueOffset] = useState(0);
    const [upcomingOffset, setUpcomingOffset] = useState(0);
    const [upcomingScope, setUpcomingScope] = useState<UpcomingScope>("24h");
    const [rechecks, setRechecks] = useState<RecheckProgress | null>(null);
    const [progressUnavailable, setProgressUnavailable] = useState(false);
    const [recoveries, setRecoveries] = useState<Recovery[]>(loaderData.recoveries);
    const [repairPreview, setRepairPreview] = useState<RecoveryPreview | null>(null);
    const [busy, setBusy] = useState(false);
    const [repairedVisible, setRepairedVisible] = useState(false);
    const [repairedLoading, setRepairedLoading] = useState(false);
    const [upcomingVisible, setUpcomingVisible] = useState(false);
    const [upcomingLoading, setUpcomingLoading] = useState(false);
    const [error, setError] = useState<string | null>(null);
    // Row actions sit far below the page alert. Reveal their failures instead of appearing to do nothing.
    const errorRef = useRef<HTMLDivElement>(null);
    const [revealError, setRevealError] = useState(0);
    const actionFailed = (e: unknown, fallback: string) => {
        setError(e instanceof Error ? e.message : fallback);
        setRevealError(value => value + 1);
    };
    useEffect(() => {
        if (revealError > 0) errorRef.current?.scrollIntoView({ behavior: "smooth", block: "center" });
    }, [revealError]);
    const [pendingRechecks, setPendingRechecks] = useState<RecheckRun[]>([]);
    const [submittingRechecks, setSubmittingRechecks] = useState<string[]>([]);
    const pendingRechecksRef = useRef(pendingRechecks);
    pendingRechecksRef.current = pendingRechecks;
    const [refresh, setRefresh] = useState(0);
    const lastEventRefresh = useRef(Date.now());
    const snapshotKey = JSON.stringify({
        issueOffset, repairedOffset, upcomingOffset, upcomingScope,
        repairedVisible, upcomingVisible, refresh,
    });
    const loadedSnapshot = useRef(snapshotKey);

    // Live file progress is lightweight and independent of the slower history refresh.
    useEffect(() => {
        const controller = new AbortController();
        let timer: ReturnType<typeof setTimeout>;
        const update = async () => {
            try {
                const { progress, requestedRunIds, jobs } = await loadRecheckProgress(pendingRechecksRef.current,
                    AbortSignal.any([controller.signal, AbortSignal.timeout(5000)]));
                if (!controller.signal.aborted) {
                    setRechecks(progress); setProgressUnavailable(false);
                    setPendingRechecks(current => reconcilePendingRechecks(current, requestedRunIds, jobs));
                }
            } catch {
                if (!controller.signal.aborted) setProgressUnavailable(true);
            } finally {
                if (!controller.signal.aborted) timer = setTimeout(update, 1000);
            }
        };
        update();
        return () => { controller.abort(); clearTimeout(timer); };
    }, []);

    // Refresh authoritative snapshots after completion and on reconnect. Polling
    // also repairs missed events and supplies persisted progress after a reload.
    useEffect(() => {
        const controller = new AbortController();
        let timer: ReturnType<typeof setTimeout>;
        const update = async () => {
            try {
                const { history: nextHistory, repaired: nextRepaired, upcoming: nextUpcoming, recoveries: nextRecoveries } =
                    await loadHealthSnapshot({
                        issueOffset, repairedOffset, upcomingOffset, upcomingScope,
                        repairedVisible, upcomingVisible,
                    }, controller.signal);
                if (controller.signal.aborted) return;
                if (issueOffset > 0 && issueOffset >= nextHistory.totalCount) {
                    setIssueOffset(Math.floor(Math.max(0, nextHistory.totalCount - 1) / 50) * 50);
                    return;
                }
                if (repairedOffset > 0 && repairedOffset >= nextRepaired.totalCount) {
                    setRepairedOffset(Math.floor(Math.max(0, nextRepaired.totalCount - 1) / 50) * 50);
                    return;
                }
                if (upcomingVisible && upcomingOffset > 0 && upcomingOffset >= nextUpcoming.totalCount) {
                    setUpcomingOffset(Math.floor(Math.max(0, nextUpcoming.totalCount - 1) / 30) * 30);
                    return;
                }
                setHistory(nextHistory);
                setRecoveries(nextRecoveries);
                setRepaired(current => repairedVisible ? nextRepaired : { ...current, totalCount: nextRepaired.totalCount });
                setUpcoming(current => upcomingVisible ? nextUpcoming : {
                    ...current,
                    automaticEnabled: nextUpcoming.automaticEnabled,
                    dueNow: nextUpcoming.dueNow,
                    next24Hours: nextUpcoming.next24Hours,
                    totalCount: nextUpcoming.totalCount,
                });
                loadedSnapshot.current = snapshotKey;
                setRepairedLoading(false); setUpcomingLoading(false);
            } catch (e) {
                if (!controller.signal.aborted) {
                    setError(e instanceof Error ? e.message : "Health refresh failed.");
                    setRepairedLoading(false); setUpcomingLoading(false);
                }
            } finally {
                if (!controller.signal.aborted) timer = setTimeout(update, 5000);
            }
        };
        // The loader already supplied this snapshot; don't immediately fetch it again.
        if (loadedSnapshot.current === snapshotKey) timer = setTimeout(update, 5000);
        else update();
        return () => { controller.abort(); clearTimeout(timer); };
    }, [refresh, repairedOffset, issueOffset, upcomingOffset, upcomingScope, repairedVisible, upcomingVisible, snapshotKey]);

    const onMessage = useCallback((topic: string) => {
        if (topic === "hs" && Date.now() - lastEventRefresh.current > 2000) {
            lastEventRefresh.current = Date.now();
            setRefresh(x => x + 1);
        }
    }, []);
    useEffect(() => {
        let connected = false;
        return connectWebsocket(ws => {
            ws.onmessage = receiveMessage(onMessage);
            ws.onopen = () => {
                ws.send(JSON.stringify({ hs: "event" }));
                if (connected) setRefresh(x => x + 1);
                connected = true;
            };
        });
    }, [onMessage]);

    const command = async (action: string, itemIds: string[], runId?: string) => {
        setBusy(true); setError(null);
        if (action === "enqueue") setSubmittingRechecks(itemIds);
        try {
            if (itemIds.length === 0) throw new Error("No mounted files remain to recheck. Refresh health checks.");
            for (let offset = 0; offset < itemIds.length; offset += 100) {
                const response = await fetch("/api/health-rechecks", {
                    method: "POST", headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ action, itemIds: itemIds.slice(offset, offset + 100), runId }),
                });
                const result = await response.json();
                if (!response.ok || result.status !== true) throw new Error(result.error || "Recheck request failed.");
                if (action === "enqueue")
                    setPendingRechecks(current => mergePendingRechecks(current, result.jobs as RecheckRun[]));
            }
            setRefresh(x => x + 1);
        } catch (e) {
            actionFailed(e, "Recheck request failed.");
        }
        finally { setBusy(false); if (action === "enqueue") setSubmittingRechecks([]); }
    };
    const repair = async (resultId: string) => {
        if (busy) return;
        setBusy(true); setError(null);
        try {
            const response = await fetch(`/api/health-recoveries?previewResultId=${encodeURIComponent(resultId)}`);
            const result = await response.json();
            if (!response.ok || result.status !== true || !result.preview)
                throw new Error(result.error || "Could not load repair options.");
            const preview = result.preview as RecoveryPreview;
            if (preview.isSeasonPack) {
                setRepairPreview(preview);
                return;
            }
            const request = recoveryRequest(preview, "episode", new Set([preview.resultId]));
            if (!request) throw new Error("This file is no longer available for repair. Refresh health checks.");
            const submission = await fetch("/api/health-recoveries", {
                method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(request),
            });
            const outcome = await submission.json();
            if (!submission.ok || outcome.status !== true) throw new Error(outcome.error || "Recovery request failed.");
            setRefresh(value => value + 1);
        } catch (e) { actionFailed(e, "Recovery request failed."); }
        finally { setBusy(false); }
    };
    const dismissRecovery = async (resultId: string, runId: string) => {
        if (busy || !window.confirm("Stop tracking this repair? The file and health result will stay. This discards the saved repair target and disables automatic repair for this selection. Downloads in Arr will continue.")) return;
        setBusy(true); setError(null);
        try {
            const response = await fetch("/api/health-recoveries", {
                method: "POST", headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ action: "dismiss", resultId, previousRunId: runId }),
            });
            const result = await response.json();
            if (!response.ok || result.status !== true)
                throw new Error(result.error || "Could not stop tracking this repair.");
            setRefresh(value => value + 1);
            if (!result.dismissed) throw new Error("The repair changed. Review its current status before trying again.");
            setRecoveries(current => current.filter(job => job.runId !== runId));
        } catch (e) { actionFailed(e, "Could not stop tracking this repair."); }
        finally { setBusy(false); }
    };
    const removeStreamed = async (jobId: string) => {
        if (busy || !window.confirm("Remove this streamed download? Its files are removed from nzbdavex, and the next play searches for it again. A season pack is removed as a whole.")) return;
        setBusy(true); setError(null);
        try {
            const response = await fetch("/api?mode=history&name=delete&del_completed_files=1", {
                method: "POST", headers: { "Content-Type": "application/json;charset=UTF-8" },
                body: JSON.stringify({ nzo_ids: [jobId] }),
            });
            const result = await response.json();
            if (!response.ok || result.status !== true)
                throw new Error(result.error || "Could not remove the streamed download.");
            setRefresh(value => value + 1);
        } catch (e) { actionFailed(e, "Could not remove the streamed download."); }
        finally { setBusy(false); }
    };

    const active = rechecks?.activeJob;
    const schedulerPill = active ? active.statusText : rechecks ? rechecks.schedulerState : "Loading…";
    const pendingRecheckIds = new Set([...submittingRechecks, ...pendingRechecks.map(run => run.davItemId)]);
    const requestedCheckRunning = pendingRechecks.some(run => run.runId === active?.runId);
    const recheckFeedbackText = submittingRechecks.length > 0
        ? submittingRechecks.length === 1 ? "Queueing health recheck…" : `Queueing ${submittingRechecks.length} health rechecks…`
        : pendingRechecks.length === 0 ? null
        : requestedCheckRunning
            ? pendingRechecks.length === 1 ? "Health recheck running…" : `${pendingRechecks.length} health rechecks remaining; one is running.`
            : pendingRechecks.length === 1 ? "Health recheck queued. Waiting for progress…"
                : `${pendingRechecks.length} health rechecks queued. Waiting for progress…`;
    const showUpcomingSection = upcoming.automaticEnabled || upcoming.dueNow.nzbCount > 0;
    const showIssuePager = history.totalCount > 50 || issueOffset > 0;
    const showRepairedPager = repaired.totalCount > 50 || repairedOffset > 0;
    const showUpcomingPager = upcoming.totalCount > 30 || upcomingOffset > 0;

    return <div className={styles.container}>
        {repairPreview && <RecoveryModal key={repairPreview.resultId} preview={repairPreview}
            onClose={() => setRepairPreview(null)}
            onRecovered={() => { setRepairPreview(null); setRefresh(value => value + 1); }} />}
        <div className={styles.pageHeader}>
            <h2 className={styles.pageTitle}>Health checks</h2>
            {error && <Alert ref={errorRef} variant="danger" className="mb-0" dismissible onClose={() => setError(null)}>{error}</Alert>}
            {recheckFeedbackText && <Alert variant="info" className="mb-0" role="status">{recheckFeedbackText}</Alert>}
        </div>

        <HealthStats stats={history.stats} attentionCount={history.totalCount} resolvedCount={repaired.totalCount} />

        <section className={styles.card}>
            <div className={styles.cardHeader}>
                <h3 className={styles.cardTitle}>Active health check</h3>
                <span className={styles.statusPill}>{schedulerPill}</span>
            </div>
            {progressUnavailable && <Alert variant="warning" className="py-2 mb-3">Progress updates unavailable. Showing the last update.</Alert>}
            {active ? <>
                <div className={styles.activeHeader}>
                    <div>
                        <div className={styles.activeFile} title={active.path}>{active.path.split("/").at(-1)}</div>
                        {active.statusText !== "Checking" && <div className={styles.activePause}>{active.statusText}</div>}
                    </div>
                    <Button size="sm" variant="outline-secondary" disabled={busy}
                        onClick={() => command("cancel", [active.davItemId], active.runId)}>Cancel check</Button>
                </div>
                {active.totalSegments > 0 ? <>
                    <ProgressBar aria-label="Current file health check progress" now={active.checkedSegments} max={active.totalSegments} />
                    <p className={styles.activeMeta}>{active.checkedSegments.toLocaleString()} / {active.totalSegments.toLocaleString()} articles checked in this file</p>
                </> : <p className={styles.mutedText}>Preparing check…</p>}
            </> : <p className={styles.mutedText}>
                {rechecks ? "No health check is running." : "Loading active check…"}
            </p>}
            {showUpcomingSection && <details className={styles.queueDivider} open={upcomingVisible} onToggle={event => {
                const open = event.currentTarget.open;
                if (open === upcomingVisible) return;
                setUpcomingVisible(open);
                if (open) setUpcomingLoading(true);
            }}>
                <summary className={styles.upcomingSummary}>
                    Queued for check{" "}
                    <span className={styles.upcomingCounts}>
                        — {formatUpcomingSummary(upcoming)}
                    </span>
                </summary>
                {upcomingVisible && <div className="mt-3">
                    {((upcoming.dueNow.nzbCount > 0 && upcoming.next24Hours.nzbCount > 0) || upcomingScope === "due") && (
                        <div className={`${styles.upcomingControls} mb-3`}>
                            <Button size="sm" variant={upcomingScope === "24h" ? "secondary" : "outline-secondary"}
                                disabled={upcomingLoading}
                                onClick={() => { if (upcomingScope !== "24h") { setUpcomingLoading(true); setUpcomingOffset(0); setUpcomingScope("24h"); } }}>
                                All (next 24h)
                            </Button>
                            <Button size="sm" variant={upcomingScope === "due" ? "secondary" : "outline-secondary"}
                                disabled={upcomingLoading}
                                onClick={() => { if (upcomingScope !== "due") { setUpcomingLoading(true); setUpcomingOffset(0); setUpcomingScope("due"); } }}>
                                Waiting now ({upcoming.dueNow.nzbCount.toLocaleString()})
                            </Button>
                        </div>
                    )}
                    {upcomingLoading && <p className={styles.mutedText} role="status">Loading queued checks…</p>}
                    {!upcomingLoading && upcoming.items.length > 0 && <Table responsive className={`${styles.upcomingTable} mb-0`}>
                        <thead><tr><th>NZB</th><th>Files / Size</th><th>Schedule</th></tr></thead>
                        <tbody>{upcoming.items.map(item => <tr key={item.groupKey}>
                            <td className={styles.upcomingName}><NzbName path={item.path} /></td>
                            <td className={styles.upcomingMeta}>{formatUpcomingFiles(item)}</td>
                            <td className={styles.upcomingMeta} title={item.nextCheckAt ? date(item.nextCheckAt) : undefined}>
                                {formatUpcomingWhen(item)}
                            </td>
                        </tr>)}</tbody>
                    </Table>}
                    {!upcomingLoading && upcoming.items.length === 0 && <p className={styles.mutedText}>
                        {upcomingScope === "due" ? "No NZBs are waiting for a health check right now." : "Nothing scheduled for a health check in the next 24 hours."}
                    </p>}
                    {showUpcomingPager && <div className={styles.pager}>
                        <Button size="sm" variant="outline-secondary" disabled={upcomingLoading || upcomingOffset === 0}
                            onClick={() => { setUpcomingLoading(true); setUpcomingOffset(Math.max(0, upcomingOffset - 30)); }}>Previous</Button>
                        <span>{upcoming.totalCount === 0 ? 0 : upcomingOffset + 1}–{upcomingOffset + upcoming.items.length} of {upcoming.totalCount} NZBs</span>
                        <Button size="sm" variant="outline-secondary" disabled={upcomingLoading || upcomingOffset + upcoming.items.length >= upcoming.totalCount}
                            onClick={() => { setUpcomingLoading(true); setUpcomingOffset(upcomingOffset + 30); }}>Next</Button>
                    </div>}
                </div>}
            </details>}
        </section>

        <section className={styles.card}>
            <div className={styles.cardHeader}>
                <h3 className={styles.cardTitle}>Health issues</h3>
                <span className={styles.statusPill}>
                    {history.totalCount.toLocaleString()} {history.totalCount === 1 ? "NZB" : "NZBs"}
                </span>
            </div>
            {history.items.length > 0 ? <Table responsive className={`${styles.issueTable} mb-0`}>
                <thead><tr><th>NZB</th><th>Status</th><th>Action</th></tr></thead>
                <tbody>{history.items.map(item => {
                    const recovery = recoveries.find(x => x.davItemId === item.davItemId);
                    const relatedRecoveries = recoveries.filter(x => x.scope === "Episode"
                        && !!item.nzbBlobId && x.sourceNzbId === item.nzbBlobId);
                    const recheckIds = item.issueGroup?.fileIds ?? [item.davItemId];
                    const recheckPending = recheckIds.some(id => pendingRecheckIds.has(id));
                    return <HealthResultRow key={item.id} item={item} busy={busy} recheckPending={recheckPending}
                        recovery={recovery} revision={refresh}
                        relatedRecoveries={relatedRecoveries} retryRecovery={repair} dismissRecovery={dismissRecovery}
                        removeStreamed={removeStreamed}
                        recheck={() => command("enqueue", recheckIds)} recover={repair} />;
                })}</tbody>
            </Table> : <p className={styles.mutedText}>No health issues found.</p>}
            {showIssuePager && <div className={styles.pager}>
                <Button size="sm" variant="outline-secondary" disabled={issueOffset === 0}
                    onClick={() => setIssueOffset(Math.max(0, issueOffset - 50))}>Previous</Button>
                <span>{history.totalCount === 0 ? 0 : issueOffset + 1}–{issueOffset + history.items.length} of {history.totalCount} NZBs</span>
                <Button size="sm" variant="outline-secondary" disabled={issueOffset + history.items.length >= history.totalCount}
                    onClick={() => setIssueOffset(issueOffset + 50)}>Next</Button>
            </div>}
        </section>

        <details className={`${styles.card} ${styles.disclosureCard}`} open={repairedVisible} onToggle={event => {
            const open = event.currentTarget.open;
            if (open === repairedVisible) return;
            setRepairedVisible(open);
            if (open) setRepairedLoading(true);
        }}>
            <summary>
                <span className={styles.disclosureTitle}>
                    <svg className={styles.disclosureChevron} viewBox="0 0 16 16" aria-hidden="true">
                        <path d="m4 6 4 4 4-4" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" />
                    </svg>
                    Repaired / replaced
                </span>
                <span className={styles.statusPill}>{repaired.totalCount.toLocaleString()}</span>
            </summary>
            {repairedVisible && <div className={styles.disclosureBody}>
                {repairedLoading && <p className={styles.mutedText} role="status">Loading replacements…</p>}
                {!repairedLoading && repaired.items.length > 0 && <Table responsive className={`${styles.issueTable} mb-0`}>
                    <thead><tr><th>NZB</th><th>Status</th><th>Action</th></tr></thead>
                    <tbody>{repaired.items.map(item => <HealthResultRow key={item.id} item={item} busy={busy} recheckPending={false} revision={refresh}
                        recovery={recoveries.find(x => x.resultId === item.id) ?? recoveries.find(x => x.davItemId === item.davItemId)}
                        dismissRecovery={dismissRecovery} recheck={() => {}} recover={() => {}} />)}</tbody>
                </Table>}
                {!repairedLoading && repaired.items.length === 0 && <p className={styles.mutedText}>No confirmed replacements yet.</p>}
                {showRepairedPager && <div className={styles.pager}>
                    <Button size="sm" variant="outline-secondary" disabled={repairedLoading || repairedOffset === 0}
                        onClick={() => { setRepairedLoading(true); setRepairedOffset(Math.max(0, repairedOffset - 50)); }}>Previous</Button>
                    <span>{repaired.totalCount === 0 ? 0 : repairedOffset + 1}–{repairedOffset + repaired.items.length} of {repaired.totalCount}</span>
                    <Button size="sm" variant="outline-secondary" disabled={repairedLoading || repairedOffset + repaired.items.length >= repaired.totalCount}
                        onClick={() => { setRepairedLoading(true); setRepairedOffset(repairedOffset + 50); }}>Next</Button>
                </div>}
            </div>}
        </details>
    </div>;
}
