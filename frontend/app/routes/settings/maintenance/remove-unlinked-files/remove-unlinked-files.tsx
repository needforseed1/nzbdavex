import { Alert, Button } from "react-bootstrap";
import styles from "./remove-unlinked-files.module.css"
import { useCallback, useEffect, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { ConfirmModal } from "~/components/confirm-modal/confirm-modal";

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
    // 0 for scans recorded before the mounted total was tracked.
    mountedFileCount: number;
    deletedCount: number;
    skippedCount: number;
    message: string | null;
    candidates: CleanupCandidate[];
    // Null for scans recorded before these were kept.
    linkFolders?: { folder: string; links: number }[] | null;
    unrecognizedLinkCount?: number | null;
    unrecognizedLinks?: { linkPath: string; target: string }[] | null;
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

const formatCount = (value: number) => value.toLocaleString();

/** Share of mounted files, never shown as 0% while any file would be removed. */
function formatShare(count: number, total: number): string | null {
    if (total <= 0) return null;
    const percent = (count * 100) / total;
    return count > 0 && percent < 1 ? "less than 1%" : `${Math.round(percent)}%`;
}

/**
 * Mounted files live under /content/<category>/<release>/. A movie's file is
 * usually named like its release, so the release is shown only when it adds
 * something, such as the season pack an episode came from.
 */
function describeCandidate(path: string): { fileName: string, release: string | null } {
    const parts = path.split("/").filter(Boolean);
    const fileName = parts.at(-1) ?? path;
    const release = parts.length >= 2 ? parts[parts.length - 2] : null;
    const stem = fileName.replace(/\.[^.]+$/, "");
    return { fileName, release: release && release !== stem ? release : null };
}

export function RemoveUnlinkedFiles({ savedConfig }: RemoveUnlinkedFilesProps) {
    const [connected, setConnected] = useState<boolean>(false);
    const [progress, setProgress] = useState<string | null>(null);
    const [isFetching, setIsFetching] = useState<boolean>(false);
    const [run, setRun] = useState<CleanupRun | null>(null);
    const [error, setError] = useState<string | null>(null);
    const [isConfirming, setIsConfirming] = useState<boolean>(false);

    const libraryDir = savedConfig["media.library-dir"];
    const canStartScan = !!libraryDir && connected && !isFetching;
    const canDelete = !!run && run.state === "Ready" && run.candidateCount > 0 && !isFetching;
    const removalCount = run ? formatCount(run.candidateCount) : "";
    const removalNoun = run?.candidateCount === 1 ? "file" : "files";
    const removalShare = run ? formatShare(run.candidateCount, run.mountedFileCount) : null;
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

    // Show the most recent scan, including one made by the daily schedule.
    useEffect(() => {
        let cancelled = false;
        fetch("/api/remove-unlinked-files/latest")
            .then(response => response.ok ? response.json() as Promise<CleanupResponse> : null)
            .then(payload => { if (!cancelled && payload?.run) setRun(current => current ?? payload.run!); })
            .catch(() => { /* The report is optional; a new scan still works. */ });
        return () => { cancelled = true; };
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
        setIsConfirming(false);
        if (!run || !canDelete) return;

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

    const checkedCount = run && run.mountedFileCount > 0 ? formatCount(run.mountedFileCount) : null;
    // Signs that the scan missed part of the library, so some listed files are still in use.
    const emptyFolders = run?.linkFolders?.filter(folder => folder.links === 0) ?? [];
    const unrecognizedCount = run?.unrecognizedLinkCount ?? 0;
    const showScanWarning = !!run && run.state === "Ready" && run.candidateCount > 0
        && (emptyFolders.length > 0 || unrecognizedCount > 0);
    // The final "Done." line repeats what the report shows; keep failures and live progress.
    const showProgress = !!progress && (isFetching || !progress.includes("Done."));

    return (
        <>
            {!libraryDir &&
                <Alert className="mb-2" variant="warning">
                    Set the Library Directory under Advanced → Library health before scanning.
                </Alert>
            }

            <div className={styles.task}>
                <p className={styles.intro}>
                    Finds files in nzbdavex that nothing in your library links to. Scanning never removes anything,
                    including the daily scheduled scan.
                </p>

                <div className={styles.toolbar}>
                    <Button
                        className={styles["run-button"]}
                        variant={canStartScan ? "success" : "secondary"}
                        onClick={onDryRun}
                        disabled={!canStartScan}
                    >
                        {isFetching && !run ? "Scanning…" : "Scan now"}
                    </Button>
                    {run && <span className={styles.meta}>
                        Last scan {new Date(run.createdAt).toLocaleString()}
                        {auditUrl && <> · <a href={auditUrl} target="_blank" rel="noreferrer">JSON report</a></>}
                    </span>}
                </div>

                {showProgress && <div className={styles["task-progress"]}>{progress}</div>}
                {error && <Alert className={styles.alert} variant="danger">{error}</Alert>}

                {showScanWarning &&
                    <Alert className={styles.alert} variant="warning">
                        <div className={styles.sectionTitle}>The scan may have missed part of your library</div>
                        {unrecognizedCount > 0 && <>
                            <p className={styles.warningText}>
                                {formatCount(unrecognizedCount)} library {unrecognizedCount === 1 ? "link points" : "links point"} into
                                nzbdavex but {unrecognizedCount === 1 ? "does" : "do"} not name a file the scan can match, usually
                                because {unrecognizedCount === 1 ? "it uses" : "they use"} an old mount path or a /content/ path.
                                Those files are listed below and would be removed.
                            </p>
                            <ul className={styles.warningList}>
                                {(run!.unrecognizedLinks ?? []).slice(0, 3).map(link =>
                                    <li key={link.linkPath}>{link.linkPath} → {link.target}</li>)}
                            </ul>
                        </>}
                        {emptyFolders.length > 0 &&
                            <p className={styles.warningText}>
                                No links found in {emptyFolders.map(folder => folder.folder).join(", ")}. If this is a
                                library folder, its bind mount may be missing, empty, or pointing at the wrong host path.
                            </p>
                        }
                    </Alert>
                }

                {run && run.state === "Ready" && run.candidateCount > 0 &&
                    <Alert className={styles.alert} variant="danger">
                        <div className={styles.removalCount} role="status">
                            {removalCount} {removalNoun} will be removed
                        </div>
                        {checkedCount &&
                            <div className={styles.removalShare}>
                                {removalCount} of {checkedCount} checked files ({removalShare})
                            </div>
                        }
                        <p className={styles.removalWarning}>
                            These files have no symlink or STRM file in your library. If the scan missed a library
                            folder, its files show up here too, and removing them breaks playback.
                        </p>
                        <Button
                            variant="danger"
                            onClick={() => setIsConfirming(true)}
                            disabled={!canDelete}
                        >
                            {isFetching ? "Removing…" : `Remove ${removalCount} ${removalNoun}`}
                        </Button>
                    </Alert>
                }

                {run && run.state === "Ready" && run.candidateCount === 0 &&
                    <Alert className={styles.alert} variant="success">
                        No unlinked files{checkedCount && <>: all {checkedCount} checked files are linked from your library</>}.
                    </Alert>
                }

                {run && run.state === "Processing" &&
                    <Alert className={styles.alert} variant="info">Removing files from this scan…</Alert>
                }

                {run && run.state === "Consumed" &&
                    <Alert className={styles.alert} variant="success">
                        Removed {formatCount(run.deletedCount)} {run.deletedCount === 1 ? "file" : "files"}
                        {run.completedAt && <> on {new Date(run.completedAt).toLocaleString()}</>}.
                        {run.skippedCount > 0 && <> {formatCount(run.skippedCount)} skipped because they were linked
                            or changed since the scan.</>}
                    </Alert>
                }

                {run && (run.state === "Aborted" || run.state === "Failed") &&
                    <Alert className={styles.alert} variant="warning">
                        {run.message ?? "This scan could not be used."} Run a new scan.
                    </Alert>
                }

                {run && run.candidates.length > 0 &&
                    <section aria-label={run.state === "Ready" ? "Files to remove" : "Files in this scan"}>
                        <div className={styles.sectionTitle}>
                            {run.state === "Ready" ? "Files to remove" : "Files in this scan"}
                        </div>
                        <ul className={styles.fileList}>
                            {run.candidates.map(candidate => {
                                const { fileName, release } = describeCandidate(candidate.path);
                                return (
                                    <li key={candidate.davItemId} className={styles.fileItem} title={candidate.path}>
                                        <div className={styles.fileName}>{fileName}</div>
                                        {release && <div className={styles.fileFolder}>{release}</div>}
                                        {candidate.outcome !== "Pending" &&
                                            <div className={styles.fileOutcome}>
                                                {candidate.outcome === "Deleted" ? "Removed" : "Skipped"}
                                                {candidate.outcome === "Skipped" && candidate.reason && <>: {candidate.reason}</>}
                                            </div>
                                        }
                                    </li>
                                );
                            })}
                        </ul>
                    </section>
                }

                {run &&
                    <ul className={styles.details}>
                        <li>
                            Your library has {formatCount(run.rawLinkCount)} links
                            to {formatCount(run.uniqueLinkedFileCount)} nzbdavex files. If that is far below the file
                            count in Radarr and Sonarr, the scan missed a library folder.
                        </li>
                        {run.linkFolders && run.linkFolders.length > 0 &&
                            <li>
                                Links per library folder: {run.linkFolders.map((folder, index) => <span key={folder.folder}>
                                    {index > 0 && " · "}{folder.folder} {formatCount(folder.links)}
                                </span>)}
                            </li>
                        }
                        {checkedCount &&
                            <li>{checkedCount} files were checked. Files still in download History are never removed.</li>
                        }
                    </ul>
                }
            </div>

            {run &&
                <ConfirmModal
                    show={isConfirming}
                    title={`Remove ${removalCount} ${removalNoun}?`}
                    message={<>
                        <strong>{removalCount} {removalNoun}</strong>
                        {removalShare && <> ({removalShare} of checked files)</>} will
                        be removed from nzbdavex.
                        This cannot be undone. Files linked in your library or added to History since the scan are
                        skipped.
                        {showScanWarning && <>
                            {" "}<strong>The scan may have missed part of your library.</strong> Check the warning above
                            before you continue.
                        </>}
                    </>}
                    cancelText="Cancel"
                    confirmText={`Remove ${removalCount} ${removalNoun}`}
                    onCancel={() => setIsConfirming(false)}
                    onConfirm={onDeleteReviewed} />
            }
        </>
    );
}
