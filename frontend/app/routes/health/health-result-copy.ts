type CheckDetails = {
    checkedSegments: number;
    totalSegments: number;
    manual: boolean;
    durationMs: number;
    scanComplete?: boolean;
    stoppedAtDamageThreshold?: boolean;
    missingArticleId: string | null;
    missingArticleIds?: string[];
};

const sentence = (value: string) => /[.!?]$/.test(value) ? value : `${value}.`;
const plural = (count: number, singular: string, multiple = `${singular}s`) =>
    `${count.toLocaleString()} ${count === 1 ? singular : multiple}`;

function recordedMissingCount(message: string | null, details: CheckDetails | null) {
    const ids = details?.missingArticleIds?.length ? details.missingArticleIds
        : details?.missingArticleId ? [details.missingArticleId] : [];
    if (ids.length > 0) return new Set(ids).size;
    const match = message?.match(/(?:scan complete:\s*)?(\d+) missing article/i);
    return match ? Number(match[1]) : message?.startsWith("Confirmed missing article:") ? 1 : null;
}

export function checkSummary(result: number, message: string | null, details: CheckDetails | null) {
    if (result === 1) {
        const count = recordedMissingCount(message, details);
        if (details?.stoppedAtDamageThreshold && count !== null)
            return `At least ${plural(count, "missing article")} confirmed. The check stopped at the damage threshold. The file was kept.`;
        const finding = count === null ? "Missing articles found" : `${plural(count, "missing article")} found`;
        return `${finding}${details?.scanComplete === false ? " before the check stopped" : ""}; file left in place.`;
    }
    if (result === 2) {
        const match = message?.match(/^Availability could not be verified:\s*(.*?)\s*File retained\.\s*Retry due in ([^.]+)\.$/i);
        if (match) {
            const cause = match[1].trim().replace(/[.!?]+$/, "");
            const retryIn = match[2].trim();
            const reason = /timed out/i.test(cause) ? "Check timed out" : `Check incomplete: ${cause}`;
            return `${reason}; retry scheduled in ${retryIn}.`;
        }
        return message ? sentence(message) : "Check incomplete; availability could not be verified.";
    }
    return message ? sentence(message.replace(/\s*File retained\.$/i, "")) : "Check completed.";
}

export function checkCoverage(details: CheckDetails | null) {
    if (!details) return null;
    if (details.scanComplete === false && details.totalSegments > 0)
        return `Saved checkpoint: first ${details.checkedSegments.toLocaleString()} of ${details.totalSegments.toLocaleString()} articles; later articles may also have been checked.`;
    return plural(details.checkedSegments, "article") + " checked";
}

export function recoveryReason(message: string) {
    const unmatchedPath = message.match(/^No Arr file matches the library path `([^`]+)`\./)?.[1];
    if (unmatchedPath)
        return `No matching file in Arr for ${unmatchedPath}—check for a leftover link or library path mappings.`;
    if (message.startsWith("No Arr file matches the library path."))
        return "No matching file in Arr—check library path mappings.";
    if (message.startsWith("Verified replacement import is not confirmed yet."))
        return "Replacement not imported—check Arr’s queue and failed-download settings.";
    if (message.startsWith("Arr reports an import, but verified replacements of all selected files are not confirmed."))
        return "Arr reported an import, but nzbdavex could not verify every replacement.";
    if (message.startsWith("Arr reports import, but library links still depend on the original selected files"))
        return "Original library links remain, so the replacement could not be confirmed.";
    if (message.startsWith("The earlier file replacement imported, but replacement of the original NZB is not confirmed."))
        return "Replacement imported, but the original NZB was not fully replaced; start a new scoped recovery.";
    if (message.startsWith("Arr needs attention before importing a replacement."))
        return "Replacement is blocked in Arr—check its queue.";
    if (message.startsWith("Arr has not confirmed the grab."))
        return "Arr did not confirm the grab—check Arr before retrying.";
    if (message.startsWith("No eligible replacement season pack covers the full season."))
        return "No eligible season pack found; the original files have been removed.";
    if (message.startsWith("No new release of the selected scope meets the Arr profile."))
        return "No eligible replacement found; the original file has been removed.";
    if (message.startsWith("Arr could not grab the selected release."))
        return "Arr could not grab the replacement; the original file has been removed.";
    return message
        .replace(/ Check Arr; recovery will continue monitoring its downloads without resubmitting the initial grab\.$/, " Check Arr.")
        .replace(/ No library files were removed\.$/, "")
        .replace(/ No files were deleted\.$/, "")
        .replace(/ Selected library files may already be removed\. Retry uses the saved target\.$/, "");
}

export function missingArticleLabel(count: number) {
    return plural(count, "missing article");
}
