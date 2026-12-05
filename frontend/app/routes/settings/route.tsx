import { Appearance } from "~/components/appearance/appearance";
import type { Route } from "./+types/route";
import styles from "./route.module.css"
import { Tabs, Tab, Button, Accordion } from "react-bootstrap"
import { backendClient } from "~/clients/backend-client.server";
import { isUsenetSettingsValid, UsenetSettings } from "./usenet/usenet";
import { isSabnzbdSettingsValid, SabnzbdSettings } from "./sabnzbd/sabnzbd";
import { isWebdavSettingsValid, WebdavSettings } from "./webdav/webdav";
import { isArrsSettingsValid, ArrsSettings } from "./arrs/arrs";
import { isIndexersSettingsValid, IndexersSettings } from "./indexers/indexers";
import { isProfilesSettingsValid, ProfilesSettings } from "./profiles/profiles";
import { isMaintenanceSettingsValid, Maintenance } from "./maintenance/maintenance";
import { isRepairsSettingsValid, RepairsSettings } from "./repairs/repairs";
import { isWatchdogSettingsValid, WatchdogSettings } from "./watchdog/watchdog";
import { isPreflightSettingsValid, PreflightSettings } from "./preflight/preflight";
import { isRcloneSettingsValid, RcloneSettings } from "./rclone/rclone";
import { isPlexSettingsValid, PlexSettings } from "./plex/plex";
import { useCallback, useEffect, useState, type ReactNode } from "react";
import { useBlocker, useSearchParams, type ShouldRevalidateFunctionArgs } from "react-router";
import { ConfirmModal } from "~/components/confirm-modal/confirm-modal";
import {
    getDirtySettingsSections,
    getSettingsSectionTab,
    getValidationSections,
    normalizeSettingsTab,
    SETTINGS_SECTION_LABELS,
    type SettingsSection,
    type SettingsTab,
} from "./settings-state";


export async function loader({ request }: Route.LoaderArgs) {
    const [settingsMetadata, blobMigrationRemaining] = await Promise.all([
        backendClient.getSettingsMetadata(),
        backendClient.getBlobMigrationRemaining(),
    ]);

    const config = Object.fromEntries(settingsMetadata.map(item => [item.key, item.effectiveValue]));

    return {
        config,
        blobMigrationRemaining,
    }
}

// Switching tabs only rewrites `?tab=`; refetching would not change the form.
export function shouldRevalidate({ currentUrl, nextUrl, defaultShouldRevalidate }: ShouldRevalidateFunctionArgs) {
    return currentUrl.pathname === nextUrl.pathname ? false : defaultShouldRevalidate;
}

export default function Settings(props: Route.ComponentProps) {
    return (
        <Body {...props.loaderData} />
    );
}

type BodyProps = {
    config: Record<string, string>,
    blobMigrationRemaining: number,
};

