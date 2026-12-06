import { useCallback, useEffect, useRef, useState } from "react";
import type { Route } from "./+types/route";
import styles from "./playback-layout.module.css";
import {
    backendClient,
    type PlaybackHistoryPage,
    type PlaybackPlay,
    type PlexStatus,
} from "~/clients/backend-client.server";
import { ActivePlays, useActiveReads } from "./active-plays";
import {
    DEEP_PLAYBACK_HISTORY_LIMIT,
    PLAYBACK_DATA_ROUTE,
    PLAYBACK_HISTORY_LIMIT,
} from "./playback-api";
import { PlaybackHistory } from "./playback-history";
import { playbackPageEqual, playsEqual, type FilterKey } from "./playback-view";

import { PlaybackRequest, refreshPlaybackData } from "./playback-refresh";

const POLL_INTERVAL_MS = 5000;

export async function loader() {
    const [page, retainedPlayback] = await Promise.all([
        backendClient.getPlaybackSessions(PLAYBACK_HISTORY_LIMIT),
        backendClient.getPlaybackSessions(DEEP_PLAYBACK_HISTORY_LIMIT, {
            filter: "playback",
            deep: true,
        }),
    ]);
    return {
        page,
        retainedPlayback,
    };
}

export default function Playback({ loaderData }: Route.ComponentProps) {
    const recentRequest = useRef(new PlaybackRequest());
    const retainedRequest = useRef(new PlaybackRequest());
    const skipInitialRetainedFetch = useRef(true);
    const [cursors, setCursors] = useState<string[]>([""]);
    const cursor = cursors[cursors.length - 1];
    const [plays, setPlays] = useState<PlaybackPlay[]>(loaderData.page.plays);
    const [filter, setFilter] = useState<FilterKey>("playback");
    const [retainedPlayback, setRetainedPlayback] =
        useState<PlaybackHistoryPage | null>(loaderData.retainedPlayback);
    const [retainedPlaybackRefreshing, setRetainedPlaybackRefreshing] = useState(false);
    const [retainedPlaybackError, setRetainedPlaybackError] = useState<string | null>(null);
    const [plexStatus, setPlexStatus] = useState<PlexStatus>(loaderData.page.plexStatus);
    const [sample, setSample] = useState({
        sampledSessions: loaderData.page.sampledSessions,
        truncated: loaderData.page.truncated,
    });
    const [autoRefresh, setAutoRefresh] = useState(true);
    const [refreshing, setRefreshing] = useState(false);
    const [clearing, setClearing] = useState(false);
    const [error, setError] = useState<string | null>(null);

    const refresh = useCallback(async (silent: boolean = false) => {
        if (!silent) setRefreshing(true);
        const request = recentRequest.current.start();
        try {
            const response = await fetch(
                `${PLAYBACK_DATA_ROUTE}?limit=${PLAYBACK_HISTORY_LIMIT}`, { signal: request.signal });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const data = await response.json();
            if (!request.isCurrent()) return;
            // This crosses an untyped fetch boundary, so the shape is checked
            // rather than trusted: a wrong one used to reach useMemo and take
            // the whole page down with "e is not iterable".
            const next: PlaybackPlay[] = Array.isArray(data?.plays) ? data.plays : [];
            setPlays(previous => playsEqual(previous, next) ? previous : next);
            setPlexStatus(data?.plexStatus ?? { enabled: false, connected: false });
            setSample({
                sampledSessions: data.sampledSessions ?? 0,
                truncated: data.truncated ?? false,
            });
            setError(null);
        } catch (e: any) {
            if (request.isCurrent()) setError(e?.message ?? String(e));
        } finally {
            if (request.isCurrent()) setRefreshing(false);
        }
    }, []);

    const refreshRetainedPlayback = useCallback(async () => {
        setRetainedPlaybackRefreshing(true);
        const request = retainedRequest.current.start();
        try {
            const params = new URLSearchParams({
                limit: String(DEEP_PLAYBACK_HISTORY_LIMIT),
                filter: "playback",
                deep: "true",
            });
            if (cursor) params.set("cursor", cursor);
            const response = await fetch(`${PLAYBACK_DATA_ROUTE}?${params}`, { signal: request.signal });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const data = await response.json();
            if (!request.isCurrent()) return;
            const nextPage: PlaybackHistoryPage = {
                plays: Array.isArray(data?.plays) ? data.plays : [],
                plexStatus: data?.plexStatus ?? { enabled: false, connected: false },
                sampledSessions: data?.sampledSessions ?? 0,
                truncated: data?.truncated ?? false,
                limit: data?.limit ?? DEEP_PLAYBACK_HISTORY_LIMIT,
                nextCursor: data?.nextCursor ?? null,
            };
            setRetainedPlayback(previous =>
                playbackPageEqual(previous, nextPage) ? previous : nextPage);
            setRetainedPlaybackError(null);
        } catch (e: any) {
            if (request.isCurrent()) setRetainedPlaybackError(e?.message ?? String(e));
        } finally {
            if (request.isCurrent()) setRetainedPlaybackRefreshing(false);
        }
    }, [cursor]);

    const clearAll = useCallback(async () => {
        const confirmed = window.confirm(
            "Delete all activity history?\n\n" +
            "The overview page counts its session totals from the same records, " +
            "so those numbers will reset too. This can't be undone.");
        if (!confirmed) return;
        setClearing(true);
        recentRequest.current.cancel();
        retainedRequest.current.cancel();
        setRefreshing(false);
        setRetainedPlaybackRefreshing(false);
        try {
            const response = await fetch(PLAYBACK_DATA_ROUTE, { method: "POST" });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            setPlays([]);
            setSample({ sampledSessions: 0, truncated: false });
            setCursors([""]);
            setRetainedPlayback(null);
            setRetainedPlaybackError(null);
            setError(null);
        } catch (e: any) {
            setError(e?.message ?? String(e));
        } finally {
            setClearing(false);
        }
    }, []);

    useEffect(() => {
        if (filter !== "playback" || clearing) return;
        if (skipInitialRetainedFetch.current && cursor === "") {
            skipInitialRetainedFetch.current = false;
            return;
        }
        skipInitialRetainedFetch.current = false;
        void refreshRetainedPlayback();
        return () => retainedRequest.current.cancel();
    }, [filter, clearing, cursor, refreshRetainedPlayback]);

    useEffect(() => {
        if (!autoRefresh || clearing) return;
        let cancelled = false;
        let timer: ReturnType<typeof setTimeout> | null = null;
        const loop = async () => {
            if (cancelled) return;
            await refreshPlaybackData(filter === "playback", () => refresh(true), refreshRetainedPlayback);
            if (cancelled) return;
            timer = setTimeout(loop, POLL_INTERVAL_MS);
        };
        timer = setTimeout(loop, POLL_INTERVAL_MS);
        return () => {
            cancelled = true;
            if (timer) clearTimeout(timer);
        };
    }, [autoRefresh, clearing, filter, refresh, refreshRetainedPlayback]);

    useEffect(() => () => {
        recentRequest.current.cancel();
        retainedRequest.current.cancel();
    }, []);

    const activeReads = useActiveReads();
    const refreshVisible = useCallback(() => {
        void refreshPlaybackData(filter === "playback", () => refresh(), refreshRetainedPlayback);
    }, [filter, refresh, refreshRetainedPlayback]);
    const handleFilterChange = useCallback((nextFilter: FilterKey) => {
        if (nextFilter !== "playback" && cursors.length > 1) {
            retainedRequest.current.cancel();
            setCursors([""]);
            setRetainedPlayback(null);
        }
        setFilter(nextFilter);
    }, [cursors.length]);
    const visibleError = filter === "playback" && retainedPlaybackError
        ? retainedPlaybackError
        : error;

    return (
        <div className={styles.page}>
            <ActivePlays reads={activeReads} />
            <PlaybackHistory
                plays={plays}
                filter={filter}
                retainedPlayback={retainedPlayback}
                retainedPlaybackLoading={
                    filter === "playback" && retainedPlaybackRefreshing
                }
                plexStatus={plexStatus}
                sampledSessions={sample.sampledSessions}
                truncated={sample.truncated}
                autoRefresh={autoRefresh}
                refreshing={
                    refreshing
                    || (filter === "playback" && retainedPlaybackRefreshing)
                }
                clearing={clearing}
                error={visibleError}
                hasNewerPlayback={cursors.length > 1}
                onNewerPlayback={() => {
                    retainedRequest.current.cancel();
                    setRetainedPlayback(null);
                    setCursors(previous => previous.slice(0, -1));
                }}
                onOlderPlayback={() => {
                    if (!retainedPlayback?.nextCursor) return;
                    retainedRequest.current.cancel();
                    setCursors(previous => [...previous, retainedPlayback.nextCursor!]);
                    setRetainedPlayback(null);
                }}
                onFilterChange={handleFilterChange}
                onToggleAutoRefresh={() => setAutoRefresh(value => !value)}
                onRefresh={refreshVisible}
                onClear={() => { void clearAll(); }}
            />
        </div>
    );
}
