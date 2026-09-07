export type RecoveryScope = "episode" | "season-pack";
export type RecoveryPreviewFile = {
    davItemId: string; path: string; resultId: string | null;
    result: 0 | 1 | 2 | null; canRepair: boolean;
};
export type RecoveryPreview = {
    resultId: string; name: string; canReplaceSeason: boolean;
    isSeasonPack: boolean; totalEpisodes: number; damagedEpisodes: number;
    savedScope: RecoveryScope | null; previousRunId: string | null;
    files: RecoveryPreviewFile[];
};

export const healthResultLabel = (result: RecoveryPreviewFile["result"]) =>
    result === 0 ? "Healthy" : result === 1 ? "Confirmed missing" : result === 2 ? "Unverified" : "Unchecked";

export function initialRecoverySelection(preview: RecoveryPreview): Set<string> {
    if (preview.savedScope) return new Set([preview.resultId]);
    return new Set(preview.files.filter(file => file.canRepair && file.result === 1 && file.resultId)
        .map(file => file.resultId!));
}

export function recoveryRequest(preview: RecoveryPreview, scope: RecoveryScope, selected: Set<string>) {
    const effectiveScope = preview.savedScope ?? scope;
    if (effectiveScope === "season-pack" && !preview.canReplaceSeason && !preview.savedScope) return null;
    const resultIds = preview.savedScope || effectiveScope === "season-pack"
        ? [preview.resultId]
        : preview.files.filter(file => file.canRepair && file.result === 1 && file.resultId && selected.has(file.resultId))
            .map(file => file.resultId!);
    if (resultIds.length === 0) return null;
    return {
        resultId: preview.resultId, previousRunId: preview.previousRunId ?? undefined,
        scope: effectiveScope, resultIds: [...new Set(resultIds)],
    };
}
