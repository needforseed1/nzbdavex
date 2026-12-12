import styles from "./usenet.module.css"
import { type Dispatch, type SetStateAction, type ReactNode, type CSSProperties, useState, useCallback, useEffect, useMemo, useRef } from "react";
import { Button } from "react-bootstrap";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";
import { randomUuid } from "~/utils/random";
import {
    DndContext,
    type DragEndEvent,
    closestCenter,
    KeyboardSensor,
    PointerSensor,
    useSensor,
    useSensors,
} from "@dnd-kit/core";
import {
    SortableContext,
    arrayMove,
    rectSortingStrategy,
    sortableKeyboardCoordinates,
    useSortable,
} from "@dnd-kit/sortable";
import { CSS } from "@dnd-kit/utilities";
import {
    getProviderConnectionSignature,
    requiresProviderConnectionTest,
} from "./provider-connection-test";
import {
    MAX_INT32,
    getSettingsDisclosureState,
    isIntegerInRange,
    isOptionalIntegerInRange,
    isPositiveInteger,
    isValidMaxDownloadConnections,
    isValidReadAheadMiB,
    isValidSegmentCacheSize,
    isValidStreamingPriority,
    normalizeOptionalIntegerInput,
} from "./settings-validation";
export { isPositiveInteger } from "./settings-validation";
import { getPlaybackReservableConnections } from "./capacity-policy";
import {
    applyBenchmarkAllToProviders,
    buildBenchmarkAllPlan,
    flattenBenchmarkAllSteps,
    formatBenchmarkModeLabel,
    getProviderDisplayLabel,
    isProviderMetered,
    resolveBenchmarkAllApply,
    type BenchmarkIntensity,
    type BenchmarkMode,
    type ProviderBenchmarkOutcome,
    type ResolvedBenchmarkAllApply,
} from "./benchmark-all";

const usenetConnectionsTopic = {'cxs': 'state'};
const benchmarkTopic = {'bench': 'state'};
const USAGE_POLL_INTERVAL_MS = 10_000;

// Mirrors the camelCase JSON the backend benchmark endpoint + websocket emit.
type BenchmarkLatency = { minMs: number; avgMs: number; samples: number };
type BenchmarkSweepPoint = { connections: number; mbPerSec: number };
type BenchmarkStartupPipeliningPoint = { depth: number; firstMs: number; readyMs: number };
type BenchmarkStartup = {
    segments: number;
    nonPipelinedConnections: number;
    nonPipelinedFirstMs: number;
    nonPipelinedReadyMs: number;
    pipelined: BenchmarkStartupPipeliningPoint[];
    recommendPlaybackPipelining: boolean;
    recommendedDepth: number;
};
type BenchmarkHealthPipeliningPoint = {
    depth: number;
    completedRounds: number;
    requiredRounds: number;
    requests: number;
    responses: number;
    found: number;
    missing: number;
    timeouts: number;
    errors: number;
    averageMs: number;
    statsPerSecond: number;
    reliable: boolean;
    failure?: string | null;
};
type BenchmarkHealthPipelining = {
    articlesPerRound: number;
    rounds: number;
    knownMissingArticles: number;
    tested: BenchmarkHealthPipeliningPoint[];
    reliable: boolean;
    recommendedDepth: number;
};
type BenchmarkResult = {
    latency?: BenchmarkLatency | null;
    throughputTested: boolean;
    startupOnly: boolean;
    healthOnly: boolean;
    sweep: BenchmarkSweepPoint[];
    recommendedConnections?: number | null;
    providerConnectionCap?: number | null;
    startup?: BenchmarkStartup | null;
    healthPipelining?: BenchmarkHealthPipelining | null;
    dataUsedBytes: number;
    warnings: string[];
};
type BenchmarkProgress = {
    phase: string;
    status: string;
    percent: number;
    currentConnections?: number | null;
    dataUsedBytes: number;
    sweep: BenchmarkSweepPoint[];
};

type UsenetSettingsProps = {
    savedConfig: Record<string, string>
    config: Record<string, string>
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>
};

enum ProviderType {
    Disabled = 0,
    Pooled = 1,
    BackupAndStats = 2,
    BackupOnly = 3,
    HealthChecksOnly = 4,
}

type ConnectionDetails = {
    Id: string;
    Type: ProviderType;
    Host: string;
    Port: number;
    UseSsl: boolean;
    User: string;
    Pass: string;
    MaxConnections: number;
    Priority?: number;
    PipeliningDepth?: number | null;
    HealthPipeliningDepth?: number | null;
    PrepOnly?: boolean;
    PrepSpreadEnabled?: boolean;
    // Optional user-set label. Shown in the UI in place of Host when present;
    // Host stays the real NNTP target.
    Nickname?: string;
    PreviousType?: ProviderType;
    // null/0 = uncapped. Stored as bytes; the modal lets the user type a
    // friendlier MB/GB/TB value that gets converted on save.
    ByteLimit?: number | null;
    // Counter adjustment, used for "initial used" on a freshly added block
    // and zeroed on reset. Bytes.
    BytesUsedOffset?: number;
    // unix-ms cutoff. Hourly rows older than this are excluded from the live
    // usage gauge. A reset bumps this to Date.now().
    BytesUsedResetAt?: number;
};

// camelCase matches the JSON wire format — ASP.NET Core MVC defaults to
// camelCase serialization, so we mirror that here instead of fighting it.
type ProviderUsage = {
    id: string;
    index: number;
    host: string;
    nickname?: string | null;
    bytesUsed: number;
    byteLimit: number | null;
    overLimit: boolean;
    bytesPerDay: number;
    daysRemaining: number | null;
};

function formatDaysRemaining(days: number): string {
    // Friendlier than "0.3 days" or "847 days" — round to the unit that's
    // actually useful at this horizon.
    if (days < 1) {
        const hours = Math.max(1, Math.round(days * 24));
        return `~${hours}h left at this pace`;
    }
    if (days < 60) return `~${Math.round(days)} days left at this pace`;
    const months = days / 30;
    if (months < 24) return `~${Math.round(months)} months left at this pace`;
    return `~${Math.round(months / 12)} years left at this pace`;
}

const BYTE_UNITS = [
    { label: "MB", multiplier: 1_000_000 },
    { label: "GB", multiplier: 1_000_000_000 },
    { label: "TB", multiplier: 1_000_000_000_000 },
] as const;
type ByteUnitLabel = typeof BYTE_UNITS[number]["label"];

function bytesToValueAndUnit(bytes: number | null | undefined): { value: string; unit: ByteUnitLabel } {
    if (!bytes || bytes <= 0) return { value: "", unit: "GB" };
    // Pick the largest unit that keeps the number readable (>= 1).
    const choice = [...BYTE_UNITS].reverse().find(u => bytes >= u.multiplier) ?? BYTE_UNITS[1];
    const v = bytes / choice.multiplier;
    // Trim trailing zeros so "500" doesn't display as "500.000".
    return { value: Number(v.toFixed(3)).toString(), unit: choice.label };
}

function valueAndUnitToBytes(value: string, unit: ByteUnitLabel): number | null {
    const trimmed = value.trim();
    if (trimmed === "") return null;
    const n = Number(trimmed);
    if (!isFinite(n) || n <= 0) return null;
    const u = BYTE_UNITS.find(x => x.label === unit) ?? BYTE_UNITS[1];
    return Math.round(n * u.multiplier);
}

function isOptionalByteValueValid(value: string, unit: ByteUnitLabel): boolean {
    const trimmed = value.trim();
    if (trimmed === "") return true;
    const n = Number(trimmed);
    const multiplier = BYTE_UNITS.find(x => x.label === unit)?.multiplier ?? 1_000_000_000;
    return Number.isFinite(n) && n > 0 && Number.isSafeInteger(Math.round(n * multiplier));
}

function formatBytes(bytes: number): string {
    if (!isFinite(bytes) || bytes <= 0) return "0 B";
    const units = ["B", "KB", "MB", "GB", "TB", "PB"];
    let i = 0;
    let v = bytes;
    while (v >= 1000 && i < units.length - 1) { v /= 1000; i++; }
    return v >= 100 ? `${v.toFixed(0)} ${units[i]}` : `${v.toFixed(1)} ${units[i]}`;
}

type ConnectionCounts = {
    live: number;
    active: number;
    max: number;
}

type UsenetProviderConfig = {
    Providers: ConnectionDetails[];
};

type ProviderSaveOptions = {
    enablePlaybackPipelining?: boolean;
    enableArticleCheckPipelining?: boolean;
};

type ProviderRole = "primary" | "prep" | "backup-health" | "backup" | "health" | "disabled";

type ProviderOverviewGroupKey = "primary" | "backup-health" | "backup" | "prep" | "disabled";

const PROVIDER_OVERVIEW_GROUPS: Array<{ key: ProviderOverviewGroupKey; label: string }> = [
    { key: "primary", label: "Primary" },
    { key: "backup-health", label: "Backup + article checks" },
    { key: "backup", label: "Backup" },
    { key: "prep", label: "Prep only" },
    { key: "disabled", label: "Disabled" },
];

const MAX_PIPELINING_DEPTH = 64;

const ADVANCED_SETTING_KEYS = [
    "usenet.cascade.enabled",
    "usenet.max-download-connections",
    "usenet.playback-reserved-connections",
    "usenet.streaming-priority",
    "usenet.ready-connections.enabled",
    "usenet.ready-connections.primary",
    "usenet.ready-connections.health",
    "usenet.read-ahead-mb",
    "usenet.segment-cache.enabled",
    "usenet.segment-cache.path",
    "usenet.segment-cache.max-gb",
    "usenet.pipelining.health.enabled",
    "usenet.pipelining.playback.enabled",
    "usenet.pipelining.depth",
    "usenet.pipelining.health.depth",
] as const;

function getProviderRole(provider: Pick<ConnectionDetails, "Type" | "PrepOnly">): ProviderRole {
    if (provider.Type === ProviderType.Disabled) return "disabled";
    if (provider.Type === ProviderType.HealthChecksOnly) return "health";
    if (provider.Type === ProviderType.BackupAndStats) return "backup-health";
    if (provider.Type === ProviderType.BackupOnly) return "backup";
    return provider.PrepOnly ? "prep" : "primary";
}

function getProviderRoleLabel(provider: Pick<ConnectionDetails, "Type" | "PrepOnly">): string {
    switch (getProviderRole(provider)) {
        case "primary":
            return "Primary";
        case "prep":
            return "Prep only";
        case "backup-health":
            return "Backup + health";
        case "backup":
            return "Backup only";
        case "health":
            return "Health checks only";
        case "disabled":
            return "Disabled";
    }
}

function getProviderOverviewGroup(provider: Pick<ConnectionDetails, "Type" | "PrepOnly">): ProviderOverviewGroupKey {
    const role = getProviderRole(provider);
    return role === "health" ? "backup-health" : role;
}

function getProviderRoleHint(role: ProviderRole): string {
    switch (role) {
        case "primary":
            return "Handles preparation, playback and article checks.";
        case "prep":
            return "Handles preparation and article checks, but never playback.";
        case "backup-health":
            return "Handles import article checks and recovers articles missing from Primary providers (including background scans).";
        case "backup":
            return "Used only when Primary providers cannot retrieve or verify an article (playback, preparation, and article checks).";
        case "health":
            return "Legacy article-check-only role; use Backup + article checks for new providers.";
        case "disabled":
            return "Saved but excluded from all work until enabled again.";
    }
}

function parseProviderConfig(jsonString: string): UsenetProviderConfig {
    try {
        if (!jsonString || jsonString.trim() === "") {
            return { Providers: [] };
        }
        const parsed = JSON.parse(jsonString);
        return { ...parsed, Providers: parsed.Providers ?? [] };
    } catch {
        return { Providers: [] };
    }
}

function isProviderConfigJsonValid(raw: string | undefined): boolean {
    if (!raw || raw.trim() === "") return true;
    try {
        const parsed = JSON.parse(raw);
        if (parsed === null || typeof parsed !== "object"
            || (parsed.Providers !== undefined && !Array.isArray(parsed.Providers))) return false;
        const ids = new Set<string>();
        return (parsed.Providers ?? []).every((provider: any) => {
            const optionalDepthValid = (value: unknown) => value === null || value === undefined
                || (Number.isInteger(value) && Number(value) >= 1
                    && Number(value) <= MAX_PIPELINING_DEPTH);
            const id = String(provider?.Id ?? "");
            if (!isUuid(id) || ids.has(id)) return false;
            ids.add(id);
            return Number.isInteger(provider?.Type) && provider.Type >= 0 && provider.Type <= 4
                && String(provider?.Host ?? "").trim() !== ""
                && Number.isInteger(provider?.Port) && provider.Port >= 1 && provider.Port <= 65_535
                && String(provider?.User ?? "").trim() !== ""
                && String(provider?.Pass ?? "").trim() !== ""
                && Number.isInteger(provider?.MaxConnections)
                && provider.MaxConnections >= 1 && provider.MaxConnections <= 1024
                && optionalDepthValid(provider?.PipeliningDepth)
                && optionalDepthValid(provider?.HealthPipeliningDepth)
                && (provider?.ByteLimit === null || provider?.ByteLimit === undefined
                    || (Number.isSafeInteger(provider.ByteLimit) && provider.ByteLimit >= 0));
        });
    } catch {
        return false;
    }
}

function serializeProviderConfig(config: UsenetProviderConfig): string {
    return JSON.stringify(config);
}

function providerKey(p: ConnectionDetails, index: number): string {
    return p.Id || `${index}::${p.Host}::${p.Port}::${p.User}`;
}

type DragBits = {
    setNodeRef: (node: HTMLElement | null) => void;
    setActivatorNodeRef: (node: HTMLElement | null) => void;
    attributes: any;
    listeners: any;
    style: CSSProperties;
    isDragging: boolean;
};

function SortableItem({ id, disabled, children }: { id: string; disabled: boolean; children: (drag: DragBits) => ReactNode }) {
    const { setNodeRef, setActivatorNodeRef, attributes, listeners, transform, transition, isDragging } = useSortable({ id, disabled });
    const style: CSSProperties = {
        transform: CSS.Transform.toString(transform),
        transition,
        opacity: isDragging ? 0.6 : 1,
        zIndex: isDragging ? 2 : undefined,
    };
    return <>{children({ setNodeRef, setActivatorNodeRef, attributes, listeners, style, isDragging })}</>;
}

