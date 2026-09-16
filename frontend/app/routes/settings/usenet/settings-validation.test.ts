import assert from "node:assert/strict";
import test from "node:test";
import {
    MAX_INT32,
    MAX_SEGMENT_CACHE_GIB,
    getSettingsDisclosureState,
    isIntegerInRange,
    isOptionalIntegerInRange,
    isValidMaxDownloadConnections,
    isValidMaxQueueConnections,
    isValidSegmentCacheSize,
    isValidStreamingPriority,
    normalizeOptionalIntegerInput,
} from "./settings-validation";

test("integer fields accept decimal syntax and reject JavaScript-only numeric syntax", () => {
    for (const value of ["0", "80", " 80 ", "+80", "080"])
        assert.equal(isValidStreamingPriority(value), true, value);
    for (const value of ["", " ", "0x50", "8e1", "80.0", "NaN", "Infinity", "1_0", "80x"])
        assert.equal(isValidStreamingPriority(value), false, value);
    assert.equal(isValidStreamingPriority(undefined), false);
    assert.equal(isValidStreamingPriority("-1"), false);
    assert.equal(isValidStreamingPriority("101"), false);
});

test("connection limits match the backend integer and pooled-capacity bounds", () => {
    assert.equal(isValidMaxDownloadConnections(String(MAX_INT32)), true);
    assert.equal(isValidMaxDownloadConnections(String(MAX_INT32 + 1)), false);
    assert.equal(isValidMaxDownloadConnections("0"), false);
    assert.equal(isValidMaxQueueConnections("20", 20), true);
    assert.equal(isValidMaxQueueConnections("21", 20), false);
    assert.equal(isValidMaxQueueConnections(String(MAX_INT32 + 1), MAX_INT32 + 1), false);
});

test("cache budget cannot overflow its signed 64-bit byte count", () => {
    assert.equal(isValidSegmentCacheSize(String(MAX_SEGMENT_CACHE_GIB)), true);
    for (const value of ["0", "-1", "1.5", String(MAX_SEGMENT_CACHE_GIB + 1), "9007199254740993"])
        assert.equal(isValidSegmentCacheSize(value), false, value);
});

test("only optional numeric fields accept blank values, normalized for saving", () => {
    for (const value of ["", " ", "\t\n"])
    {
        assert.equal(isOptionalIntegerInRange(value, 1, MAX_INT32), true);
        assert.equal(isValidMaxQueueConnections(value, 20), true);
        assert.equal(isIntegerInRange(value, 0, MAX_INT32), false);
        assert.equal(normalizeOptionalIntegerInput(value), "");
    }
    assert.equal(normalizeOptionalIntegerInput(" 12 "), " 12 ");
    assert.equal(isOptionalIntegerInRange("0", 1, MAX_INT32), false);
    assert.equal(isOptionalIntegerInRange("0", 0, MAX_INT32), true);
    assert.equal(isOptionalIntegerInRange("1e1", 1, MAX_INT32), false);
});

test("advanced disclosure state compares raw saved values and surfaces nested errors", () => {
    const keys = ["usenet.pipelining.depth", "usenet.read-ahead-mb"];
    const saved = { "usenet.pipelining.depth": "8", "usenet.read-ahead-mb": "32" };

    assert.deepEqual(getSettingsDisclosureState(saved, { ...saved }, keys, new Set()), {
        dirty: false,
        invalid: false,
    });
    assert.deepEqual(getSettingsDisclosureState(
        saved,
        { ...saved, "usenet.pipelining.depth": "128" },
        keys,
        new Set(["usenet.pipelining.depth"]),
    ), { dirty: true, invalid: true });
    assert.deepEqual(getSettingsDisclosureState(
        {},
        { "usenet.pipelining.depth": "8" },
        keys,
        new Set(),
    ), { dirty: true, invalid: false });
});
