export type CapacityProvider = {
    Type: number;
    MaxConnections: number;
    PrepOnly?: boolean;
};

const BACKUP_AND_ARTICLE_CHECKS = 2;
const BACKUP_ONLY = 3;
const POOLED = 1;

function canServePlayback(provider: CapacityProvider): boolean {
    return !provider.PrepOnly
        && (provider.Type === POOLED
            || provider.Type === BACKUP_AND_ARTICLE_CHECKS
            || provider.Type === BACKUP_ONLY);
}

export function getPlaybackReservableConnections(providers: CapacityProvider[]): number {
    return providers
        .filter(canServePlayback)
        .reduce((sum, provider) => sum + Math.max(0, provider.MaxConnections - 1), 0);
}