export function UsenetSettings({ savedConfig, config, setNewConfig }: UsenetSettingsProps) {
    // state
    const [showModal, setShowModal] = useState(false);
    const [showBenchmarkAll, setShowBenchmarkAll] = useState(false);
    const [benchmarkAllRunning, setBenchmarkAllRunning] = useState(false);
    const [editingIndex, setEditingIndex] = useState<number | null>(null);
    const [connections, setConnections] = useState<Record<string, ConnectionCounts>>({});
    const [usage, setUsage] = useState<Record<string, ProviderUsage>>({});
    const providerConfig = useMemo(() => parseProviderConfig(config["usenet.providers"]), [config]);
    // Provider edits are applied to the page first and only persist on Save.
    const savedProviders = useMemo(() => new Map(
        parseProviderConfig(savedConfig["usenet.providers"]).Providers.map(p => [p.Id, JSON.stringify(p)])),
        [savedConfig]);
    const isProviderUnsaved = (provider: ConnectionDetails) =>
        !provider.Id || savedProviders.get(provider.Id) !== JSON.stringify(provider);
    const providerConfigJsonValid = isProviderConfigJsonValid(config["usenet.providers"]);
    const cascadeEnabled = config["usenet.cascade.enabled"] === "true";
    const invalidSettingKeys = getInvalidUsenetSettingKeys(config);
    const advancedState = getSettingsDisclosureState(savedConfig, config, ADVANCED_SETTING_KEYS, invalidSettingKeys);
    const [advancedOpen, setAdvancedOpen] = useState(false);
    const providerGroups = useMemo(() => {
        const entries = providerConfig.Providers.map((provider, index) => ({
            provider,
            index,
            id: providerKey(provider, index),
            group: getProviderOverviewGroup(provider),
        }));
        return PROVIDER_OVERVIEW_GROUPS
            .map(group => ({
                ...group,
                entries: entries.filter(entry => entry.group === group.key),
            }))
            .filter(group => group.entries.length > 0);
    }, [providerConfig]);
    const visibleProviderEntries = useMemo(
        () => providerGroups.flatMap(group => group.entries),
        [providerGroups],
    );
    const providersRef = useRef(providerConfig.Providers);
    const anyModalOpen = showModal || showBenchmarkAll;
    const showModalRef = useRef(anyModalOpen);
    providersRef.current = providerConfig.Providers;
    showModalRef.current = anyModalOpen;
    const hasEnabledProviders = providerConfig.Providers.some(p => p.Type !== ProviderType.Disabled);

    useEffect(() => {
        if (advancedState.invalid) setAdvancedOpen(true);
    }, [advancedState.invalid]);

    // Check if a background Benchmark All run is already in progress on the server.
    useEffect(() => {
        let disposed = false;
        async function checkBenchmarkAllStatus() {
            try {
                const response = await fetch("/api/benchmark-all");
                if (!response.ok || disposed) return;
                const data = await response.json();
                if (!disposed) setBenchmarkAllRunning(data?.snapshot?.state === "running");
            } catch { /* best-effort indicator */ }
        }
        checkBenchmarkAllStatus();
        return () => { disposed = true; };
    }, [showBenchmarkAll]);

    // handlers
    const handleAddProvider = useCallback(() => {
        setEditingIndex(null);
        setShowModal(true);
    }, []);

    const handleEditProvider = useCallback((index: number) => {
        setEditingIndex(index);
        setShowModal(true);
    }, []);

    const handleDeleteProvider = useCallback((index: number) => {
        const newProviderConfig = { ...providerConfig };
        newProviderConfig.Providers = providerConfig.Providers.filter((_, i) => i !== index);
        setNewConfig({ ...config, "usenet.providers": serializeProviderConfig(newProviderConfig) });
    }, [config, providerConfig, setNewConfig]);

    const handleToggleProvider = useCallback((index: number) => {
        const current = providerConfig.Providers[index];
        if (!current) return;
        const isDisabled = current.Type === ProviderType.Disabled;
        const updated: ConnectionDetails = isDisabled
            ? { ...current, Type: current.PreviousType ?? ProviderType.Pooled, PreviousType: undefined }
            : { ...current, Type: ProviderType.Disabled, PreviousType: current.Type };
        const newProviderConfig = { ...providerConfig };
        newProviderConfig.Providers = providerConfig.Providers.map((p, i) => i === index ? updated : p);
        setNewConfig({ ...config, "usenet.providers": serializeProviderConfig(newProviderConfig) });
    }, [config, providerConfig, setNewConfig]);

    const handleResetUsage = useCallback((index: number) => {
        const current = providerConfig.Providers[index];
        if (!current) return;
        const label = current.Nickname?.trim() || current.Host;
        if (!confirm(`Reset bytes-used counter for "${label}" to zero?\n\nThis only rewinds the gauge for this provider's data cap. Historical metrics and graphs are untouched. Takes effect after you save settings.`)) return;
        const updated: ConnectionDetails = {
            ...current,
            BytesUsedOffset: 0,
            BytesUsedResetAt: Date.now(),
        };
        const newProviderConfig = { ...providerConfig };
        newProviderConfig.Providers = providerConfig.Providers.map((p, i) => i === index ? updated : p);
        setNewConfig({ ...config, "usenet.providers": serializeProviderConfig(newProviderConfig) });
    }, [config, providerConfig, setNewConfig]);

    const handleCloseModal = useCallback(() => {
        setShowModal(false);
        setEditingIndex(null);
    }, []);

    const handleSaveProvider = useCallback((provider: ConnectionDetails, options: ProviderSaveOptions = {}) => {
        setNewConfig(prev => {
            const currentProviderConfig = parseProviderConfig(prev["usenet.providers"]);
            const providers = [...currentProviderConfig.Providers];
            if (editingIndex !== null) {
                providers[editingIndex] = provider;
            } else {
                providers.push({ ...provider, Priority: providers.length });
            }
            return {
                ...prev,
                "usenet.providers": serializeProviderConfig({ ...currentProviderConfig, Providers: providers }),
                ...(options.enablePlaybackPipelining
                    ? { "usenet.pipelining.playback.enabled": "true" }
                    : {}),
                ...(options.enableArticleCheckPipelining
                    ? { "usenet.pipelining.health.enabled": "true" }
                    : {}),
            };
        });
        handleCloseModal();
    }, [editingIndex, setNewConfig, handleCloseModal]);

    const handleApplyBenchmarkAll = useCallback((resolved: ResolvedBenchmarkAllApply) => {
        setNewConfig(prev => {
            const currentProviderConfig = parseProviderConfig(prev["usenet.providers"]);
            const providers = applyBenchmarkAllToProviders(currentProviderConfig.Providers, resolved);
            return {
                ...prev,
                "usenet.providers": serializeProviderConfig({ ...currentProviderConfig, Providers: providers }),
                ...(resolved.enablePlaybackPipelining
                    ? { "usenet.pipelining.playback.enabled": "true" }
                    : {}),
                ...(resolved.enableHealthPipelining
                    ? { "usenet.pipelining.health.enabled": "true" }
                    : {}),
            };
        });
        setShowBenchmarkAll(false);
    }, [setNewConfig]);

    const handleReorder = useCallback((from: number, to: number) => {
        if (from === to) return;
        const providers = arrayMove(providerConfig.Providers, from, to)
            .map((p, i) => ({ ...p, Priority: i }));
        setNewConfig({ ...config, "usenet.providers": serializeProviderConfig({ ...providerConfig, Providers: providers }) });
    }, [config, providerConfig, setNewConfig]);

    const sensors = useSensors(
        useSensor(PointerSensor, { activationConstraint: { distance: 5 } }),
        useSensor(KeyboardSensor, { coordinateGetter: sortableKeyboardCoordinates }),
    );

    const handleDragEnd = useCallback((event: DragEndEvent) => {
        const { active, over } = event;
        if (!over || active.id === over.id) return;
        const activeEntry = visibleProviderEntries.find(entry => entry.id === String(active.id));
        const overEntry = visibleProviderEntries.find(entry => entry.id === String(over.id));
        if (!activeEntry || !overEntry || activeEntry.group !== overEntry.group) return;
        handleReorder(activeEntry.index, overEntry.index);
    }, [visibleProviderEntries, handleReorder]);

    const handleConnectionsMessage = useCallback((message: string) => {
        const parts = (message || "0|0|0|0|1|0").split("|");
        const [providerId, liveRaw, idleRaw] = parts;
        const live = Number(liveRaw);
        const idle = Number(idleRaw);
        if (showModalRef.current) return;
        const provider = providersRef.current.find(item => item.Id === providerId);
        if (!provider) return;
        setConnections(prev => ({...prev, [providerId]: {
            active: live - idle,
            live: live,
            max: provider.MaxConnections || 1
        }}));
    }, []);

    // effects
    useEffect(() => {
        function onClose(e: CloseEvent) {
            setConnections({});
        }
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage((_, message) => handleConnectionsMessage(message));
            ws.onopen = () => ws.send(JSON.stringify(usenetConnectionsTopic));
            ws.onclose = onClose;
        });
    }, [setConnections, handleConnectionsMessage]);

    // Poll provider usage. Backend computes "bytes since reset + offset" from
    // the persisted hourly rollup plus the in-memory tracker; cheap enough to
    // hit on a 10s tick. We skip while the edit modal is open since the user
    // may be mid-edit and we don't want the card behind the modal flickering.
    useEffect(() => {
        let disposed = false;
        async function fetchUsage() {
            try {
                const response = await fetch('/api/get-provider-usage');
                if (!response.ok || disposed) return;
                const data: { providers?: ProviderUsage[] } = await response.json();
                if (disposed || !data.providers) return;
                const next: Record<string, ProviderUsage> = {};
                const currentProviders = providersRef.current;
                for (const p of data.providers) {
                    if (currentProviders[p.index]?.Id === p.id) next[p.id] = p;
                }
                setUsage(next);
                setConnections(prev => Object.fromEntries(
                    Object.entries(prev).filter(([id]) => currentProviders.some(provider => provider.Id === id)),
                ));
            } catch {
                // network blips are fine — next tick retries.
            }
        }
        fetchUsage();
        if (anyModalOpen) return () => { disposed = true; };
        const id = setInterval(fetchUsage, USAGE_POLL_INTERVAL_MS);
        return () => { disposed = true; clearInterval(id); };
    }, [anyModalOpen, providerConfig.Providers.length]);

    if (!providerConfigJsonValid) {
        return <div className={styles.container}>
            <p className={styles.alertMessage} role="alert">
                Usenet provider settings contain invalid JSON. This section is locked to prevent overwriting it; restore a valid <code>usenet.providers</code> value before editing.
            </p>
        </div>;
    }

    // view
    return (
        <div className={styles.container}>
            <div className={styles.section}>
                <div className={styles.sectionHeader}>
                    <div>Usenet Providers</div>
                    <div className={styles.sectionHeaderActions}>
                        {hasEnabledProviders && (
                            <Button variant="secondary" size="sm" onClick={() => setShowBenchmarkAll(true)}>
                                {benchmarkAllRunning ? "Benchmarking…" : "Benchmark all"}
                            </Button>
                        )}
                        <Button variant="primary" size="sm" onClick={handleAddProvider}>
                            Add
                        </Button>
                    </div>
                </div>
                {providerConfig.Providers.length === 0 ? (
                    <p className={styles.alertMessage}>
                        No Usenet providers configured.
                        Click on the "Add" button to get started.
                    </p>
                ) : (
                    <DndContext sensors={sensors} collisionDetection={closestCenter} onDragEnd={handleDragEnd}>
                    <SortableContext items={visibleProviderEntries.map(entry => entry.id)} strategy={rectSortingStrategy}>
                    <div className={styles["provider-groups"]}>
                        {providerGroups.map(group => (
                            <section
                                key={group.key}
                                className={styles["provider-group"]}
                                aria-labelledby={`provider-group-${group.key}`}
                            >
                                <div className={styles["provider-group-header"]}>
                                    <h6 id={`provider-group-${group.key}`} className={styles["provider-group-title"]}>
                                        {group.label}
                                    </h6>
                                    <span className={styles["provider-group-count"]}>
                                        {group.entries.length}
                                    </span>
                                </div>
                                <div className={styles["providers-grid"]}>
                                    {group.entries.map(({ provider, index, id }, groupIndex) => {
                                        const isDisabled = provider.Type === ProviderType.Disabled;
                                        const pipelineOverrides = [
                                            provider.PipeliningDepth != null
                                                ? `Playback ${provider.PipeliningDepth}`
                                                : null,
                                            provider.HealthPipeliningDepth != null
                                                ? `Article checks ${provider.HealthPipeliningDepth}`
                                                : null,
                                        ].filter((value): value is string => value !== null);
                                        return (
                                        <SortableItem key={id} id={id} disabled={!cascadeEnabled || isDisabled}>
                                        {({ setNodeRef, setActivatorNodeRef, attributes, listeners, style, isDragging }) => (
                                        <div ref={setNodeRef} style={style} className={`${styles["provider-card"]} ${isDisabled ? styles["provider-card-disabled"] : ""}`}>
                                            <div className={styles["provider-card-inner"]}>
                                                <div className={styles["provider-header"]}>
                                                    <div className={styles["provider-header-content"]}>
                                                        <div className={styles["provider-name"]}>
                                                            {cascadeEnabled && !isDisabled && (
                                                                <span className={styles["provider-order"]}>
                                                                    #{groupIndex + 1}
                                                                </span>
                                                            )}
                                                            {provider.Nickname?.trim() || `Provider ${index + 1}`}
                                                            {isProviderUnsaved(provider) && (
                                                                <span className={styles["provider-unsaved"]}
                                                                    title="Applied to this page. Save settings to keep it.">
                                                                    Unsaved
                                                                </span>
                                                            )}
                                                        </div>
                                                    </div>
                                                    <div className={styles["provider-header-actions"]}>
                                                        {cascadeEnabled && !isDisabled && (
                                                            <button
                                                                type="button"
                                                                ref={setActivatorNodeRef}
                                                                className={styles["header-action-button"]}
                                                                style={{ cursor: isDragging ? "grabbing" : "grab", touchAction: "none" }}
                                                                data-tooltip="Drag within group"
                                                                aria-label={`Reorder ${provider.Nickname?.trim() || `Provider ${index + 1}`} within ${group.label}`}
                                                                {...attributes}
                                                                {...listeners}
                                                            >
                                                                <svg width="14" height="14" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
                                                                    <circle cx="9" cy="5" r="1.6" /><circle cx="15" cy="5" r="1.6" />
                                                                    <circle cx="9" cy="12" r="1.6" /><circle cx="15" cy="12" r="1.6" />
                                                                    <circle cx="9" cy="19" r="1.6" /><circle cx="15" cy="19" r="1.6" />
                                                                </svg>
                                                            </button>
                                                        )}
                                                        <button
                                                            className={`${styles["header-action-button"]} ${styles["toggle"]} ${isDisabled ? styles["toggle-off"] : styles["toggle-on"]}`}
                                                            onClick={() => handleToggleProvider(index)}
                                                            data-tooltip={isDisabled ? "Enable Provider" : "Disable Provider"}
                                                            aria-label={isDisabled ? "Enable Provider" : "Disable Provider"}
                                                            aria-pressed={!isDisabled}
                                                        >
                                                            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                                                <path d="M18.36 6.64a9 9 0 1 1-12.73 0" />
                                                                <line x1="12" y1="2" x2="12" y2="12" />
                                                            </svg>
                                                        </button>
                                                        <button
                                                            className={styles["header-action-button"]}
                                                            onClick={() => handleEditProvider(index)}
                                                            data-tooltip="Edit Provider"
                                                            aria-label="Edit Provider"
                                                        >
                                                            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
                                                                <path d="M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7" />
                                                                <path d="M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z" />
                                                            </svg>
                                                        </button>
                                                        <button
                                                            className={`${styles["header-action-button"]} ${styles["delete"]}`}
                                                            onClick={() => handleDeleteProvider(index)}
                                                            data-tooltip="Delete Provider"
                                                            aria-label="Delete Provider"
                                                        >
                                                            <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
                                                                <polyline points="3 6 5 6 21 6" />
                                                                <path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6m3 0V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2" />
                                                            </svg>
                                                        </button>
                                                    </div>
                                                </div>

                                                <div className={styles["provider-details"]}>
                                                    <div className={styles["provider-detail-row"]}>
                                                        <div className={styles["provider-detail-item"]}>
                                                            <div className={styles["provider-detail-icon"]}>
                                                                <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2">
                                                                    <path d="M21 16V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16z" />
                                                                </svg>
                                                            </div>
                                                            <div className={styles["provider-detail-content"]}>
                                                                <span className={styles["provider-detail-label"]}>Connections</span>
                                                                <span className={styles["provider-detail-value"]}>
                                                                    {connections[provider.Id]
                                                                        ? `${connections[provider.Id].live} / ${provider.MaxConnections} max`
                                                                        : `${provider.MaxConnections} max`}
                                                                </span>
                                                            </div>
                                                        </div>
                                                        {pipelineOverrides.length > 0 && (
                                                            <div
                                                                className={styles["provider-detail-item"]}
                                                                title="Provider-specific pipeline depths override the global defaults."
                                                            >
                                                                <div className={styles["provider-detail-icon"]}>
                                                                    <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                                                        <path d="M4 6h9" />
                                                                        <path d="M4 12h16" />
                                                                        <path d="M4 18h6" />
                                                                        <circle cx="16" cy="6" r="2" />
                                                                        <circle cx="13" cy="18" r="2" />
                                                                    </svg>
                                                                </div>
                                                                <div className={styles["provider-detail-content"]}>
                                                                    <span className={styles["provider-detail-label"]}>Pipeline overrides</span>
                                                                    <span className={styles["provider-detail-value"]}>
                                                                        {pipelineOverrides.join(" · ")}
                                                                    </span>
                                                                </div>
                                                            </div>
                                                        )}
                                                    </div>

                                                    <UsageRow
                                                        provider={provider}
                                                        usage={usage[provider.Id]}
                                                        onReset={() => handleResetUsage(index)}
                                                    />
                                                </div>
                                            </div>
                                        </div>
                                        )}
                                        </SortableItem>
                                        );
                                    })}
                                </div>
                            </section>
                        ))}
                    </div>
                    </SortableContext>
                    </DndContext>
                )}
            </div>

            <details
                className={styles["advanced-panel"]}
                open={advancedOpen}
                onToggle={(event) => setAdvancedOpen(event.currentTarget.open)}
            >
                <summary>
                    <span className={styles["advanced-summary-title"]}>
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" aria-hidden="true">
                            <path d="M4 7h10M18 7h2M4 17h2M10 17h10M14 4v6M6 14v6" />
                        </svg>
                        Advanced Usenet settings
                    </span>
                    <span className={styles["advanced-summary-note"]}>
                        {advancedState.invalid && <span className={styles["status-invalid"]}>Needs attention</span>}
                        {!advancedState.invalid && advancedState.dirty && <span className={styles["status-dirty"]}>Unsaved</span>}
                        {!advancedState.invalid && !advancedState.dirty && "Routing, performance, storage & pipelining"}
                    </span>
                </summary>
                <div className={styles["advanced-panel-content"]}>
                    <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
                        <div className={styles.sectionHeader}>
                            <div>Provider routing</div>
                        </div>
                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-routing" className={styles["form-label"]}>How primary providers are used</label>
                            <select
                                id="provider-routing"
                                className={styles["form-select"]}
                                value={cascadeEnabled ? "ordered" : "balanced"}
                                onChange={(event) => {
                                    const enabling = event.target.value === "ordered";
                                    setNewConfig(prev => {
                                        const currentProviderConfig = parseProviderConfig(prev["usenet.providers"]);
                                        const needsSeed = enabling && currentProviderConfig.Providers.every(provider => !provider.Priority);
                                        const providers = needsSeed
                                            ? currentProviderConfig.Providers.map((provider, index) => ({ ...provider, Priority: index }))
                                            : currentProviderConfig.Providers;
                                        return {
                                            ...prev,
                                            "usenet.cascade.enabled": enabling ? "true" : "false",
                                            "usenet.providers": serializeProviderConfig({ ...currentProviderConfig, Providers: providers }),
                                        };
                                    });
                                }}
                            >
                                <option value="balanced">Spread load across providers</option>
                                <option value="ordered">Prefer provider order</option>
                            </select>
                            <div className={styles["form-hint"]}>
                                Prefer provider order uses the cards in the order shown when providers are equally ready; drag cards within a group to reorder them.
                            </div>
                        </div>
                    </div>
                    <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
                        <div className={styles.sectionHeader}>
                            <div>Performance &amp; storage</div>
                        </div>
                        <div className={styles["form-hint"]}>Optional disk reuse. Automatic settings are recommended.</div>
                        <CacheSettings config={config} setNewConfig={setNewConfig} />
                    </div>
                    <ConcurrencyAndSchedulingSettings
                        config={config}
                        setNewConfig={setNewConfig}
                        providers={providerConfig.Providers} />
                    <ReadAheadSettings config={config} setNewConfig={setNewConfig} />
                    <PipeliningSettings config={config} setNewConfig={setNewConfig} />
                </div>
            </details>

            <ProviderModal
                show={showModal}
                provider={editingIndex !== null ? providerConfig.Providers[editingIndex] : null}
                onClose={handleCloseModal}
                onSave={handleSaveProvider}
                defaultPipeliningDepth={config["usenet.pipelining.depth"] ?? ""}
                defaultHealthPipeliningDepth={config["usenet.pipelining.health.depth"] ?? ""}
                playbackConnectionLimit={config["usenet.max-download-connections"] || "15"}
                playbackPipeliningEnabled={config["usenet.pipelining.playback.enabled"] === "true"}
                healthPipeliningEnabled={config["usenet.pipelining.health.enabled"] !== "false"}
            />

            <BenchmarkAllModal
                show={showBenchmarkAll}
                providers={providerConfig.Providers}
                onClose={() => setShowBenchmarkAll(false)}
                onApply={handleApplyBenchmarkAll}
                onRunningChange={setBenchmarkAllRunning}
                playbackConnectionLimit={config["usenet.max-download-connections"] || "15"}
                playbackPipeliningEnabled={config["usenet.pipelining.playback.enabled"] === "true"}
                healthPipeliningEnabled={config["usenet.pipelining.health.enabled"] !== "false"}
            />
        </div>
    );
}

