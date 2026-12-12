export const HISTORY_CATEGORY_PARAM = "hc";
export const QUEUE_SEARCH_PARAM = "q";
export const QUEUE_STATUS_PARAM = "st";
export const ALL_CATEGORIES_OPTION = "All";
export const STREAMING_HISTORY_CATEGORIES = ["streaming-movie", "streaming-series"] as const;

export type QueueStatusParam = "all" | "importing" | "completed" | "failed" | "excluded";

const VALID_QUEUE_STATUSES = new Set<QueueStatusParam>(["all", "importing", "completed", "failed", "excluded"]);

export function normalizeQueueSearch(value: string | null | undefined): string {
    return value?.trim() ?? "";
}

export function normalizeQueueStatus(value: string | null | undefined): QueueStatusParam {
    const normalized = value?.trim().toLowerCase() as QueueStatusParam | undefined;
    return normalized && VALID_QUEUE_STATUSES.has(normalized) ? normalized : "all";
}

export function queueFilterSearchParams(
    current: URLSearchParams,
    patch: {
        category?: string | null,
        search?: string,
        status?: QueueStatusParam,
    },
): URLSearchParams {
    const next = new URLSearchParams(current);
    if ("category" in patch) {
        const normalizedCategory = normalizeHistoryCategory(patch.category);
        if (normalizedCategory === null) next.delete(HISTORY_CATEGORY_PARAM);
        else next.set(HISTORY_CATEGORY_PARAM, normalizedCategory);
    }
    if ("search" in patch) {
        const normalizedSearch = normalizeQueueSearch(patch.search);
        if (!normalizedSearch) next.delete(QUEUE_SEARCH_PARAM);
        else next.set(QUEUE_SEARCH_PARAM, normalizedSearch);
    }
    if ("status" in patch) {
        const normalizedStatus = normalizeQueueStatus(patch.status);
        if (normalizedStatus === "all") next.delete(QUEUE_STATUS_PARAM);
        else next.set(QUEUE_STATUS_PARAM, normalizedStatus);
    }
    next.set("hp", "1");
    return next;
}

export function normalizeHistoryCategory(value: string | null | undefined): string | null {
    const normalized = value?.trim();
    if (!normalized || normalized.toLowerCase() === ALL_CATEGORIES_OPTION.toLowerCase()) {
        return null;
    }
    return normalized;
}

export function matchesHistoryCategory(category: string, selectedCategory: string | null): boolean {
    const normalizedSelected = normalizeHistoryCategory(selectedCategory);
    return normalizedSelected === null || category === normalizedSelected;
}

export function historyCategorySearchParams(
    current: URLSearchParams,
    selectedCategory: string | null,
): URLSearchParams {
    const next = new URLSearchParams(current);
    const normalized = normalizeHistoryCategory(selectedCategory);
    if (normalized === null) next.delete(HISTORY_CATEGORY_PARAM);
    else next.set(HISTORY_CATEGORY_PARAM, normalized);
    next.set("hp", "1");
    return next;
}

export function historyCategoryOptions(categories: string[], selectedCategory: string | null): string[] {
    const normalizedSelected = normalizeHistoryCategory(selectedCategory);
    const uniqueCategories = categories
        .map(category => category.trim())
        .filter((category, index, all) =>
            category.length > 0
            && category.toLowerCase() !== ALL_CATEGORIES_OPTION.toLowerCase()
            && all.indexOf(category) === index,
        );
    if (normalizedSelected !== null && !uniqueCategories.includes(normalizedSelected)) {
        return [normalizedSelected, ...uniqueCategories];
    }
    return uniqueCategories;
}

export function queueCategoryOptions(categories: string[], selectedCategory: string | null): string[] {
    return [ALL_CATEGORIES_OPTION, ...historyCategoryOptions(categories, selectedCategory)];
}

export function resolveUploadCategory(
    selectedCategory: string | null,
    uploadableCategories: string[],
    fallbackManualCategory: string,
): string {
    const normalized = normalizeHistoryCategory(selectedCategory);
    if (normalized === null) return fallbackManualCategory;
    if (uploadableCategories.includes(normalized)) return normalized;
    return fallbackManualCategory;
}