function Body(props: BodyProps) {
    // stateful variables
    const [config, setConfig] = useState(props.config);
    const [newConfig, setNewConfig] = useState(config);
    const [isSaving, setIsSaving] = useState(false);
    const [isSaved, setIsSaved] = useState(false);
    const [saveError, setSaveError] = useState<string | null>(null);
    const [searchParams, setSearchParams] = useSearchParams();
    const activeTab = normalizeSettingsTab(searchParams.get("tab"));
    const [openAdvanced, setOpenAdvanced] = useState<string[]>([]);
    const [revealing, setRevealing] = useState<SettingsSection | null>(null);

    // derived variables
    const changedKeys = new Set(Object.keys(getChangedConfig(config, newConfig)));
    const dirtySections = getDirtySettingsSections(changedKeys);
    const validationSections = getValidationSections(changedKeys, dirtySections);
    const isUsenetUpdated = dirtySections.has("usenet");
    const isIndexersUpdated = dirtySections.has("indexers");
    const isProfilesUpdated = dirtySections.has("profiles");
    const isWatchdogUpdated = dirtySections.has("watchdog");
    const isPreflightUpdated = dirtySections.has("preflight");
    const isWebdavUpdated = dirtySections.has("webdav");
    const isSabnzbdUpdated = dirtySections.has("sabnzbd");
    const isArrsUpdated = dirtySections.has("arrs");
    const isRepairsUpdated = dirtySections.has("repairs");
    const isRcloneUpdated = dirtySections.has("rclone");
    const isPlexUpdated = dirtySections.has("plex");
    const isMaintenanceUpdated = dirtySections.has("maintenance");
    const isUpdated = changedKeys.size > 0;
    const isAdvancedUpdated = isWebdavUpdated || isSabnzbdUpdated || isArrsUpdated || isRepairsUpdated || isRcloneUpdated || isPlexUpdated || isMaintenanceUpdated;
    const navigationBlocker = useNavigationBlocker(isUpdated);
    useUnloadWarning(isUpdated);

    const usenetTitle = tabTitle("Usenet", isUsenetUpdated);
    const indexersTitle = tabTitle("Indexers", isIndexersUpdated);
    const profilesTitle = tabTitle("Search Profiles", isProfilesUpdated);
    const watchdogTitle = tabTitle("Watchdog", isWatchdogUpdated);
    const preflightTitle = tabTitle("Preflight", isPreflightUpdated);
    const advancedTitle = tabTitle("Advanced", isAdvancedUpdated);

    const invalidSection = findInvalidSection(validationSections, [
        ["sabnzbd", () => isSabnzbdSettingsValid(newConfig)],
        ["webdav", () => isWebdavSettingsValid(newConfig)],
        ["arrs", () => isArrsSettingsValid(newConfig)],
        ["indexers", () => isIndexersSettingsValid(newConfig)],
        ["profiles", () => isProfilesSettingsValid(newConfig)],
        ["usenet", () => isUsenetSettingsValid(newConfig)],
        ["watchdog", () => isWatchdogSettingsValid(newConfig)],
        ["preflight", () => isPreflightSettingsValid(newConfig)],
        ["rclone", () => isRcloneSettingsValid(newConfig)],
        ["plex", () => isPlexSettingsValid(newConfig)],
        ["repairs", () => isRepairsSettingsValid(newConfig)],
        ["maintenance", () => isMaintenanceSettingsValid(newConfig)],
    ]);

    // events
    const selectTab = useCallback((tab: SettingsTab) => {
        setSearchParams(prev => {
            const next = new URLSearchParams(prev);
            next.set("tab", tab);
            return next;
        }, { replace: true, preventScrollReset: true });
    }, [setSearchParams]);

    // Bring the section that blocks saving into view: switch tab, open its
    // accordion item, then focus the first field it marks as invalid.
    const onRevealInvalid = useCallback((section: SettingsSection) => {
        const tab = getSettingsSectionTab(section);
        if (tab !== activeTab) selectTab(tab);
        if (tab === "advanced") setOpenAdvanced(open => open.includes(section) ? open : [...open, section]);
        setRevealing(section);
    }, [activeTab, selectTab]);

    useEffect(() => {
        if (!revealing) return;
        // Let a newly opened accordion item finish expanding before scrolling.
        const timer = setTimeout(() => {
            setRevealing(null);
            const container = document.querySelector(`[data-settings-section="${revealing}"]`);
            if (!container) return;
            const field = container.querySelector<HTMLElement>(INVALID_FIELD_SELECTOR);
            (field ?? container).scrollIntoView({ behavior: "smooth", block: "center" });
            field?.focus({ preventScroll: true });
        }, getSettingsSectionTab(revealing) === "advanced" ? 380 : 50);
        return () => clearTimeout(timer);
    }, [revealing]);

    // A save confirmation only needs to be seen, not dismissed.
    useEffect(() => {
        if (!isSaved) return;
        const timer = setTimeout(() => setIsSaved(false), 4000);
        return () => clearTimeout(timer);
    }, [isSaved]);

    const onClear = useCallback(() => {
        setNewConfig(config);
        setIsSaved(false);
        setSaveError(null);
    }, [config, setNewConfig]);

    const onSave = useCallback(async () => {
        const configAtSave = config;
        const newConfigAtSave = newConfig;
        const changedConfig = getChangedConfig(configAtSave, newConfigAtSave);

        setIsSaving(true);
        setIsSaved(false);
        setSaveError(null);

        try {
            const form = new FormData();
            form.append("config", JSON.stringify(changedConfig));
            const response = await fetch("/settings/update", {
                method: "POST",
                body: form,
            });
            const result = await response.json().catch(() => null) as { status?: boolean, error?: string } | null;
            if (!response.ok || result?.status !== true) {
                throw new Error(result?.error || `Failed to save settings (${response.status})`);
            }

            const savedConfig = {
                ...newConfigAtSave,
                "webdav.pass": "",
                "rclone.pass": "",
                "plex.token": "",
            };
            setConfig(savedConfig);
            setNewConfig(current => ({
                ...current,
                // Clear a successfully submitted replacement from browser
                // state, but preserve a newer password typed while saving.
                "webdav.pass": current["webdav.pass"] === newConfigAtSave["webdav.pass"]
                    ? ""
                    : current["webdav.pass"],
                "rclone.pass": current["rclone.pass"] === newConfigAtSave["rclone.pass"]
                    ? ""
                    : current["rclone.pass"],
                "plex.token": current["plex.token"] === newConfigAtSave["plex.token"]
                    ? ""
                    : current["plex.token"],
            }));
            setIsSaved(true);
        } catch (error) {
            setSaveError(error instanceof Error ? error.message : "Failed to save settings");
        } finally {
            setIsSaving(false);
        }
    }, [config, newConfig, setIsSaving, setIsSaved, setConfig]);

    return (
        <div className={styles.container}>
            <Tabs
                activeKey={activeTab}
                onSelect={x => selectTab(normalizeSettingsTab(x))}
                className={styles.tabs}
            >
                <Tab eventKey="usenet" title={usenetTitle}>
                    <div data-settings-section="usenet">
                        <UsenetSettings savedConfig={config} config={newConfig} setNewConfig={setNewConfig} />
                    </div>
                </Tab>
                <Tab eventKey="indexers" title={indexersTitle}>
                    <div data-settings-section="indexers">
                        <IndexersSettings config={newConfig} setNewConfig={setNewConfig} />
                    </div>
                </Tab>
                <Tab eventKey="profiles" title={profilesTitle}>
                    <div data-settings-section="profiles">
                        <ProfilesSettings config={newConfig} setNewConfig={setNewConfig} />
                    </div>
                </Tab>
                <Tab eventKey="watchdog" title={watchdogTitle}>
                    <div data-settings-section="watchdog">
                        <WatchdogSettings config={newConfig} setNewConfig={setNewConfig} />
                    </div>
                </Tab>
                <Tab eventKey="preflight" title={preflightTitle}>
                    <div data-settings-section="preflight">
                        <PreflightSettings config={newConfig} setNewConfig={setNewConfig} />
                    </div>
                </Tab>
                <Tab eventKey="appearance" title="Appearance">
                    <Appearance />
                </Tab>
                <Tab eventKey="advanced" title={advancedTitle}>
                    <div className={styles.advanced}>
                        <div className={styles.advancedIntro}>
                            <div className={styles.advancedTitle}>Advanced Settings</div>
                            <div className={styles.advancedSubtitle}>
                                Integrations, server access, and maintenance. Expand a section to view its options.
                            </div>
                        </div>
                        <Accordion
                            className={styles.advancedAccordion}
                            alwaysOpen
                            activeKey={openAdvanced}
                            onSelect={keys => setOpenAdvanced(Array.isArray(keys) ? keys : keys ? [keys] : [])}>
                            <AdvancedItem
                                eventKey="webdav"
                                title="WebDAV"
                                description="Remote file access — credentials, hidden files, and read-only mode."
                                isUpdated={isWebdavUpdated}>
                                <WebdavSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="sabnzbd"
                                title="SABnzbd"
                                description="Compatible API for *arr apps — API key, categories, import strategy."
                                isUpdated={isSabnzbdUpdated}>
                                <SabnzbdSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="arrs"
                                title="Radarr / Sonarr"
                                description="Connect Radarr and Sonarr instances and configure queue rules."
                                isUpdated={isArrsUpdated}>
                                <ArrsSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="repairs"
                                title="Library health"
                                description="Background availability scans, optional repairs, and allowed checking hours."
                                isUpdated={isRepairsUpdated}>
                                <RepairsSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="rclone"
                                title="Rclone Server"
                                description="Remote control protocol settings for mounting nzbdav via rclone."
                                isUpdated={isRcloneUpdated}>
                                <RcloneSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="plex"
                                title="Plex"
                                description="Label existing mount reads using current Plex sessions and background activities."
                                isUpdated={isPlexUpdated}>
                                <PlexSettings config={newConfig} setNewConfig={setNewConfig} />
                            </AdvancedItem>
                            <AdvancedItem
                                eventKey="maintenance"
                                title="Maintenance"
                                description="Unlinked file cleanup, database vacuum, and one-off migration tools."
                                isUpdated={isMaintenanceUpdated}>
                                <Maintenance
                                    savedConfig={config}
                                    config={newConfig}
                                    setNewConfig={setNewConfig}
                                    blobMigrationRemaining={props.blobMigrationRemaining} />
                            </AdvancedItem>
                        </Accordion>
                    </div>
                </Tab>
            </Tabs>
            <SaveBar
                dirtySections={[...dirtySections]}
                invalidSection={invalidSection}
                isSaving={isSaving}
                isSaved={isSaved && !isUpdated}
                saveError={saveError}
                onRevealInvalid={onRevealInvalid}
                onDiscard={onClear}
                onSave={onSave}
                onDismissError={() => setSaveError(null)} />
            <ConfirmModal
                show={navigationBlocker.showConfirmation}
                title="Unsaved Changes"
                message={<>You have unsaved changes.<br/>Are you sure you want to leave this page?</>}
                cancelText="Stay"
                confirmText="Leave"
                onCancel={navigationBlocker.onCancelNavigation}
                onConfirm={navigationBlocker.onConfirmNavigation}
            />
        </div>
    );
}