type PerformanceSettingsProps = {
    config: Record<string, string>;
    setNewConfig: Dispatch<SetStateAction<Record<string, string>>>;
};

function ConcurrencyAndSchedulingSettings({
    config,
    setNewConfig,
    providers,
}: PerformanceSettingsProps & { providers: ConnectionDetails[] }) {
    const playbackReservableConnections = getPlaybackReservableConnections(providers);
    const playbackReservedConnections = config["usenet.playback-reserved-connections"] ?? "";
    const requestedPlaybackReservation = playbackReservedConnections.trim() === ""
        ? 20
        : Number(playbackReservedConnections);
    const effectivePlaybackReservation = Math.min(
        Number.isInteger(requestedPlaybackReservation)
            ? Math.max(0, requestedPlaybackReservation)
            : 0,
        playbackReservableConnections);
    const readyConnectionPrewarmingEnabled = config["usenet.ready-connections.enabled"] !== "false";
    const primaryReadyConnections = config["usenet.ready-connections.primary"] ?? "5";
    const healthReadyConnections = config["usenet.ready-connections.health"] ?? "10";
    return (
        <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
            <div className={styles.sectionHeader}>
                <div>Connection budgets &amp; readiness</div>
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <label htmlFor="max-download-connections-input" className={styles["form-label"]}>
                    Max playback connections
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="max-download-connections-input"
                    className={`${styles["form-input"]} ${!isValidMaxDownloadConnections(config["usenet.max-download-connections"]) ? styles.error : ""}`}
                    aria-invalid={(!isValidMaxDownloadConnections(config["usenet.max-download-connections"])) || undefined}
                    placeholder="15"
                    value={config["usenet.max-download-connections"]}
                    onChange={event => setNewConfig(prev => ({ ...prev, "usenet.max-download-connections": event.target.value }))} />
                <div className={styles["form-hint"]}>Maximum simultaneous connections used to fetch playback articles, shared by all viewers.</div>
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <label htmlFor="playback-reserved-connections-input" className={styles["form-label"]}>
                    Reserved for playback
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="playback-reserved-connections-input"
                    className={`${styles["form-input"]} ${!isOptionalIntegerInRange(playbackReservedConnections, 0, MAX_INT32) ? styles.error : ""}`}
                    aria-invalid={(!isOptionalIntegerInRange(playbackReservedConnections, 0, MAX_INT32)) || undefined}
                    placeholder="Automatic (20)"
                    value={playbackReservedConnections}
                    onChange={event => setNewConfig(prev => ({
                        ...prev,
                        "usenet.playback-reserved-connections": normalizeOptionalIntegerInput(event.target.value),
                    }))} />
                <div className={styles["form-hint"]}>
                    Protects up to {effectivePlaybackReservation} connections while playback is active or waiting; blank uses Automatic.
                </div>
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <label htmlFor="streaming-priority-input" className={styles["form-label"]}>
                    Playback scheduling weight
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="streaming-priority-input"
                    className={`${styles["form-input"]} ${!isValidStreamingPriority(config["usenet.streaming-priority"]) ? styles.error : ""}`}
                    aria-invalid={(!isValidStreamingPriority(config["usenet.streaming-priority"])) || undefined}
                    placeholder="80"
                    value={config["usenet.streaming-priority"]}
                    onChange={event => setNewConfig(prev => ({ ...prev, "usenet.streaming-priority": event.target.value }))} />
                <div className={styles["form-hint"]}>Controls which waiting workload gets the next shared connection; this is not a bandwidth percentage.</div>
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <div className={styles["form-checkbox-wrapper"]}>
                    <input
                        type="checkbox"
                        id="ready-connections-enabled"
                        className={`${styles["form-checkbox"]} toggle-switch`}
                        checked={readyConnectionPrewarmingEnabled}
                        onChange={event => setNewConfig(prev => ({
                            ...prev,
                            "usenet.ready-connections.enabled": event.target.checked ? "true" : "false",
                        }))} />
                    <label htmlFor="ready-connections-enabled" className={styles["form-checkbox-label"]}>
                        Pre-warm connections
                    </label>
                </div>
                <div className={styles["form-hint"]}>
                    Keep authenticated connections ready per provider. These count against provider limits.
                </div>
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <label htmlFor="primary-ready-connections-input" className={styles["form-label"]}>
                    Primary connections per provider
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="primary-ready-connections-input"
                    disabled={!readyConnectionPrewarmingEnabled}
                    className={`${styles["form-input"]} ${!isIntegerInRange(primaryReadyConnections, 0, MAX_INT32) ? styles.error : ""}`}
                    aria-invalid={(!isIntegerInRange(primaryReadyConnections, 0, MAX_INT32)) || undefined}
                    placeholder="5"
                    value={primaryReadyConnections}
                    onChange={event => setNewConfig(prev => ({
                        ...prev,
                        "usenet.ready-connections.primary": event.target.value,
                    }))} />
            </div>
            <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                <label htmlFor="health-ready-connections-input" className={styles["form-label"]}>
                    Backup + health-check connections per provider
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="health-ready-connections-input"
                    disabled={!readyConnectionPrewarmingEnabled}
                    className={`${styles["form-input"]} ${!isIntegerInRange(healthReadyConnections, 0, MAX_INT32) ? styles.error : ""}`}
                    aria-invalid={(!isIntegerInRange(healthReadyConnections, 0, MAX_INT32)) || undefined}
                    placeholder="10"
                    value={healthReadyConnections}
                    onChange={event => setNewConfig(prev => ({
                        ...prev,
                        "usenet.ready-connections.health": event.target.value,
                    }))} />
            </div>
        </div>
    );
}

function ReadAheadSettings({ config, setNewConfig }: PerformanceSettingsProps) {
    return (
        <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
            <div className={styles.sectionHeader}><div>Playback buffering</div></div>
            <div className={styles["form-group"]}>
                <label htmlFor="read-ahead-mib-input" className={styles["form-label"]}>
                    Read-ahead per stream (MiB)
                </label>
                <input
                    type="text"
                    inputMode="numeric"
                    id="read-ahead-mib-input"
                    className={`${styles["form-input"]} ${!isValidReadAheadMiB(config["usenet.read-ahead-mb"] ?? "") ? styles.error : ""}`}
                    aria-invalid={(!isValidReadAheadMiB(config["usenet.read-ahead-mb"] ?? "")) || undefined}
                    placeholder="32"
                    value={config["usenet.read-ahead-mb"] ?? ""}
                    onChange={event => setNewConfig(prev => ({ ...prev, "usenet.read-ahead-mb": event.target.value }))} />
                <div className={styles["form-hint"]}>
                    Approximate decoded data buffered for each open stream; higher values multiply memory use across concurrent streams.
                </div>
            </div>
        </div>
    );
}

function CacheSettings({ config, setNewConfig }: PerformanceSettingsProps) {
    const cacheEnabled = config["usenet.segment-cache.enabled"] === "true";
    return (
        <div className={styles["cache-settings"]}>
            <div className={styles["form-group"]}>
                <div className={styles["form-checkbox-wrapper"]}>
                    <input
                        type="checkbox"
                        id="segment-cache-enabled-checkbox"
                        className={`${styles["form-checkbox"]} toggle-switch`}
                        checked={cacheEnabled}
                        onChange={event => setNewConfig(prev => ({
                            ...prev,
                            "usenet.segment-cache.enabled": event.target.checked ? "true" : "false",
                        }))} />
                    <label htmlFor="segment-cache-enabled-checkbox" className={styles["form-checkbox-label"]}>
                        Reuse downloaded segments on disk
                    </label>
                </div>
                <div className={styles["form-hint"]}>
                    Helps seeks, retries and reopened streams when stored on fast local SSD/NVMe. Changes require a restart.
                </div>
            </div>
            {cacheEnabled && (
                <div className={styles["cache-grid"]}>
                    <div className={styles["form-group"]}>
                        <label htmlFor="segment-cache-max-gb-input" className={styles["form-label"]}>
                            Maximum cached data (GiB)
                        </label>
                        <input
                            type="text"
                            inputMode="numeric"
                            id="segment-cache-max-gb-input"
                            className={`${styles["form-input"]} ${!isValidSegmentCacheSize(config["usenet.segment-cache.max-gb"]) ? styles.error : ""}`}
                            aria-invalid={(!isValidSegmentCacheSize(config["usenet.segment-cache.max-gb"])) || undefined}
                            placeholder="10"
                            value={config["usenet.segment-cache.max-gb"]}
                            onChange={event => setNewConfig(prev => ({ ...prev, "usenet.segment-cache.max-gb": event.target.value }))} />
                        <div className={styles["form-hint"]}>Completed segments are evicted least-recently-used above this soft limit.</div>
                    </div>
                    <div className={styles["form-group"]}>
                        <label htmlFor="segment-cache-path-input" className={styles["form-label"]}>
                            Storage location
                        </label>
                        <input
                            type="text"
                            id="segment-cache-path-input"
                            className={`${styles["form-input"]} ${!isValidSegmentCachePath(config["usenet.segment-cache.path"]) ? styles.error : ""}`}
                            aria-invalid={(!isValidSegmentCachePath(config["usenet.segment-cache.path"])) || undefined}
                            placeholder="/config/segment-cache"
                            value={config["usenet.segment-cache.path"]}
                            onChange={event => setNewConfig(prev => ({ ...prev, "usenet.segment-cache.path": event.target.value }))} />
                        <div className={styles["form-hint"]}>Use a dedicated directory on fast local storage.</div>
                    </div>
                </div>
            )}
        </div>
    );
}

function PipeliningSettings({ config, setNewConfig }: PerformanceSettingsProps) {
    const playbackEnabled = config["usenet.pipelining.playback.enabled"] === "true";
    const articleChecksEnabled = config["usenet.pipelining.health.enabled"] !== "false";
    return (
        <>
            <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
                <div className={styles.sectionHeader}><div>Playback pipelining</div></div>
                <div className={styles["form-group"]}>
                    <div className={styles["form-checkbox-wrapper"]}>
                        <input
                            type="checkbox"
                            id="playback-pipelining-enabled"
                            className={`${styles["form-checkbox"]} toggle-switch`}
                            checked={playbackEnabled}
                            onChange={event => setNewConfig(prev => ({
                                ...prev,
                                "usenet.pipelining.playback.enabled": event.target.checked ? "true" : "false",
                            }))} />
                        <label htmlFor="playback-pipelining-enabled" className={styles["form-checkbox-label"]}>
                            Enable playback pipelining
                        </label>
                    </div>
                    <div className={styles["form-hint"]}>Keep off unless the provider optimizer or playback testing shows a clear startup improvement.</div>
                </div>
                <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                    <label htmlFor="pipelining-depth" className={styles["form-label"]}>Default playback pipeline depth</label>
                    <input
                        type="text"
                        inputMode="numeric"
                        id="pipelining-depth"
                        disabled={!playbackEnabled && isIntegerInRange(config["usenet.pipelining.depth"], 1, MAX_PIPELINING_DEPTH)}
                        className={`${styles["form-input"]} ${!isIntegerInRange(config["usenet.pipelining.depth"] ?? "", 1, MAX_PIPELINING_DEPTH) ? styles.error : ""}`}
                        aria-invalid={(!isIntegerInRange(config["usenet.pipelining.depth"] ?? "", 1, MAX_PIPELINING_DEPTH)) || undefined}
                        placeholder="8"
                        value={config["usenet.pipelining.depth"] ?? ""}
                        onChange={event => setNewConfig(prev => ({ ...prev, "usenet.pipelining.depth": event.target.value }))} />
                    <div className={styles["form-hint"]}>Requests kept in flight per connection (1–64); providers can override this value.</div>
                </div>
            </div>

            <div className={`${styles.section} ${styles["advanced-subsection"]}`}>
                <div className={styles.sectionHeader}><div>Article checks</div></div>
                <div className={styles["form-group"]}>
                    <div className={styles["form-checkbox-wrapper"]}>
                        <input
                            type="checkbox"
                            id="health-pipelining-enabled"
                            className={`${styles["form-checkbox"]} toggle-switch`}
                            checked={articleChecksEnabled}
                            onChange={event => setNewConfig(prev => ({
                                ...prev,
                                "usenet.pipelining.health.enabled": event.target.checked ? "true" : "false",
                            }))} />
                        <label htmlFor="health-pipelining-enabled" className={styles["form-checkbox-label"]}>
                            STAT pipelining for article checks
                        </label>
                    </div>
                    <div className={styles["form-hint"]}>When article checks run, send multiple existence requests per connection. This may make checks faster.</div>
                </div>
                <div className={styles["form-group"]} style={{ marginTop: 12 }}>
                    <label htmlFor="health-pipelining-depth" className={styles["form-label"]}>Article-check pipeline depth</label>
                    <input
                        type="text"
                        inputMode="numeric"
                        id="health-pipelining-depth"
                        disabled={!articleChecksEnabled && isIntegerInRange(config["usenet.pipelining.health.depth"], 1, MAX_PIPELINING_DEPTH)}
                        className={`${styles["form-input"]} ${!isIntegerInRange(config["usenet.pipelining.health.depth"] ?? "", 1, MAX_PIPELINING_DEPTH) ? styles.error : ""}`}
                        aria-invalid={(!isIntegerInRange(config["usenet.pipelining.health.depth"] ?? "", 1, MAX_PIPELINING_DEPTH)) || undefined}
                        placeholder="32"
                        value={config["usenet.pipelining.health.depth"] ?? ""}
                        onChange={event => setNewConfig(prev => ({ ...prev, "usenet.pipelining.health.depth": event.target.value }))} />
                    <div className={styles["form-hint"]}>STAT requests kept in flight per connection (1–64); Library health scans use at most 32.</div>
                </div>
            </div>
        </>
    );
}

