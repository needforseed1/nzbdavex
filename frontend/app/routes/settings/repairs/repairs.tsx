import { Form } from "react-bootstrap";
import styles from "./repairs.module.css";
import { type Dispatch, type SetStateAction } from "react";
import { isHealthSettingsValid } from "./health-settings";

type RepairsSettingsProps = {
    config: Record<string, string>;
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>;
};

export function RepairsSettings({ config, setNewConfig }: RepairsSettingsProps) {
    const set = (key: string, value: string) => setNewConfig(current => ({ ...current, [key]: value }));
    const windowEnabled = config["repair.window.enabled"] === "true";
    return <div className={styles.container}>
        <p>Check article availability while keeping your files and library links. Missing articles are reported for attention; checks do not delete files or request replacements.</p>
        <Form.Check type="switch" id="health-enabled" label="Enable automatic health checks"
            checked={config["repair.enable"] === "true"}
            onChange={e => set("repair.enable", String(e.target.checked))} />
        <Form.Group className="mt-3" controlId="health-connections">
            <Form.Label>Maximum background health connections</Form.Label>
            <Form.Control className={styles.input} type="number" min={1} max={64}
                value={config["repair.connections"] ?? "2"}
                onChange={e => set("repair.connections", e.target.value)} />
            <Form.Text>Shared across all providers, manual rechecks, and retries. Checks pause while playback or download processing is active. Download-time verification keeps its own limits.</Form.Text>
        </Form.Group>
        <Form.Group className="mt-3" controlId="health-interval">
            <Form.Label>Recheck available files every (days)</Form.Label>
            <Form.Control className={styles.input} type="number" min={1} max={365}
                value={config["repair.interval-days"] ?? "7"}
                onChange={e => set("repair.interval-days", e.target.value)} />
            <Form.Text>Measured from the last successful check, including import checks, regardless of release age. Changing this recalculates existing dates. Unverified checks retry after 1 hour; missing articles after 24 hours.</Form.Text>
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
                <Form.Text>Use a timezone such as Europe/Oslo or UTC. Overnight windows are supported. Checks pause at closing time and resume from saved progress. Start and end must differ.</Form.Text>
            </Form.Group>
        </>}
        <hr />
        <Form.Group controlId="library-dir-input">
            <Form.Label>Library Directory</Form.Label>
            <Form.Control className={styles.input} value={config["media.library-dir"] ?? ""}
                onChange={e => set("media.library-dir", e.target.value)} />
            <Form.Text>The organized library containing imported symlinks or STRM files. Used by library maintenance; health checks do not require it.</Form.Text>
        </Form.Group>
    </div>;
}

export const isRepairsSettingsValid = isHealthSettingsValid;
