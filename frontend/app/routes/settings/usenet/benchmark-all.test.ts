import assert from "node:assert/strict";
import test from "node:test";
import {
    applyBenchmarkAllToProviders,
    buildBenchmarkAllPlan,
    flattenBenchmarkAllSteps,
    PROVIDER_TYPE,
    resolveBenchmarkAllApply,
    type BenchmarkableProvider,
    type ProviderBenchmarkOutcome,
} from "./benchmark-all";

function makeProvider(overrides: Partial<BenchmarkableProvider> & { Id: string }): BenchmarkableProvider {
    return {
        Type: PROVIDER_TYPE.Pooled,
        Host: `${overrides.Id}.example.com`,
        Port: 563,
        UseSsl: true,
        User: "user",
        Pass: "pass",
        MaxConnections: 20,
        PipeliningDepth: null,
        HealthPipeliningDepth: null,
        PrepOnly: false,
        ByteLimit: null,
        ...overrides,
    };
}

test("plan matches provider roles and protects metered block accounts by default", () => {
    const providers = [
        makeProvider({ Id: "primary", Nickname: "Primary" }),
        makeProvider({ Id: "prep", PrepOnly: true, Nickname: "Prep" }),
        makeProvider({ Id: "block-health", Type: PROVIDER_TYPE.BackupAndStats, ByteLimit: 500_000_000_000, Nickname: "Block+Health" }),
        makeProvider({ Id: "block-only", Type: PROVIDER_TYPE.BackupOnly, ByteLimit: 100_000_000_000, Nickname: "BlockOnly" }),
        makeProvider({ Id: "health-only", Type: PROVIDER_TYPE.HealthChecksOnly, Nickname: "HealthOnly" }),
        makeProvider({ Id: "disabled", Type: PROVIDER_TYPE.Disabled, Nickname: "Disabled" }),
    ];

    const defaultPlan = buildBenchmarkAllPlan(providers, { includeMeteredBodyTests: false });
    assert.deepEqual(defaultPlan[0].modes, ["speed", "startup", "health"]);
    assert.deepEqual(defaultPlan[1].modes, ["speed", "health"]);
    assert.deepEqual(defaultPlan[2].modes, ["health"]);
    assert.deepEqual(defaultPlan[3].modes, []);
    assert.match(defaultPlan[3].skippedReason ?? "", /Metered block/);
    assert.deepEqual(defaultPlan[4].modes, ["health"]);
    assert.deepEqual(defaultPlan[5].modes, []);
    assert.equal(defaultPlan[5].skippedReason, "Disabled");

    const withMetered = buildBenchmarkAllPlan(providers, { includeMeteredBodyTests: true });
    assert.deepEqual(withMetered[2].modes, ["speed", "startup", "health"]);
    assert.deepEqual(withMetered[3].modes, ["speed", "startup"]);
    assert.equal(flattenBenchmarkAllSteps(withMetered).length, 11);
});