type UsageRowProps = {
    provider: ConnectionDetails;
    usage: ProviderUsage | undefined;
    onReset: () => void;
};

function UsageRow({ provider, usage, onReset }: UsageRowProps) {
    const limit = provider.ByteLimit ?? null;
    const used = usage?.bytesUsed ?? 0;
    const hasLimit = limit !== null && limit > 0;
    const pct = hasLimit ? Math.min(100, (used / (limit as number)) * 100) : 0;
    // Thresholds match the soft-warning levels the backend would alert on if
    // we wired notifications. Keeping the same numbers here means the colors
    // tell the same story as any future alert email or webhook.
    const tone = hasLimit
        ? (pct >= 100 ? "danger" : pct >= 95 ? "danger" : pct >= 80 ? "warn" : "ok")
        : "neutral";

    const showAnything = hasLimit || used > 0 || usage !== undefined;
    if (!showAnything) return null;

    return (
        <div className={`${styles["usage-row"]} ${usage?.overLimit ? styles["usage-row-danger"] : ""}`}>
            <div className={styles["usage-header"]}>
                <span className={styles["usage-label"]}>
                    {hasLimit ? "Data Cap" : "Data Used"}
                </span>
                <span className={styles[`usage-value-${tone}`]}>
                    {hasLimit
                        ? `${formatBytes(used)} / ${formatBytes(limit as number)}  ·  ${pct.toFixed(1)}%`
                        : formatBytes(used)}
                </span>
                {hasLimit && (
                    <div className={styles["usage-bar-track"]} title={`${pct.toFixed(1)}% used`}>
                        <div
                            className={`${styles["usage-bar-fill"]} ${styles[`usage-bar-${tone}`]}`}
                            style={{ width: `${pct}%` }}
                        />
                    </div>
                )}
                {usage && usage.daysRemaining !== null && usage.daysRemaining !== undefined && !usage.overLimit && (
                    <span className={styles["usage-hint"]}>
                        {formatDaysRemaining(usage.daysRemaining)}
                    </span>
                )}
                <button
                    type="button"
                    className={styles["usage-reset"]}
                    onClick={onReset}
                    title="Reset the counter to zero (e.g. after buying a new block)"
                >
                    Reset
                </button>
            </div>
            {usage?.overLimit && (
                <div className={styles["usage-warning"]}>
                    Data cap reached. This provider is paused to keep in-flight fetches from overshooting. Reset the counter or raise the cap to resume.
                </div>
            )}
        </div>
    );
}

type ProviderModalProps = {
    show: boolean;
    provider: ConnectionDetails | null;
    onClose: () => void;
    onSave: (provider: ConnectionDetails, options?: ProviderSaveOptions) => void;
    defaultPipeliningDepth: string;
    defaultHealthPipeliningDepth: string;
    playbackConnectionLimit: string;
    playbackPipeliningEnabled: boolean;
    healthPipeliningEnabled: boolean;
};

