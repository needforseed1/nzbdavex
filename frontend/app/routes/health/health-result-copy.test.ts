import assert from "node:assert/strict";
import test from "node:test";
import { checkCoverage, checkSummary, missingArticleLabel, recoveryReason } from "./health-result-copy";

const details = {
    checkedSegments: 56350, totalSegments: 56350, manual: false, durationMs: 12400,
    scanComplete: true, missingArticleId: null, missingArticleIds: ["missing@test"],
};

test("failed check copy is concise, grammatical, and keeps the retention outcome", () => {
    assert.equal(checkSummary(1,
        "Full file scan complete: 1 missing articles. File retained; replacement needs attention.", details),
    "1 missing article found; file left in place.");
    assert.equal(checkSummary(1,
        "Check stopped after confirming 50 missing articles. File retained; replacement needs attention.",
        { ...details, scanComplete: false, stoppedAtDamageThreshold: true,
            missingArticleIds: Array.from({ length: 50 }, (_, i) => `missing-${i}@test`) }),
    "At least 50 missing articles confirmed. The check stopped at the damage threshold. The file was kept.");
    assert.equal(missingArticleLabel(1), "1 missing article");
    assert.equal(missingArticleLabel(23), "23 missing articles");
});

test("incomplete checks combine the cause and next step", () => {
    assert.equal(checkSummary(2,
        "Availability could not be verified: Article availability check timed out. File retained. Retry due in one hour.",
        { ...details, checkedSegments: 12340, scanComplete: false, missingArticleIds: [] }),
    "Check timed out; retry scheduled in one hour.");
    assert.equal(checkSummary(2,
        "Availability could not be verified: Article availability check timed out. File retained. Retry due in 6 hours.",
        { ...details, checkedSegments: 12340, scanComplete: false, missingArticleIds: [] }),
    "Check timed out; retry scheduled in 6 hours.");
    assert.equal(checkSummary(2,
        "Availability could not be verified: File has no usable article metadata. File retained. Retry due in 24 hours.",
        { ...details, checkedSegments: 0, scanComplete: false, missingArticleIds: [] }),
    "Check incomplete: File has no usable article metadata; retry scheduled in 24 hours.");
    assert.equal(checkCoverage({ ...details, checkedSegments: 12340, scanComplete: false }),
        "Saved checkpoint: first 12,340 of 56,350 articles; later articles may also have been checked.");
    assert.equal(checkCoverage(details), "56,350 articles checked");
});

test("an interrupted scan does not present its contiguous checkpoint as total work", () => {
    assert.equal(checkCoverage({ ...details, checkedSegments: 0, scanComplete: false }),
        "Saved checkpoint: first 0 of 56,350 articles; later articles may also have been checked.");
});

test("replacement failures become short actionable messages", () => {
    assert.equal(recoveryReason("Verified replacement import is not confirmed yet. Recovery continues to follow Arr; check its queue and failed-download settings."),
        "Replacement not imported—check Arr’s queue and failed-download settings.");
    assert.equal(recoveryReason("Arr needs attention before importing a replacement. Review its queue; recovery continues to follow Arr's retries."),
        "Replacement is blocked in Arr—check its queue.");
    assert.equal(recoveryReason("No new release of the selected scope meets the Arr profile. Selected library files were removed; retry uses the saved target."),
        "No eligible replacement found; the original file has been removed.");
    assert.equal(recoveryReason("Arr reports import, but library links still depend on the original selected files or could not be checked. Recovery is not confirmed."),
        "Original library links remain, so the replacement could not be confirmed.");
    assert.equal(recoveryReason("No Arr file matches the library path `/user/media/movie/Old.(2015)/old.mkv`. It may be a leftover link, or nzbdavex and Arr may use different library paths. No library files were removed."),
        "No matching file in Arr for /user/media/movie/Old.(2015)/old.mkv—check for a leftover link or library path mappings.");
    assert.equal(recoveryReason("No Arr file matches the library path. Check that nzbdavex and Arr use the same library paths. No library files were removed."),
        "No matching file in Arr—check library path mappings.");
});
