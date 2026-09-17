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
    const [error, setError] = useState<string | null>(null);

    const libraryDir = savedConfig["media.library-dir"];
    const canStartScan = !!libraryDir && connected && !isFetching;
    const canDelete = !!run && run.state === "Ready" && run.candidateCount > 0 && !isFetching;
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
        try {
            const response = await fetch("/api/remove-unlinked-files/dry-run", { method: "POST" });
            const payload = await readCleanupResponse(response);
            setRun(payload.run!);
        } catch (requestError) {
            setError(requestError instanceof Error ? requestError.message : "Scan failed.");
        } finally {
            setIsFetching(false);
        }
    }, []);

    const onDeleteReviewed = useCallback(async () => {
        if (!run || !canDelete) return;
        if (!window.confirm(`Remove up to ${run.candidateCount} orphaned files from this scan?`)) return;

        const reviewedRunId = run.runId;
        setIsFetching(true);
        setError(null);
        try {
            const response = await fetch(
                `/api/remove-unlinked-files?runId=${encodeURIComponent(reviewedRunId)}`,
                { method: "POST" });
            const payload = await readCleanupResponse(response);
            setRun(payload.run!);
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

    const auditText = run
        ? run.candidates.map(candidate => {
            const detail = candidate.reason ? ` — ${candidate.reason}` : "";
            return `${candidate.outcome}: ${candidate.path} [${candidate.davItemId}]${detail}`;
        }).join("\n") || "No orphaned files found."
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
                                {isFetching && !run ? "Scanning…" : "Scan"}
                            </Button>
                            {run && <span>
                                Found {run.candidateCount} candidate{run.candidateCount === 1 ? "" : "s"}.
                            </span>}
                        </div>

                        {run &&
                            <section aria-label="Audit report">
                                <div className={styles.auditSummary}>
                                    State: {run.state}. Candidates: {run.candidateCount}. Deleted: {run.deletedCount}. Skipped: {run.skippedCount}.
                                    {auditUrl && <> <a href={auditUrl} target="_blank" rel="noreferrer">JSON</a></>}
                                </div>
                                <pre className={styles.audit}>{auditText}</pre>
                            </section>
                        }

                        {run && run.state === "Ready" && run.candidateCount > 0 &&
                            <Alert className={styles.alert} variant="danger">
                                <div>Only files in this report will be removed, after a fresh safety check.</div>
                                <Button
                                    className={styles.deleteButton}
                                    variant="danger"
                                    onClick={onDeleteReviewed}
                                    disabled={!canDelete}
                                >
                                    {isFetching ? "Removing…" : "Remove orphaned files"}
                                </Button>
                            </Alert>
                        }
                    </div>

                    {error && <Alert className={styles.alert} variant="danger">{error}</Alert>}
                    {progress && <div className={styles["task-progress"]}>{progress}</div>}

                    <Form.Text id="cleanup-task-progress-help" muted>
                        <br />
                        Scanning does not delete files. Removal uses this scan once and protects files in History.
                    </Form.Text>
                </Form.Group>
            </div>
        </>
    );
}