function ProviderModal({
    show, provider, onClose, onSave, defaultPipeliningDepth, defaultHealthPipeliningDepth,
    playbackConnectionLimit, playbackPipeliningEnabled, healthPipeliningEnabled,
}: ProviderModalProps) {
    const isEditing = provider !== null;
    const initialLimit = bytesToValueAndUnit(provider?.ByteLimit);
    const initialUsed = bytesToValueAndUnit(provider?.BytesUsedOffset);

    const [nickname, setNickname] = useState(provider?.Nickname || "");
    const [host, setHost] = useState(provider?.Host || "");
    const [port, setPort] = useState(provider?.Port?.toString() || "");
    const [useSsl, setUseSsl] = useState(provider?.UseSsl ?? true);
    const [user, setUser] = useState(provider?.User || "");
    const [pass, setPass] = useState(provider?.Pass || "");
    const [showPassword, setShowPassword] = useState(false);
    const [maxConnections, setMaxConnections] = useState(provider?.MaxConnections?.toString() || "");
    const [pipeliningDepth, setPipeliningDepth] = useState(provider?.PipeliningDepth?.toString() || "");
    const [healthPipeliningDepth, setHealthPipeliningDepth] = useState(provider?.HealthPipeliningDepth?.toString() || "");
    const [prepOnly, setPrepOnly] = useState(provider?.PrepOnly ?? false);
    const [type, setType] = useState<ProviderType>(provider?.Type ?? ProviderType.Pooled);
    const [limitValue, setLimitValue] = useState(initialLimit.value);
    const [limitUnit, setLimitUnit] = useState<ByteUnitLabel>(initialLimit.unit);
    const [initialUsedValue, setInitialUsedValue] = useState(initialUsed.value);
    const [initialUsedUnit, setInitialUsedUnit] = useState<ByteUnitLabel>(initialUsed.unit);
    const [isTestingConnection, setIsTestingConnection] = useState(false);
    const [connectionTested, setConnectionTested] = useState(false);
    const [testError, setTestError] = useState<string | null>(null);
    const [intensity, setIntensity] = useState<BenchmarkIntensity>("quick");
    const [isBenchmarking, setIsBenchmarking] = useState(false);
    const [benchmarkProgress, setBenchmarkProgress] = useState<BenchmarkProgress | null>(null);
    const [benchmarkResult, setBenchmarkResult] = useState<BenchmarkResult | null>(null);
    const [benchmarkError, setBenchmarkError] = useState<string | null>(null);
    const [benchmarkMode, setBenchmarkMode] = useState<BenchmarkMode>(
        (provider?.Type ?? ProviderType.Pooled) === ProviderType.HealthChecksOnly ? "health" : "speed",
    );
    const [expertOverridesOpen, setExpertOverridesOpen] = useState(
        provider?.PipeliningDepth != null || provider?.HealthPipeliningDepth != null,
    );
    const [optimizerOpen, setOptimizerOpen] = useState(false);
    const [enablePlaybackPipeliningOnSave, setEnablePlaybackPipeliningOnSave] = useState(false);
    const [enableArticleCheckPipeliningOnSave, setEnableArticleCheckPipeliningOnSave] = useState(false);
    const benchmarkAbortRef = useRef<AbortController | null>(null);
    const currentConnectionDetails = { host, port, useSsl, user, pass };
    const savedConnectionDetails = provider === null ? null : {
        host: provider.Host,
        port: provider.Port,
        useSsl: provider.UseSsl,
        user: provider.User,
        pass: provider.Pass,
    };
    const role = getProviderRole({ Type: type, PrepOnly: prepOnly });
    const canBenchmarkSpeed = type !== ProviderType.HealthChecksOnly;
    const canServePlayback = !prepOnly
        && (type === ProviderType.Pooled
            || type === ProviderType.BackupAndStats
            || type === ProviderType.BackupOnly);
    const canServeArticleChecks = type === ProviderType.Pooled
        || type === ProviderType.BackupAndStats
        || type === ProviderType.BackupOnly
        || type === ProviderType.HealthChecksOnly;
    const connectionSignature = getProviderConnectionSignature(currentConnectionDetails);
    const connectionTestRequired = requiresProviderConnectionTest(
        savedConnectionDetails,
        currentConnectionDetails,
    );
    const connectionSignatureRef = useRef(connectionSignature);
    connectionSignatureRef.current = connectionSignature;

    // Reset form when modal opens or provider changes
    useEffect(() => {
        if (show) {
            const lim = bytesToValueAndUnit(provider?.ByteLimit);
            const used = bytesToValueAndUnit(provider?.BytesUsedOffset);
            setNickname(provider?.Nickname || "");
            setHost(provider?.Host || "");
            setPort(provider?.Port?.toString() || "");
            setUseSsl(provider?.UseSsl ?? true);
            setUser(provider?.User || "");
            setPass(provider?.Pass || "");
            setShowPassword(false);
            setMaxConnections(provider?.MaxConnections?.toString() || "");
            setPipeliningDepth(provider?.PipeliningDepth?.toString() || "");
            setHealthPipeliningDepth(provider?.HealthPipeliningDepth?.toString() || "");
            setPrepOnly(provider?.PrepOnly ?? false);
            setType(provider?.Type ?? ProviderType.Pooled);
            setLimitValue(lim.value);
            setLimitUnit(lim.unit);
            setInitialUsedValue(used.value);
            setInitialUsedUnit(used.unit);
            // A saved provider with unchanged connection details may be edited
            // without opening another socket. New or changed connection details
            // still require a successful test before they can be saved.
            setConnectionTested(false);
            setTestError(null);
            setIntensity("quick");
            setIsBenchmarking(false);
            setBenchmarkProgress(null);
            setBenchmarkResult(null);
            setBenchmarkError(null);
            setBenchmarkMode(
                (provider?.Type ?? ProviderType.Pooled) === ProviderType.HealthChecksOnly ? "health" : "speed",
            );
            setExpertOverridesOpen(provider?.PipeliningDepth != null || provider?.HealthPipeliningDepth != null);
            setOptimizerOpen(false);
            setEnablePlaybackPipeliningOnSave(false);
            setEnableArticleCheckPipeliningOnSave(false);
        }
    }, [show, provider]);

    // Stop any in-flight speed test when the modal closes or unmounts so it
    // aborts on the backend and frees its connections immediately.
    useEffect(() => {
        if (!show) benchmarkAbortRef.current?.abort();
    }, [show]);
    useEffect(() => () => benchmarkAbortRef.current?.abort(), []);

    // Handle Escape key to close modal
    useEffect(() => {
        const handleEscape = (e: KeyboardEvent) => {
            if (e.key === 'Escape' && show) {
                onClose();
            }
        };

        if (show) {
            document.addEventListener('keydown', handleEscape);
            return () => document.removeEventListener('keydown', handleEscape);
        }
    }, [show, onClose]);

    const handleTestConnection = useCallback(async () => {
        const requestedSignature = connectionSignature;
        setIsTestingConnection(true);
        setTestError(null);

        try {
            const formData = new FormData();
            formData.append('host', host);
            formData.append('port', port);
            formData.append('use-ssl', useSsl.toString());
            formData.append('user', user);
            formData.append('pass', pass);

            const response = await fetch('/api/test-usenet-connection', {
                method: 'POST',
                body: formData,
            });

            if (response.ok) {
                const data = await response.json();
                if (data.connected) {
                    // Do not let a response for credentials edited while this
                    // request was running approve the new, untested values.
                    setConnectionTested(connectionSignatureRef.current === requestedSignature);
                    setTestError(null);
                } else {
                    setTestError("Connection test failed");
                }
            } else {
                setTestError("Failed to test connection");
            }
        } catch (error) {
            setTestError("Network error: " + (error instanceof Error ? error.message : "Unknown error"));
        } finally {
            setIsTestingConnection(false);
        }
    }, [host, port, useSsl, user, pass, connectionSignature]);

    const handleAutoTune = useCallback(async () => {
        const requestedSignature = connectionSignature;
        const startupOnly = benchmarkMode === "startup";
        // Abort any previous run still in flight before starting a new one.
        benchmarkAbortRef.current?.abort();
        const controller = new AbortController();
        benchmarkAbortRef.current = controller;

        setIsBenchmarking(true);
        setBenchmarkError(null);
        setBenchmarkResult(null);
        setBenchmarkProgress({ phase: "latency", status: "Starting benchmark…", percent: 0, dataUsedBytes: 0, sweep: [] });

        // Live progress over the websocket — best-effort eye-candy; the POST
        // below returns the authoritative result regardless.
        let ws: WebSocket | null = null;
        try {
            ws = new WebSocket(window.location.origin.replace(/^http/, 'ws'));
            ws.onopen = () => ws?.send(JSON.stringify(benchmarkTopic));
            ws.onmessage = receiveMessage((topic, message) => {
                if (topic !== 'bench') return;
                try {
                    const update = JSON.parse(message) as BenchmarkProgress;
                    // Ignore the terminal "done" frame (incl. any replayed from a
                    // previous run) so the bar doesn't flash to 100% then restart.
                    if (update.phase !== 'done') setBenchmarkProgress(update);
                } catch { /* ignore malformed progress */ }
            });
            ws.onerror = () => ws?.close();
        } catch { /* progress is optional */ }

        try {
            const formData = new FormData();
            const benchmarkConnections = startupOnly
                ? getPlaybackBenchmarkConnections(maxConnections, playbackConnectionLimit)
                : maxConnections || "10";
            formData.append('host', host);
            formData.append('port', port);
            formData.append('use-ssl', useSsl.toString());
            formData.append('user', user);
            formData.append('pass', pass);
            formData.append('max-connections', String(benchmarkConnections));
            formData.append('intensity', intensity);
            formData.append('mode', benchmarkMode);
            formData.append('is-metered', valueAndUnitToBytes(limitValue, limitUnit) != null ? 'true' : 'false');
            formData.append('provider-type', String(type));

            const response = await fetch('/api/benchmark-usenet-connection', {
                method: 'POST', body: formData, signal: controller.signal,
            });
            let data: { status?: boolean; error?: string; result?: BenchmarkResult } | null = null;
            try {
                data = await response.json();
            } catch { /* non-JSON error body */ }
            if (!response.ok) {
                setBenchmarkError(data?.error || "The benchmark couldn't run. Please try again.");
                return;
            }
            if (!data?.status || !data.result) {
                setBenchmarkError(data?.error || "The benchmark couldn't run.");
                return;
            }
            setBenchmarkResult(data.result);
            // A benchmark proves only the exact connection details it tested.
            setConnectionTested(connectionSignatureRef.current === requestedSignature);
        } catch (error) {
            if (error instanceof DOMException && error.name === 'AbortError') {
                // Cancelled by the user (Cancel button or closing the modal) — not an error.
                setBenchmarkProgress(null);
            } else {
                setBenchmarkError("Network error: " + (error instanceof Error ? error.message : "Unknown error"));
            }
        } finally {
            setIsBenchmarking(false);
            if (benchmarkAbortRef.current === controller) benchmarkAbortRef.current = null;
            ws?.close();
        }
    }, [host, port, useSsl, user, pass, maxConnections, playbackConnectionLimit,
        intensity, benchmarkMode, limitValue, limitUnit, type, connectionSignature]);

    const handleApplyRecommendation = useCallback(() => {
        if (!benchmarkResult) return;

        if (benchmarkMode === "speed") {
            if (benchmarkResult.recommendedConnections && benchmarkResult.recommendedConnections > 0)
                setMaxConnections(String(benchmarkResult.recommendedConnections));
            return;
        }

        if (benchmarkMode === "startup" && canServePlayback && benchmarkResult.startup?.recommendPlaybackPipelining) {
            setPipeliningDepth(String(benchmarkResult.startup.recommendedDepth));
            setExpertOverridesOpen(true);
            if (!playbackPipeliningEnabled) setEnablePlaybackPipeliningOnSave(true);
            return;
        }

        if (benchmarkMode === "health" && canServeArticleChecks && benchmarkResult.healthPipelining?.reliable) {
            setHealthPipeliningDepth(String(benchmarkResult.healthPipelining.recommendedDepth));
            setExpertOverridesOpen(true);
            if (!healthPipeliningEnabled) setEnableArticleCheckPipeliningOnSave(true);
        }
    }, [benchmarkResult, benchmarkMode, canServePlayback, canServeArticleChecks,
        playbackPipeliningEnabled, healthPipeliningEnabled]);

    const handleCancelBenchmark = useCallback(() => {
        benchmarkAbortRef.current?.abort();
    }, []);

    const handleBenchmarkModeChange = useCallback((value: BenchmarkMode) => {
        setBenchmarkMode(value);
        setBenchmarkProgress(null);
        setBenchmarkResult(null);
        setBenchmarkError(null);
    }, []);

    const handleSave = useCallback(() => {
        const byteLimit = valueAndUnitToBytes(limitValue, limitUnit);
        const initialUsedBytes = valueAndUnitToBytes(initialUsedValue, initialUsedUnit);

        // On a brand-new provider, an initial-used value also sets ResetAt to
        // now — otherwise the metrics rollup would count any pre-existing
        // history for the same hostname twice. On edit, leave ResetAt alone
        // (the dedicated Reset button is the right surface for that).
        const isNew = !isEditing;
        const offsetToPersist = isNew
            ? (initialUsedBytes ?? 0)
            : (provider?.BytesUsedOffset ?? 0);
        const resetAtToPersist = isNew && initialUsedBytes !== null
            ? Date.now()
            : (provider?.BytesUsedResetAt ?? 0);

        const trimmedNickname = nickname.trim();
        onSave({
            ...(provider ?? {}),
            Id: provider?.Id || randomUuid(),
            Type: type,
            Host: host,
            Port: parseInt(port, 10),
            UseSsl: useSsl,
            User: user,
            Pass: pass,
            MaxConnections: parseInt(maxConnections, 10),
            PipeliningDepth: pipeliningDepth.trim() === "" ? null : parseInt(pipeliningDepth, 10),
            HealthPipeliningDepth: healthPipeliningDepth.trim() === "" ? null : parseInt(healthPipeliningDepth, 10),
            PrepOnly: type === ProviderType.HealthChecksOnly ? false : prepOnly,
            PrepSpreadEnabled: type === ProviderType.Pooled
                ? (provider?.Type === ProviderType.Pooled ? provider.PrepSpreadEnabled ?? true : true)
                : false,
            Priority: provider?.Priority ?? 0,
            Nickname: trimmedNickname === "" ? undefined : trimmedNickname,
            PreviousType: type === ProviderType.Disabled ? provider?.PreviousType : undefined,
            ByteLimit: byteLimit,
            BytesUsedOffset: offsetToPersist,
            BytesUsedResetAt: resetAtToPersist,
        }, {
            enablePlaybackPipelining: enablePlaybackPipeliningOnSave && canServePlayback,
            enableArticleCheckPipelining: enableArticleCheckPipeliningOnSave && canServeArticleChecks,
        });
    }, [type, host, port, useSsl, user, pass, maxConnections, pipeliningDepth, healthPipeliningDepth,
        prepOnly, nickname, provider, isEditing, limitValue, limitUnit, initialUsedValue, initialUsedUnit,
        enablePlaybackPipeliningOnSave, enableArticleCheckPipeliningOnSave,
        canServePlayback, canServeArticleChecks, onSave]);

    useEffect(() => {
        if (!canServePlayback) setEnablePlaybackPipeliningOnSave(false);
        if (!canServeArticleChecks) setEnableArticleCheckPipeliningOnSave(false);
    }, [canServePlayback, canServeArticleChecks]);

    const handleRoleChange = useCallback((nextRole: ProviderRole) => {
        switch (nextRole) {
            case "primary":
                setType(ProviderType.Pooled);
                setPrepOnly(false);
                break;
            case "prep":
                setType(ProviderType.Pooled);
                setPrepOnly(true);
                break;
            case "backup-health":
                setType(ProviderType.BackupAndStats);
                setPrepOnly(false);
                break;
            case "backup":
                setType(ProviderType.BackupOnly);
                setPrepOnly(false);
                break;
            case "health":
                setType(ProviderType.HealthChecksOnly);
                setPrepOnly(false);
                break;
            case "disabled":
                setType(ProviderType.Disabled);
                setPrepOnly(false);
                break;
        }
    }, []);

    const handleOverlayClick = useCallback((e: React.MouseEvent) => {
        if (e.target === e.currentTarget) {
            onClose();
        }
    }, [onClose]);

    const isPipeliningDepthValid = pipeliningDepth.trim() === ""
        || (isPositiveInteger(pipeliningDepth) && Number(pipeliningDepth) <= MAX_PIPELINING_DEPTH);
    const isHealthPipeliningDepthValid = healthPipeliningDepth.trim() === ""
        || (isPositiveInteger(healthPipeliningDepth)
            && Number(healthPipeliningDepth) <= MAX_PIPELINING_DEPTH);
    const isByteLimitValid = isOptionalByteValueValid(limitValue, limitUnit);
    const isInitialUsedValid = isEditing || isOptionalByteValueValid(initialUsedValue, initialUsedUnit);

    useEffect(() => {
        if (!isPipeliningDepthValid || !isHealthPipeliningDepthValid)
            setExpertOverridesOpen(true);
    }, [isPipeliningDepthValid, isHealthPipeliningDepthValid]);

    const isConnectionFormValid = host.trim() !== ""
        && isPositiveInteger(port) && Number(port) <= 65_535
        && user.trim() !== ""
        && pass.trim() !== "";
    const isFormValid = isConnectionFormValid
        && isPositiveInteger(maxConnections) && Number(maxConnections) <= 1024
        && isPipeliningDepthValid
        && isHealthPipeliningDepthValid
        && isByteLimitValid
        && isInitialUsedValid;

    // The speed test doesn't need Max Connections (it can recommend one), just
    // a reachable provider.
    const canBenchmark = isConnectionFormValid;

    const canSave = isFormValid && (
        type == ProviderType.Disabled
        || !connectionTestRequired
        || connectionTested
    );

    if (!show) return null;

    return (
        <div className={styles["modal-overlay"]} onClick={handleOverlayClick}>
            <div className={styles["modal-container"]}>
                <div className={styles["modal-header"]}>
                    <h2 className={styles["modal-title"]}>
                        {provider ? "Edit Provider" : "Add Provider"}
                    </h2>
                    <button className={styles["modal-close"]} onClick={onClose} aria-label="Close">
                        ×
                    </button>
                </div>

                <div className={styles["modal-body"]}>
                    <div className={styles["form-grid"]}>
                        <div className={`${styles["form-group"]} ${styles["full-width"]}`}>
                            <label htmlFor="provider-nickname" className={styles["form-label"]}>
                                Nickname (optional)
                            </label>
                            <input
                                type="text"
                                id="provider-nickname"
                                className={styles["form-input"]}
                                placeholder="e.g. Main provider"
                                value={nickname}
                                onChange={(e) => setNickname(e.target.value)}
                            />
                            <div className={styles["form-hint"]}>
                                Friendly label shown in the UI in place of the hostname.
                            </div>
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-host" className={styles["form-label"]}>
                                Host
                            </label>
                            <input
                                type="text"
                                id="provider-host"
                                className={styles["form-input"]}
                                placeholder="news.provider.com"
                                value={host}
                                onChange={(e) => {
                                    setHost(e.target.value);
                                    setConnectionTested(false);
                                }}
                            />
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-port" className={styles["form-label"]}>
                                Port
                            </label>
                            <input
                                type="text"
                                id="provider-port"
                                className={`${styles["form-input"]} ${!isPositiveInteger(port) && port !== "" ? styles.error : ""}`}
                                aria-invalid={(!isPositiveInteger(port) && port !== "") || undefined}
                                placeholder="563"
                                value={port}
                                onChange={(e) => {
                                    setPort(e.target.value);
                                    setConnectionTested(false);
                                }}
                            />
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-user" className={styles["form-label"]}>
                                Username
                            </label>
                            <input
                                type="text"
                                id="provider-user"
                                className={styles["form-input"]}
                                placeholder="username"
                                value={user}
                                onChange={(e) => {
                                    setUser(e.target.value);
                                    setConnectionTested(false);
                                }}
                            />
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-pass" className={styles["form-label"]}>
                                Password
                            </label>
                            <div className={styles["password-input-wrapper"]}>
                                <input
                                    type={showPassword ? "text" : "password"}
                                    id="provider-pass"
                                    className={styles["form-input"]}
                                    placeholder="password"
                                    value={pass}
                                    onChange={(e) => {
                                        setPass(e.target.value);
                                        setConnectionTested(false);
                                    }}
                                />
                                <button
                                    type="button"
                                    className={styles["password-toggle"]}
                                    onClick={() => setShowPassword((visible) => !visible)}
                                    aria-label={showPassword ? "Hide password" : "Show password"}
                                    aria-pressed={showPassword}
                                    aria-controls="provider-pass"
                                    title={showPassword ? "Hide password" : "Show password"}
                                >
                                    <svg
                                        viewBox="0 0 24 24"
                                        width="18"
                                        height="18"
                                        fill="none"
                                        stroke="currentColor"
                                        strokeWidth="1.8"
                                        strokeLinecap="round"
                                        strokeLinejoin="round"
                                        aria-hidden="true"
                                    >
                                        <path d="M2.5 12s3.5-6 9.5-6 9.5 6 9.5 6-3.5 6-9.5 6-9.5-6-9.5-6Z" />
                                        <circle cx="12" cy="12" r="2.5" />
                                        {showPassword && <path d="m4 4 16 16" />}
                                    </svg>
                                </button>
                            </div>
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-max-connections" className={styles["form-label"]}>
                                Max Connections
                            </label>
                            <input
                                type="text"
                                id="provider-max-connections"
                                className={`${styles["form-input"]} ${(!isPositiveInteger(maxConnections) || Number(maxConnections) > 1024) && maxConnections !== "" ? styles.error : ""}`}
                                aria-invalid={((!isPositiveInteger(maxConnections) || Number(maxConnections) > 1024) && maxConnections !== "") || undefined}
                                placeholder="20"
                                value={maxConnections}
                                onChange={(e) => setMaxConnections(e.target.value)}
                            />
                        </div>

                        <div className={styles["form-group"]}>
                            <label htmlFor="provider-role" className={styles["form-label"]}>
                                Role
                            </label>
                            <select
                                id="provider-role"
                                className={styles["form-select"]}
                                value={role}
                                disabled={isBenchmarking}
                                onChange={(e) => handleRoleChange(e.target.value as ProviderRole)}
                            >
                                <option value="primary">Primary</option>
                                <option value="prep">Prep only</option>
                                <option value="backup-health">Backup + article checks</option>
                                <option value="backup">Backup</option>
                                {role === "health" && (
                                    <option value="health" disabled>Article checks only (legacy)</option>
                                )}
                                <option value="disabled">Disabled</option>
                            </select>
                            <div className={styles["form-hint"]}>{getProviderRoleHint(role)}</div>
                        </div>

                        <details
                            className={`${styles["advanced-disclosure"]} ${styles["full-width"]}`}
                            open={expertOverridesOpen}
                            onToggle={event => setExpertOverridesOpen(event.currentTarget.open)}
                        >
                            <summary>
                                <span>Expert overrides</span>
                                {(pipeliningDepth.trim() !== "" || healthPipeliningDepth.trim() !== "") && (
                                    <span className={styles["disclosure-status"]}>Configured</span>
                                )}
                            </summary>
                            <div className={styles["advanced-disclosure-content"]}>
                                <div className={styles["form-grid"]}>
                                    <div className={styles["form-group"]}>
                                        <label htmlFor="provider-pipelining-depth" className={styles["form-label"]}>
                                            Playback pipeline depth
                                        </label>
                                        <input
                                            type="text"
                                            inputMode="numeric"
                                            id="provider-pipelining-depth"
                                            className={`${styles["form-input"]} ${!isPipeliningDepthValid ? styles.error : ""}`}
                                            aria-invalid={(!isPipeliningDepthValid) || undefined}
                                            placeholder={defaultPipeliningDepth || "8"}
                                            value={pipeliningDepth}
                                            onChange={event => {
                                                setPipeliningDepth(event.target.value);
                                                setEnablePlaybackPipeliningOnSave(false);
                                            }}
                                        />
                                        <div className={styles["form-hint"]}>Blank inherits the global playback depth.</div>
                                    </div>
                                    <div className={styles["form-group"]}>
                                        <label htmlFor="provider-health-pipelining-depth" className={styles["form-label"]}>
                                            Article-check pipeline depth
                                        </label>
                                        <input
                                            type="text"
                                            inputMode="numeric"
                                            id="provider-health-pipelining-depth"
                                            className={`${styles["form-input"]} ${!isHealthPipeliningDepthValid ? styles.error : ""}`}
                                            aria-invalid={(!isHealthPipeliningDepthValid) || undefined}
                                            placeholder={defaultHealthPipeliningDepth || "32"}
                                            value={healthPipeliningDepth}
                                            onChange={event => {
                                                setHealthPipeliningDepth(event.target.value);
                                                setEnableArticleCheckPipeliningOnSave(false);
                                            }}
                                        />
                                        <div className={styles["form-hint"]}>Blank inherits the global article-check depth.</div>
                                    </div>
                                </div>
                            </div>
                        </details>

                        <div className={`${styles["form-group"]} ${styles["compact-toggle-group"]}`}>
                            <div className={styles["form-checkbox-wrapper"]}>
                                <input
                                    type="checkbox"
                                    id="provider-ssl"
                                    className={`${styles["form-checkbox"]} toggle-switch`}
                                    checked={useSsl}
                                    onChange={(e) => {
                                        setUseSsl(e.target.checked);
                                        setConnectionTested(false);
                                    }}
                                />
                                <label htmlFor="provider-ssl" className={styles["form-checkbox-label"]}>
                                    Use SSL
                                </label>
                            </div>
                        </div>

                        <div className={styles["form-group"]}>
                            <label className={styles["form-label"]}>
                                Data Cap (optional)
                            </label>
                            <div className={styles["form-paired-input"]}>
                                <input
                                    type="text"
                                    inputMode="decimal"
                                    className={`${styles["form-input"]} ${!isByteLimitValid ? styles.error : ""}`}
                                    aria-invalid={(!isByteLimitValid) || undefined}
                                    placeholder="Leave blank for no cap"
                                    value={limitValue}
                                    onChange={(e) => setLimitValue(e.target.value)}
                                />
                                <select
                                    className={styles["form-select"]}
                                    value={limitUnit}
                                    onChange={(e) => setLimitUnit(e.target.value as ByteUnitLabel)}
                                >
                                    {BYTE_UNITS.map(u => (
                                        <option key={u.label} value={u.label}>{u.label}</option>
                                    ))}
                                </select>
                            </div>
                            <div className={styles["form-hint"]}>
                                {isByteLimitValid
                                    ? "For block accounts. Pauses near 95% so in-flight requests do not exceed the cap."
                                    : "Enter a positive number within the supported range, or leave this blank."}
                            </div>
                        </div>

                        {!isEditing && (
                            <div className={`${styles["form-group"]} ${styles["full-width"]}`}>
                                <label className={styles["form-label"]}>
                                    Already Used (optional)
                                </label>
                                <div className={styles["form-paired-input"]}>
                                    <input
                                        type="text"
                                        inputMode="decimal"
                                        className={`${styles["form-input"]} ${!isInitialUsedValid ? styles.error : ""}`}
                                        aria-invalid={(!isInitialUsedValid) || undefined}
                                        placeholder="0"
                                        value={initialUsedValue}
                                        onChange={(e) => setInitialUsedValue(e.target.value)}
                                    />
                                    <select
                                        className={styles["form-select"]}
                                        value={initialUsedUnit}
                                        onChange={(e) => setInitialUsedUnit(e.target.value as ByteUnitLabel)}
                                    >
                                        {BYTE_UNITS.map(u => (
                                            <option key={u.label} value={u.label}>{u.label}</option>
                                        ))}
                                    </select>
                                </div>
                                <div className={styles["form-hint"]}>
                                    {isInitialUsedValid
                                        ? "Seed the counter when migrating a partially-used block from another client. Leave empty for a fresh block."
                                        : "Enter a positive number within the supported range, or leave this blank."}
                                </div>
                            </div>
                        )}

                    </div>

                    <details
                        className={`${styles["advanced-disclosure"]} ${styles["provider-optimizer-disclosure"]}`}
                        open={optimizerOpen}
                        onToggle={event => setOptimizerOpen(event.currentTarget.open)}
                    >
                        <summary>
                            <span>Provider optimizer</span>
                            {(enablePlaybackPipeliningOnSave || enableArticleCheckPipeliningOnSave) && (
                                <span className={styles["disclosure-status"]}>Change selected</span>
                            )}
                        </summary>
                        <div className={styles["advanced-disclosure-content"]}>
                            <BenchmarkPanel
                                canBenchmark={canBenchmark}
                                canBenchmarkSpeed={canBenchmarkSpeed}
                                canServePlayback={canServePlayback}
                                canServeArticleChecks={canServeArticleChecks}
                                isBenchmarking={isBenchmarking}
                                intensity={intensity}
                                setIntensity={setIntensity}
                                mode={benchmarkMode}
                                setMode={handleBenchmarkModeChange}
                                progress={benchmarkProgress}
                                result={benchmarkResult}
                                error={benchmarkError}
                                playbackBenchmarkConnections={getPlaybackBenchmarkConnections(maxConnections, playbackConnectionLimit)}
                                playbackPipeliningEnabled={playbackPipeliningEnabled}
                                healthPipeliningEnabled={healthPipeliningEnabled}
                                onRun={handleAutoTune}
                                onCancel={handleCancelBenchmark}
                                onApply={handleApplyRecommendation}
                            />
                        </div>
                    </details>

                    {enablePlaybackPipeliningOnSave && (
                        <div className={styles["pending-change"]}>
                            <span>
                                Saving this provider will enable playback pipelining for all playback providers.
                                {isIntegerInRange(defaultPipeliningDepth, 1, MAX_PIPELINING_DEPTH)
                                    ? ` Providers without an override use depth ${defaultPipeliningDepth}.`
                                    : " The global depth needs attention."}
                            </span>
                            <button type="button" onClick={() => setEnablePlaybackPipeliningOnSave(false)}>Undo</button>
                        </div>
                    )}
                    {enableArticleCheckPipeliningOnSave && (
                        <div className={styles["pending-change"]}>
                            <span>
                                Saving this provider will enable STAT pipelining for queue article checks and Library health scans.
                                {isIntegerInRange(defaultHealthPipeliningDepth, 1, MAX_PIPELINING_DEPTH)
                                    ? ` Providers without an override use depth ${defaultHealthPipeliningDepth}.`
                                    : " The global depth needs attention."}
                            </span>
                            <button type="button" onClick={() => setEnableArticleCheckPipeliningOnSave(false)}>Undo</button>
                        </div>
                    )}

                    {testError && (
                        <div className={`${styles.alert} ${styles["alert-danger"]}`} style={{ marginTop: '16px' }}>
                            {testError}
                        </div>
                    )}

                    {connectionTested && (
                        <div className={`${styles.alert} ${styles["alert-success"]}`} style={{ marginTop: '16px' }}>
                            Connection test successful!
                        </div>
                    )}
                </div>

                <div className={styles["modal-footer"]}>
                    <div className={styles["modal-footer-left"]}>
                        <Button variant="secondary" onClick={onClose}>Cancel</Button>
                        <span className={styles["modal-staged-hint"]}>
                            Apply updates the page. Save settings to keep it.
                        </span>
                    </div>
                    <div className={styles["modal-footer-right"]}>
                        <Button
                            variant="secondary"
                            onClick={handleTestConnection}
                            disabled={!isConnectionFormValid || isTestingConnection}
                        >
                            {isTestingConnection ? "Testing..." : "Test Connection"}
                        </Button>
                        <Button variant="primary" onClick={handleSave} disabled={!canSave}>
                            Apply
                        </Button>
                    </div>
                </div>
            </div>
        </div>
    );
}