test("mixed pipelining results enable global pipelining and pin failing providers to depth 1", () => {
    const providers = [
        makeProvider({ Id: "fast", MaxConnections: 50 }),
        makeProvider({ Id: "strict", MaxConnections: 20 }),
        makeProvider({ Id: "missing-corpus", Type: PROVIDER_TYPE.HealthChecksOnly, MaxConnections: 10 }),
    ];

    const outcomes: Record<string, ProviderBenchmarkOutcome> = {
        fast: {
            providerId: "fast",
            providerLabel: "fast",
            speed: { recommendedConnections: 24, bestMbPerSec: 110, providerCap: null, latencyAvgMs: 12, dataUsedBytes: 90_000_000, warnings: [] },
            startup: { tested: true, recommendPlaybackPipelining: true, recommendedDepth: 8, dataUsedBytes: 12_000_000, warnings: [] },
            health: { tested: true, reliable: true, recommendedDepth: 32, anyFound: true, latencyAvgMs: 12, warnings: [] },
        },
        strict: {
            providerId: "strict",
            providerLabel: "strict",
            speed: { recommendedConnections: 20, bestMbPerSec: 60, providerCap: 20, latencyAvgMs: 30, dataUsedBytes: 80_000_000, warnings: [] },
            startup: { tested: true, recommendPlaybackPipelining: false, recommendedDepth: 8, dataUsedBytes: 12_000_000, warnings: [] },
            health: { tested: true, reliable: false, recommendedDepth: 0, anyFound: true, latencyAvgMs: 30, warnings: [] },
        },
        "missing-corpus": {
            providerId: "missing-corpus",
            providerLabel: "missing-corpus",
            health: { tested: true, reliable: false, recommendedDepth: 0, anyFound: false, latencyAvgMs: 40, warnings: [] },
        },
    };

    const resolved = resolveBenchmarkAllApply(
        providers,
        outcomes,
        new Set(["fast", "strict", "missing-corpus"]),
        { playbackPipeliningEnabled: false, healthPipeliningEnabled: false },
    );

    assert.equal(resolved.enablePlaybackPipelining, true);
    assert.equal(resolved.enableHealthPipelining, true);
    assert.equal(resolved.changedProviderCount, 2);

    const updated = applyBenchmarkAllToProviders(providers, resolved);
    assert.equal(updated[0].MaxConnections, 24);
    assert.equal(updated[0].PipeliningDepth, 8);
    assert.equal(updated[0].HealthPipeliningDepth, 32);

    // Provider that failed pipelining on real articles is pinned to depth 1 so
    // enabling global pipelining does not force it onto the global default depth.
    assert.equal(updated[1].MaxConnections, 20);
    assert.equal(updated[1].PipeliningDepth, 1);
    assert.equal(updated[1].HealthPipeliningDepth, 1);
    assert.equal(resolved.changesByProviderId["strict"].pinnedPlaybackOff, true);
    assert.equal(resolved.changesByProviderId["strict"].pinnedHealthOff, true);

    // Provider with 0 found articles (inconclusive) is left untouched.
    assert.equal(updated[2].HealthPipeliningDepth, null);
    assert.equal(resolved.changesByProviderId["missing-corpus"].hasChanges, false);
});

test("does not pin failing providers when global pipelining stays disabled", () => {
    const providers = [makeProvider({ Id: "only", MaxConnections: 16 })];
    const outcomes: Record<string, ProviderBenchmarkOutcome> = {
        only: {
            providerId: "only",
            providerLabel: "only",
            startup: { tested: true, recommendPlaybackPipelining: false, recommendedDepth: 8, dataUsedBytes: 6_000_000, warnings: [] },
            health: { tested: true, reliable: false, recommendedDepth: 0, anyFound: true, latencyAvgMs: 20, warnings: [] },
        },
    };

    const resolved = resolveBenchmarkAllApply(
        providers,
        outcomes,
        new Set(["only"]),
        { playbackPipeliningEnabled: false, healthPipeliningEnabled: false },
    );

    assert.equal(resolved.enablePlaybackPipelining, false);
    assert.equal(resolved.enableHealthPipelining, false);
    assert.equal(resolved.changedProviderCount, 0);
    assert.equal(resolved.changesByProviderId["only"].hasChanges, false);
});

test("does not auto-enable global playback pipelining when all tested primary providers failed it", () => {
    const providers = [
        makeProvider({ Id: "primary", Type: PROVIDER_TYPE.Pooled, MaxConnections: 40 }),
        makeProvider({ Id: "backup", Type: PROVIDER_TYPE.BackupAndStats, MaxConnections: 20 }),
    ];
    const outcomes: Record<string, ProviderBenchmarkOutcome> = {
        primary: {
            providerId: "primary",
            providerLabel: "Primary",
            startup: { tested: true, recommendPlaybackPipelining: false, recommendedDepth: 8, dataUsedBytes: 12_000_000, warnings: [] },
        },
        backup: {
            providerId: "backup",
            providerLabel: "Backup",
            startup: { tested: true, recommendPlaybackPipelining: true, recommendedDepth: 8, dataUsedBytes: 12_000_000, warnings: [] },
        },
    };

    const resolved = resolveBenchmarkAllApply(
        providers,
        outcomes,
        new Set(["primary", "backup"]),
        { playbackPipeliningEnabled: false, healthPipeliningEnabled: false },
    );

    assert.equal(resolved.enablePlaybackPipelining, false);
    assert.equal(resolved.changedProviderCount, 0);
    assert.equal(resolved.changesByProviderId["primary"].pinnedPlaybackOff, false);
    assert.equal(resolved.changesByProviderId["backup"].nextPipeliningDepth, undefined);
});
