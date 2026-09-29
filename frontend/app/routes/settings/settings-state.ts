export type SettingsSection =
    "usenet" | "indexers" | "profiles" | "watchdog" | "preflight"
    | "webdav" | "sabnzbd" | "arrs" | "repairs" | "rclone" | "plex" | "maintenance";

export function getSettingsSection(key: string): SettingsSection | null {
    if (key.startsWith("usenet.")) return "usenet";
    if (["indexers.instances", "api.user-agent", "api.search-user-agent", "search.exclude-patterns"].includes(key))
        return "indexers";
    if (key.startsWith("profiles.") || key === "general.base-url") return "profiles";
    if (key.startsWith("play.") || key.startsWith("grab.") || key.startsWith("variants.")) return "watchdog";
    if (key.startsWith("preflight.")) return "preflight";
    if (key.startsWith("webdav.")) return "webdav";
    if (key === "rclone.mount-dir" || key.startsWith("api.")) return "sabnzbd";
    if (key === "arr.instances") return "arrs";
    if (key.startsWith("repair.") || key === "media.library-dir") return "repairs";
    if (key.startsWith("rclone.")) return "rclone";
    if (key.startsWith("plex.")) return "plex";
    if (key.startsWith("db.") || key.startsWith("maintenance.")) return "maintenance";
    return null;
}

export function getDirtySettingsSections(changedKeys: ReadonlySet<string>): ReadonlySet<SettingsSection> {
    const sections = new Set<SettingsSection>();
    for (const key of changedKeys) {
        const section = getSettingsSection(key);
        if (section) sections.add(section);
    }
    return sections;
}

export function getValidationSections(
    changedKeys: ReadonlySet<string>,
    dirtySections = getDirtySettingsSections(changedKeys),
): ReadonlySet<SettingsSection> {
    const sections = new Set(dirtySections);
    if (dirtySections.has("indexers")) sections.add("profiles");
    if (dirtySections.has("arrs")) sections.add("repairs");
    if (dirtySections.has("repairs")) sections.add("maintenance");
    if (changedKeys.has("general.base-url")) sections.add("sabnzbd");
    return sections;
}

export const SETTINGS_TABS = ["usenet", "indexers", "profiles", "watchdog", "preflight", "appearance", "advanced"] as const;
export type SettingsTab = typeof SETTINGS_TABS[number];

/** The `?tab=` value to show; unknown or missing values fall back to Usenet. */
export function normalizeSettingsTab(value: string | null | undefined): SettingsTab {
    return SETTINGS_TABS.find(tab => tab === value) ?? "usenet";
}

export const SETTINGS_SECTION_LABELS: Record<SettingsSection, string> = {
    usenet: "Usenet", indexers: "Indexers", profiles: "Search Profiles", watchdog: "Watchdog",
    preflight: "Preflight", webdav: "WebDAV", sabnzbd: "SABnzbd", arrs: "Radarr / Sonarr",
    repairs: "Library health", rclone: "Rclone", plex: "Plex", maintenance: "Maintenance",
};

/** Sections without a tab of their own live in the Advanced tab's accordion. */
export function getSettingsSectionTab(section: SettingsSection): SettingsTab {
    return SETTINGS_TABS.find(tab => tab === section) ?? "advanced";
}