type BenchmarkPanelProps = {
    canBenchmark: boolean;
    canBenchmarkSpeed: boolean;
    canServePlayback: boolean;
    canServeArticleChecks: boolean;
    isBenchmarking: boolean;
    intensity: BenchmarkIntensity;
    setIntensity: (value: BenchmarkIntensity) => void;
    mode: BenchmarkMode;
    setMode: (value: BenchmarkMode) => void;
    progress: BenchmarkProgress | null;
    result: BenchmarkResult | null;
    error: string | null;
    playbackBenchmarkConnections: number;
    playbackPipeliningEnabled: boolean;
    healthPipeliningEnabled: boolean;
    onRun: () => void;
    onCancel: () => void;
    onApply: () => void;
};

function BenchmarkPanel(props: BenchmarkPanelProps) {
    const {
        canBenchmark, canBenchmarkSpeed, canServePlayback, canServeArticleChecks, isBenchmarking, intensity, setIntensity,
        mode, setMode, progress, result, error, playbackBenchmarkConnections,
        playbackPipeliningEnabled, healthPipeliningEnabled,
        onRun, onCancel, onApply,
    } = props;
    const startupOnly = mode === "startup";
    const healthOnly = mode === "health";

    useEffect(() => {
        if (mode === "speed" && !canBenchmarkSpeed) {
            if (canServeArticleChecks) setMode("health");
            return;
        }
        if ((mode === "startup" && !canServePlayback)
            || (mode === "health" && !canServeArticleChecks))
            setMode(canBenchmarkSpeed ? "speed" : "health");
    }, [mode, canBenchmarkSpeed, canServePlayback, canServeArticleChecks, setMode]);

    const recommended = result?.recommendedConnections ?? null;
    const livePoints = isBenchmarking ? (progress?.sweep ?? []) : (result?.sweep ?? []);
    const bestSpeed = result?.throughputTested && result.sweep.length > 0
        ? Math.max(...result.sweep.map(p => p.mbPerSec))
        : null;
    const startup = result?.startup ?? null;
    const health = result?.healthPipelining ?? null;
    const startupRecommended = startup ? getStartupPoint(startup, startup.recommendedDepth) : null;
    const startupFirstGain = startup && startupRecommended ? percentImprovement(startup.nonPipelinedFirstMs, startupRecommended.firstMs) : null;
    const startupReadyGain = startup && startupRecommended ? percentImprovement(startup.nonPipelinedReadyMs, startupRecommended.readyMs) : null;
    const canUseSelectedTest = (mode === "speed" && canBenchmarkSpeed)
        || (mode === "startup" && canServePlayback)
        || (mode === "health" && canServeArticleChecks);
    const canApply = !!result && (
        (mode === "speed" && canBenchmarkSpeed && result.throughputTested && recommended != null)
        || (mode === "startup" && canServePlayback && startup?.recommendPlaybackPipelining === true)
        || (mode === "health" && canServeArticleChecks && health?.reliable === true)
    );
    const testOptions: Array<{ value: BenchmarkMode; label: string; description: string; disabled?: boolean }> = [
        { value: "speed", label: "Connections", description: "Find the fastest stable connection count.", disabled: !canBenchmarkSpeed },
        { value: "startup", label: "Playback pipeline", description: "Compare normal startup vs pipelined.", disabled: !canServePlayback },
        { value: "health", label: "Article checks", description: "Find the fastest reliable STAT depth.", disabled: !canServeArticleChecks },
    ];
    const applyLabel = result?.healthOnly
        ? healthPipeliningEnabled
            ? `Use depth ${health?.recommendedDepth ?? ""}`
            : `Use depth ${health?.recommendedDepth ?? ""} and enable STAT pipelining`
        : result?.startupOnly
            ? playbackPipeliningEnabled
                ? `Use depth ${startup?.recommendedDepth ?? ""}`
                : `Use depth ${startup?.recommendedDepth ?? ""} and enable playback pipelining`
            : "Use recommended connection count";

    return (
        <div className={styles["bench-panel"]}>
            <div className={styles["benchmark-test-grid"]} role="group" aria-label="Benchmark test">
                {testOptions.map(option => (
                    <button
                        key={option.value}
                        type="button"
                        className={`${styles["benchmark-test-option"]} ${mode === option.value ? styles["benchmark-test-option-selected"] : ""}`}
                        aria-pressed={mode === option.value}
                        onClick={() => setMode(option.value)}
                        disabled={isBenchmarking || option.disabled}
                    >
                        <span className={styles["benchmark-test-name"]}>{option.label}</span>
                        <span className={styles["benchmark-test-description"]}>{option.description}</span>
                    </button>
                ))}
            </div>

            <div className={styles["bench-toolbar"]}>
                <div className={styles["bench-toolbar-left"]}>
                    <div className={styles["benchmark-duration"]} role="group" aria-label="Test length">
                        <button type="button" aria-pressed={intensity === "quick"}
                            className={intensity === "quick" ? styles["benchmark-duration-selected"] : ""}
                            onClick={() => setIntensity("quick")} disabled={isBenchmarking}>Fast</button>
                        <button type="button" aria-pressed={intensity === "thorough"}
                            className={intensity === "thorough" ? styles["benchmark-duration-selected"] : ""}
                            onClick={() => setIntensity("thorough")} disabled={isBenchmarking}>Thorough</button>
                    </div>
                    <span className={styles["benchmark-test-hint"]}>
                        {startupOnly
                            ? `Up to ${playbackBenchmarkConnections} normal conns vs one pipelined lane.`
                            : healthOnly
                                ? "Mixed present/missing STAT batches (depths 1–64). No body data."
                                : (intensity === "quick"
                                    ? "Fast sweep across connection counts (capped on metered accounts)."
                                    : "Longer sweep per level for steadier numbers on fast lines.")}
                    </span>
                </div>
                <div className={styles["bench-controls"]}>
                    {isBenchmarking && <Button variant="secondary" onClick={onCancel}>Cancel</Button>}
                    <Button variant="primary" onClick={onRun} disabled={!canBenchmark || !canUseSelectedTest || isBenchmarking}>
                        {isBenchmarking ? "Testing…" : "Run test"}
                    </Button>
                </div>
            </div>

            {error && (
                <div className={`${styles.alert} ${styles["alert-danger"]}`} style={{ marginTop: 12 }}>{error}</div>
            )}

            {isBenchmarking && progress && (
                <div className={styles["bench-progress"]}>
                    <div className={styles["bench-progress-head"]}>
                        <span>{progress.status}</span>
                        <span>{healthOnly ? "STAT only" : `${formatBytes(progress.dataUsedBytes)} used`}</span>
                    </div>
                    <div className={styles["usage-bar-track"]}>
                        <div
                            className={`${styles["usage-bar-fill"]} ${styles["bench-progress-fill"]}`}
                            style={{ width: `${Math.max(2, Math.min(100, progress.percent))}%` }}
                        />
                    </div>
                </div>
            )}

            {livePoints.length > 0 && !(isBenchmarking ? (startupOnly || healthOnly) : (result?.startupOnly || result?.healthOnly)) && (
                <SweepChart points={livePoints} recommended={recommended} />
            )}

            {result && !isBenchmarking && (
                <>
                    {result.healthOnly ? (
                        health ? (
                            <>
                                <HealthStatTable health={health} />
                                <div className={styles["bench-stats"]}>
                                    <div className={styles["bench-stat"]}>
                                        <span className={styles["bench-stat-label"]}>Recommendation</span>
                                        <span className={`${styles["bench-stat-value"]} ${styles["bench-stat-strong"]}`}>
                                            {health.reliable ? `Depth ${health.recommendedDepth}` : "Unavailable"}
                                        </span>
                                        <span className={styles["bench-stat-sub"]}>
                                            {health.reliable ? "all reliability checks passed" : "no reliable tested depth"}
                                        </span>
                                    </div>
                                    <div className={styles["bench-stat"]}>
                                        <span className={styles["bench-stat-label"]}>Test shape</span>
                                        <span className={styles["bench-stat-value"]}>
                                            {health.articlesPerRound} × {health.rounds}
                                        </span>
                                        <span className={styles["bench-stat-sub"]}>
                                            STATs per depth · {health.knownMissingArticles} known missing
                                        </span>
                                    </div>
                                    {result.latency && (
                                        <div className={styles["bench-stat"]}>
                                            <span className={styles["bench-stat-label"]}>Latency</span>
                                            <span className={styles["bench-stat-value"]}>{result.latency.avgMs} ms</span>
                                            <span className={styles["bench-stat-sub"]}>{result.latency.minMs} ms min</span>
                                        </div>
                                    )}
                                </div>
                                <div className={styles["bench-pipe"]}>
                                    {health.reliable
                                        ? <>Use provider article-check depth <strong>{health.recommendedDepth}</strong>. Every repeated batch completed and matched the reference results.{healthPipeliningEnabled ? "" : " Applying this recommendation will enable STAT pipelining for queue article checks and Library health scans."}</>
                                        : <>Article-check STAT pipelining was not reliable on this provider. Leave its override blank.</>}
                                </div>
                            </>
                        ) : (
                            <div className={styles["bench-note"]}>Couldn’t measure article-check STAT pipelining. Try again when idle.</div>
                        )
                    ) : result.startupOnly ? (
                        startup ? (
                            <>
                                <div className={styles["bench-stats"]}>
	                                    <div className={styles["bench-stat"]}>
	                                        <span className={styles["bench-stat-label"]}>Normal buffer</span>
	                                        <span className={`${styles["bench-stat-value"]} ${styles["bench-stat-strong"]}`}>
	                                            {startup.nonPipelinedReadyMs} ms
	                                        </span>
	                                        <span className={styles["bench-stat-sub"]}>
	                                            {startup.nonPipelinedFirstMs} ms first segment
	                                        </span>
	                                    </div>
	                                    <div className={styles["bench-stat"]}>
	                                        <span className={styles["bench-stat-label"]}>Playback pipelining</span>
	                                        <span className={`${styles["bench-stat-value"]} ${styles["bench-stat-strong"]}`}>
	                                            {startup.recommendPlaybackPipelining ? `Depth ${startup.recommendedDepth}` : "Off"}
	                                        </span>
	                                        <span className={styles["bench-stat-sub"]}>
	                                            {startup.recommendPlaybackPipelining && startupReadyGain != null
	                                                ? `${startupReadyGain}% faster buffer`
	                                                : "no safe startup gain"}
	                                        </span>
	                                    </div>
	                                    {startupRecommended && (
	                                        <div className={styles["bench-stat"]}>
	                                            <span className={styles["bench-stat-label"]}>Best tested depth</span>
	                                            <span className={styles["bench-stat-value"]}>
	                                                D{startupRecommended.depth} · {startupRecommended.readyMs} ms
	                                            </span>
	                                            <span className={styles["bench-stat-sub"]}>
	                                                {startupFirstGain != null
	                                                    ? `${startupRecommended.firstMs} ms first · ${formatStartupGain(startup.nonPipelinedFirstMs, startupRecommended.firstMs)}`
	                                                    : `${startupRecommended.firstMs} ms first`}
	                                            </span>
	                                        </div>
	                                    )}
                                </div>
	                                <StartupChart startup={startup} />
	                                <div className={styles["bench-chart-foot"]}>
	                                    <span className={styles["form-hint"]} style={{ margin: 0 }}>
	                                        {startup.segments} articles · {startup.nonPipelinedConnections} normal conns
	                                    </span>
	                                    <span className={styles["form-hint"]} style={{ margin: 0 }}>
	                                        {formatBytes(result.dataUsedBytes)} used
	                                    </span>
	                                </div>
	                                <div className={styles["bench-pipe"]}>
	                                    {startup.recommendPlaybackPipelining
	                                        ? <>Use provider playback depth <strong>{startup.recommendedDepth}</strong>.{playbackPipeliningEnabled ? "" : " Applying this recommendation will enable playback pipelining for all playback providers."}</>
	                                        : <>Playback pipelining did not improve startup enough without delaying the first segment. No setting will be changed.</>}
	                                </div>
	                            </>
                        ) : (
                            <div className={styles["bench-note"]}>
                                Couldn’t measure playback startup{result.latency ? ` (latency ${result.latency.avgMs} ms)` : ""}. Try again when idle.
                            </div>
                        )
                    ) : result.throughputTested && recommended ? (
                        <div className={styles["bench-stats"]}>
                            <div className={styles["bench-stat"]}>
                                <span className={styles["bench-stat-label"]}>Recommended</span>
                                <span className={`${styles["bench-stat-value"]} ${styles["bench-stat-strong"]}`}>{recommended}</span>
                                <span className={styles["bench-stat-sub"]}>
                                    connection{recommended === 1 ? "" : "s"}{bestSpeed != null ? ` · ≈ ${bestSpeed.toFixed(1)} MB/s` : ""}
                                </span>
                            </div>
                            {result.latency && (
                                <div className={styles["bench-stat"]}>
                                    <span className={styles["bench-stat-label"]}>Latency</span>
                                    <span className={styles["bench-stat-value"]}>{result.latency.avgMs} ms</span>
                                    <span className={styles["bench-stat-sub"]}>{result.latency.minMs} ms min</span>
                                </div>
                            )}
                            {result.providerConnectionCap != null && (
                                <div className={styles["bench-stat"]}>
                                    <span className={styles["bench-stat-label"]}>Provider cap</span>
                                    <span className={styles["bench-stat-value"]}>{result.providerConnectionCap}</span>
                                    <span className={styles["bench-stat-sub"]}>max at once</span>
                                </div>
                            )}
                            <div className={styles["bench-stat"]}>
                                <span className={styles["bench-stat-label"]}>Data used</span>
                                <span className={styles["bench-stat-value"]}>{formatBytes(result.dataUsedBytes)}</span>
                            </div>
                        </div>
                    ) : (
                        <div className={styles["bench-note"]}>
                            Latency measured{result.latency ? ` — ${result.latency.avgMs} ms avg` : ""}. Download something first to get a connection recommendation.
                        </div>
                    )}

                    {result.warnings.length > 0 && (
                        <ul className={styles["bench-warnings"]}>
                            {result.warnings.map((w, i) => <li key={i}>{w}</li>)}
                        </ul>
                    )}

                    {canApply && (
                        <div className={styles["bench-actions"]}>
                            <Button variant="primary" onClick={onApply}>{applyLabel}</Button>
                        </div>
                    )}
                </>
            )}
        </div>
    );
}

