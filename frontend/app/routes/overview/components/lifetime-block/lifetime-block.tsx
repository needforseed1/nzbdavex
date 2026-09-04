import styles from "./lifetime-block.module.css";
import { formatBytes, formatNumber } from "../../utils/format";

export type LifetimeBlockProps = {
    lifetime: {
        bytesFetched: number,
        bytesRead: number,
        articles: number,
        readSessions: number,
        readSeconds: number,
        firstSeenAt: number | null,
    },
};

export function LifetimeBlock({ lifetime }: LifetimeBlockProps) {
    const isEmpty = lifetime.bytesRead === 0 && lifetime.articles === 0;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Retained totals</h3>
                <div className={styles.sub}>Fetch attempts: up to 365 days · Read totals: up to 90 days</div>
            </div>

            {isEmpty ? (
                <div className={styles.empty}>Totals appear after your first activity.</div>
            ) : (
                <div className={styles.grid}>
                    <Tile label="Bytes served" value={formatBytes(lifetime.bytesRead)} />
                    <Tile label="Fetch attempts" value={formatNumber(lifetime.articles)} />
                    <Tile label="Read sessions" value={formatNumber(lifetime.readSessions)} />
                    <Tile label="Combined session time" value={formatHours(lifetime.readSeconds)} />
                </div>
            )}
        </div>
    );
}

function Tile({ label, value }: { label: string, value: string }) {
    return (
        <div className={styles.cell}>
            <div className={styles.label}>{label}</div>
            <div className={styles.value}>{value}</div>
        </div>
    );
}

function formatHours(seconds: number): string {
    if (seconds < 60) return `${seconds} s`;
    const m = seconds / 60;
    if (m < 60) return `${m.toFixed(0)} min`;
    const h = m / 60;
    if (h < 48) return `${h.toFixed(1)} h`;
    const d = h / 24;
    return `${d.toFixed(1)} d`;
}
