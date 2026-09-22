import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { RecoveryActions } from "./components/recovery-actions";
import { HealthActionIcon } from "./components/health-action-icon";
import { RecoveryScopeDetails } from "./components/recovery-modal";
import { healthResultLabel, initialRecoverySelection, recoveryRequest, type RecoveryPreview } from "./recovery-selection";

const preview: RecoveryPreview = {
    resultId: "failed-a", name: "Season pack", canReplaceSeason: true, savedScope: null, previousRunId: null,
    isSeasonPack: true, totalEpisodes: 6, damagedEpisodes: 3,
    files: [
        { davItemId: "a", path: "E01.mkv", resultId: "failed-a", result: 1, canRepair: true },
        { davItemId: "b", path: "E02.mkv", resultId: "failed-b", result: 1, canRepair: true },
        { davItemId: "c", path: "E03.mkv", resultId: "healthy", result: 0, canRepair: false },
        { davItemId: "d", path: "E04.mkv", resultId: "unverified", result: 2, canRepair: false },
        { davItemId: "e", path: "E05.mkv", resultId: null, result: null, canRepair: false },
        { davItemId: "f", path: "E06.mkv", resultId: "busy", result: 1, canRepair: false },
    ],
};

test("manual repair preselects only available files with confirmed missing articles", () => {
    assert.deepEqual([...initialRecoverySelection(preview)], ["failed-a", "failed-b"]);
    assert.deepEqual([0, 1, 2, null].map(value => healthResultLabel(value as 0 | 1 | 2 | null)),
        ["Healthy", "Confirmed missing", "Unverified", "Unchecked"]);
});

test("individual selection may omit the clicked file and cannot submit ineligible or stale selections", () => {
    assert.deepEqual(recoveryRequest(preview, "episode", new Set(["failed-b", "healthy", "unverified", "busy", "old-result"])), {
        resultId: "failed-a", previousRunId: undefined, scope: "episode", resultIds: ["failed-b"],
    });
    assert.equal(recoveryRequest(preview, "episode", new Set()), null);
    assert.equal(recoveryRequest(preview, "episode", new Set(["unverified"])), null);
});

test("full season submits one recovery anchored to the clicked failure", () => {
    assert.deepEqual(recoveryRequest(preview, "season-pack", new Set()), {
        resultId: "failed-a", previousRunId: undefined, scope: "season-pack", resultIds: ["failed-a"],
    });
    assert.equal(recoveryRequest({ ...preview, canReplaceSeason: false }, "season-pack", new Set()), null);
});

test("retry preserves saved scope and target after original files are removed", () => {
    const retry: RecoveryPreview = { ...preview, files: [], savedScope: "episode", previousRunId: "previous" };
    assert.deepEqual([...initialRecoverySelection(retry)], ["failed-a"]);
    assert.deepEqual(recoveryRequest(retry, "season-pack", new Set(["failed-b"])), {
        resultId: "failed-a", previousRunId: "previous", scope: "episode", resultIds: ["failed-a"],
    });
    assert.equal(recoveryRequest({ ...retry, savedScope: "season-pack", canReplaceSeason: false },
        "episode", new Set())?.scope, "season-pack");
});

function recoveryButtons(recovery: { resultId: string; canRetry: boolean } | undefined,
    newRecoveryResultId: string | null, busy = false) {
    const html = renderToStaticMarkup(createElement(RecoveryActions, {
        recovery, newRecoveryResultId, busy, onRecover: () => {},
        retryChildren: createElement(HealthActionIcon, { action: "retry" }),
        children: createElement(HealthActionIcon, { action: "replacement" }),
    }));
    return [...html.matchAll(/<button\b([^>]*)>([\s\S]*?)<\/button>/g)].map(([, attributes, content]) => ({
        label: attributes.match(/aria-label="([^"]+)"/)?.[1],
        disabled: /\sdisabled(?:=|\s|$)/.test(attributes),
        icon: content.includes("<svg"),
    }));
}

test("an ongoing episode repair leaves replacement available for a newly failed sibling", () => {
    assert.deepEqual(recoveryButtons({ resultId: "ongoing", canRetry: false }, "new-failure"), [
        { label: "Find replacement", disabled: false, icon: true },
    ]);
});

test("a saved retry and a new episode repair remain available as separate icon actions", () => {
    assert.deepEqual(recoveryButtons({ resultId: "saved-retry", canRetry: true }, "new-failure"), [
        { label: "Retry replacement", disabled: false, icon: true },
        { label: "Find replacement", disabled: false, icon: true },
    ]);
    assert.deepEqual(recoveryButtons({ resultId: "saved-retry", canRetry: true }, null), [
        { label: "Retry replacement", disabled: false, icon: true },
    ]);
});

test("missing eligible failures and busy requests cannot start additional repairs", () => {
    assert.deepEqual(recoveryButtons({ resultId: "ongoing", canRetry: false }, null), [
        { label: "Find replacement", disabled: true, icon: true },
    ]);
    assert.deepEqual(recoveryButtons(undefined, null), [
        { label: "Find replacement", disabled: true, icon: true },
    ]);
    assert.deepEqual(recoveryButtons({ resultId: "saved-retry", canRetry: true }, "new-failure", true), [
        { label: "Retry replacement", disabled: true, icon: true },
        { label: "Find replacement", disabled: true, icon: true },
    ]);
});

test("health check and replacement retry use distinct action glyphs", () => {
    const check = renderToStaticMarkup(createElement(HealthActionIcon, { action: "check" }));
    const retry = renderToStaticMarkup(createElement(HealthActionIcon, { action: "retry" }));
    assert.notEqual(check, retry);
    assert.match(check, /m22 4-10 10-3-3/);
    assert.match(retry, /M20 7h-5/);
});

test("season scope discloses that deletion can exceed the remaining original NZB episode count", () => {
    const html = renderToStaticMarkup(createElement(RecoveryScopeDetails, {
        preview: { ...preview, totalEpisodes: 2, damagedEpisodes: 1 }, season: true,
    }));
    assert.match(html, /1 \/ 2 remaining episodes in the original NZB/);
    assert.match(html, /All imported files for this season will be deleted before searching/);
    assert.match(html, /healthy episodes, previously confirmed replacements, and files from other NZBs/);
    assert.match(html, /original NZB count above does not limit this deletion/);
    assert.match(html, /If no eligible replacement is found, the deleted files remain unavailable/);
});

test("episode scope and saved retries describe their own deletion consequences", () => {
    const html = renderToStaticMarkup(createElement(RecoveryScopeDetails, {
        preview: { ...preview, savedScope: "episode" }, season: false,
    }));
    assert.match(html, /Replace the selected damaged episodes/);
    assert.match(html, /imported library files are deleted before searching/);
    assert.match(html, /retry keeps the previously saved deletion scope/);
    assert.doesNotMatch(html, /All imported files for this season/);
});
