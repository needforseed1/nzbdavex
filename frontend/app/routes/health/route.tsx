import type { Route } from "./+types/route";
import styles from "./route.module.css";
import { backendClient, type HealthCheckQueueResponse, type HealthCheckHistoryResponse, type HealthCheckResult } from "~/clients/backend-client.server";
import { HealthStats } from "./components/health-stats/health-stats";
import { useCallback, useEffect, useRef, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { Alert, Button, Form, ProgressBar, Table } from "react-bootstrap";

type Job = {
    davItemId: string; runId: string; path: string; statusText: string;
    checkedSegments: number; totalSegments: number;
};
type Recovery = {
    davItemId: string; resultId: string; runId: string; state: string; message: string;
    releaseTitle: string | null; canRetry: boolean; scope: string; sourceNzbId: string | null;
};
type Recoveries = { status: boolean; items: Recovery[] };

type Rechecks = {
    automaticEnabled: boolean; connections: number; windowEnabled: boolean;
    windowStart: string; windowEnd: string; timezone: string; nextOpening: string | null;
    schedulerState: string; activeJob: Job | null;
};

export async function loader() {
    const [queue, history, repaired] = await Promise.all([
        backendClient.getHealthCheckQueue(30), backendClient.getHealthCheckHistory(50),
        backendClient.getHealthCheckHistory(50, true),
    ]);
    return { queue, history, repaired };
}

const date = (value: string | null) => value ? new Date(value).toLocaleString() : "Never";
const recoveryLabel = (state: string) => ({
    Queued: "Replacement search queued", Searching: "Searching for a replacement…",
    Submitting: "Sending replacement to Arr…", Monitoring: "Waiting for replacement to finish",
    Attention: "Replacement needs attention", Failed: "Replacement failed",
    NoMatch: "No suitable replacement found", Partial: "Replacement incomplete", Replaced: "Repaired",
}[state] ?? "Replacement in progress");

function NzbName({ path }: { path: string }) {
    const parts = path.split("/").filter(Boolean);
    // Mounted files live under /content/<category>/<NZB name>/...
    const name = parts[0] === "content" && parts.length >= 4 ? parts[2] : parts.at(-1) || path;
    return <span title={path}>{name}</span>;
}

function HealthActionIcon({ action }: { action: "details" | "recheck" | "download" }) {
    return <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor"
        strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
        {action === "details" && <><circle cx="12" cy="12" r="9" /><path d="M12 11v6M12 7h.01" /></>}
        {action === "recheck" && <><path d="M20 7h-5m5 0V2M4 17h5m-5 0v5" /><path d="M20 7a9 9 0 0 0-15-2M4 17a9 9 0 0 0 15 2" /></>}
        {action === "download" && <><path d="M12 3v12m-5-5 5 5 5-5M4 16v5h16v-5" /></>}
    </svg>;
}

function HealthResultRow({ item, busy, recheck, recovery, recover }: {
    item: HealthCheckResult; busy: boolean; recheck: () => void; recovery?: Recovery; recover: () => void;
}) {
    const [expanded, setExpanded] = useState(false);
    const detailsId = `health-details-${item.id}`;
    const details = item.details;
    const group = item.issueGroup;
    const replaced = recovery?.state === "Replaced" || item.repairStatus === 4;
    const successMessage = "Replacement verified and imported.";
    return <>
        <tr>
            <td style={{ overflowWrap: "anywhere" }}><NzbName path={item.path} /></td>
            <td>{date(item.createdAt)}</td>
            <td><div className={styles.reasonSummary}>
                {!replaced && item.result === 2 && <strong>Unverified. </strong>}
                {replaced ? successMessage : group && group.confirmedMissingArticles > 0
                    ? `${group.confirmedMissingArticles.toLocaleString()} missing articles across ${group.files.length.toLocaleString()} files`
                    : item.result === 2 ? "Check incomplete. Try rechecking." : "Missing articles found."}</div>
                {recovery && <div className="mt-2" role="status">
                    {!replaced && <div><strong>{recoveryLabel(recovery.state)}</strong>
                        {["Failed", "Attention", "Partial", "NoMatch"].includes(recovery.state) && <> — see Details</>}</div>}
                    {recovery.releaseTitle && <small style={{ overflowWrap: "anywhere" }}>Replacement: {recovery.releaseTitle}</small>}
                </div>}
            </td>
            <td><div className="d-flex flex-wrap gap-2">
                {item.result === 1 && !replaced && (!recovery || recovery.canRetry) && <Button size="sm" variant="outline-warning"
                    disabled={busy} onClick={recover}
                    title="Find a replacement in Arr. Your existing files are kept until it succeeds.">
                    {recovery ? "Retry replacement" : "Find replacement"}
                </Button>}
                <button type="button" className={styles.iconButton}
                    aria-label={expanded ? "Hide details" : "Show details"} title={expanded ? "Hide details" : "Show details"}
                    aria-expanded={expanded} aria-controls={detailsId}
                    onClick={() => setExpanded(value => !value)}><HealthActionIcon action="details" /></button>
                {recovery?.state !== "Replaced" && item.repairStatus !== 1 && item.repairStatus !== 2 && item.repairStatus !== 4 && <button type="button"
                    className={styles.iconButton} aria-label={group ? "Recheck all files in this NZB" : "Recheck"}
                    title={group ? "Recheck all files in this NZB" : "Recheck"}
                    disabled={busy} onClick={recheck}><HealthActionIcon action="recheck" /></button>}
                {item.nzbBlobId
                    ? <a className={styles.iconButton} download
                        aria-label="Download NZB" title="Download NZB"
                        href={`/api/download-nzb?nzbBlobId=${encodeURIComponent(item.nzbBlobId)}`}><HealthActionIcon action="download" /></a>
                    : <span title="The original NZB is no longer available."><button type="button"
                        className={styles.iconButton} aria-label="NZB unavailable" disabled><HealthActionIcon action="download" /></button></span>}
            </div></td>
        </tr>
        {expanded && <tr><td colSpan={4}>
            <section id={detailsId} className={styles.resultDetails} aria-label="Health check details">
                {recovery && !replaced && <div className="mb-3">
                    <h4>{recoveryLabel(recovery.state)}</h4>
                    <p>{recovery.message}</p>
                </div>}
                {group && group.files.length > 0 && <>
                    <h4>Affected files</h4>
                    <p>Known missing articles. Incomplete checks may not show all damage.</p>
                    <Table responsive size="sm"><thead><tr><th>File</th><th>Missing articles</th></tr></thead>
                        <tbody>{group.files.map(file => <tr key={file.davItemId}>
                            <td style={{ overflowWrap: "anywhere" }} title={file.path}>{file.path.split("/").at(-1)}</td>
                            <td style={{ overflowWrap: "anywhere" }}>{file.missingArticleIds.length > 0
                                ? <details><summary>{file.missingArticleIds.length.toLocaleString()}</summary>
                                    {file.missingArticleIds.map(id => <div key={id}><code>{id}</code></div>)}
                                </details> : "Not recorded"}</td>
                        </tr>)}</tbody>
                    </Table>
                </>}
                <details>
                <summary>Technical details</summary>
                <h4 className="mt-3">File check</h4>
                <p className={styles.failureReason}>{item.message || "No failure reason was recorded."}</p>
                {details ? <>
                    <dl className={styles.statsGrid}>
                        <div><dt>Check type</dt><dd>{details.manual ? "Manual recheck" : "Automatic check"}</dd></div>
                        <div><dt>Last active attempt</dt><dd>{(details.durationMs / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} s</dd></div>
                        <div><dt>Articles checked</dt><dd>{details.checkedSegments.toLocaleString()} / {details.totalSegments > 0 ? details.totalSegments.toLocaleString() : "Unknown"}</dd></div>
                        <div><dt>Connection limit</dt><dd>{details.connectionLimit}</dd></div>
                        <div><dt>Resumed after article</dt><dd>{details.resumedFrom.toLocaleString()}</dd></div>
                    </dl>
                    <p>{details.scanComplete ? "Full file scan complete, including missing articles."
                        : "Incomplete or older scan. Recheck for a complete damage assessment."} Time covers the last active attempt.</p>
                    {(details.missingArticleIds?.length || details.missingArticleId) && <div className={styles.failureReason}>
                        <strong>Confirmed missing articles:</strong>
                        {(details.missingArticleIds?.length ? details.missingArticleIds : [details.missingArticleId!])
                            .map(id => <div key={id} style={{ overflowWrap: "anywhere" }}><code>{id}</code></div>)}
                    </div>}
                    {details.errorType && <p><strong>Error:</strong> {details.errorType}</p>}
                    <h4>Provider activity</h4>
                    {details.providers?.length > 0 ? <>
                        <Table responsive size="sm">
                            <thead><tr><th>Provider</th><th>Attempted</th><th>Article replies</th><th>Found</th><th>Missing</th><th>Errors</th><th>Work time</th></tr></thead>
                            <tbody>{details.providers.map(provider => <tr key={provider.providerId}>
                                <td>{provider.host}</td><td>{provider.attempted.toLocaleString()}</td>
                                <td>{provider.received.toLocaleString()}</td><td>{provider.found.toLocaleString()}</td>
                                <td>{provider.missing.toLocaleString()}</td><td>{provider.failures.toLocaleString()}</td>
                                <td>{(provider.workMs / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} s</td>
                            </tr>)}</tbody>
                        </Table>
                        <p>Counts include retries during the last active attempt. A missing response from one provider may be found on another. Work time adds concurrent requests and can exceed elapsed time.</p>
                    </> : <p>No provider activity was captured for this attempt.</p>}
                </> : <p>Detailed statistics were not recorded for this older check. Recheck to capture them.</p>}
                <dl className={styles.fileDetails}>
                    <dt>Checked file</dt><dd>{item.path}</dd>
                    <dt>NZB</dt><dd>{item.nzbName || "Original NZB unavailable"}</dd>
                    <dt>Completed</dt><dd>{date(item.createdAt)}</dd>
                </dl>
                </details>
            </section>
        </td></tr>}
    </>;
}

export default function Health({ loaderData }: Route.ComponentProps) {
    const [queue, setQueue] = useState<HealthCheckQueueResponse>(loaderData.queue);
    const [history, setHistory] = useState<HealthCheckHistoryResponse>(loaderData.history);
    const [repaired, setRepaired] = useState<HealthCheckHistoryResponse>(loaderData.repaired);
    const [repairedOffset, setRepairedOffset] = useState(0);
    const [issueOffset, setIssueOffset] = useState(0);
    const [rechecks, setRechecks] = useState<Rechecks | null>(null);
    const [progressUnavailable, setProgressUnavailable] = useState(false);
    const [recoveries, setRecoveries] = useState<Recovery[]>([]);
    const [searchInput, setSearchInput] = useState("");
    const [search, setSearch] = useState("");
    const [offset, setOffset] = useState(0);
    const [selected, setSelected] = useState<Set<string>>(new Set());
    const [runNow, setRunNow] = useState(false);
    const [busy, setBusy] = useState(false);
    const [loading, setLoading] = useState(false);
    const [error, setError] = useState<string | null>(null);
    const [notice, setNotice] = useState<string | null>(null);
    const [refresh, setRefresh] = useState(0);
    const lastEventRefresh = useRef(0);

    // Live file progress is lightweight and independent of the slower history/library refresh.
    useEffect(() => {
        const controller = new AbortController();
        let timer: ReturnType<typeof setTimeout>;
        const update = async () => {
            try {
                const response = await fetch("/api/health-rechecks?progressOnly=true", {
                    signal: AbortSignal.any([controller.signal, AbortSignal.timeout(5000)]),
                });
                if (!response.ok) throw new Error("Progress unavailable");
                const next = await response.json() as Rechecks;
                if (!controller.signal.aborted) { setRechecks(next); setProgressUnavailable(false); }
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
        const read = async <T,>(url: string): Promise<T> => {
            const response = await fetch(url, { signal: controller.signal });
            if (!response.ok) throw new Error(`Could not refresh health status (${response.status}).`);
            return response.json();
        };
        const update = async () => {
            try {
                const [nextQueue, nextHistory, nextRepaired] = await Promise.all([
                    read<HealthCheckQueueResponse>(`/api/get-health-check-queue?pageSize=30&offset=${offset}&search=${encodeURIComponent(search)}`),
                    read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&offset=${issueOffset}`),
                    read<HealthCheckHistoryResponse>(`/api/get-health-check-history?pageSize=50&repairedOnly=true&offset=${repairedOffset}`),
                ]);
                if (controller.signal.aborted) return;
                if (offset > 0 && offset >= nextQueue.totalCount) {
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
                const nextRecoveries = await read<Recoveries>(`/api/health-recoveries?itemIds=${[...new Set([...nextHistory.items, ...nextRepaired.items].map(x => x.davItemId))].join(",")}`);
                if (controller.signal.aborted) return;
                setQueue(nextQueue); setHistory(nextHistory);
                setRecoveries(nextRecoveries.items);
                setRepaired(nextRepaired);
                setSelected(current => new Set([...current].filter(id => nextQueue.items.some(item => item.id === id))));
                setLoading(false);
            } catch (e) {
                if (!controller.signal.aborted) { setError(e instanceof Error ? e.message : "Health refresh failed."); setLoading(false); }
            } finally {
                if (!controller.signal.aborted) timer = setTimeout(update, 5000);
            }
        };
        update();
        return () => { controller.abort(); clearTimeout(timer); };
    }, [offset, search, refresh, repairedOffset, issueOffset]);

    const onMessage = useCallback((topic: string) => {
        if (topic === "hs" && Date.now() - lastEventRefresh.current > 2000) {
            lastEventRefresh.current = Date.now();
            setRefresh(x => x + 1);
        }
    }, []);
    useEffect(() => connectWebsocket(ws => {
        ws.onmessage = receiveMessage(onMessage);
        ws.onopen = () => { ws.send(JSON.stringify({ hs: "event" })); setRefresh(x => x + 1); };
    }), [onMessage]);

    const command = async (action: string, itemIds: string[], runId?: string) => {
        setBusy(true); setError(null); setNotice(null);
        try {
            let changed = 0;
            for (let offset = 0; offset < itemIds.length; offset += 100) {
                const response = await fetch("/api/health-rechecks", {
                    method: "POST", headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ action, itemIds: itemIds.slice(offset, offset + 100), runId, runNow }),
                });
                const result = await response.json();
                if (!response.ok || result.status !== true) throw new Error(result.error || "Recheck request failed.");
                changed += result.changed;
            }
            setNotice(changed === 0 ? "Already queued or finished."
                : action === "enqueue" ? `Queued ${changed} files for checking.`
                    : action === "cancel" ? "Check cancelled." : "Checking hours overridden.");
            if (action === "enqueue") setSelected(new Set());
            setRefresh(x => x + 1);
        } catch (e) { setError(e instanceof Error ? e.message : "Recheck request failed."); }
        finally { setBusy(false); }
    };
    const recover = async (item: HealthCheckResult, previous?: Recovery) => {
        setBusy(true); setError(null); setNotice(null);
        try {
            const response = await fetch("/api/health-recoveries", {
                method: "POST", headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ resultId: item.id, previousRunId: previous?.runId }),
            });
            const result = await response.json();
            if (!response.ok || result.status !== true) throw new Error(result.error || "Recovery request failed.");
            const next = result.recovery as Recovery;
            setRecoveries(current => [...current.filter(x => x.davItemId !== next.davItemId), next]);
            setNotice(recoveryLabel(next.state));
            setRefresh(x => x + 1);
        } catch (e) { setError(e instanceof Error ? e.message : "Recovery request failed."); }
        finally { setBusy(false); }
    };
    const changePage = (next: number) => { setOffset(next); setSelected(new Set()); setLoading(true); };
    const active = rechecks?.activeJob;
    return <div className={styles.container}>
        <div className={styles.section}>
            <h2>Health checks</h2>
            {error && <Alert variant="danger" dismissible onClose={() => setError(null)}>{error}</Alert>}
            {notice && <Alert variant="success" dismissible onClose={() => setNotice(null)}>{notice}</Alert>}
        </div>
        <div className={styles.section}><HealthStats stats={history.stats} /></div>
        <div className={styles.section}>
            <h3>Active health check</h3>
            {progressUnavailable && <Alert variant="warning">Progress updates unavailable. Showing the last update.</Alert>}
            {active ? <>
                <div className="d-flex flex-wrap justify-content-between align-items-center gap-3 mb-3">
                    <div style={{ overflowWrap: "anywhere" }}><strong><NzbName path={active.path} /></strong>
                        <div style={{ overflowWrap: "anywhere" }}>Current file: {active.path.split("/").at(-1)}</div>
                        <div>{active.statusText}</div>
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
            <Table responsive><thead><tr><th>NZB</th><th>Attempted</th><th>Details</th><th>Action</th></tr></thead>
                <tbody>{history.items.map(item => {
                    const recovery = recoveries.find(x => x.davItemId === item.davItemId);
                    return <HealthResultRow key={item.id} item={item} busy={busy} recovery={recovery}
                        recheck={() => command("enqueue", item.issueGroup?.fileIds ?? [item.davItemId])} recover={() => recover(item, recovery)} />;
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
        <details className={styles.section}>
            <summary>Repaired / replaced ({repaired.totalCount})</summary>

            <Table responsive><thead><tr><th>NZB</th><th>Attempted</th><th>Details</th><th>Action</th></tr></thead>
                <tbody>{repaired.items.map(item => <HealthResultRow key={item.id} item={item} busy={busy}
                    recovery={recoveries.find(x => x.davItemId === item.davItemId)}
                    recheck={() => {}} recover={() => {}} />)}</tbody>
            </Table>
            {repaired.items.length === 0 && <p>No confirmed replacements yet.</p>}
            <div className="d-flex gap-3 align-items-center">
                <Button variant="outline-secondary" disabled={repairedOffset === 0}
                    onClick={() => setRepairedOffset(Math.max(0, repairedOffset - 50))}>Previous</Button>
                <span>{repaired.totalCount === 0 ? 0 : repairedOffset + 1}–{repairedOffset + repaired.items.length} of {repaired.totalCount}</span>
                <Button variant="outline-secondary" disabled={repairedOffset + repaired.items.length >= repaired.totalCount}
                    onClick={() => setRepairedOffset(repairedOffset + 50)}>Next</Button>
            </div>
        </details>
        <details className={styles.section}>
            <summary>Find NZBs to recheck</summary>
            <div className="mt-3">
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
                <Table responsive aria-busy={loading}>
                    <thead><tr><th><Form.Check aria-label="Select this page" disabled={loading || queue.items.length === 0}
                        checked={queue.items.length > 0 && queue.items.every(x => selected.has(x.id))}
                        onChange={e => setSelected(e.target.checked ? new Set(queue.items.map(x => x.id)) : new Set())} /></th>
                        <th>NZB</th><th>Last attempt</th></tr></thead>
                    <tbody>{queue.items.map(item => <tr key={item.id}>
                        <td><Form.Check aria-label={`Select ${item.name}`} disabled={loading} checked={selected.has(item.id)}
                            onChange={e => setSelected(current => { const next = new Set(current); if (e.target.checked) next.add(item.id); else next.delete(item.id); return next; })} /></td>
                        <td style={{ overflowWrap: "anywhere" }}><NzbName path={item.path} /></td><td>{date(item.lastHealthCheck)}</td>
                    </tr>)}</tbody>
                </Table>
                {queue.items.length === 0 && <p>No matching files.</p>}
                <div className="d-flex gap-3 align-items-center">
                    <Button variant="outline-secondary" disabled={loading || offset === 0} onClick={() => changePage(Math.max(0, offset - 30))}>Previous</Button>
                    <span>{queue.totalCount === 0 ? 0 : offset + 1}–{offset + queue.items.length} of {queue.totalCount}</span>
                    <Button variant="outline-secondary" disabled={loading || offset + queue.items.length >= queue.totalCount} onClick={() => changePage(offset + 30)}>Next</Button>
                </div>
            </div>
        </details>
    </div>;
}
