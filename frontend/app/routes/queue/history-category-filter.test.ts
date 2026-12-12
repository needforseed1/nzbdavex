import assert from "node:assert/strict";
import test from "node:test";
import {
    ALL_CATEGORIES_OPTION,
    historyCategoryOptions,
    historyCategorySearchParams,
    matchesHistoryCategory,
    normalizeHistoryCategory,
    normalizeQueueSearch,
    normalizeQueueStatus,
    queueCategoryOptions,
    queueFilterSearchParams,
    resolveUploadCategory,
    STREAMING_HISTORY_CATEGORIES,
} from "./history-category-filter";

test("normalizes an empty or All history category to the unfiltered state", () => {
    assert.equal(normalizeHistoryCategory(null), null);
    assert.equal(normalizeHistoryCategory("   "), null);
    assert.equal(normalizeHistoryCategory("All"), null);
    assert.equal(normalizeHistoryCategory(" all "), null);
    assert.equal(normalizeHistoryCategory(" movies "), "movies");
});

test("matches every history row when unfiltered or All and only exact categories when filtered", () => {
    assert.equal(matchesHistoryCategory("movies", null), true);
    assert.equal(matchesHistoryCategory("tv-dav", ALL_CATEGORIES_OPTION), true);
    assert.equal(matchesHistoryCategory("uncategorized", "all"), true);
    assert.equal(matchesHistoryCategory("movies", "movies"), true);
    assert.equal(matchesHistoryCategory("Movies", "movies"), false);
});

test("updates the history category query and returns to the first history page", () => {
    const current = new URLSearchParams("qp=4&hp=3");
    assert.equal(historyCategorySearchParams(current, "movies").toString(), "qp=4&hp=1&hc=movies");
    assert.equal(
        historyCategorySearchParams(new URLSearchParams("hp=3&hc=movies"), null).toString(),
        "hp=1",
    );
    assert.equal(
        historyCategorySearchParams(new URLSearchParams("hp=3&hc=movies"), ALL_CATEGORIES_OPTION).toString(),
        "hp=1",
    );
});

test("deduplicates available categories, excludes All duplicates, and retains a selected legacy category", () => {
    assert.deepEqual(
        historyCategoryOptions([" All ", " movies ", "tv", "movies", "all", ""], null),
        ["movies", "tv"],
    );
    assert.deepEqual(
        historyCategoryOptions(["movies", "tv"], "benchmark"),
        ["benchmark", "movies", "tv"],
    );
});

test("queueCategoryOptions prepends All as the default first option", () => {
    assert.deepEqual(
        queueCategoryOptions(["uncategorized", "tv-dav", "movies"], null),
        ["All", "uncategorized", "tv-dav", "movies"],
    );
    assert.deepEqual(
        queueCategoryOptions(["uncategorized", "movies"], "benchmark"),
        ["All", "benchmark", "uncategorized", "movies"],
    );
});

test("resolveUploadCategory falls back to manual upload category when All or virtual streaming category is selected", () => {
    const uploadable = ["uncategorized", "tv-dav", "movies"];
    assert.equal(resolveUploadCategory(null, uploadable, "uncategorized"), "uncategorized");
    assert.equal(resolveUploadCategory(ALL_CATEGORIES_OPTION, uploadable, "uncategorized"), "uncategorized");
    assert.equal(resolveUploadCategory("tv-dav", uploadable, "uncategorized"), "tv-dav");
    assert.equal(resolveUploadCategory("streaming-movie", uploadable, "uncategorized"), "uncategorized");
});

test("defines explicit history categories for profile playback", () => {
    assert.deepEqual(
        [...STREAMING_HISTORY_CATEGORIES],
        ["streaming-movie", "streaming-series"],
    );
});

test("normalizes search and status params and updates URL filter query cleanly", () => {
    assert.equal(normalizeQueueSearch("  matrix  "), "matrix");
    assert.equal(normalizeQueueSearch(null), "");
    assert.equal(normalizeQueueStatus("FAILED"), "failed");
    assert.equal(normalizeQueueStatus("bogus"), "all");

    const updated = queueFilterSearchParams(
        new URLSearchParams("hp=4&hc=tv-dav"),
        { search: "show", status: "failed" },
    );
    assert.equal(updated.toString(), "hp=1&hc=tv-dav&q=show&st=failed");

    const reset = queueFilterSearchParams(updated, { category: null, search: "", status: "all" });
    assert.equal(reset.toString(), "hp=1");
});
