import { Button, Form, InputGroup } from "react-bootstrap";
import { useCallback, useEffect, useMemo, useRef, type Dispatch, type SetStateAction } from "react";
import { TagInput } from "~/components/tag-input/tag-input";
import { MultiCheckboxInput } from "~/components/multi-checkbox-input/multi-checkbox-input";
import { randomUuid } from "~/utils/random";
import styles from "./sabnzbd.module.css"

type SabnzbdSettingsProps = {
    config: Record<string, string>
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>
};

export function SabnzbdSettings({ config, setNewConfig }: SabnzbdSettingsProps) {

    const onRefreshApiKey = useCallback(() => {
        setNewConfig({ ...config, "api.key": generateNewApiKey() })
    }, [setNewConfig, config]);

    const ensureArticleExistanceSetting =
        useEnsureArticleExistanceSetting(config, setNewConfig);

    return (
        <div className={styles.container}>
            <Form.Group>
                <Form.Label htmlFor="api-key-input">API Key</Form.Label>
                <InputGroup className={styles.input}>
                    <Form.Control
                        type="text"
                        id="api-key-input"
                        aria-describedby="api-key-help"
                        value={config["api.key"]}
                        readOnly />
                    <Button variant="primary" onClick={onRefreshApiKey}>
                        Refresh
                    </Button>
                </InputGroup>
                <Form.Text id="api-key-help" muted>
                    Use this API key when configuring your download client in Radarr or Sonarr.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Label htmlFor="categories-input">Categories</Form.Label>
                <TagInput
                    className={!isValidCategories(config["api.categories"]) ? `${styles.error} ${styles.input}` : styles.input}
                    aria-invalid={!isValidCategories(config["api.categories"]) || undefined}
                    id="categories-input"
                    aria-describedby="categories-help"
                    value={config["api.categories"]}
                    placeholder="tv, movies, audio, software"
                    onChange={value => setNewConfig({ ...config, "api.categories": value })} />
                <Form.Text id="categories-help" muted>
                    The complete list of categories for organizing imported NZBs. Leave blank to use
                    audio, software, tv, and movies. Only letters, numbers, and dashes are allowed.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Label htmlFor="manual-category-input">Manual Upload Category</Form.Label>
                <Form.Control
                    className={styles.input}
                    type="text"
                    id="manual-category-input"
                    aria-describedby="manual-category-help"
                    value={config["api.manual-category"]}
                    placeholder="uncategorized"
                    isInvalid={!isValidManualCategory(config["api.manual-category"] ?? "")}
                    onChange={e => setNewConfig({ ...config, "api.manual-category": e.target.value })} />
                <Form.Text id="manual-category-help" muted>
                    The category to use for manual uploads through the Queue page. Use one name containing only letters, numbers, and dashes.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Label htmlFor="import-strategy-input">Import Strategy</Form.Label>
                <Form.Select
                    className={styles.input}
                    value={config["api.import-strategy"]}
                    onChange={e => setNewConfig({ ...config, "api.import-strategy": e.target.value })}
                >
                    <option value="symlinks">Symlinks — Plex</option>
                    <option value="strm">STRM Files — Emby/Jellyfin</option>
                </Form.Select>
                <Form.Text id="import-strategy-help" muted>
                    If you need to be able to stream from Plex, you will need to configure rclone and should select the `Symlinks` option here. If you only need to stream through Emby or Jellyfin, then you can skip rclone altogether and select the `STRM Files` option.
                </Form.Text>
            </Form.Group>
            {/* <hr /> */}
            {config["api.import-strategy"] === 'symlinks' &&
                <Form.Group className={styles.subGroup}>
                    <Form.Label htmlFor="mount-dir-input">Rclone Mount Directory</Form.Label>
                    <Form.Control
                        className={styles.input}
                        type="text"
                        id="mount-dir-input"
                        aria-describedby="mount-dir-help"
                        placeholder="/mnt/nzbdav"
                        value={config["rclone.mount-dir"]}
                        isInvalid={!config["rclone.mount-dir"]?.trim()}
                        onChange={e => setNewConfig({ ...config, "rclone.mount-dir": e.target.value })} />
                    <Form.Text id="mount-dir-help" muted>
                        The location at which you've mounted (or will mount) the webdav root, through Rclone. This is used to tell Radarr / Sonarr where to look for completed "downloads."
                    </Form.Text>
                </Form.Group>
            }
            {config["api.import-strategy"] === 'strm' &&
                <Form.Group className={styles.subGroup}>
                    <Form.Label htmlFor="completed-downloads-dir-input">Completed Downloads Dir</Form.Label>
                    <Form.Control
                        className={styles.input}
                        type="text"
                        id="completed-downloads-dir-input"
                        aria-describedby="completed-downloads-dir-help"
                        placeholder="/data/completed-downloads"
                        value={config["api.completed-downloads-dir"]}
                        isInvalid={!config["api.completed-downloads-dir"]?.trim()}
                        onChange={e => setNewConfig({ ...config, "api.completed-downloads-dir": e.target.value })} />
                    <Form.Text id="completed-downloads-dir-help" muted>
                        This is used to tell Radarr / Sonarr where to look for completed "downloads." Make sure this path is also visible to your Radarr / Sonarr containers. The "downloads" placed in this folder will all be *.strm files that point to nzbdav for streaming.
                    </Form.Text>
                </Form.Group>
            }
            <hr />
            <Form.Group>
                <Form.Label htmlFor="ignored-files-input">Ignored Files</Form.Label>
                <TagInput
                    className={styles.input}
                    id="ignored-files-input"
                    aria-describedby="ignored-files-help"
                    placeholder="*.nfo, *.par2, *.sfv, *sample.mkv"
                    value={config["api.download-file-blocklist"]}
                    onChange={value => setNewConfig({ ...config, "api.download-file-blocklist": value })} />
                <Form.Text id="ignored-files-help" muted>
                    Files that match these patterns will be ignored and not mounted onto the webdav when processing an nzb. Wildcards (*) are supported.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Label htmlFor="duplicate-nzb-behavior-input">Behavior for Duplicate NZBs</Form.Label>
                <Form.Select
                    className={styles.input}
                    aria-describedby="duplicate-nzb-behavior-help"
                    value={config["api.duplicate-nzb-behavior"]}
                    onChange={e => setNewConfig({ ...config, "api.duplicate-nzb-behavior": e.target.value })}
                >
                    <option value="increment">Download again with suffix (2)</option>
                    <option value="mark-failed">Mark the download as failed</option>
                </Form.Select>
                <Form.Text id="duplicate-nzb-behavior-help" muted>
                    When an NZB is added, a new folder is created on the webdav. What should be done when the download folder for an NZB already exists?
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Check
                    className={styles.input}
                    type="switch"
                    id="ensure-importable-video-checkbox"
                    aria-describedby="ensure-importable-video-help"
                    label={`Fail downloads for nzbs without video content`}
                    checked={config["api.ensure-importable-video"] === "true"}
                    onChange={e => setNewConfig({ ...config, "api.ensure-importable-video": "" + e.target.checked })} />
                <Form.Text id="ensure-importable-video-help" muted>
                    Whether to mark downloads as `failed` when no single video file is found inside the nzb. This will force Radarr / Sonarr to automatically look for a new nzb.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Check
                    className={styles.input}
                    type="switch"
                    id="ensure-article-existence-checkbox"
                    aria-describedby="ensure-article-existence-help"
                    label={`Check article availability before completing`}
                    ref={ensureArticleExistanceSetting.masterCheckboxRef}
                    checked={!ensureArticleExistanceSetting.areNoneSelected}
                    onChange={e => ensureArticleExistanceSetting.onMasterCheckboxChange(e.target.checked)} />
                <Form.Text id="ensure-article-existence-help" muted>
                    Checks required articles for important files with NNTP STAT before marking the queue item complete.
                    This does not download, repair, hash-check, or validate media quality. If any required article is
                    unavailable, the queue item fails so Radarr / Sonarr can try another NZB.
                </Form.Text>
                <MultiCheckboxInput
                    options={ensureArticleExistanceSetting.categories}
                    value={config["api.ensure-article-existence-categories"] ?? ""}
                    onChange={value => setNewConfig({ ...config, "api.ensure-article-existence-categories": value })}
                />
            </Form.Group>
            {!ensureArticleExistanceSetting.areNoneSelected &&
                <Form.Group className={styles.subGroup}>
                    <Form.Label htmlFor="ensure-article-existence-mode-input">Verification depth — Library / Arr imports</Form.Label>
                    <Form.Select
                        className={styles.input}
                        id="ensure-article-existence-mode-input"
                        aria-describedby="ensure-article-existence-mode-help"
                        value={config["api.ensure-article-existence-mode"] === "sampled" ? "sampled" : "full"}
                        onChange={e => setNewConfig({ ...config, "api.ensure-article-existence-mode": e.target.value })}
                    >
                        <option value="full">Full — verify every required article</option>
                        <option value="sampled">Sampled — verify spaced articles, defer full scan to background</option>
                    </Form.Select>
                    <Form.Label htmlFor="ensure-article-existence-streaming-mode-input" style={{ marginTop: '15px' }}>
                        Verification depth — Direct streams
                    </Form.Label>
                    <Form.Select
                        className={styles.input}
                        id="ensure-article-existence-streaming-mode-input"
                        aria-describedby="ensure-article-existence-mode-help"
                        value={config["api.ensure-article-existence-streaming-mode"] === "sampled" ? "sampled" : "full"}
                        onChange={e => setNewConfig({ ...config, "api.ensure-article-existence-streaming-mode": e.target.value })}
                    >
                        <option value="full">Full — verify every required article</option>
                        <option value="sampled">Sampled — verify spaced articles, defer full scan to background</option>
                    </Form.Select>
                    {(config["api.ensure-article-existence-mode"] === "sampled" ||
                        config["api.ensure-article-existence-streaming-mode"] === "sampled") &&
                        <>
                            <Form.Label htmlFor="ensure-article-existence-sample-count-input" style={{ marginTop: '15px' }}>
                                Sampled article count
                            </Form.Label>
                            <Form.Control
                                className={styles.input}
                                type="number"
                                min="128"
                                max="4096"
                                step="1"
                                id="ensure-article-existence-sample-count-input"
                                aria-describedby="ensure-article-existence-mode-help"
                                placeholder="1024"
                                value={config["api.ensure-article-existence-sample-count"] ?? "1024"}
                                isInvalid={!isValidSampledArticleCount(config)}
                                onChange={e => setNewConfig({ ...config, "api.ensure-article-existence-sample-count": e.target.value })}
                            />
                        </>
                    }
                    <Form.Text id="ensure-article-existence-mode-help" muted>
                        <strong>Library / Arr imports</strong> applies to Sonarr, Radarr, and manual queue items.{" "}
                        <strong>Direct streams</strong> applies to jobs submitted with the <code>streaming:</code> API key
                        (such as AIOStreams / Nuvio) and Search Profile playback. Sampled mode verifies evenly spaced
                        articles up to the configured sample count (128–4,096, default 1,024, plus each episode's tail
                        in season packs) and leaves full verification to background health checks. Automatic and manual
                        Arr repairs always run a full check.
                    </Form.Text>
                </Form.Group>
            }
            <hr />
            <Form.Group>
                <Form.Check
                    className={styles.input}
                    type="switch"
                    id="ignore-history-limit-checkbox"
                    aria-describedby="ignore-history-limit-help"
                    label={`Always send full History to Radarr/Sonarr`}
                    checked={config["api.ignore-history-limit"] === "true"}
                    onChange={e => setNewConfig({ ...config, "api.ignore-history-limit": "" + e.target.checked })} />
                <Form.Text id="ignore-history-limit-help" muted>
                    When enabled, this will ignore the History limit sent by radarr/sonarr and always reply with all History items.&nbsp;
                    <a href="https://github.com/Sonarr/Sonarr/issues/5452">See here</a>.
                </Form.Text>
            </Form.Group>
            <hr />
            <Form.Group>
                <Form.Check
                    className={styles.input}
                    type="switch"
                    id="nzb-backup-enabled-checkbox"
                    aria-describedby="nzb-backup-location-help"
                    label={`Save backup copies of incoming NZBs`}
                    checked={config["api.nzb-backup-enabled"] === "true"}
                    onChange={e => setNewConfig({ ...config, "api.nzb-backup-enabled": "" + e.target.checked })} />
                <Form.Control
                    className={styles.input}
                    style={{ marginTop: '15px' }}
                    type="text"
                    id="nzb-backup-location-input"
                    aria-describedby="nzb-backup-location-help"
                    placeholder="/data/nzb-backups"
                    value={config["api.nzb-backup-location"]}
                    disabled={config["api.nzb-backup-enabled"] !== "true"}
                    isInvalid={!isValidNzbBackupLocation(config)}
                    onChange={e => setNewConfig({ ...config, "api.nzb-backup-location": e.target.value })} />
                <Form.Label htmlFor="nzb-backup-retention-count-input" style={{ marginTop: '15px' }}>
                    Maximum NZB backups
                </Form.Label>
                <Form.Control
                    className={styles.input}
                    type="number"
                    min="1"
                    step="1"
                    id="nzb-backup-retention-count-input"
                    aria-describedby="nzb-backup-location-help"
                    value={config["api.nzb-backup-retention-count"]}
                    disabled={config["api.nzb-backup-enabled"] !== "true"}
                    isInvalid={!isValidNzbBackupRetentionCount(config)}
                    onChange={e => setNewConfig({ ...config, "api.nzb-backup-retention-count": e.target.value })} />
                <Form.Text id="nzb-backup-location-help" muted>
                    When enabled, a copy of each incoming NZB will be saved to this directory, organized by category.
                    The directory will be created if it doesn't already exist. The retention limit keeps the newest
                    NZB backups across all categories combined.
                </Form.Text>
            </Form.Group>
        </div>
    );
}

