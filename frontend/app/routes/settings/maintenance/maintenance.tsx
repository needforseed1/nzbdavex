import { Form } from "react-bootstrap";
import styles from "./maintenance.module.css";
import { RemoveUnlinkedFiles } from "./remove-unlinked-files/remove-unlinked-files";
import { ConvertStrmToSymlinks } from "./strm-to-symlinks/strm-to-symlinks";
import { MigrateDatabaseFilesToBlobstore } from "./migrate-database-files-to-blobstore/migrate-database-files-to-blobstore";
import { useCallback, useState, type Dispatch, type SetStateAction } from "react";

type MaintenanceProps = {
    savedConfig: Record<string, string>,
    config: Record<string, string>,
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>,
    blobMigrationRemaining: number,
};

export function Maintenance({
    savedConfig,
    config,
    setNewConfig,
    blobMigrationRemaining,
}: MaintenanceProps) {
    const scheduleEnabled = isScheduledOrphanTaskEnabled(config);
    const hasLibraryDirectory = (config["media.library-dir"] ?? "").trim() !== "";
    const scheduleTimeValid = getScheduledMinutes(config) !== null;
    const [showBlobMigration, setShowBlobMigration] = useState(blobMigrationRemaining > 0);
    const hideBlobMigration = useCallback(() => setShowBlobMigration(false), []);

    return (
        <div className={styles.container}>
            <section className={styles.section} aria-labelledby="maintenance-unlinked-heading">
                <h4 id="maintenance-unlinked-heading" className={styles.sectionHeading}>Unlinked files</h4>
                <RemoveUnlinkedFiles savedConfig={savedConfig} />

                <div className={styles.scheduleBlock}>
                    <Form.Group>
                        <Form.Check
                            className={styles.input}
                            type="switch"
                            id="remove-orphaned-schedule-enabled-checkbox"
                            aria-describedby="remove-orphaned-schedule-help"
                            label="Scan for unlinked files daily"
                            checked={scheduleEnabled}
                            disabled={!scheduleEnabled && !hasLibraryDirectory}
                            isInvalid={scheduleEnabled && (!hasLibraryDirectory || !scheduleTimeValid)}
                            onChange={e => {
                                if (e.target.checked && !hasLibraryDirectory) return;
                                setNewConfig({
                                    ...config,
                                    "maintenance.remove-orphaned-schedule-enabled": "" + e.target.checked,
                                    ...(e.target.checked && !scheduleTimeValid
                                        ? { "maintenance.remove-orphaned-schedule-time": "0" }
                                        : {}),
                                });
                            }} />
                        {scheduleEnabled && (
                            <div className={styles.scheduleRow}>
                                <Form.Select
                                    aria-label="Daily scan hour"
                                    value={getScheduledTime(config).hour}
                                    onChange={e => setNewConfig({
                                        ...config,
                                        "maintenance.remove-orphaned-schedule-time": buildScheduledTime(
                                            parseInt(e.target.value),
                                            getScheduledTime(config).minute,
                                            getScheduledTime(config).period
                                        )
                                    })}>
                                    {Array.from({ length: 12 }, (_, i) => i + 1).map(h => (
                                        <option key={h} value={h}>{h}</option>
                                    ))}
                                </Form.Select>
                                <Form.Select
                                    aria-label="Daily scan minute"
                                    value={getScheduledTime(config).minute}
                                    onChange={e => setNewConfig({
                                        ...config,
                                        "maintenance.remove-orphaned-schedule-time": buildScheduledTime(
                                            getScheduledTime(config).hour,
                                            parseInt(e.target.value),
                                            getScheduledTime(config).period
                                        )
                                    })}>
                                    <option value={0}>00</option>
                                    <option value={15}>15</option>
                                    <option value={30}>30</option>
                                    <option value={45}>45</option>
                                </Form.Select>
                                <Form.Select
                                    aria-label="Daily scan period"
                                    value={getScheduledTime(config).period}
                                    onChange={e => setNewConfig({
                                        ...config,
                                        "maintenance.remove-orphaned-schedule-time": buildScheduledTime(
                                            getScheduledTime(config).hour,
                                            getScheduledTime(config).minute,
                                            e.target.value as "am" | "pm"
                                        )
                                    })}>
                                    <option value="am">am</option>
                                    <option value="pm">pm</option>
                                </Form.Select>
                            </div>
                        )}
                        <Form.Text id="remove-orphaned-schedule-help" muted>
                            {!hasLibraryDirectory
                                ? "Configure a Library Directory under Library health before enabling this schedule."
                                : !scheduleTimeValid && scheduleEnabled
                                    ? "The stored schedule time is invalid. Choose a time between midnight and 23:59."
                                    : "Runs a daily scan at the selected time without deleting anything. Review the report above to remove files. Set the TZ environment variable if needed for local time."}
                        </Form.Text>
                    </Form.Group>
                </div>
            </section>

            <hr className={styles.divider} />

            <section className={styles.section} aria-labelledby="maintenance-database-heading">
                <h4 id="maintenance-database-heading" className={styles.sectionHeading}>Database</h4>
                <Form.Group>
                    <Form.Check
                        className={styles.input}
                        type="switch"
                        id="db-startup-vacuum-enabled-checkbox"
                        aria-describedby="db-startup-vacuum-enabled-help"
                        label="Vacuum database on startup"
                        checked={config["db.is-startup-vacuum-enabled"] === "true"}
                        onChange={e => setNewConfig({ ...config, "db.is-startup-vacuum-enabled": "" + e.target.checked })} />
                    <Form.Text id="db-startup-vacuum-enabled-help" muted>
                        Runs SQLite VACUUM at every startup to reclaim unused disk space and keep queries fast. May add startup time on large databases.
                    </Form.Text>
                </Form.Group>

                {showBlobMigration && (
                    <div className={styles.migrationCard}>
                        <MigrateDatabaseFilesToBlobstore
                            remaining={blobMigrationRemaining}
                            onComplete={hideBlobMigration} />
                    </div>
                )}
            </section>

            <hr className={styles.divider} />

            <details className={styles.disclosure}>
                <summary className={styles.disclosureSummary}>Convert STRM files to symlinks</summary>
                <div className={styles.disclosureBody}>
                    <ConvertStrmToSymlinks savedConfig={savedConfig} />
                </div>
            </details>
        </div>
    );
}

