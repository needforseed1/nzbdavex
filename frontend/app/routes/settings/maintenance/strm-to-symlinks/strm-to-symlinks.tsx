import { Alert, Button } from "react-bootstrap";
import styles from "./strm-to-symlinks.module.css";
import { useCallback, useEffect, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { ConfirmModal } from "~/components/confirm-modal/confirm-modal";

const cleanupTaskTopic = { 'st2sy': 'state' };

type ConvertStrmToSymlinksProps = {
    savedConfig: Record<string, string>
};

export function ConvertStrmToSymlinks({ savedConfig }: ConvertStrmToSymlinksProps) {
    const [connected, setConnected] = useState<boolean>(false);
    const [progress, setProgress] = useState<string | null>(null);
    const [isFetching, setIsFetching] = useState<boolean>(false);
    const [isConfirming, setIsConfirming] = useState<boolean>(false);
    const [error, setError] = useState<string | null>(null);

    const libraryDir = savedConfig["media.library-dir"];
    const isFinished = progress?.startsWith("Done") || progress?.startsWith("Failed");
    const isRunning = !isFinished && (isFetching || progress !== null);
    const canRun = !!libraryDir && connected && !isRunning;

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage((_, message) => setProgress(message));
            ws.onopen = () => { setConnected(true); ws.send(JSON.stringify(cleanupTaskTopic)); };
            ws.onclose = () => { setConnected(false); setProgress(null); };
        });
    }, []);

    const onConfirmRun = useCallback(async () => {
        setIsConfirming(false);
        setIsFetching(true);
        setError(null);
        try {
            const response = await fetch("/api/convert-strm-to-symlinks");
            if (!response.ok) {
                throw new Error(`Conversion request failed with HTTP ${response.status}.`);
            }
        } catch (requestError) {
            setError(requestError instanceof Error ? requestError.message : "Conversion request failed.");
        } finally {
            setIsFetching(false);
        }
    }, []);

    return (
        <>
            <div className={styles.task}>
                {!libraryDir && (
                    <Alert className={styles.alert} variant="warning">
                        Set the Library Directory under Advanced → Library health before running this task.
                    </Alert>
                )}

                <p className={styles.intro}>
                    One-time migration: scans your library for <code>*.strm</code> files pointing to nzbdavex media,
                    deletes them, and replaces each one with a symlink to your rclone mount. Back up your library
                    directory first.
                </p>

                <div className={styles.toolbar}>
                    <Button
                        className={styles.runButton}
                        variant={canRun ? "outline-danger" : "secondary"}
                        size="sm"
                        onClick={() => setIsConfirming(true)}
                        disabled={!canRun}
                    >
                        {isRunning ? "Converting…" : "Convert STRM files"}
                    </Button>
                    {progress && <div className={styles.taskProgress}>{progress}</div>}
                </div>

                {error && <Alert className={styles.alert} variant="danger">{error}</Alert>}
            </div>

            {libraryDir && (
                <ConfirmModal
                    show={isConfirming}
                    title="Convert STRM files to symlinks?"
                    message={<>
                        All nzbdavex <code>*.strm</code> files under <strong>{libraryDir}</strong> will be deleted and
                        replaced with symlinks to your rclone mount. Back up your library directory before continuing—this
                        cannot be undone.
                    </>}
                    cancelText="Cancel"
                    confirmText="Convert STRM files"
                    onCancel={() => setIsConfirming(false)}
                    onConfirm={onConfirmRun}
                />
            )}
        </>
    );
}