function HealthStatTable({ health }: { health: BenchmarkHealthPipelining }) {
    return (
        <div className={styles["bench-startup-table"]}>
            <div className={`${styles["bench-startup-row"]} ${styles["bench-startup-head"]}`}>
                <span>Depth</span>
                <span>STAT rate</span>
                <span>Average batch</span>
                <span>Reliability</span>
            </div>
            {health.tested.map(point => {
                const recommended = health.reliable && point.reliable && point.depth === health.recommendedDepth;
                const failure = point.failure
                    ?? (point.reliable ? `${point.completedRounds}/${point.requiredRounds} rounds` : "failed");
                return (
                    <div
                        className={`${styles["bench-startup-row"]} ${recommended ? styles["bench-startup-row-rec"] : ""}`}
                        key={point.depth}
                        title={point.failure ?? undefined}
                    >
                        <span>D{point.depth}</span>
                        <span>{point.statsPerSecond.toFixed(0)} /s</span>
                        <span>{point.averageMs.toFixed(0)} ms</span>
                        <span>{recommended ? "recommended" : point.reliable ? "reliable" : failure}</span>
                    </div>
                );
            })}
        </div>
    );
}

function StartupChart({ startup }: { startup: BenchmarkStartup }) {
    const rows = [
        {
            label: "Normal",
            firstMs: startup.nonPipelinedFirstMs,
            readyMs: startup.nonPipelinedReadyMs,
            note: `${startup.nonPipelinedConnections} connection${startup.nonPipelinedConnections === 1 ? "" : "s"}`,
            recommended: !startup.recommendPlaybackPipelining,
        },
        ...startup.pipelined.map(p => ({
            label: `D${p.depth}`,
            firstMs: p.firstMs,
            readyMs: p.readyMs,
            note: p.readyMs <= 0
                ? "failed"
                : p.depth === startup.recommendedDepth && startup.recommendPlaybackPipelining ? "recommended" : "",
            recommended: p.readyMs > 0 && p.depth === startup.recommendedDepth && startup.recommendPlaybackPipelining,
        })),
    ];
    return (
        <div className={styles["bench-startup-table"]}>
            <div className={`${styles["bench-startup-row"]} ${styles["bench-startup-head"]}`}>
                <span>Mode</span>
                <span>First segment</span>
                <span>Startup buffer</span>
                <span>Result</span>
            </div>
            {rows.map(row => (
                <div
                    className={`${styles["bench-startup-row"]} ${row.recommended ? styles["bench-startup-row-rec"] : ""}`}
                    key={row.label}
                >
                    <span>{row.label}</span>
                    <span>{row.firstMs > 0 ? `${row.firstMs.toFixed(0)} ms` : "—"}</span>
                    <span>{row.readyMs > 0 ? `${row.readyMs.toFixed(0)} ms` : "—"}</span>
                    <span>{row.note || formatStartupGain(startup.nonPipelinedReadyMs, row.readyMs)}</span>
                </div>
            ))}
        </div>
    );
}

function getStartupPoint(startup: BenchmarkStartup, depth: number) {
    return startup.pipelined.find(p => p.depth === depth) ?? null;
}

function percentImprovement(baseline: number, measured: number) {
    if (baseline <= 0 || measured <= 0) return null;
    return Math.round((1 - measured / baseline) * 100);
}

function formatStartupGain(baseline: number, measured: number) {
    const gain = percentImprovement(baseline, measured);
    if (gain == null) return "";
    if (gain > 0) return `${gain}% faster`;
    if (gain < 0) return `${Math.abs(gain)}% slower`;
    return "same";
}

function SweepChart({ points, recommended }: { points: BenchmarkSweepPoint[]; recommended: number | null }) {
    const max = Math.max(...points.map(p => p.mbPerSec), 0.0001);
    return (
        <div className={styles["bench-chart"]}>
            <div className={styles["bench-chart-bars"]}>
                {points.map((p, i) => {
                    const isRec = recommended != null && p.connections === recommended;
                    const height = Math.max(4, Math.round((p.mbPerSec / max) * 104));
                    return (
                        <div key={i} className={`${styles["bench-chart-col"]} ${isRec ? styles["bench-chart-col-rec"] : ""}`}>
                            <span className={styles["bench-chart-val"]}>
                                {p.mbPerSec >= 10 ? p.mbPerSec.toFixed(0) : p.mbPerSec.toFixed(1)}
                            </span>
                            <div
                                className={styles["bench-chart-bar"]}
                                style={{ height: `${height}px` }}
                                title={`${p.connections} connections → ${p.mbPerSec.toFixed(1)} MB/s`}
                            />
                            <span className={styles["bench-chart-label"]}>{p.connections}</span>
                        </div>
                    );
                })}
            </div>
            <div className={styles["bench-chart-foot"]}>
                <span className={styles["form-hint"]} style={{ margin: 0 }}>MB/s by connection count</span>
                {recommended != null && <span className={styles["form-hint"]} style={{ margin: 0 }}>recommended: {recommended}</span>}
            </div>
        </div>
    );
}

type BenchmarkAllModalProps = {
    show: boolean;
    providers: ConnectionDetails[];
    onClose: () => void;
    onApply: (resolved: ResolvedBenchmarkAllApply) => void;
    onRunningChange?: (running: boolean) => void;
    playbackConnectionLimit: string;
    playbackPipeliningEnabled: boolean;
    healthPipeliningEnabled: boolean;
};

type ActiveBatchStep = {
    stepIndex: number;
    totalSteps: number;
    providerId: string;
    providerLabel: string;
    mode: BenchmarkMode;
};

type BenchmarkAllStatusSnapshot = {
    runId: string;
    state: "idle" | "running" | "completed" | "cancelled" | "failed";
    intensity: BenchmarkIntensity;
    includeMeteredBodyTests: boolean;
    startedAtUtc?: string | null;
    finishedAtUtc?: string | null;
    totalSteps: number;
    completedSteps: number;
    activeStep?: ActiveBatchStep | null;
    stepProgress?: BenchmarkProgress | null;
    outcomes: Record<string, ProviderBenchmarkOutcome>;
    error?: string | null;
};

const BENCHMARK_ALL_POLL_INTERVAL_MS = 1_500;

