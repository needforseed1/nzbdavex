// Links between the troubleshooting pages. Each helper produces the URL
// format the target page already reads, so a link opens it pre-filtered.

import type { LogLevel } from "~/clients/backend-client.server";
import type { SettingsTab } from "~/routes/settings/settings-state";

export const PROBLEM_LOG_LEVELS: LogLevel[] = ["Warning", "Error", "Fatal"];

export const HISTORY_ITEM_PARAM = "hid";

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** Logs page, using its existing `q`, `src` and `levels` URL filters. */
export function logsLink(search: string | null | undefined, options: { source?: string, levels?: LogLevel[] } = {}): string {
    const params = new URLSearchParams();
    if (options.levels && options.levels.length > 0) params.set("levels", options.levels.join(","));
    const q = search?.trim();
    if (q) params.set("q", q);
    const src = options.source?.trim();
    if (src) params.set("src", src);
    const qs = params.toString();
    return qs ? `/logs?${qs}` : "/logs";
}

/** The NZB (job) name of a mounted path: /content/<category>/<NZB name>/... */
export function mountedNzbName(path: string): string {
    const parts = path.split("/").filter(Boolean);
    return parts[0] === "content" && parts.length >= 4 ? parts[2] : parts.at(-1) || path;
}

/** Files page opened on the folder that contains a mounted WebDAV path. */
export function filesFolderLink(path: string | null | undefined): string | null {
    const segments = (path ?? "").split("/").filter(Boolean);
    if (segments.length < 2) return null;
    return "/explore/" + segments.slice(0, -1).map(encodeURIComponent).join("/");
}

/** Queue page narrowed to a single history item. */
export function historyItemLink(id: string | null | undefined): string | null {
    const value = id?.trim();
    if (!value || !isHistoryItemId(value)) return null;
    return `/queue?${HISTORY_ITEM_PARAM}=${value}#history`;
}

export function isHistoryItemId(value: string | null | undefined): value is string {
    return !!value && GUID.test(value);
}

/** Health page with "Find NZBs to recheck" opened on a search. */
export function healthRecheckLink(search: string | null | undefined): string | null {
    const q = search?.trim();
    return q ? `/health?q=${encodeURIComponent(q)}` : null;
}

export function settingsLink(tab: SettingsTab): string {
    return `/settings?tab=${encodeURIComponent(tab)}`;
}
