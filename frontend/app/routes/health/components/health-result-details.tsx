import { Button, Table } from "react-bootstrap";
import type { HealthCheckResult, HealthRecovery as Recovery } from "~/clients/backend-client.server";
import styles from "./health-result-details.module.css";

export type { HealthRecovery as Recovery } from "~/clients/backend-client.server";

export const recoveryLabel = (state: string) => ({
    Queued: "Queued", Deleting: "Preparing replacement…", Searching: "Searching…",
    Submitting: "Submitting…", Monitoring: "Waiting for import",
    Attention: "Needs attention", Failed: "Repair failed",
    NoMatch: "No replacement found", Partial: "Replacement incomplete", Replaced: "Repaired",
}[state] ?? "Replacement in progress");

const needsAttention = (state: string) => ["Failed", "Attention", "Partial", "NoMatch"].includes(state);
const filename = (path: string) => path.split("/").at(-1) || path;
const seconds = (ms: number) => `${(ms / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} s`;

function recoveryReason(message: string) {
    if (message.startsWith("No Arr file matches the library path."))
        return "No matching file in Arr. Check library path mappings.";
    return message
        .replace(/ No library files were removed\.$/, "")
        .replace(/ No files were deleted\.$/, "")
        .replace(/ Selected library files may already be removed\. Retry uses the saved target\.$/, "");
}

type HealthResultDetailsProps = {
    id: string;
    item: HealthCheckResult;
    recovery?: Recovery;
    otherRecoveries: Recovery[];
    replaced: boolean;
    busy: boolean;
    retryRecovery?: (resultId: string) => void;
    dismissRecovery?: (resultId: string, runId: string) => void;
};