export function isMaintenanceSettingsValid(config: Record<string, string>) {
    return !isScheduledOrphanTaskEnabled(config)
        || ((config["media.library-dir"] ?? "").trim() !== ""
            && getScheduledMinutes(config) !== null);
}

function isScheduledOrphanTaskEnabled(config: Record<string, string>) {
    return config["maintenance.remove-orphaned-schedule-enabled"] === "true";
}

function getScheduledTime(config: Record<string, string>): { hour: number, minute: number, period: "am" | "pm" } {
    const totalMinutes = getScheduledMinutes(config) ?? 0;
    const hour24 = Math.floor(totalMinutes / 60);
    return {
        hour: hour24 % 12 || 12, // 0→12 (midnight), 1→1, ..., 12→12 (noon), 13→1, ...
        minute: totalMinutes % 60,
        period: Math.floor(totalMinutes / 60) >= 12 ? "pm" : "am"
    };
}

function getScheduledMinutes(config: Record<string, string>): number | null {
    const raw = (config["maintenance.remove-orphaned-schedule-time"] ?? "").trim();
    if (!/^\d+$/.test(raw)) return null;
    const value = Number(raw);
    return Number.isInteger(value) && value >= 0 && value <= 1439 ? value : null;
}

function buildScheduledTime(hour: number, minute: number, period: "am" | "pm"): string {
    const hour24 = (hour % 12) + (period === "pm" ? 12 : 0);
    return "" + (hour24 * 60 + minute);
}
