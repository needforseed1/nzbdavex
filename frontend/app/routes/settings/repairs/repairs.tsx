import { Alert, Form } from "react-bootstrap";
import styles from "./repairs.module.css";
import { type Dispatch, type SetStateAction } from "react";
import { isHealthSettingsValid } from "./health-settings";

type RepairsSettingsProps = {
    config: Record<string, string>;
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>;
};

export function RepairsSettings({ config, setNewConfig }: RepairsSettingsProps) {
    const set = (key: string, value: string) => setNewConfig(current => ({ ...current, [key]: value }));
    const automaticRepairs = config["repair.auto-recovery-enabled"] === "true";
    const windowEnabled = config["repair.window.enabled"] === "true";
    return <div className={styles.container}>
        <Form.Check type="switch" id="health-enabled" label="Enable background library scans"
            checked={config["repair.enable"] === "true"}
            onChange={e => set("repair.enable", String(e.target.checked))} />
        <Form.Group className="mt-3" controlId="health-connections">
            <Form.Label>Maximum scan connections</Form.Label>
            <Form.Control className={styles.input} type="number" min={1} max={64}
                value={config["repair.connections"] ?? "2"}
                onChange={e => set("repair.connections", e.target.value)} />
            <Form.Text>Shared across Primary providers; backup providers are only queried for missing articles. Checks pause during playback and downloads.</Form.Text>
        </Form.Group>
        <Form.Group className="mt-3" controlId="health-interval">
            <Form.Label>Recheck available files every (days)</Form.Label>
            <Form.Control className={styles.input} type="number" min={1} max={365}
                value={config["repair.interval-days"] ?? "7"}
                onChange={e => set("repair.interval-days", e.target.value)} />
            <Form.Text>
                Releases under 7 days old check every 2 days (or this interval if shorter, with up to 25% spread);
                releases 30+ days old check at 2× this interval (up to 365 days). Standard and 30+ day checks add
                up to 50% spread to smooth out large imports.
                Missing-article files retry after 1 day, 3 days, then 30 days (or this interval if longer).
                Incomplete checks retry after 1 hour, 6 hours, then 24 hours.
            </Form.Text>
        </Form.Group>
        <Form.Check className="mt-3" type="switch" id="health-window" label="Only check during specified hours"
            checked={windowEnabled} onChange={e => set("repair.window.enabled", String(e.target.checked))} />
        {windowEnabled && <>
            <Form.Group className="mt-3" controlId="health-start">
                <Form.Label>Start time</Form.Label>
                <Form.Control className={styles.input} type="time" value={config["repair.window.start"] ?? "01:00"}
                    onChange={e => set("repair.window.start", e.target.value)} />
            </Form.Group>
            <Form.Group className="mt-3" controlId="health-end">
                <Form.Label>End time</Form.Label>
                <Form.Control className={styles.input} type="time" value={config["repair.window.end"] ?? "07:00"}
                    onChange={e => set("repair.window.end", e.target.value)} />
            </Form.Group>
            <Form.Group className="mt-3" controlId="health-timezone">
                <Form.Label>Timezone</Form.Label>
                <Form.Control className={styles.input} value={config["repair.window.timezone"] ?? "UTC"}
                    placeholder="Europe/Oslo" onChange={e => set("repair.window.timezone", e.target.value)} />
                <Form.Text>For example, Europe/Oslo or UTC. Overnight windows are supported.</Form.Text>
            </Form.Group>
        </>}
        <hr />
        <Form.Check type="switch" id="health-auto-recovery" label="Automatic repairs"
            checked={automaticRepairs} onChange={e => set("repair.auto-recovery-enabled", String(e.target.checked))} />
        <Alert variant="warning" className="mt-2 py-2 small">
            <strong>Warning:</strong> Repairs delete the existing library files through Sonarr/Radarr before
            searching for replacements. If no replacement is found, the files remain unavailable.
        </Alert>
        {automaticRepairs && <Form.Group className="mb-3" controlId="health-recovery-scope">
            <Form.Label>For season packs, replace</Form.Label>
            <Form.Select className={styles.input}
                value={(config["repair.recovery-scope"] ?? "episode").toLowerCase()}
                onChange={e => set("repair.recovery-scope", e.target.value)}>
                <option value="episode">Damaged episodes only</option>
                <option value="season-pack">The entire season</option>
            </Form.Select>
        </Form.Group>}
        <Form.Check className="mb-3" type="switch" id="health-remove-damaged-streams"
            label="Remove damaged streamed downloads"
            checked={config["repair.remove-damaged-streams"] === "true"}
            onChange={e => set("repair.remove-damaged-streams", String(e.target.checked))} />
        <Form.Text as="p" className="mt-n2">
            Streaming apps such as AIOStreams keep their downloads in History, and no Sonarr or Radarr
            can replace them. When a health check confirms missing articles, the whole download is removed
            (unless it was played in the last 10 minutes) so the next play searches for it again.
        </Form.Text>
        <Form.Group controlId="library-dir-input">
            <Form.Label>Library Directory</Form.Label>
            <Form.Control className={styles.input} value={config["media.library-dir"] ?? ""}
                onChange={e => set("media.library-dir", e.target.value)} />
            <Form.Text>Folder containing your imported symlinks or STRM files.</Form.Text>
        </Form.Group>
    </div>;
}

export const isRepairsSettingsValid = isHealthSettingsValid;