export function HealthResultDetails({ id, item, recovery, otherRecoveries, replaced, busy, retryRecovery, dismissRecovery }: HealthResultDetailsProps) {
    const details = item.details;
    const group = item.issueGroup;
    const checkedFile = {
        davItemId: item.davItemId,
        path: item.path,
        missingArticleIds: details?.missingArticleIds?.length ? details.missingArticleIds
            : details?.missingArticleId ? [details.missingArticleId] : [],
    };
    const files = group?.files.length ? group.files : [checkedFile];
    const recordedEvidence = files.filter(file => file.missingArticleIds.length > 0);
    const evidence = recordedEvidence.length ? recordedEvidence : checkedFile.missingArticleIds.length ? [checkedFile] : [];
    const articleCount = new Set(evidence.flatMap(file => file.missingArticleIds)).size;
    const jobs = [...(recovery ? [recovery] : []), ...(!replaced ? otherRecoveries : [])];

    return <section id={id} className={styles.panel} aria-label="Health check details">
        {jobs.length > 0 && <section className={styles.section} aria-label="Replacement status">
                <h4>Replacement{jobs.length > 1 ? "s" : ""}</h4>
                <ul className={styles.recoveryList}>
                    {jobs.map(job => {
                        const path = group?.files.find(file => file.davItemId === job.davItemId)?.path
                            ?? (job.davItemId === item.davItemId ? item.path : null);
                        const label = job.scope === "Episode" ? path ? filename(path) : "Episode replacement"
                            : job.scope === "SeasonPack" ? "Season pack" : "Replacement";
                        return <li key={job.runId} className={styles.recoveryItem}>
                            {jobs.length > 1 && <div className={styles.filename} title={path ?? undefined}>{label}</div>}
                            <div className={styles.recoveryHeading}>
                                <strong className={needsAttention(job.state) ? styles.attention : undefined}>{recoveryLabel(job.state)}</strong>
                                {job.runId !== recovery?.runId && job.canRetry && retryRecovery && <Button
                                    variant="outline-secondary" size="sm" disabled={busy}
                                    aria-label={`Retry replacement for ${label}`}
                                    onClick={() => retryRecovery(job.resultId)}>Retry</Button>}
                                {job.canDismiss && dismissRecovery && <Button
                                    variant="outline-secondary" size="sm" disabled={busy}
                                    aria-label={`Dismiss replacement for ${label}`}
                                    onClick={() => dismissRecovery(job.resultId, job.runId)}>Dismiss</Button>}
                            </div>
                            {needsAttention(job.state) && job.message && <p className={styles.reason}>{recoveryReason(job.message)}</p>}
                            {job.releaseTitle && <div className={styles.release}>
                                <span>Release</span><span>{job.releaseTitle}</span>
                            </div>}
                        </li>;
                    })}
                </ul>
        </section>}

        <section className={styles.diagnostics} aria-label="Technical details">
            <div className={styles.diagnosticContent}>
                {item.message && <p className={styles.reason}>{item.message}</p>}
                <dl className={styles.fileDetails}>
                    <dt>Checked file</dt><dd title={item.path}>{filename(item.path)}</dd>
                    <dt>Checked</dt><dd>{new Date(item.createdAt).toLocaleString()}</dd>
                </dl>
                {details ? <>
                    <dl className={styles.metrics}>
                        <div><dt>Check</dt><dd>{details.manual ? "Manual" : "Automatic"}</dd></div>
                        <div><dt>Articles checked</dt><dd>{details.checkedSegments.toLocaleString()}
                            {!details.scanComplete && ` / ${details.totalSegments > 0 ? details.totalSegments.toLocaleString() : "unknown"}`}</dd></div>
                        <div><dt>Last attempt</dt><dd>{seconds(details.durationMs)}</dd></div>
                        <div><dt>Connection limit</dt><dd>{details.connectionLimit}</dd></div>
                        {details.scanComplete !== undefined && <div><dt>Scan</dt><dd>{details.scanComplete ? "Complete" : "Incomplete"}</dd></div>}
                        {details.resumedFrom > 0 && <div><dt>Resumed after article</dt><dd>{details.resumedFrom.toLocaleString()}</dd></div>}
                    </dl>
                    {details.errorType && <p className={styles.reason}><strong>Error:</strong> {details.errorType}</p>}
                    {details.providers?.length > 0 && <details className={styles.disclosure}>
                        <summary>Provider activity ({details.providers.length})</summary>
                        <Table responsive size="sm" className={styles.providerTable}>
                            <thead><tr><th>Provider</th><th>Attempted</th><th>Replies</th><th>Found</th><th>Missing</th><th>Errors</th><th>Work time</th></tr></thead>
                            <tbody>{details.providers.map(provider => <tr key={provider.providerId}>
                                <td>{provider.host}</td><td>{provider.attempted.toLocaleString()}</td>
                                <td>{provider.received.toLocaleString()}</td><td>{provider.found.toLocaleString()}</td>
                                <td>{provider.missing.toLocaleString()}</td><td>{provider.failures.toLocaleString()}</td>
                                <td>{seconds(provider.workMs)}</td>
                            </tr>)}</tbody>
                        </Table>
                        <p className={styles.note}>Last attempt, including retries; provider misses may be found elsewhere. Work time sums concurrent requests.</p>
                    </details>}
                </> : <p className={styles.note}>No detailed statistics recorded.</p>}
                {files.length > 1 && <details className={styles.disclosure}>
                    <summary>Affected files ({files.length})</summary>
                    <ul className={styles.fileList}>
                        {files.map(file => <li key={file.davItemId}>
                            <span className={styles.filename} title={file.path}>{filename(file.path)}</span>
                            {file.missingArticleIds.length > 0 && <span className={styles.fileCount}>
                                {file.missingArticleIds.length.toLocaleString()} recorded missing
                            </span>}
                        </li>)}
                    </ul>
                </details>}
                {evidence.length > 0 && <details className={styles.disclosure}>
                    <summary>Missing article IDs ({articleCount.toLocaleString()})</summary>
                    <div className={styles.articleIds}>
                        {evidence.map(file => <div key={file.davItemId}>
                            {files.length > 1 && <strong className={styles.filename} title={file.path}>{filename(file.path)}</strong>}
                            {file.missingArticleIds.map(articleId => <div key={articleId}><code>{articleId}</code></div>)}
                        </div>)}
                    </div>
                </details>}
            </div>
        </section>
    </section>;
}
