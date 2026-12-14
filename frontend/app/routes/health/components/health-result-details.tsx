import { Button, Table } from "react-bootstrap";
import type { HealthCheckObservation, HealthCheckResult, HealthRecovery as Recovery } from "~/clients/backend-client.server";
import styles from "./health-result-details.module.css";
import { checkCoverage, checkSummary, missingArticleLabel, recoveryReason } from "../health-result-copy";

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
    const group = item.issueGroup;
    const files = group?.files ?? [];
    const evidence = files.filter(file => file.missingArticleIds.length > 0);
    const articleCount = new Set(evidence.flatMap(file => file.missingArticleIds)).size;
    const jobs = [...(recovery ? [recovery] : []), ...(!replaced ? otherRecoveries : [])];
    const showHistory = files.length > 1 || (group?.recordedFailedChecks ?? 0) > 1 || !!item.latestCheck
        || (!item.details?.missingArticleIds?.length && !item.details?.missingArticleId);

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
                                <div className={styles.recoveryStatus}>
                                    <strong className={needsAttention(job.state) ? styles.attention : undefined}>{recoveryLabel(job.state)}</strong>
                                    {needsAttention(job.state) && job.message && <> — {recoveryReason(job.message)}</>}
                                </div>
                                {job.runId !== recovery?.runId && job.canRetry && retryRecovery && <Button
                                    variant="outline-secondary" size="sm" disabled={busy}
                                    aria-label={`Retry replacement for ${label}`}
                                    onClick={() => retryRecovery(job.resultId)}>
                                    Retry repair
                                </Button>}
                                {job.runId !== recovery?.runId && job.canDismiss && dismissRecovery && <Button
                                    variant="outline-secondary" size="sm" disabled={busy}
                                    aria-label={`Stop tracking repair for ${label}`}
                                    onClick={() => dismissRecovery(job.resultId, job.runId)}>Stop tracking</Button>}
                            </div>
                            {job.releaseTitle && <div className={styles.release}>
                                <span>Release</span><span>{job.releaseTitle}</span>
                            </div>}
                        </li>;
                    })}
                </ul>
        </section>}

        <section className={styles.diagnostics} aria-label="Check details">
            <div className={styles.diagnosticContent}>
                <CheckDiagnostics item={item.latestCheck ?? item} path={item.path}
                    title={replaced ? "Check before replacement" : "Latest check"} />
                {item.latestCheck && <details className={styles.disclosure}>
                    <summary>Original check · {new Date(item.createdAt).toLocaleString()}</summary>
                    <CheckDiagnostics item={item} path={item.path} />
                </details>}
                {files.length > 1 && <details className={styles.disclosure}>
                    <summary>Files with recorded issues ({files.length})</summary>
                    <ul className={styles.fileList}>
                        {files.map(file => <li key={file.davItemId}>
                            <span className={styles.filename} title={file.path}>{filename(file.path)}</span>
                            {file.missingArticleIds.length > 0 && <span className={styles.fileCount}>
                                {missingArticleLabel(file.missingArticleIds.length)}
                            </span>}
                        </li>)}
                    </ul>
                </details>}
                {showHistory && evidence.length > 0 && <details className={styles.disclosure}>
                    <summary>Historical missing article IDs for this NZB ({articleCount.toLocaleString()})</summary>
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

function CheckDiagnostics({ item, path, title }: { item: HealthCheckObservation; path: string; title?: string }) {
    const details = item.details;
    const missingIds = [...new Set(details?.missingArticleIds?.length ? details.missingArticleIds
        : details?.missingArticleId ? [details.missingArticleId] : [])];
    const summary = checkSummary(item.result, item.message, details);
    const coverage = checkCoverage(details);
    const checkMeta = details
        ? `${details.manual ? "Manual" : "Automatic"} · ${new Date(item.createdAt).toLocaleString()} · ${seconds(details.durationMs)}`
        : new Date(item.createdAt).toLocaleString();
    const providers = details?.providers ?? [];
    const resumedFrom = details?.resumedFrom ?? 0;

    return <div className={styles.diagnosticContent}>
        {title && <strong>{title}</strong>}
        <p className={styles.reason}>{summary}</p>
        <div className={styles.checkIdentity}>
            <strong className={styles.filename} title={path}>{filename(path)}</strong>
            <span className={styles.checkMeta}>{checkMeta}</span>
            {coverage && <span>{coverage}</span>}
        </div>
        {providers.length > 0 && <details className={styles.disclosure}>
            <summary>Provider activity ({providers.length})</summary>
            <Table responsive size="sm" className={styles.providerTable}>
                <thead><tr><th>Provider</th><th>Attempted</th><th>Replies</th><th>Found</th><th>Missing here</th><th>Errors</th><th>Work time</th></tr></thead>
                <tbody>{providers.map(provider => <tr key={provider.providerId}>
                    <td>{provider.host}</td><td>{provider.attempted.toLocaleString()}</td>
                    <td>{provider.received?.toLocaleString() ?? "—"}</td><td>{provider.found.toLocaleString()}</td><td>{provider.missing.toLocaleString()}</td>
                    <td>{provider.failures.toLocaleString()}</td><td>{seconds(provider.workMs)}</td>
                </tr>)}</tbody>
            </Table>
            <p className={styles.note}>Counts include retries. An article counts as missing only when every eligible provider reports it missing. Work time adds up across parallel connections.</p>
        </details>}
        {!details && <p className={styles.note}>Details unavailable for this older check.</p>}
        {missingIds.length > 0 && <details className={styles.disclosure}>
            <summary>Missing article IDs in this check ({missingIds.length.toLocaleString()})</summary>
            <div className={styles.articleIds}>
                {missingIds.map(articleId => <div key={articleId}><code>{articleId}</code></div>)}
            </div>
        </details>}
        {(details || item.message) && <details className={styles.disclosure}>
            <summary>Technical diagnostics</summary>
            <dl className={styles.technicalDetails}>
                {details && <><dt>Connection limit</dt><dd>{details.connectionLimit}</dd></>}
                {resumedFrom > 0 && <><dt>Resumed after article</dt><dd>{resumedFrom.toLocaleString()}</dd></>}
                {details?.errorType && <><dt>Error type</dt><dd>{details.errorType}</dd></>}
                {item.message && <><dt>Recorded message</dt><dd>{item.message}</dd></>}
            </dl>
        </details>}
    </div>;
}