function tabTitle(label: string, isDirty: boolean): ReactNode {
    return (
        <span className={styles.tabLabel}>
            {isDirty && <PencilIcon />}
            {label}
        </span>
    );
}

function PencilIcon() {
    return (
        <svg
            className={styles.tabIcon}
            width="12"
            height="12"
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            strokeWidth="2"
            strokeLinecap="round"
            strokeLinejoin="round"
            aria-hidden="true"
        >
            <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7" />
            <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z" />
        </svg>
    );
}

type AdvancedItemProps = {
    eventKey: string,
    title: string,
    description: string,
    isUpdated: boolean,
    children: ReactNode,
};

function AdvancedItem({ eventKey, title, description, isUpdated, children }: AdvancedItemProps) {
    return (
        <Accordion.Item eventKey={eventKey} className={styles.advancedItem} data-settings-section={eventKey}>
            <Accordion.Header className={styles.advancedItemHeader}>
                <div className={styles.advancedItemHeaderInner}>
                    <div className={styles.advancedItemTitleRow}>
                        <span className={styles.advancedItemTitle}>{title}</span>
                        {isUpdated && (
                            <span className={styles.advancedItemBadge}>Unsaved</span>
                        )}
                    </div>
                    <span className={styles.advancedItemDescription}>{description}</span>
                </div>
            </Accordion.Header>
            <Accordion.Body className={styles.advancedItemBody}>
                {children}
            </Accordion.Body>
        </Accordion.Item>
    );
}

