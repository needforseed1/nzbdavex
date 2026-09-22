import WebSocket, { WebSocketServer } from 'ws';
import { isAuthenticated } from "../app/auth/authentication.server";
import type { IncomingMessage } from 'http';
import { BACKEND_URL, FRONTEND_BACKEND_API_KEY } from "~/utils/runtime-config.server";

function initializeWebsocketServer(wss: WebSocketServer) {
    // keep track of socket subscriptions
    const subscriptions = new Map<string, Set<WebSocket>>();
    const lastMessage = new Map<string, string>();
    initializeWebsocketClient(subscriptions, lastMessage);

    // authenticate new websocket sessions
    wss.on("connection", async (ws: WebSocket, request: IncomingMessage) => {
        let topics: string[] = [];
        const unsubscribe = () => {
            for (const topic of topics) {
                const subscribers = subscriptions.get(topic);
                subscribers?.delete(ws);
                if (subscribers?.size === 0) subscriptions.delete(topic);
            }
            topics = [];
        };
        // Protocol errors can arrive before authentication completes. Every
        // accepted socket needs an error listener to prevent a process crash.
        ws.on('error', () => ws.terminate());
        ws.on('close', unsubscribe);
        try {
            // ensure user is logged in
            if (!await isAuthenticated(request)) {
                ws.close(1008, "Unauthorized");
                return;
            }
            if (ws.readyState !== WebSocket.OPEN) return;

            // handle topic subscription
            ws.onmessage = (event: WebSocket.MessageEvent) => {
                try {
                    const requested: unknown = JSON.parse(event.data.toString());
                    if (requested === null || typeof requested !== 'object' || Array.isArray(requested)
                        || Object.values(requested).some(value => value !== 'state' && value !== 'event')) {
                        throw new Error('Invalid topic subscriptions');
                    }
                    unsubscribe();
                    topics = Object.keys(requested);
                    for (const [topic, mode] of Object.entries(requested)) {
                        var topicSubscriptions = subscriptions.get(topic);
                        if (topicSubscriptions) topicSubscriptions.add(ws);
                        else subscriptions.set(topic, new Set<WebSocket>([ws]));
                        if (mode === 'state') {
                            var messageToSend = lastMessage.get(topic);
                            if (messageToSend) ws.send(messageToSend);
                        }
                    }
                } catch {
                    ws.close(1003, "Could not process topic subscription. If recently updated, try refreshing the page.");
                }
            };
        } catch (error) {
            console.error("Error authenticating websocket session:", error);
            ws.close(1011, "Internal server error");
            return;
        }
    });
}

export function initializeWebsocketClient(subscriptions: Map<string, Set<WebSocket>>, lastMessage: Map<string, string>) {
    let reconnectRetryDelay = 1000;
    let reconnectTimeout: NodeJS.Timeout | null = null;
    const url = getBackendWebsocketUrl();

    function publish(topic: string, rawMessage: string) {
        lastMessage.set(topic, rawMessage);
        const subscribed = subscriptions.get(topic) || [];
        subscribed.forEach(client => {
            if (client.readyState === client.OPEN) {
                client.send(rawMessage);
            }
        });
    }

    function connect() {
        const socket = new WebSocket(url);

        socket.on('error', (error: Error) => {
            console.error('WebSocket error:', error.message);
        });

        socket.onopen = () => {
            console.info("WebSocket connected");
            if (reconnectTimeout) {
                clearTimeout(reconnectTimeout);
                reconnectTimeout = null;
            }

            socket.send(Buffer.from(FRONTEND_BACKEND_API_KEY, "utf-8"), { binary: false });
        };

        socket.onmessage = (event: WebSocket.MessageEvent) => {
            const rawMessage = event.data.toString();
            let topicMessage: unknown;
            try {
                topicMessage = JSON.parse(rawMessage);
            } catch {
                return;
            }
            if (!topicMessage || typeof topicMessage !== 'object'
                || !('Topic' in topicMessage) || typeof topicMessage.Topic !== 'string'
                || !('Message' in topicMessage) || typeof topicMessage.Message !== 'string') return;
            const topic = topicMessage.Topic;
            if (!topic) return;
            publish(topic, rawMessage);
        };

        socket.onclose = (event: WebSocket.CloseEvent) => {
            console.info(`WebSocket closed (code: ${event.code}, reason: ${event.reason})`);
            // Browsers remain connected to this relay while the backend
            // reconnects. Clear both their active reads and the cached state
            // replayed to new subscribers so a restart cannot leave ghost plays.
            const emptyReads = JSON.stringify({ Topic: "ar", Message: JSON.stringify({ reads: [] }) });
            if (lastMessage.get("ar") !== emptyReads) publish("ar", emptyReads);
            scheduleReconnect();
        };
    }

    function scheduleReconnect() {
        if (reconnectTimeout) clearTimeout(reconnectTimeout);

        reconnectTimeout = setTimeout(() => {
            console.info(`WebSocket reconnecting...`);
            connect();
        }, reconnectRetryDelay);
    }

    connect();
}

function getBackendWebsocketUrl() {
    const host = BACKEND_URL;
    return `${host.replace(/\/$/, '')}/ws`.replace(/^http/, 'ws');
}

export const websocketServer = {
    initialize: initializeWebsocketServer
}
