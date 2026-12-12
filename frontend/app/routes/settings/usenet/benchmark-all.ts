export type BenchmarkIntensity = "quick" | "thorough";
export type BenchmarkMode = "speed" | "startup" | "health";

export const PROVIDER_TYPE = {
    Disabled: 0,
    Pooled: 1,
    BackupAndStats: 2,
    BackupOnly: 3,
    HealthChecksOnly: 4,
} as const;

export type BenchmarkableProvider = {
    Id: string;
    Type: number;
    Host: string;
    Port: number;
    UseSsl: boolean;
    User: string;
    Pass: string;
    MaxConnections: number;
    PipeliningDepth?: number | null;
    HealthPipeliningDepth?: number | null;
    PrepOnly?: boolean;
    Nickname?: string;
    ByteLimit?: number | null;
};

export type BenchmarkAllPlanOptions = {
    includeMeteredBodyTests: boolean;
};

export type ProviderBenchmarkPlan = {
    providerIndex: number;
    providerId: string;
    providerLabel: string;
    isMetered: boolean;
    modes: BenchmarkMode[];
    skippedReason?: string;
};

export type BenchmarkAllStep = {
    providerIndex: number;
    providerId: string;
    providerLabel: string;
    mode: BenchmarkMode;
};

export type ProviderSpeedOutcome = {
    recommendedConnections: number | null;
    bestMbPerSec: number | null;
    sweep?: Array<{ connections: number; mbPerSec: number }>;
    providerCap: number | null;
    latencyAvgMs: number | null;
    dataUsedBytes: number;
    warnings: string[];
    error?: string;
};

export type ProviderStartupOutcome = {
    tested: boolean;
    recommendPlaybackPipelining: boolean;
    recommendedDepth: number;
    nonPipelinedFirstMs?: number;
    nonPipelinedReadyMs?: number;
    pipelined?: Array<{ depth: number; firstMs: number; readyMs: number }>;
    dataUsedBytes: number;
    warnings: string[];
    error?: string;
};

export type ProviderHealthOutcome = {
    tested: boolean;
    reliable: boolean;
    recommendedDepth: number;
    anyFound: boolean;
    latencyAvgMs: number | null;
    warnings: string[];
    error?: string;
};

export type ProviderBenchmarkOutcome = {
    providerId: string;
    providerLabel: string;
    speed?: ProviderSpeedOutcome;
    startup?: ProviderStartupOutcome;
    health?: ProviderHealthOutcome;
};

export type ResolvedProviderChange = {
    providerId: string;
    nextMaxConnections?: number;
    nextPipeliningDepth?: number | null;
    nextHealthPipeliningDepth?: number | null;
    pinnedPlaybackOff: boolean;
    pinnedHealthOff: boolean;
    hasChanges: boolean;
};

export type ResolvedBenchmarkAllApply = {
    changesByProviderId: Record<string, ResolvedProviderChange>;
    enablePlaybackPipelining: boolean;
    enableHealthPipelining: boolean;
    changedProviderCount: number;
};

export function getProviderDisplayLabel(provider: BenchmarkableProvider, index: number): string {
    return provider.Nickname?.trim() || provider.Host.trim() || `Provider ${index + 1}`;
}

export function isProviderMetered(provider: Pick<BenchmarkableProvider, "ByteLimit">): boolean {
    return provider.ByteLimit != null && provider.ByteLimit > 0;
}

function hasValidBenchmarkCredentials(provider: BenchmarkableProvider): boolean {
    return provider.Host.trim() !== ""
        && Number.isInteger(provider.Port)
        && provider.Port >= 1
        && provider.Port <= 65_535
        && provider.User.trim() !== ""
        && provider.Pass.length > 0;
}

