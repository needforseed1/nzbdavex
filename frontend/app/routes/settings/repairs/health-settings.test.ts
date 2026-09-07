import assert from "node:assert/strict";
import test from "node:test";
import { isHealthSettingsValid } from "./health-settings";

test("check-only monitoring has no Arr or library prerequisite", () => {
    assert.equal(isHealthSettingsValid({ "repair.enable": "true" }), true);
});
test("automatic repairs are opt-in and independent of automatic health monitoring", () => {
    assert.equal(isHealthSettingsValid({}), true);
    for (const enabled of ["true", "false"])
        assert.equal(isHealthSettingsValid({ "repair.enable": "false", "repair.auto-recovery-enabled": enabled }), true);
    assert.equal(isHealthSettingsValid({ "repair.auto-recovery-enabled": "yes" }), false);
    assert.equal(isHealthSettingsValid({ "repair.auto-recovery-enabled": "true", "repair.recovery-scope": "season-pack" }), true);
    assert.equal(isHealthSettingsValid({ "repair.recovery-scope": "invalid" }), false);
});
test("connection budgets are bounded positive integers", () => {
    for (const value of ["0", "65", "-1", "2.5", "", "two"])
        assert.equal(isHealthSettingsValid({ "repair.connections": value }), false, value);
    for (const value of ["1", "2", "64"])
        assert.equal(isHealthSettingsValid({ "repair.connections": value }), true, value);
});
test("recheck intervals are bounded whole days", () => {
    for (const value of ["0", "366", "-1", "1.5", "", "weekly"])
        assert.equal(isHealthSettingsValid({ "repair.interval-days": value }), false, value);
    for (const value of ["1", "7", "365"])
        assert.equal(isHealthSettingsValid({ "repair.interval-days": value }), true, value);
});
test("overnight windows are valid but ambiguous or invalid settings are rejected", () => {
    const config = { "repair.window.enabled": "true", "repair.window.start": "23:00", "repair.window.end": "06:00", "repair.window.timezone": "Europe/Oslo" };
    assert.equal(isHealthSettingsValid(config), true);
    assert.equal(isHealthSettingsValid({ ...config, "repair.window.end": "23:00" }), false);
    assert.equal(isHealthSettingsValid({ ...config, "repair.window.start": "24:00" }), false);
    assert.equal(isHealthSettingsValid({ ...config, "repair.window.timezone": "Bad/Zone" }), false);
});
