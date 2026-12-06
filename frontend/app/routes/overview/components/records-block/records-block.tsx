import styles from "./records-block.module.css";
import { formatBytes, formatNumber } from "../../utils/format";

export type RecordsBlockProps = {
    records: {
        bestDayBytes: number,
        bestDayAt: number | null,
        bestHourBytes: number,
        bestHourAt: number | null,
    },
    lifetime: {
        bytesFetched: number,
        articles: number,
        firstSeenAt: number | null,
    },
};

export function RecordsBlock({ records, lifetime }: RecordsBlockProps) {
    const isEmpty = records.bestDayBytes === 0 && records.bestHourBytes === 0 && lifetime.bytesFetched === 0;

    return (
        <div className={styles.container}>
            <div className={styles.header}>
                <h3 className={styles.title}>Retained highlights</h3>
                <div className={styles.sub}>Up to 365 days of provider history</div>
            </div>

            {isEmpty ? (
                <div className={styles.empty}>Highlights appear after some activity.</div>
            ) : (
                <div className={styles.grid}>
                    <Record
                        label="Total fetched"
                        value={formatBytes(lifetime.bytesFetched)}
                        when={`${formatNumber(lifetime.articles)} fetch attempts`}
                    />
                    <Record
                        label="Tracking since"
                        value={lifetime.firstSeenAt ? formatSinceDate(lifetime.firstSeenAt) : "—"}
                        when={lifetime.firstSeenAt ? formatDaysActive(lifetime.firstSeenAt) : ""}
                    />
                    <Record
                        label="Busiest day"
                        value={formatBytes(records.bestDayBytes)}
                        when={records.bestDayAt ? `${formatUtcDay(records.bestDayAt)} (UTC)` : ""}
                    />
                    <Record
                        label="Busiest hour"
                        value={formatBytes(records.bestHourBytes)}
                        when={records.bestHourAt ? formatLocalHour(records.bestHourAt) : ""}
                    />
                </div>
            )}
        </div>
    );
}

function Record({ label, value, when }: { label: string, value: string, when: string }) {
    return (
        <div className={styles.cell}>
            <div className={styles.label}>{label}</div>
            <div className={styles.value}>{value}</div>
            {when && <div className={styles.when}>{when}</div>}
        </div>
    );
}

function formatUtcDay(ms: number): string {
    const d = new Date(ms);
    return d.toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });
}

function formatLocalHour(ms: number): string {
    const d = new Date(ms);
    const day = d.toLocaleDateString(undefined, { day: "numeric", month: "short" });
    const hh = String(d.getHours()).padStart(2, "0");
    return `${day} · ${hh}:00`;
}

function formatSinceDate(ms: number): string {
    const d = new Date(ms);
    return d.toLocaleDateString(undefined, { day: "numeric", month: "short", year: "numeric" });
}

function formatDaysActive(ms: number): string {
    const days = Math.max(1, Math.floor((Date.now() - ms) / 86_400_000));
    return days === 1 ? "1 day retained" : `${days} days retained`;
}