function useEnsureArticleExistanceSetting(
    config: Record<string, string>,
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>
) {
    const manualCategoryValue = config["api.manual-category"];
    const categoriesValue = config["api.categories"];
    const healthCheckCategoriesValue = config["api.ensure-article-existence-categories"];

    const manualCategory = useMemo(() => {
        return !!(manualCategoryValue?.trim())
            ? manualCategoryValue.trim()
            : "uncategorized";
    }, [manualCategoryValue]);

    const categories = useMemo(() => {
        var list = !!(categoriesValue?.trim())
            ? categoriesValue.split(",").map(c => c.trim()).filter(c => c.length > 0)
            : ["audio", "software", "tv", "movies"];
        return [manualCategory, ...list];
    }, [categoriesValue]);

    const healthCheckCategories = useMemo(() => {
        const cats = healthCheckCategoriesValue;
        if (!cats || cats.trim() === "") return [];
        return cats.split(",").map(c => c.trim()).filter(c => c.length > 0);
    }, [healthCheckCategoriesValue]);

    const masterCheckboxRef = useRef<HTMLInputElement>(null);
    const areAllSelected = categories.length > 0 && categories.every(c => healthCheckCategories.includes(c));
    const areNoneSelected = healthCheckCategories.length === 0 || categories.every(c => !healthCheckCategories.includes(c));
    const areSomeSelected = !areAllSelected && !areNoneSelected;

    useEffect(() => {
        if (masterCheckboxRef.current) {
            masterCheckboxRef.current.indeterminate = areSomeSelected;
        }
    }, [areSomeSelected]);

    const onMasterCheckboxChange = useCallback((checked: boolean) => {
        if (checked) {
            setNewConfig(prev => ({ ...prev, "api.ensure-article-existence-categories": categories.join(", ") }));
        } else {
            setNewConfig(prev => ({ ...prev, "api.ensure-article-existence-categories": "" }));
        }
    }, [setNewConfig, categories]);

    return {
        categories,
        masterCheckboxRef,
        areAllSelected,
        areNoneSelected,
        areSomeSelected,
        onMasterCheckboxChange
    }
}

