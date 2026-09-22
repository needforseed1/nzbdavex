export function missingHealthStatsMessage({
    failed,
    hasPrepStats,
    healthDurationMs,
    healthQualificationMs,
}: {
    failed: boolean,
    hasPrepStats: boolean,
    healthDurationMs?: number | null,
    healthQualificationMs?: number | null,
}): string {
    if (failed || (healthDurationMs ?? 0) > 0 || (healthQualificationMs ?? 0) > 0)
        return "The run stopped before provider-level health statistics were captured.";
    if (hasPrepStats)
        return "Article verification was not run for this import.";
    return "Detailed health statistics were not recorded for this older entry.";
}
