import type { Route } from "./+types/route";
import styles from "./route.module.css";
import { backendClient, type HealthCheckQueueResponse, type HealthCheckHistoryResponse, type HealthCheckResult } from "~/clients/backend-client.server";
import { HealthStats } from "./components/health-stats/health-stats";
import { recoveryLabel, type Recovery } from "./components/health-result-details";
import { HealthResultExpansion } from "./components/health-result-expansion";
import { loadHealthSnapshot } from "./health-data";
import { loadRecheckProgress, mergePendingRechecks, reconcilePendingRechecks,
    type RecheckProgress, type RecheckRun } from "./recheck-data";
import { RecoveryModal } from "./components/recovery-modal";
import { RecoveryActions } from "./components/recovery-actions";
import { recoveryRequest, type RecoveryPreview } from "./recovery-selection";
import { useCallback, useEffect, useRef, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { Alert, Button, Form, ProgressBar, Table } from "react-bootstrap";
import { useSearchParams } from "react-router";
import { mountedNzbName } from "~/utils/deep-links";

export async function loader() {
    const [history, repaired] = await Promise.all([
        backendClient.getHealthCheckHistory(50, false, { summaryOnly: true }),
        backendClient.getHealthCheckHistory(50, true, { countOnly: true, includeStats: false }),
    ]);
    const recoveries = await backendClient.getHealthRecoveries(history.items.map(item => item.davItemId));
    return { history, repaired, recoveries };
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
                    {item.result === 2 ? "Unverified" : group?.confirmedMissingArticles != null && group.confirmedMissingArticles > 0
                        ? `${group.confirmedMissingArticles.toLocaleString()} missing articles${group.files.length > 1 ? ` · ${group.files.length} files` : ""}`
                        : "Missing articles"}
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
                            : recheckPending ? "Health recheck queued or running" : "Recheck all files in this NZB"}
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
                    title="Stop tracking this repair. Automatic repair stays off for it; manual repair remains available."
                    onClick={() => dismissRecovery(recovery.resultId, recovery.runId)}>
                    Dismiss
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
    const [queue, setQueue] = useState<HealthCheckQueueResponse>({ items: [], totalCount: 0, uncheckedCount: 0 });
    const [history, setHistory] = useState<HealthCheckHistoryResponse>(loaderData.history);
    const [repaired, setRepaired] = useState<HealthCheckHistoryResponse>(loaderData.repaired);
    const [repairedOffset, setRepairedOffset] = useState(0);
    const [issueOffset, setIssueOffset] = useState(0);
    const [rechecks, setRechecks] = useState<RecheckProgress | null>(null);
    const [progressUnavailable, setProgressUnavailable] = useState(false);
    const [recoveries, setRecoveries] = useState<Recovery[]>(loaderData.recoveries);
    const [repairPreview, setRepairPreview] = useState<RecoveryPreview | null>(null);
    // Links from other pages open "Find NZBs to recheck" on a search.
    const [searchParams] = useSearchParams();
    const linkedSearch = searchParams.get("q")?.trim().slice(0, 200) ?? "";
    const [searchInput, setSearchInput] = useState(linkedSearch);
    const [search, setSearch] = useState(linkedSearch);
    const [offset, setOffset] = useState(0);
    const [selected, setSelected] = useState<Set<string>>(new Set());
    const [runNow, setRunNow] = useState(false);
    const [busy, setBusy] = useState(false);
    const [loading, setLoading] = useState(linkedSearch !== "");
    const [queueVisible, setQueueVisible] = useState(linkedSearch !== "");
    const [repairedVisible, setRepairedVisible] = useState(false);
    const [repairedLoading, setRepairedLoading] = useState(false);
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
    const snapshotKey = JSON.stringify({ offset, search, issueOffset, repairedOffset, queueVisible, repairedVisible, refresh });
    // The loader never fetches the recheck finder, so a linked search loads it now.
    const loadedSnapshot = useRef(linkedSearch ? "" : snapshotKey);

    // Live file progress is lightweight and independent of the slower history/library refresh.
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
                const { queue: nextQueue, history: nextHistory, repaired: nextRepaired, recoveries: nextRecoveries } =
                    await loadHealthSnapshot({ offset, search, issueOffset, repairedOffset, queueVisible, repairedVisible }, controller.signal);
                if (controller.signal.aborted) return;
                if (nextQueue && offset > 0 && offset >= nextQueue.totalCount) {
                    setOffset(Math.floor(Math.max(0, nextQueue.totalCount - 1) / 30) * 30);
                    return;
                }
                if (issueOffset > 0 && issueOffset >= nextHistory.totalCount) {
                    setIssueOffset(Math.floor(Math.max(0, nextHistory.totalCount - 1) / 50) * 50);
                    return;
                }
                if (repairedOffset > 0 && repairedOffset >= nextRepaired.totalCount) {
                    setRepairedOffset(Math.floor(Math.max(0, nextRepaired.totalCount - 1) / 50) * 50);
                    return;
                }
                if (nextQueue) {
                    setQueue(nextQueue);
                    setSelected(current => new Set([...current].filter(id => nextQueue.items.some(item => item.id === id))));
                }
                setHistory(nextHistory);
                setRecoveries(nextRecoveries);
                setRepaired(current => repairedVisible ? nextRepaired : { ...current, totalCount: nextRepaired.totalCount });
                loadedSnapshot.current = snapshotKey;
                setLoading(false); setRepairedLoading(false);
            } catch (e) {
                if (!controller.signal.aborted) {
                    setError(e instanceof Error ? e.message : "Health refresh failed.");
                    setLoading(false); setRepairedLoading(false);
                }
            } finally {
                if (!controller.signal.aborted) timer = setTimeout(update, 5000);
            }
        };
        // The loader already supplied this snapshot; don't immediately fetch it again.
        if (loadedSnapshot.current === snapshotKey) timer = setTimeout(update, 5000);
        else update();
        return () => { controller.abort(); clearTimeout(timer); };
    }, [offset, search, refresh, repairedOffset, issueOffset, queueVisible, repairedVisible, snapshotKey]);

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
                    body: JSON.stringify({ action, itemIds: itemIds.slice(offset, offset + 100), runId, runNow }),
                });
                const result = await response.json();
                if (!response.ok || result.status !== true) throw new Error(result.error || "Recheck request failed.");
                if (action === "enqueue")
                    setPendingRechecks(current => mergePendingRechecks(current, result.jobs as RecheckRun[]));
            }
            if (action === "enqueue") {
                setSelected(new Set());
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
        if (busy || !window.confirm("Stop tracking this replacement? Automatic repair will stay disabled for this scope; manual replacement remains available. This does not cancel downloads in Arr.")) return;
        setBusy(true); setError(null);
        try {
            const response = await fetch("/api/health-recoveries", {
                method: "POST", headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ action: "dismiss", resultId, previousRunId: runId }),
            });
            const result = await response.json();
            if (!response.ok || result.status !== true)
                throw new Error(result.error || "Could not dismiss replacement.");
            setRecoveries(current => current.filter(job => job.runId !== runId));
            setRefresh(value => value + 1);
        } catch (e) { actionFailed(e, "Could not dismiss replacement."); }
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
    const changePage = (next: number) => { setOffset(next); setSelected(new Set()); setLoading(true); };
    const active = rechecks?.activeJob;
    const pendingRecheckIds = new Set([...submittingRechecks, ...pendingRechecks.map(run => run.davItemId)]);
    const requestedCheckRunning = pendingRechecks.some(run => run.runId === active?.runId);
    const recheckFeedbackText = submittingRechecks.length > 0
        ? submittingRechecks.length === 1 ? "Queueing health recheck…" : `Queueing ${submittingRechecks.length} health rechecks…`
        : pendingRechecks.length === 0 ? null
        : requestedCheckRunning
            ? pendingRechecks.length === 1 ? "Health recheck running…" : `${pendingRechecks.length} health rechecks remaining; one is running.`
            : pendingRechecks.length === 1 ? "Health recheck queued. Waiting for progress…"
                : `${pendingRechecks.length} health rechecks queued. Waiting for progress…`;
    return <div className={styles.container}>
        {repairPreview && <RecoveryModal key={repairPreview.resultId} preview={repairPreview}
            onClose={() => setRepairPreview(null)}
            onRecovered={() => { setRepairPreview(null); setRefresh(value => value + 1); }} />}
        <div className={styles.section}>
            <h2>Health checks</h2>
            {error && <Alert ref={errorRef} variant="danger" dismissible onClose={() => setError(null)}>{error}</Alert>}
            {recheckFeedbackText && <Alert variant="info" role="status">{recheckFeedbackText}</Alert>}
        </div>
        <div className={styles.section}><HealthStats stats={history.stats} attentionCount={history.totalCount} resolvedCount={repaired.totalCount} /></div>
        <div className={styles.section}>
            <h3>Active health check</h3>
            {progressUnavailable && <Alert variant="warning">Progress updates unavailable. Showing the last update.</Alert>}
            {active ? <>
                <div className="d-flex flex-wrap justify-content-between align-items-center gap-3 mb-3">
                    <div style={{ overflowWrap: "anywhere" }}><strong>{active.path.split("/").at(-1)}</strong>
                        {active.statusText !== "Checking" && <div>{active.statusText}</div>}
                    </div>
                    <Button size="sm" variant="outline-secondary" disabled={busy}
                        onClick={() => command("cancel", [active.davItemId], active.runId)}>Cancel check</Button>
                </div>
                {active.totalSegments > 0 ? <>
                    <ProgressBar aria-label="Current file health check progress" now={active.checkedSegments} max={active.totalSegments} />
                    <p className="mt-2">{active.checkedSegments.toLocaleString()} / {active.totalSegments.toLocaleString()} articles checked in this file</p>
                </> : <p>Preparing check…</p>}
            </> : <p>{rechecks ? "No health check is running." : "Loading active check…"}
                {rechecks && rechecks.schedulerState !== "Ready" && <> {rechecks.schedulerState}.</>}
            </p>}
        </div>
        <div className={styles.section}>
            <h3>Health issues</h3>
            <Table responsive className={styles.issueTable}><thead><tr><th>NZB</th><th>Status</th><th>Action</th></tr></thead>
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
            </Table>
            {history.items.length === 0 && <p>No health issues found.</p>}
            <div className="d-flex gap-3 align-items-center">
                <Button variant="outline-secondary" disabled={issueOffset === 0}
                    onClick={() => setIssueOffset(Math.max(0, issueOffset - 50))}>Previous</Button>
                <span>{history.totalCount === 0 ? 0 : issueOffset + 1}–{issueOffset + history.items.length} of {history.totalCount} NZBs</span>
                <Button variant="outline-secondary" disabled={issueOffset + history.items.length >= history.totalCount}
                    onClick={() => setIssueOffset(issueOffset + 50)}>Next</Button>
            </div>
        </div>
        <details className={styles.section} open={repairedVisible} onToggle={event => {
            const open = event.currentTarget.open;
            if (open === repairedVisible) return;
            setRepairedVisible(open);
            if (open) setRepairedLoading(true);
        }}>
            <summary>Repaired / replaced ({repaired.totalCount})</summary>
            {repairedVisible && <>
            {repairedLoading && <p role="status">Loading replacements…</p>}
            <Table responsive aria-busy={repairedLoading} className={styles.issueTable}><thead><tr><th>NZB</th><th>Status</th><th>Action</th></tr></thead>
                <tbody>{!repairedLoading && repaired.items.map(item => <HealthResultRow key={item.id} item={item} busy={busy} recheckPending={false} revision={refresh}
                    recovery={recoveries.find(x => x.resultId === item.id) ?? recoveries.find(x => x.davItemId === item.davItemId)}
                    dismissRecovery={dismissRecovery} recheck={() => {}} recover={() => {}} />)}</tbody>
            </Table>
            {!repairedLoading && repaired.items.length === 0 && <p>No confirmed replacements yet.</p>}
            <div className="d-flex gap-3 align-items-center">
                <Button variant="outline-secondary" disabled={repairedLoading || repairedOffset === 0}
                    onClick={() => { setRepairedLoading(true); setRepairedOffset(Math.max(0, repairedOffset - 50)); }}>Previous</Button>
                <span>{repaired.totalCount === 0 ? 0 : repairedOffset + 1}–{repairedOffset + repaired.items.length} of {repaired.totalCount}</span>
                <Button variant="outline-secondary" disabled={repairedLoading || repairedOffset + repaired.items.length >= repaired.totalCount}
                    onClick={() => { setRepairedLoading(true); setRepairedOffset(repairedOffset + 50); }}>Next</Button>
            </div>
            </>}
        </details>
        <details className={styles.section} open={queueVisible} onToggle={event => {
            const open = event.currentTarget.open;
            if (open === queueVisible) return;
            setQueueVisible(open);
            if (open) setLoading(true);
        }}>
            <summary>Find NZBs to recheck</summary>
            {queueVisible && <div className="mt-3">
                {loading && <p role="status">Loading files…</p>}
                <Form className="d-flex gap-2 mb-3" onSubmit={e => {
                    e.preventDefault(); setSearch(searchInput); changePage(0); setRefresh(x => x + 1);
                }}>
                    <Form.Control aria-label="Search NZBs or paths" placeholder="Search NZBs or paths" maxLength={200}
                        value={searchInput} onChange={e => setSearchInput(e.target.value)} />
                    <Button type="submit" variant="outline-secondary">Search</Button>
                </Form>
                <div className="d-flex flex-wrap align-items-center gap-3 mb-3">
                    <Button disabled={busy || loading || selected.size === 0}
                        onClick={() => command("enqueue", [...selected])}>Recheck selected ({selected.size})</Button>
                    <Form.Check id="health-run-now" label="Run outside scheduled hours"
                        checked={runNow} onChange={e => setRunNow(e.target.checked)} />
                    <span>{queue.uncheckedCount.toLocaleString()} files awaiting an initial check</span>
                </div>
                <Table responsive aria-busy={loading} className={styles.queueTable}>
                    <thead><tr><th><Form.Check aria-label="Select this page" disabled={loading || queue.items.length === 0}
                        checked={queue.items.length > 0 && queue.items.every(x => selected.has(x.id))}
                        onChange={e => setSelected(e.target.checked ? new Set(queue.items.map(x => x.id)) : new Set())} /></th>
                        <th>NZB</th><th>Last attempt</th></tr></thead>
                    <tbody>{queue.items.map(item => <tr key={item.id}>
                        <td><Form.Check aria-label={`Select ${item.name}`} disabled={loading} checked={selected.has(item.id)}
                            onChange={e => setSelected(current => { const next = new Set(current); if (e.target.checked) next.add(item.id); else next.delete(item.id); return next; })} /></td>
                        <td className={styles.queueName}><NzbName path={item.path} /></td>
                        <td className={styles.queueDate}><span className={styles.mobileLabel}>Last attempt </span>{date(item.lastHealthCheck)}</td>
                    </tr>)}</tbody>
                </Table>
                {!loading && queue.items.length === 0 && <p>No matching files.</p>}
                <div className="d-flex gap-3 align-items-center">
                    <Button variant="outline-secondary" disabled={loading || offset === 0} onClick={() => changePage(Math.max(0, offset - 30))}>Previous</Button>
                    <span>{queue.totalCount === 0 ? 0 : offset + 1}–{offset + queue.items.length} of {queue.totalCount}</span>
                    <Button variant="outline-secondary" disabled={loading || offset + queue.items.length >= queue.totalCount} onClick={() => changePage(offset + 30)}>Next</Button>
                </div>
            </div>}
        </details>
    </div>;
}