export function isSabnzbdSettingsValid(newConfig: Record<string, string>) {
    return isValidCategories(newConfig["api.categories"] ?? "")
        && isValidManualCategory(newConfig["api.manual-category"] ?? "")
        && isValidImportConfiguration(newConfig)
        && isValidSampledArticleCount(newConfig)
        && isValidNzbBackupLocation(newConfig)
        && isValidNzbBackupRetentionCount(newConfig);
}

export function generateNewApiKey(): string {
    return randomUuid().replaceAll("-", "");
}

function isValidCategories(categories: string): boolean {
    if (categories === "") return true;
    var parts = categories.split(",");
    return parts.map(x => x.trim()).every(x => isAlphaNumericWithDashes(x));
}

function isValidManualCategory(category: string): boolean {
    return isAlphaNumericWithDashes(category.trim());
}

function isValidImportConfiguration(config: Record<string, string>): boolean {
    const strategy = config["api.import-strategy"];
    if (strategy === "symlinks") {
        return (config["rclone.mount-dir"] ?? "").trim() !== "";
    }
    if (strategy === "strm") {
        return (config["api.completed-downloads-dir"] ?? "").trim() !== ""
            && isAbsoluteHttpUrl(config["general.base-url"] ?? "");
    }
    return false;
}

function isAbsoluteHttpUrl(value: string): boolean {
    try {
        const url = new URL(value.trim());
        return (url.protocol === "http:" || url.protocol === "https:") && url.host !== "";
    } catch {
        return false;
    }
}

function isValidNzbBackupLocation(config: Record<string, string>) {
    return config["api.nzb-backup-enabled"] !== "true"
        || !!config["api.nzb-backup-location"]?.trim();
}

function isValidSampledArticleCount(config: Record<string, string>) {
    const usesSampled = config["api.ensure-article-existence-mode"] === "sampled"
        || config["api.ensure-article-existence-streaming-mode"] === "sampled";
    if (!usesSampled) return true;
    const raw = (config["api.ensure-article-existence-sample-count"] ?? "1024").trim();
    if (raw === "") return false;
    const value = Number(raw);
    return Number.isSafeInteger(value) && value >= 128 && value <= 4096;
}

function isValidNzbBackupRetentionCount(config: Record<string, string>) {
    if (config["api.nzb-backup-enabled"] !== "true") return true;
    const value = Number(config["api.nzb-backup-retention-count"]);
    return Number.isSafeInteger(value) && value >= 1;
}

function isAlphaNumericWithDashes(input: string): boolean {
    const regex = /^[A-Za-z0-9-]+$/;
    return regex.test(input);
}
