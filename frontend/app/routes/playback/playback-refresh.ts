/** A filter's visible dataset must participate in every automatic refresh. */
export async function refreshPlaybackData(
    playbackVisible: boolean,
    refreshRecent: () => Promise<void>,
    refreshRetained: () => Promise<void>,
) {
    await Promise.all([refreshRecent(), ...(playbackVisible ? [refreshRetained()] : [])]);
}

/** Superseded responses must not restore old history after paging or clearing. */
export class PlaybackRequest {
    private controller: AbortController | null = null;
    start() {
        this.cancel();
        const controller = new AbortController();
        this.controller = controller;
        return {
            signal: controller.signal,
            isCurrent: () => this.controller === controller && !controller.signal.aborted,
        };
    }
    cancel() {
        this.controller?.abort();
        this.controller = null;
    }
}
