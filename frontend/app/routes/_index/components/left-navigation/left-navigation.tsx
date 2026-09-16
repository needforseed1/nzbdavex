import { Form, Link, useLocation, useNavigation } from "react-router";
import styles from "./left-navigation.module.css";
import { className } from "~/utils/styling";
import type React from "react";
import { LiveUsenetConnections } from "../live-usenet-connections/live-usenet-connections";
import { LiveReads } from "../live-reads/live-reads";
import { useCallback, useEffect, useState } from "react";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";

export type LeftNavigationProps = {
    isFrontendAuthDisabled?: boolean,
    isWatchdogEnabled?: boolean,
}

export function LeftNavigation({ isFrontendAuthDisabled, isWatchdogEnabled }: LeftNavigationProps) {
    return (
        <div className={styles.container}>
            <Link to="/" className={styles.brand}>
                <img className={styles["brand-logo"]} src="/logo.png?v=8" alt="davex" />
                <div className={styles["brand-title"]}>davex</div>
            </Link>
            <Item target="/overview">
                <div className={styles["overview-icon"]} />
                <div className={styles.title}>Overview</div>
            </Item>
            <Item target="/queue">
                <div className={styles["queue-icon"]} />
                <div className={styles.title}>Queue</div>
            </Item>
            {isWatchdogEnabled && (
                <Item target="/watchdog">
                    <div className={styles["watchdog-icon"]} />
                    <div className={styles.title}>Watchdog</div>
                </Item>
            )}
            <Item target="/playback">
                <div className={styles["playback-icon"]} />
                <div className={styles.title}>Activity</div>
            </Item>
            <Item target="/explore">
                <div className={styles["explore-icon"]} />
                <div className={styles.title}>Files</div>
            </Item>
            <Item target="/health">
                <div className={styles["health-icon"]} />
                <div className={styles.title}>Health</div>
                <HealthAttention />
            </Item>
            <Item target="/logs">
                <div className={styles["logs-icon"]} />
                <div className={styles.title}>Logs</div>
            </Item>
            <Item target="/search">
                <div className={styles["search-icon"]} />
                <div className={styles.title}>Search</div>
            </Item>
            <Item target="/settings">
                <div className={styles["settings-icon"]} />
                <div className={styles.title}>Settings</div>
            </Item>
            <LiveUsenetConnections />
            <LiveReads />

            {!isFrontendAuthDisabled && (
                <div className={styles.footer}>
                    <Form method="post" action="/logout">
                        <input name="confirm" value="true" type="hidden" />
                        <button className={styles.unstyled + ' ' + styles.item} type="submit">
                            <div className={styles["logout-icon"]} />
                            <div className={styles.title}>Logout</div>
                        </button>
                    </Form>
                </div>
            )}
        </div>
    );
}

function HealthAttention() {
    const [count, setCount] = useState(0);

    const refresh = useCallback(async (signal: AbortSignal) => {
        try {
            const response = await fetch("/api/get-health-attention", { signal });
            if (!response.ok) return;
            const data = await response.json() as { count?: unknown };
            if (typeof data.count === "number" && Number.isFinite(data.count)) {
                setCount(Math.max(0, Math.floor(data.count)));
            }
        } catch {
            // Keep the last known count until the next live event or fallback refresh.
        }
    }, []);

    useEffect(() => {
        const controller = new AbortController();
        let refreshTimer: ReturnType<typeof setTimeout> | undefined;
        const scheduleRefresh = (delay = 250) => {
            clearTimeout(refreshTimer);
            refreshTimer = setTimeout(() => void refresh(controller.signal), delay);
        };
        const fallbackTimer = setInterval(() => scheduleRefresh(0), 30_000);
        const disconnect = connectWebsocket(ws => {
            ws.onmessage = receiveMessage(topic => {
                if (topic === "hs") scheduleRefresh();
            });
            ws.onopen = () => {
                ws.send(JSON.stringify({ hs: "state" }));
                scheduleRefresh(0);
            };
        });

        scheduleRefresh(0);
        return () => {
            controller.abort();
            clearTimeout(refreshTimer);
            clearInterval(fallbackTimer);
            disconnect();
        };
    }, [refresh]);

    if (count === 0) return null;
    const label = `${count} unresolved health ${count === 1 ? "issue needs" : "issues need"} attention`;
    return (
        <span className={styles["health-attention"]} aria-label={label} title={label}>
            {count > 99 ? "99+" : count}
        </span>
    );
}

function Item({ target, children }: { target: string, children: React.ReactNode }) {
    const location = useLocation();
    const navigation = useNavigation();
    const pathname = navigation.location?.pathname ?? location.pathname;
    const isSelected = pathname.startsWith(target);
    const classes = [styles.item, isSelected ? styles.selected : null];
    return <>
        <Link {...className(classes)} to={target}>
            {children}
        </Link>
    </>;
}
