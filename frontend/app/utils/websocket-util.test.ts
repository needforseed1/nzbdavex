import assert from "node:assert/strict";
import test from "node:test";
import { connectWebsocket, receiveMessage } from "./websocket-util";

class FakeSocket {
    static instances: FakeSocket[] = [];
    onopen: WebSocket["onopen"] = null;
    onclose: WebSocket["onclose"] = null;
    onmessage: WebSocket["onmessage"] = null;
    onerror: WebSocket["onerror"] = null;
    sent: string[] = [];
    closed = false;

    constructor(readonly url: string) { FakeSocket.instances.push(this); }
    send(data: string) { this.sent.push(data); }
    close() {
        this.closed = true;
        this.onclose?.call(this as unknown as WebSocket, { code: 1000 } as CloseEvent);
    }
    open() { this.onopen?.call(this as unknown as WebSocket, {} as Event); }
}

test("reconnects and resubscribes, but leaving the page cancels a pending reconnect", (t) => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const originalSocket = globalThis.WebSocket;
    const originalLocation = Object.getOwnPropertyDescriptor(globalThis, "location");
    globalThis.WebSocket = FakeSocket as unknown as typeof WebSocket;
    Object.defineProperty(globalThis, "location", { value: { origin: "https://example.test" }, configurable: true });
    FakeSocket.instances = [];
    t.after(() => {
        globalThis.WebSocket = originalSocket;
        if (originalLocation) Object.defineProperty(globalThis, "location", originalLocation);
        else Reflect.deleteProperty(globalThis, "location");
    });
    let closeNotifications = 0;
    const stop = connectWebsocket(socket => {
        socket.onopen = () => socket.send('{"reads":"state"}');
        socket.onclose = () => closeNotifications++;
    });
    const first = FakeSocket.instances[0];
    assert.equal(first.url, "wss://example.test");
    first.open();
    first.close();
    t.mock.timers.tick(1000);
    const second = FakeSocket.instances[1];
    second.open();
    assert.deepEqual(second.sent, first.sent);
    second.close();
    stop();
    t.mock.timers.tick(5000);

    assert.equal(FakeSocket.instances.length, 2);
    assert.equal(closeNotifications, 2);
    assert.equal(second.closed, true);
    assert.equal(second.onopen, null);
    assert.equal(second.onmessage, null);
});

test("ignores malformed websocket envelopes while preserving valid empty messages", () => {
    const messages: [string, string][] = [];
    const receive = receiveMessage((topic, message) => messages.push([topic, message]));
    for (const data of ["invalid", "null", "[]", '{"Topic":1,"Message":"x"}', '{"Topic":"x"}']) {
        receive({ data } as MessageEvent);
    }
    receive({ data: '{"Topic":"progress","Message":""}' } as MessageEvent);
    receive({ data: '{"Topic":"progress","Message":"done"}' } as MessageEvent);
    assert.deepEqual(messages, [["progress", ""], ["progress", "done"]]);
});