export function buildBenchmarkAllPlan(
    providers: readonly BenchmarkableProvider[],
    options: BenchmarkAllPlanOptions,
): ProviderBenchmarkPlan[] {
    return providers.map((provider, providerIndex) => {
        const providerLabel = getProviderDisplayLabel(provider, providerIndex);
        const isMetered = isProviderMetered(provider);

        if (provider.Type === PROVIDER_TYPE.Disabled) {
            return {
                providerIndex,
                providerId: provider.Id,
                providerLabel,
                isMetered,
                modes: [],
                skippedReason: "Disabled",
            };
        }

        if (!hasValidBenchmarkCredentials(provider)) {
            return {
                providerIndex,
                providerId: provider.Id,
                providerLabel,
                isMetered,
                modes: [],
                skippedReason: "Incomplete connection details",
            };
        }

        const canSpeed = provider.Type !== PROVIDER_TYPE.HealthChecksOnly;
        const canPlayback = !provider.PrepOnly && (
            provider.Type === PROVIDER_TYPE.Pooled
            || provider.Type === PROVIDER_TYPE.BackupAndStats
            || provider.Type === PROVIDER_TYPE.BackupOnly
        );
        const canHealth = provider.Type === PROVIDER_TYPE.Pooled
            || provider.Type === PROVIDER_TYPE.BackupAndStats
            || provider.Type === PROVIDER_TYPE.BackupOnly
            || provider.Type === PROVIDER_TYPE.HealthChecksOnly;

        const allowBodyTests = !isMetered || options.includeMeteredBodyTests;
        const modes: BenchmarkMode[] = [];
        if (canSpeed && allowBodyTests) modes.push("speed");
        if (canPlayback && allowBodyTests) modes.push("startup");
        if (canHealth) modes.push("health");

        if (modes.length === 0 && isMetered && !options.includeMeteredBodyTests) {
            return {
                providerIndex,
                providerId: provider.Id,
                providerLabel,
                isMetered,
                modes,
                skippedReason: "Metered block (body tests skipped)",
            };
        }

        return {
            providerIndex,
            providerId: provider.Id,
            providerLabel,
            isMetered,
            modes,
        };
    });
}

export function flattenBenchmarkAllSteps(plans: readonly ProviderBenchmarkPlan[]): BenchmarkAllStep[] {
    const steps: BenchmarkAllStep[] = [];
    for (const plan of plans) {
        for (const mode of plan.modes) {
            steps.push({
                providerIndex: plan.providerIndex,
                providerId: plan.providerId,
                providerLabel: plan.providerLabel,
                mode,
            });
        }
    }
    return steps;
}

