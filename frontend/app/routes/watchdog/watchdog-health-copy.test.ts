import assert from "node:assert/strict";
import test from "node:test";
import { missingHealthStatsMessage } from "./watchdog-health-copy";

test("identifies current imports where article verification was skipped", () => {
    assert.equal(missingHealthStatsMessage({
        failed: false,
        hasPrepStats: true,
    }), "Article verification was not run for this import.");
});

test("identifies attempts that stopped during verification", () => {
    assert.equal(missingHealthStatsMessage({
        failed: false,
        hasPrepStats: true,
        healthQualificationMs: 250,
    }), "The run stopped before provider-level health statistics were captured.");
});

test("keeps the legacy explanation only for entries without modern prep telemetry", () => {
    assert.equal(missingHealthStatsMessage({
        failed: false,
        hasPrepStats: false,
    }), "Detailed health statistics were not recorded for this older entry.");
});
