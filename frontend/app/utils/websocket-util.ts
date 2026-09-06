export function receiveMessage(
    onMessage: (topic: string, message: string) => void
): (event: MessageEvent) => void {
    return (event) => {
        let parsed: unknown;
        try { parsed = JSON.parse(event.data); }
        catch { return; }
        if (parsed && typeof parsed === "object" && "Topic" in parsed && "Message" in parsed &&
            typeof parsed.Topic === "string" && typeof parsed.Message === "string") {
            onMessage(parsed.Topic, parsed.Message);
        }
    }
}

/** Returns an effect cleanup that also cancels any pending reconnect. */
export function connectWebsocket(configure: (socket: WebSocket) => void): () => void {
    let disposed = false;
    let socket: WebSocket;
    let reconnectTimer: ReturnType<typeof setTimeout> | undefined;

    function connect() {
        if (disposed) return;
        reconnectTimer = undefined;
        socket = new WebSocket(globalThis.location.origin.replace(/^http/, "ws"));
        const current = socket;
        configure(current);
        const onClose = current.onclose;
        current.onclose = (event) => {
            if (disposed || socket !== current) return;
            reconnectTimer = setTimeout(connect, 1000);
            onClose?.call(current, event);
        };
        current.onerror = () => current.close();
    }

    connect();
    return () => {
        disposed = true;
        clearTimeout(reconnectTimer);
        socket.onopen = socket.onmessage = socket.onclose = socket.onerror = null;
        socket.close();
    };
}
