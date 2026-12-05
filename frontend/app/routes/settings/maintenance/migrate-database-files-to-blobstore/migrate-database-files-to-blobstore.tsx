import styles from "./migrate-database-files-to-blobstore.module.css";
import { useEffect, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";

const TaskTopic = { 'uftbmp': 'state' };

type MigrateDatabaseFilesToBlobstoreProps = {
    remaining: number;
    onComplete: () => void;
};

export function MigrateDatabaseFilesToBlobstore({ remaining, onComplete }: MigrateDatabaseFilesToBlobstoreProps) {
    const [progress, setProgress] = useState<string | null>(null);

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage((_, message) => {
                setProgress(message);
                if (message.startsWith("Done!")) onComplete();
            });
            ws.onopen = () => { ws.send(JSON.stringify(TaskTopic)); };
            ws.onclose = () => { setProgress(null); };
        });
    }, [onComplete]);

    return (
        <div className={styles.task}>
            <div className={styles.title}>
                Database blob migration ({remaining.toLocaleString()} remaining)
            </div>
            <p className={styles.description}>
                Runs automatically in the background to move large blobs out of SQLite onto the filesystem for better
                performance. No action is needed.
            </p>
            <code className={styles.status}>
                {progress || "Waiting to start…"}
            </code>
        </div>
    );
}