export function resolveBenchmarkAllApply(
    providers: readonly BenchmarkableProvider[],
    outcomesByProviderId: Readonly<Record<string, ProviderBenchmarkOutcome>>,
    selectedProviderIds: ReadonlySet<string>,
    currentGlobals: {
        playbackPipeliningEnabled: boolean;
        healthPipeliningEnabled: boolean;
    },
): ResolvedBenchmarkAllApply {
    const selectedProviders = providers.filter(p => selectedProviderIds.has(p.Id));

    const hasTestedPrimaryPlayback = selectedProviders.some(provider => {
        if (provider.Type !== PROVIDER_TYPE.Pooled) return false;
        const startup = outcomesByProviderId[provider.Id]?.startup;
        return startup?.tested === true && !startup.error;
    });
    const anyPrimaryPlaybackRecommended = selectedProviders.some(provider => {
        if (provider.Type !== PROVIDER_TYPE.Pooled) return false;
        const startup = outcomesByProviderId[provider.Id]?.startup;
        return startup?.tested === true
            && !startup.error
            && startup.recommendPlaybackPipelining
            && startup.recommendedDepth > 1;
    });
    const anyPlaybackRecommended = selectedProviders.some(provider => {
        const startup = outcomesByProviderId[provider.Id]?.startup;
        return startup?.tested === true
            && !startup.error
            && startup.recommendPlaybackPipelining
            && startup.recommendedDepth > 1;
    });
    // Do not auto-enable global playback pipelining if every tested Primary
    // (Pooled) provider failed it — enabling it just for a backup provider
    // forces every primary to be pinned to depth 1 for little real-world gain.
    const shouldEnablePlaybackPipelining = hasTestedPrimaryPlayback
        ? anyPrimaryPlaybackRecommended
        : anyPlaybackRecommended;

    const anyHealthRecommended = selectedProviders.some(provider => {
        const health = outcomesByProviderId[provider.Id]?.health;
        return health?.tested === true
            && !health.error
            && health.reliable
            && health.recommendedDepth > 1;
    });

    const willPlaybackBeEnabled = currentGlobals.playbackPipeliningEnabled || shouldEnablePlaybackPipelining;
    const willHealthBeEnabled = currentGlobals.healthPipeliningEnabled || anyHealthRecommended;

    const changesByProviderId: Record<string, ResolvedProviderChange> = {};
    let changedProviderCount = 0;

    for (const provider of providers) {
        const outcome = outcomesByProviderId[provider.Id];
        const isSelected = selectedProviderIds.has(provider.Id);
        if (!outcome || !isSelected) {
            changesByProviderId[provider.Id] = {
                providerId: provider.Id,
                pinnedPlaybackOff: false,
                pinnedHealthOff: false,
                hasChanges: false,
            };
            continue;
        }

        let nextMaxConnections: number | undefined;
        let nextPipeliningDepth: number | null | undefined;
        let nextHealthPipeliningDepth: number | null | undefined;
        let pinnedPlaybackOff = false;
        let pinnedHealthOff = false;

        if (outcome.speed && !outcome.speed.error && outcome.speed.recommendedConnections && outcome.speed.recommendedConnections > 0) {
            if (outcome.speed.recommendedConnections !== provider.MaxConnections) {
                nextMaxConnections = outcome.speed.recommendedConnections;
            }
        }

        if (outcome.startup && outcome.startup.tested && !outcome.startup.error && willPlaybackBeEnabled) {
            if (outcome.startup.recommendPlaybackPipelining && outcome.startup.recommendedDepth > 1) {
                if (provider.PipeliningDepth !== outcome.startup.recommendedDepth) {
                    nextPipeliningDepth = outcome.startup.recommendedDepth;
                }
            } else {
                if (provider.PipeliningDepth !== 1) {
                    nextPipeliningDepth = 1;
                    pinnedPlaybackOff = true;
                }
            }
        }

        if (outcome.health && outcome.health.tested && !outcome.health.error) {
            if (outcome.health.reliable && outcome.health.recommendedDepth > 1) {
                if (provider.HealthPipeliningDepth !== outcome.health.recommendedDepth) {
                    nextHealthPipeliningDepth = outcome.health.recommendedDepth;
                }
            } else if (willHealthBeEnabled && outcome.health.anyFound) {
                if (provider.HealthPipeliningDepth !== 1) {
                    nextHealthPipeliningDepth = 1;
                    pinnedHealthOff = true;
                }
            }
        }

        const hasChanges = nextMaxConnections !== undefined
            || nextPipeliningDepth !== undefined
            || nextHealthPipeliningDepth !== undefined;

        if (hasChanges) changedProviderCount++;

        changesByProviderId[provider.Id] = {
            providerId: provider.Id,
            nextMaxConnections,
            nextPipeliningDepth,
            nextHealthPipeliningDepth,
            pinnedPlaybackOff,
            pinnedHealthOff,
            hasChanges,
        };
    }

    return {
        changesByProviderId,
        enablePlaybackPipelining: !currentGlobals.playbackPipeliningEnabled && shouldEnablePlaybackPipelining,
        enableHealthPipelining: !currentGlobals.healthPipeliningEnabled && anyHealthRecommended,
        changedProviderCount,
    };
}

export function applyBenchmarkAllToProviders<T extends BenchmarkableProvider>(
    providers: readonly T[],
    resolved: ResolvedBenchmarkAllApply,
): T[] {
    return providers.map(provider => {
        const change = resolved.changesByProviderId[provider.Id];
        if (!change || !change.hasChanges) return provider;
        return {
            ...provider,
            ...(change.nextMaxConnections !== undefined ? { MaxConnections: change.nextMaxConnections } : {}),
            ...(change.nextPipeliningDepth !== undefined ? { PipeliningDepth: change.nextPipeliningDepth } : {}),
            ...(change.nextHealthPipeliningDepth !== undefined ? { HealthPipeliningDepth: change.nextHealthPipeliningDepth } : {}),
        };
    });
}

export function formatBenchmarkModeLabel(mode: BenchmarkMode): string {
    switch (mode) {
        case "speed":
            return "Connections";
        case "startup":
            return "Playback pipeline";
        case "health":
            return "Article checks";
    }
}