type SaveBarProps = {
    dirtySections: SettingsSection[],
    invalidSection: SettingsSection | null,
    isSaving: boolean,
    isSaved: boolean,
    saveError: string | null,
    onRevealInvalid: (section: SettingsSection) => void,
    onDiscard: () => void,
    onSave: () => void,
    onDismissError: () => void,
};

/** Sticks to the bottom of the viewport while there is something to save or report. */
function SaveBar(props: SaveBarProps) {
    const { dirtySections, invalidSection, isSaving, isSaved, saveError } = props;
    const isDirty = dirtySections.length > 0;
    if (!isDirty && !isSaving && !isSaved && !saveError) return null;

    const status = saveError
        ? <span className={styles.saveBarError}>
            Settings were not saved: {saveError}
            <button type="button" className={styles.saveBarLink} onClick={props.onDismissError}>Dismiss</button>
        </span>
        : isSaving ? <span>Saving…</span>
        : invalidSection
            ? <span className={styles.saveBarWarning}>
                {SETTINGS_SECTION_LABELS[invalidSection]} settings need attention before saving.
                <button type="button" className={styles.saveBarLink} onClick={() => props.onRevealInvalid(invalidSection)}>
                    Show problem
                </button>
            </span>
        : isDirty ? <span>Unsaved changes in {dirtySections.map(x => SETTINGS_SECTION_LABELS[x]).join(", ")}</span>
        : <span className={styles.saveBarSuccess}>Settings saved.</span>;

    return (
        <div className={styles.saveBar} role="region" aria-label="Unsaved settings">
            <div className={styles.saveBarStatus} role="status">{status}</div>
            {isDirty && <div className={styles.saveBarActions}>
                <Button variant="secondary" disabled={isSaving} onClick={props.onDiscard}>Discard</Button>
                <Button variant="primary" disabled={isSaving || !!invalidSection} onClick={props.onSave}>
                    {isSaving ? "Saving…" : "Save"}
                </Button>
            </div>}
        </div>
    );
}

