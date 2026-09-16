import { Alert, Button, Form } from "react-bootstrap";
import styles from "./remove-unlinked-files.module.css"
import { useCallback, useEffect, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";

const cleanupTaskTopic = { 'ctp': 'state' };

type RemoveUnlinkedFilesProps = {
    savedConfig: Record<string, string>
};

type CleanupCandidate = {
    davItemId: string;
    path: string;
    capturedType: number;
    capturedSubType: number;
    capturedCreatedAt: string;
    outcome: "Pending" | "Deleted" | "Skipped";
    reason: string | null;
    processedAt: string | null;
};

type CleanupRun = {
    runId: string;
    createdAt: string;
    consumedAt: string | null;
    completedAt: string | null;
    state: "Ready" | "Processing" | "Consumed" | "Aborted" | "Failed";
    rawLinkCount: number;
    uniqueLinkedFileCount: number;
    candidateCount: number;
    deletedCount: number;
    skippedCount: number;
    message: string | null;
    candidates: CleanupCandidate[];
};

type CleanupResponse = {
    status: boolean;
    error?: string;
    run?: CleanupRun | null;
};

async function readCleanupResponse(response: Response): Promise<CleanupResponse> {
    let payload: CleanupResponse;
    try {
        payload = await response.json() as CleanupResponse;
    } catch {
        throw new Error(`Cleanup request failed with HTTP ${response.status}.`);
    }
    if (!response.ok || !payload.status)
        throw Object.assign(new Error(payload.error ?? "Cleanup request failed."), { run: payload.run });
    if (!payload.run) throw new Error("Cleanup response did not include a dry-run snapshot.");
    return payload;
}

export function RemoveUnlinkedFiles({ savedConfig }: RemoveUnlinkedFilesProps) {
    const [connected, setConnected] = useState<boolean>(false);
    const [progress, setProgress] = useState<string | null>(null);
    const [isFetching, setIsFetching] = useState<boolean>(false);
    const [run, setRun] = useState<CleanupRun | null>(null);
    const [hasReviewed, setHasReviewed] = useState<boolean>(false);
    const [error, setError] = useState<string | null>(null);

    const libraryDir = savedConfig["media.library-dir"];
    const canStartScan = !!libraryDir && connected && !isFetching;
    const canReview = !!run && !isFetching;
    const canDelete = !!run && hasReviewed && run.state === "Ready" && run.candidateCount > 0 && !isFetching;
    const auditUrl = run
        ? `/api/remove-unlinked-files/audit?runId=${encodeURIComponent(run.runId)}`
        : null;

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage((_, message) => setProgress(message));
            ws.onopen = () => { setConnected(true); ws.send(JSON.stringify(cleanupTaskTopic)); }
            ws.onclose = () => { setConnected(false); };
        });
    }, []);

    const onDryRun = useCallback(async () => {
        setIsFetching(true);
        setError(null);
        setProgress(null);
        setRun(null);
        setHasReviewed(false);
        try {
            const response = await fetch("/api/remove-unlinked-files/dry-run", { method: "POST" });
            const payload = await readCleanupResponse(response);
            setRun(payload.run!);
        } catch (requestError) {
            setError(requestError instanceof Error ? requestError.message : "Dry-run failed.");
        } finally {
            setIsFetching(false);
        }
    }, []);

    const onReview = useCallback(async () => {
        if (!auditUrl) return;
        setIsFetching(true);
        setError(null);
        try {
            const response = await fetch(auditUrl);
            const payload = await readCleanupResponse(response);
            setRun(payload.run!);
            setHasReviewed(true);
        } catch (requestError) {
            setError(requestError instanceof Error ? requestError.message : "Could not load the audit.");
        } finally {
            setIsFetching(false);
        }
    }, [auditUrl]);

    const onDeleteReviewed = useCallback(async () => {
        if (!run || !canDelete) return;
        if (!window.confirm(`Delete up to ${run.candidateCount} files from reviewed dry-run ${run.runId}?`)) return;

        const reviewedRunId = run.runId;
        setIsFetching(true);
        setError(null);
        try {
            const response = await fetch(
                `/api/remove-unlinked-files?runId=${encodeURIComponent(reviewedRunId)}`,
                { method: "POST" });
            const payload = await readCleanupResponse(response);
            setRun(payload.run!);
            setHasReviewed(true);
        } catch (requestError) {
            const failedRun = requestError instanceof Error && "run" in requestError
                ? (requestError as Error & { run?: CleanupRun }).run
                : null;
            if (failedRun) setRun(failedRun);
            setError(requestError instanceof Error ? requestError.message : "Delete failed.");
        } finally {
            setIsFetching(false);
        }
    }, [run, canDelete]);

    const auditText = run && hasReviewed
        ? run.candidates.map(candidate => {
            const detail = candidate.reason ? ` — ${candidate.reason}` : "";
            return `${candidate.outcome}: ${candidate.path} [${candidate.davItemId}]${detail}`;
        }).join("\n") || "This dry-run found no deletion candidates."
        : null;

    return (
        <>
            {!libraryDir &&
                <Alert className={styles.alert} variant="warning">
                    Warning
                    <ul className={styles.list}>
                        <li className={styles["list-item"]}>
                            You must first configure the Library Directory setting before running this task.
                            Configure it under Advanced → Repairs.
                        </li>
                    </ul>
                </Alert>
            }

            <div className={styles.task}>
                <Form.Group>
                    <div className={styles.workflow}>
                        <div className={styles.run}>
                            <Button
                                className={styles["run-button"]}
                                variant={canStartScan ? "success" : "secondary"}
                                onClick={onDryRun}
                                disabled={!canStartScan}
                            >
                                {isFetching && !run ? "⌛ Scanning..." : "1. Scan / Dry Run"}
                            </Button>
                            {run && <span>
                                Dry-run <code>{run.runId}</code> found {run.candidateCount} candidate{run.candidateCount === 1 ? "" : "s"}.
                            </span>}
                        </div>

                        {run &&
                            <div className={styles.run}>
                                <Button variant="primary" onClick={onReview} disabled={!canReview}>
                                    2. Review Audit
                                </Button>
                                {auditUrl && <a href={auditUrl} target="_blank" rel="noreferrer">Open run-specific JSON</a>}
                            </div>
                        }

                        {run && hasReviewed &&
                            <>
                                <div className={styles.auditSummary}>
                                    State: {run.state}. Candidates: {run.candidateCount}. Deleted: {run.deletedCount}. Skipped: {run.skippedCount}.
                                </div>
                                <pre className={styles.audit}>{auditText}</pre>
                            </>
                        }

                        {run && hasReviewed && run.state === "Ready" && run.candidateCount > 0 &&
                            <Alert className={styles.alert} variant="danger">
                                <strong>Destructive step</strong>
                                <ul className={styles.list}>
                                    <li className={styles["list-item"]}>Only IDs listed in this reviewed dry-run can be deleted.</li>
                                    <li className={styles["list-item"]}>Each candidate is rechecked against current database state and a fresh library-link scan.</li>
                                </ul>
                                <Button
                                    className={styles.deleteButton}
                                    variant="danger"
                                    onClick={onDeleteReviewed}
                                    disabled={!canDelete}
                                >
                                    3. Delete Reviewed Files
                                </Button>
                            </Alert>
                        }
                    </div>

                    {error && <Alert className={styles.alert} variant="danger">{error}</Alert>}
                    {progress && <div className={styles["task-progress"]}>{progress}</div>}

                    <Form.Text id="cleanup-task-progress-help" muted>
                        <br />
                        Dry-run finds unlinked files and saves a reviewable deletion list. Deletion is limited to that
                        list and rechecks links, History, and file eligibility first.
                        <br />
                        <br />
                        Files in History are protected. A dry-run can be used for deletion only once.
                    </Form.Text>
                </Form.Group>
            </div>
        </>
    );
}