function BenchmarkAllModal({
    show,
    providers,
    onClose,
    onApply,
    onRunningChange,
    playbackConnectionLimit,
    playbackPipeliningEnabled,
    healthPipeliningEnabled,
}: BenchmarkAllModalProps) {
    const [intensity, setIntensity] = useState<BenchmarkIntensity>("quick");
    const [includeMeteredBodyTests, setIncludeMeteredBodyTests] = useState(false);
    const [runId, setRunId] = useState("");
    const [batchState, setBatchState] = useState<BenchmarkAllStatusSnapshot["state"]>("idle");
    const [isStarting, setIsStarting] = useState(false);
    const [isCancelling, setIsCancelling] = useState(false);
    const [batchError, setBatchError] = useState<string | null>(null);
    const [activeStep, setActiveStep] = useState<ActiveBatchStep | null>(null);
    const [stepProgress, setStepProgress] = useState<BenchmarkProgress | null>(null);
    const [outcomes, setOutcomes] = useState<Record<string, ProviderBenchmarkOutcome>>({});
    const [selectedProviderIds, setSelectedProviderIds] = useState<Set<string>>(() => new Set());
    const initializedRunIdRef = useRef<string>("");

    const isRunning = batchState === "running" || isStarting;
    const hasRun = batchState !== "idle";
    const wasCancelled = batchState === "cancelled";

    const allPlans = useMemo(
        () => buildBenchmarkAllPlan(providers, { includeMeteredBodyTests }),
        [providers, includeMeteredBodyTests],
    );
    const visiblePlans = useMemo(
        () => allPlans.filter(plan => plan.skippedReason !== "Disabled"),
        [allPlans],
    );
    const disabledCount = allPlans.length - visiblePlans.length;
    const steps = useMemo(() => flattenBenchmarkAllSteps(visiblePlans), [visiblePlans]);
    const hasMeteredProviders = useMemo(
        () => visiblePlans.some(plan => plan.isMetered),
        [visiblePlans],
    );

    const resolved = useMemo(
        () => resolveBenchmarkAllApply(providers, outcomes, selectedProviderIds, {
            playbackPipeliningEnabled,
            healthPipeliningEnabled,
        }),
        [providers, outcomes, selectedProviderIds, playbackPipeliningEnabled, healthPipeliningEnabled],
    );

    const potentialChanges = useMemo(
        () => resolveBenchmarkAllApply(
            providers,
            outcomes,
            new Set(visiblePlans.map(p => p.providerId)),
            { playbackPipeliningEnabled, healthPipeliningEnabled },
        ),
        [providers, outcomes, visiblePlans, playbackPipeliningEnabled, healthPipeliningEnabled],
    );

    const applySnapshot = useCallback((snapshot: BenchmarkAllStatusSnapshot) => {
        const snapshotOutcomes = snapshot.outcomes ?? {};
        const hasMatchingOutcomes = Object.keys(snapshotOutcomes).some(id =>
            providers.some(p => p.Id === id),
        );

        if (snapshot.state === "idle" || (snapshot.state !== "running" && !hasMatchingOutcomes && !snapshot.error)) {
            setRunId("");
            setBatchState("idle");
            setActiveStep(null);
            setStepProgress(null);
            setOutcomes({});
            setIsCancelling(false);
            onRunningChange?.(false);
            return;
        }

        const isNewRun = snapshot.runId !== "" && initializedRunIdRef.current !== snapshot.runId;
        if (isNewRun) {
            initializedRunIdRef.current = snapshot.runId;
            setIntensity(snapshot.intensity === "thorough" ? "thorough" : "quick");
            setIncludeMeteredBodyTests(snapshot.includeMeteredBodyTests === true);
            setSelectedProviderIds(new Set(
                providers
                    .filter(p => p.Type !== ProviderType.Disabled)
                    .map(p => p.Id),
            ));
        }

        setRunId(snapshot.runId);
        setBatchState(snapshot.state);
        setActiveStep(snapshot.activeStep ?? null);
        setStepProgress(snapshot.stepProgress ?? null);
        setOutcomes(snapshotOutcomes);
        if (snapshot.error) setBatchError(snapshot.error);
        if (snapshot.state !== "running") setIsCancelling(false);
        onRunningChange?.(snapshot.state === "running");
    }, [providers, onRunningChange]);

    const fetchStatus = useCallback(async () => {
        try {
            const response = await fetch("/api/benchmark-all");
            if (!response.ok) return;
            const data = await response.json();
            if (data?.status && data.snapshot) {
                applySnapshot(data.snapshot as BenchmarkAllStatusSnapshot);
            }
        } catch {
            // Transient mobile/VPN blip — next poll tick recovers automatically.
        }
    }, [applySnapshot]);

    // Sync with the backend whenever the modal opens.
    useEffect(() => {
        if (!show) return;
        setBatchError(null);
        fetchStatus();
    }, [show, fetchStatus]);

    // Poll while running on the server + refresh immediately when returning to the tab/waking phone.
    useEffect(() => {
        if (!show || batchState !== "running") return;

        const pollId = setInterval(fetchStatus, BENCHMARK_ALL_POLL_INTERVAL_MS);
        const onResume = () => {
            if (document.visibilityState === "visible") fetchStatus();
        };
        document.addEventListener("visibilitychange", onResume);
        window.addEventListener("focus", fetchStatus);

        let ws: WebSocket | null = null;
        try {
            ws = new WebSocket(window.location.origin.replace(/^http/, "ws"));
            ws.onopen = () => ws?.send(JSON.stringify(benchmarkTopic));
            ws.onmessage = receiveMessage((topic, message) => {
                if (topic !== "bench") return;
                try {
                    const update = JSON.parse(message) as BenchmarkProgress;
                    if (update.phase !== "done") setStepProgress(update);
                } catch { /* ignore malformed progress */ }
            });
            ws.onerror = () => ws?.close();
        } catch { /* polling still keeps UI current */ }

        return () => {
            clearInterval(pollId);
            document.removeEventListener("visibilitychange", onResume);
            window.removeEventListener("focus", fetchStatus);
            ws?.close();
        };
    }, [show, batchState, fetchStatus]);

    useEffect(() => {
        if (!show) return;
        const handleEscape = (e: KeyboardEvent) => {
            if (e.key === "Escape") onClose();
        };
        document.addEventListener("keydown", handleEscape);
        return () => document.removeEventListener("keydown", handleEscape);
    }, [show, onClose]);

    const handleRunAll = useCallback(async () => {
        if (steps.length === 0) return;
        setIsStarting(true);
        setIsCancelling(false);
        setBatchError(null);
        try {
            const payload = {
                action: "start",
                intensity,
                includeMeteredBodyTests,
                playbackConnectionLimit: isPositiveInteger(playbackConnectionLimit)
                    ? Number(playbackConnectionLimit)
                    : 15,
                providers: providers.map((provider, index) => ({
                    id: provider.Id,
                    label: getProviderDisplayLabel(provider, index),
                    type: provider.Type,
                    host: provider.Host,
                    port: provider.Port,
                    useSsl: provider.UseSsl,
                    user: provider.User,
                    pass: provider.Pass,
                    maxConnections: provider.MaxConnections || 10,
                    prepOnly: provider.PrepOnly ?? false,
                    isMetered: isProviderMetered(provider),
                })),
            };
            const response = await fetch("/api/benchmark-all", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify(payload),
            });
            let data: { status?: boolean; error?: string; snapshot?: BenchmarkAllStatusSnapshot } | null = null;
            try {
                data = await response.json();
            } catch { /* non-JSON error body */ }

            if (!response.ok || !data?.status || !data.snapshot) {
                setBatchError(data?.error || "Couldn't start the provider benchmark.");
                if (data?.snapshot) applySnapshot(data.snapshot);
                return;
            }
            initializedRunIdRef.current = "";
            applySnapshot(data.snapshot);
        } catch (error) {
            setBatchError("Network error: " + (error instanceof Error ? error.message : "Unknown error"));
        } finally {
            setIsStarting(false);
        }
    }, [steps.length, intensity, includeMeteredBodyTests, playbackConnectionLimit, providers, applySnapshot]);

    const handleCancel = useCallback(async () => {
        setIsCancelling(true);
        try {
            const response = await fetch("/api/benchmark-all", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ action: "cancel", runId: runId || undefined }),
            });
            const data = await response.json().catch(() => null);
            if (data?.snapshot) applySnapshot(data.snapshot as BenchmarkAllStatusSnapshot);
            setTimeout(fetchStatus, 300);
        } catch {
            setIsCancelling(false);
        }
    }, [runId, applySnapshot, fetchStatus]);

    const toggleProviderSelection = useCallback((providerId: string) => {
        setSelectedProviderIds(prev => {
            const next = new Set(prev);
            if (next.has(providerId)) next.delete(providerId);
            else next.add(providerId);
            return next;
        });
    }, []);

    const handleOverlayClick = useCallback((e: React.MouseEvent) => {
        if (e.target === e.currentTarget) onClose();
    }, [onClose]);

    const aggregatedNotes = useMemo(() => {
        const notes: string[] = [];
        for (const plan of visiblePlans) {
            const outcome = outcomes[plan.providerId];
            if (!outcome) continue;
            const seen = new Set<string>();
            const addNote = (text: string) => {
                if (!seen.has(text)) {
                    seen.add(text);
                    notes.push(`${plan.providerLabel}: ${text}`);
                }
            };
            if (outcome.speed?.error) addNote(`Connections failed — ${outcome.speed.error}`);
            outcome.speed?.warnings.forEach(addNote);
            if (outcome.startup?.error) addNote(`Playback pipeline failed — ${outcome.startup.error}`);
            outcome.startup?.warnings.forEach(addNote);
            if (outcome.health?.error) addNote(`Article checks failed — ${outcome.health.error}`);
            outcome.health?.warnings.forEach(addNote);
        }
        return notes;
    }, [visiblePlans, outcomes]);

    const totalDataUsedBytes = useMemo(
        () => Object.values(outcomes).reduce(
            (sum, o) => sum + (o.speed?.dataUsedBytes ?? 0) + (o.startup?.dataUsedBytes ?? 0),
            0,
        ),
        [outcomes],
    );

    const canApply = !isRunning && (
        resolved.changedProviderCount > 0
        || resolved.enablePlaybackPipelining
        || resolved.enableHealthPipelining
    );

    const overallPercent = activeStep
        ? Math.min(
            100,
            Math.round(((activeStep.stepIndex + (stepProgress?.percent ?? 0) / 100) / Math.max(1, activeStep.totalSteps)) * 100),
        )
        : (hasRun && !isRunning ? 100 : 0);

    if (!show) return null;

    return (
        <div className={styles["modal-overlay"]} onClick={handleOverlayClick}>
            <div className={`${styles["modal-container"]} ${styles["bench-all-modal"]}`}>
                <div className={styles["modal-header"]}>
                    <h2 className={styles["modal-title"]}>Benchmark all providers</h2>
                    <button className={styles["modal-close"]} onClick={onClose} aria-label="Close">
                        ×
                    </button>
                </div>

                <div className={styles["modal-body"]}>
                    <div className={styles["form-hint"]} style={{ marginTop: 0 }}>
                        Runs on the server sequentially for each enabled provider — safe to close this dialog or lock your phone while it runs.
                        {disabledCount > 0 ? ` ${disabledCount} disabled provider${disabledCount === 1 ? "" : "s"} skipped.` : ""}
                    </div>

                    {batchError && (
                        <div className={`${styles.alert} ${styles["alert-danger"]}`} style={{ marginTop: 12 }}>
                            {batchError}
                        </div>
                    )}

                    <div className={styles["benchmark-run-row"]}>
                        <div>
                            <div className={styles["benchmark-field-label"]}>Test length</div>
                            <div className={styles["benchmark-duration"]} role="group" aria-label="Test length">
                                <button
                                    type="button"
                                    aria-pressed={intensity === "quick"}
                                    className={intensity === "quick" ? styles["benchmark-duration-selected"] : ""}
                                    onClick={() => setIntensity("quick")}
                                    disabled={isRunning}
                                >
                                    Fast
                                </button>
                                <button
                                    type="button"
                                    aria-pressed={intensity === "thorough"}
                                    className={intensity === "thorough" ? styles["benchmark-duration-selected"] : ""}
                                    onClick={() => setIntensity("thorough")}
                                    disabled={isRunning}
                                >
                                    Thorough
                                </button>
                            </div>
                        </div>
                        <div className={styles["bench-controls"]}>
                            <Button
                                variant="primary"
                                onClick={handleRunAll}
                                disabled={isRunning || steps.length === 0}
                            >
                                {isRunning ? "Running…" : hasRun ? "Run again" : "Start benchmark"}
                            </Button>
                            {isRunning && (
                                <Button variant="secondary" onClick={handleCancel} disabled={isCancelling}>
                                    {isCancelling ? "Cancelling…" : "Cancel"}
                                </Button>
                            )}
                        </div>
                    </div>

                    {hasMeteredProviders && (
                        <label className={styles["bench-all-option-check"]}>
                            <input
                                type="checkbox"
                                checked={includeMeteredBodyTests}
                                onChange={e => setIncludeMeteredBodyTests(e.target.checked)}
                                disabled={isRunning}
                            />
                            <span>
                                Include metered/block accounts in download tests (Connections and Playback pipeline).
                                Article checks (STAT only) always run on eligible accounts.
                            </span>
                        </label>
                    )}

                    {isRunning && activeStep && (
                        <div className={styles["bench-progress"]}>
                            <div className={styles["bench-progress-head"]}>
                                <span>
                                    Step {activeStep.stepIndex + 1} of {activeStep.totalSteps} · {activeStep.providerLabel} — {formatBenchmarkModeLabel(activeStep.mode)}
                                    {stepProgress?.status ? ` (${stepProgress.status})` : ""}
                                </span>
                                <span>
                                    {formatBytes(totalDataUsedBytes + (stepProgress?.dataUsedBytes ?? 0))} used
                                </span>
                            </div>
                            <div className={styles["usage-bar-track"]}>
                                <div
                                    className={`${styles["usage-bar-fill"]} ${styles["bench-progress-fill"]}`}
                                    style={{ width: `${Math.max(2, overallPercent)}%` }}
                                />
                            </div>
                        </div>
                    )}

                    <div className={styles["bench-all-list"]}>
                        <div className={`${styles["bench-all-row"]} ${styles["bench-all-head"]}`}>
                            <span />
                            <span>Provider</span>
                            <span>Connections</span>
                            <span>Playback</span>
                            <span>Article checks</span>
                            <span>Status</span>
                        </div>
                        {visiblePlans.map(plan => {
                            const provider = providers[plan.providerIndex];
                            const outcome = outcomes[plan.providerId];
                            const appliedChange = resolved.changesByProviderId[plan.providerId];
                            const potentialChange = potentialChanges.changesByProviderId[plan.providerId];
                            const isActive = activeStep?.providerId === plan.providerId;
                            const hasError = !!(outcome?.speed?.error || outcome?.startup?.error || outcome?.health?.error);
                            const completedCount = (outcome?.speed ? 1 : 0) + (outcome?.startup ? 1 : 0) + (outcome?.health ? 1 : 0);
                            const isComplete = plan.modes.length > 0 && completedCount === plan.modes.length;
                            const canSelect = hasRun && !isRunning && !!potentialChange?.hasChanges;
                            const isChecked = canSelect && selectedProviderIds.has(plan.providerId);

                            const speedCell = (() => {
                                if (!plan.modes.includes("speed")) return plan.isMetered && !includeMeteredBodyTests && provider.Type !== ProviderType.HealthChecksOnly ? "skipped" : "—";
                                if (!outcome?.speed) return isActive && activeStep?.mode === "speed" ? "testing…" : "—";
                                if (outcome.speed.error) return "error";
                                if (!outcome.speed.recommendedConnections) return "—";
                                return outcome.speed.recommendedConnections !== provider.MaxConnections
                                    ? `${provider.MaxConnections} → ${outcome.speed.recommendedConnections}`
                                    : `${provider.MaxConnections} (ok)`;
                            })();

                            const speedSub = outcome?.speed?.bestMbPerSec != null && outcome.speed.bestMbPerSec > 0
                                ? `${outcome.speed.bestMbPerSec.toFixed(0)} MB/s`
                                : null;

                            const speedTooltip = outcome?.speed?.sweep && outcome.speed.sweep.length > 0
                                ? outcome.speed.sweep
                                    .map((p) => `${p.connections}c: ${p.mbPerSec.toFixed(1)} MB/s`)
                                    .join(" · ")
                                : undefined;

                            const startupCell = (() => {
                                if (!plan.modes.includes("startup")) return plan.isMetered && !includeMeteredBodyTests && !provider.PrepOnly && provider.Type !== ProviderType.HealthChecksOnly ? "skipped" : "—";
                                if (!outcome?.startup) return isActive && activeStep?.mode === "startup" ? "testing…" : "—";
                                if (outcome.startup.error) return "error";
                                if (!outcome.startup.tested) return "unavailable";
                                if (outcome.startup.recommendPlaybackPipelining) return `D${outcome.startup.recommendedDepth}`;
                                if (appliedChange?.pinnedPlaybackOff) return "D1 (off)";
                                return "off";
                            })();

                            const startupTooltip = (() => {
                                const s = outcome?.startup;
                                if (!s?.tested || !s.nonPipelinedReadyMs || s.nonPipelinedReadyMs <= 0) return undefined;
                                const parts = [`Normal: ${Math.round(s.nonPipelinedReadyMs)} ms`];
                                if (s.pipelined && s.pipelined.length > 0) {
                                    for (const p of s.pipelined) {
                                        parts.push(p.readyMs > 0
                                            ? `D${p.depth}: ${Math.round(p.readyMs)} ms`
                                            : `D${p.depth}: failed`);
                                    }
                                }
                                return parts.join(" · ");
                            })();

                            const healthCell = (() => {
                                if (!plan.modes.includes("health")) return "—";
                                if (!outcome?.health) return isActive && activeStep?.mode === "health" ? "testing…" : "—";
                                if (outcome.health.error) return "error";
                                if (!outcome.health.tested) return "unavailable";
                                if (outcome.health.reliable) return `D${outcome.health.recommendedDepth}`;
                                if (!outcome.health.anyFound) return "no articles";
                                if (appliedChange?.pinnedHealthOff) return "D1 (off)";
                                return "off";
                            })();

                            const statusLabel = (() => {
                                if (plan.modes.length === 0) return plan.skippedReason ?? "Skipped";
                                if (isActive && activeStep) return formatBenchmarkModeLabel(activeStep.mode);
                                if (!hasRun) return `${plan.modes.length} test${plan.modes.length === 1 ? "" : "s"}`;
                                if (isComplete) return hasError ? "Partial error" : "Done";
                                if (wasCancelled && !isRunning) return completedCount > 0 ? "Partial" : "Cancelled";
                                return "Queued";
                            })();

                            const statusClass = isActive
                                ? styles["bench-all-status-running"]
                                : hasError
                                    ? styles["bench-all-status-error"]
                                    : plan.modes.length === 0 || (!hasRun && !isActive)
                                        ? styles["bench-all-status-muted"]
                                        : "";

                            return (
                                <div className={styles["bench-all-row"]} key={plan.providerId}>
                                    <input
                                        type="checkbox"
                                        className={styles["bench-all-check"]}
                                        checked={isChecked}
                                        disabled={!canSelect}
                                        onChange={() => toggleProviderSelection(plan.providerId)}
                                        aria-label={`Apply recommendations for ${plan.providerLabel}`}
                                    />
                                    <div className={styles["bench-all-provider-cell"]}>
                                        <span className={styles["bench-all-provider-name"]}>{plan.providerLabel}</span>
                                        <span className={styles["bench-all-provider-sub"]}>
                                            {getProviderRoleLabel(provider)}
                                            {isProviderMetered(provider) ? " · metered" : ""}
                                        </span>
                                    </div>
                                    <div className={styles["bench-all-metrics"]}>
                                        <div className={styles["bench-all-metric"]} title={speedTooltip}>
                                            <span className={styles["bench-all-cell-label"]}>Connections</span>
                                            <span className={`${styles["bench-all-metric-value"]} ${appliedChange?.nextMaxConnections !== undefined ? styles["bench-all-cell-changed"] : ""}`}>
                                                {speedCell}
                                            </span>
                                            {speedSub && (
                                                <span className={styles["bench-all-metric-sub"]}>{speedSub}</span>
                                            )}
                                        </div>
                                        <div className={styles["bench-all-metric"]} title={startupTooltip}>
                                            <span className={styles["bench-all-cell-label"]}>Playback</span>
                                            <span className={`${styles["bench-all-metric-value"]} ${appliedChange?.nextPipeliningDepth !== undefined ? styles["bench-all-cell-changed"] : ""}`}>
                                                {startupCell}
                                            </span>
                                        </div>
                                        <div className={styles["bench-all-metric"]}>
                                            <span className={styles["bench-all-cell-label"]}>Article checks</span>
                                            <span className={`${styles["bench-all-metric-value"]} ${appliedChange?.nextHealthPipeliningDepth !== undefined ? styles["bench-all-cell-changed"] : ""}`}>
                                                {healthCell}
                                            </span>
                                        </div>
                                    </div>
                                    <span className={`${styles["bench-all-status"]} ${statusClass}`}>{statusLabel}</span>
                                </div>
                            );
                        })}
                    </div>

                    {!isRunning && hasRun && (resolved.enablePlaybackPipelining || resolved.enableHealthPipelining) && (
                        <div className={styles["pending-change"]}>
                            <span>
                                Applying will also enable{" "}
                                {[
                                    resolved.enablePlaybackPipelining ? "global playback pipelining" : null,
                                    resolved.enableHealthPipelining ? "global STAT article-check pipelining" : null,
                                ].filter(Boolean).join(" and ")}
                                . Any tested provider that did not pass pipelining will be pinned to depth 1.
                            </span>
                        </div>
                    )}

                    {!isRunning && aggregatedNotes.length > 0 && (
                        <div className={styles["bench-all-warnings"]}>
                            <strong>Notes &amp; warnings</strong>
                            <ul>
                                {aggregatedNotes.map((note, idx) => <li key={idx}>{note}</li>)}
                            </ul>
                        </div>
                    )}
                </div>

                <div className={`${styles["modal-footer"]} ${styles["bench-all-footer"]}`}>
                    <span className={styles["modal-staged-hint"]}>
                        {hasRun && !isRunning
                            ? `${formatBytes(totalDataUsedBytes)} used · Apply updates the page. Save settings to keep it.`
                            : "Apply updates the page. Save settings to keep it."}
                    </span>
                    <div className={styles["bench-all-footer-actions"]}>
                        <Button variant="secondary" onClick={onClose}>Close</Button>
                        <Button
                            variant="primary"
                            onClick={() => onApply(resolved)}
                            disabled={!canApply}
                        >
                            Apply selected{resolved.changedProviderCount > 0 ? ` (${resolved.changedProviderCount})` : ""}
                        </Button>
                    </div>
                </div>
            </div>
        </div>
    );
}

export function getInvalidUsenetSettingKeys(config: Record<string, string>): ReadonlySet<string> {
    const invalid = new Set<string>();
    const require = (key: string, valid: boolean) => {
        if (!valid) invalid.add(key);
    };

    require("usenet.providers", isProviderConfigJsonValid(config["usenet.providers"]));
    require("usenet.max-download-connections", isValidMaxDownloadConnections(config["usenet.max-download-connections"]));
    require("usenet.playback-reserved-connections", isOptionalIntegerInRange(
        config["usenet.playback-reserved-connections"] ?? "", 0, MAX_INT32));
    require("usenet.ready-connections.primary", isIntegerInRange(
        config["usenet.ready-connections.primary"] ?? "", 0, MAX_INT32));
    require("usenet.ready-connections.health", isIntegerInRange(
        config["usenet.ready-connections.health"] ?? "", 0, MAX_INT32));
    require("usenet.streaming-priority", isValidStreamingPriority(config["usenet.streaming-priority"]));
    require("usenet.read-ahead-mb", isValidReadAheadMiB(config["usenet.read-ahead-mb"] ?? ""));
    require("usenet.pipelining.depth", isIntegerInRange(
        config["usenet.pipelining.depth"] ?? "", 1, MAX_PIPELINING_DEPTH));
    require("usenet.pipelining.health.depth", isIntegerInRange(
        config["usenet.pipelining.health.depth"] ?? "", 1, MAX_PIPELINING_DEPTH));

    if (config["usenet.segment-cache.enabled"] === "true") {
        require("usenet.segment-cache.path", isValidSegmentCachePath(config["usenet.segment-cache.path"]));
        require("usenet.segment-cache.max-gb", isValidSegmentCacheSize(config["usenet.segment-cache.max-gb"]));
    }
    return invalid;
}

export function isUsenetSettingsValid(config: Record<string, string>) {
    return getInvalidUsenetSettingKeys(config).size === 0;
}

function isValidSegmentCachePath(value: string | undefined): boolean {
    return (value?.trim().length ?? 0) > 0;
}

function getPlaybackBenchmarkConnections(providerMax: string, playbackLimit: string): number {
    const parsedProviderMax = isPositiveInteger(providerMax) ? Number(providerMax) : 10;
    const parsedPlaybackLimit = isPositiveInteger(playbackLimit) ? Number(playbackLimit) : 15;
    return Math.max(1, Math.min(parsedProviderMax, parsedPlaybackLimit));
}

function isUuid(value: string): boolean {
    return /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value);
}