// Fields mark themselves invalid through react-bootstrap's `isInvalid` or `aria-invalid`.
const INVALID_FIELD_SELECTOR = ".is-invalid, [aria-invalid='true']";

function findInvalidSection(
    sections: ReadonlySet<SettingsSection>,
    checks: [SettingsSection, () => boolean][],
): SettingsSection | null {
    for (const [section, isValid] of checks) {
        if (sections.has(section) && !isValid()) return section;
    }
    return null;
}

function getChangedConfig(
    config: Record<string, string>,
    newConfig: Record<string, string>
): Record<string, string> {
    let changedConfig: Record<string, string> = {};
    const configKeys = new Set([...Object.keys(config), ...Object.keys(newConfig)]);
    for (const configKey of configKeys) {
        if (config[configKey] !== newConfig[configKey]) {
            changedConfig[configKey] = newConfig[configKey];
        }
    }
    return changedConfig;
}

function useNavigationBlocker(isConfigUpdated: boolean) {
    // Tab changes only rewrite `?tab=`, so only leaving Settings needs confirming.
    const blocker = useBlocker(({ currentLocation, nextLocation }) =>
        isConfigUpdated && currentLocation.pathname !== nextLocation.pathname);

    const onConfirmNavigation = useCallback(() => {
        if (blocker.state === "blocked") {
            blocker.proceed();
        }
    }, [blocker]);

    const onCancelNavigation = useCallback(() => {
        if (blocker.state === "blocked") {
            blocker.reset();
        }
    }, [blocker]);

    return {
        showConfirmation: blocker.state === "blocked",
        onConfirmNavigation,
        onCancelNavigation
    }
}

// The router blocker cannot see reloads, closed tabs or typed URLs.
function useUnloadWarning(isConfigUpdated: boolean) {
    useEffect(() => {
        if (!isConfigUpdated) return;
        const onBeforeUnload = (event: BeforeUnloadEvent) => {
            event.preventDefault();
            event.returnValue = "";
        };
        window.addEventListener("beforeunload", onBeforeUnload);
        return () => window.removeEventListener("beforeunload", onBeforeUnload);
    }, [isConfigUpdated]);
}
