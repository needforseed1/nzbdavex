import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { createServer } from "node:net";
import test, { type TestContext } from "node:test";
import { fileURLToPath } from "node:url";
import WebSocket, { WebSocketServer } from "ws";

async function startServer(t: TestContext, overrides: NodeJS.ProcessEnv = {}) {
    const reservation = createServer();
    reservation.listen(0, "127.0.0.1");
    await once(reservation, "listening");
    const address = reservation.address();
    assert.ok(address && typeof address === "object");
    const port = address.port;
    await new Promise<void>((resolve, reject) => reservation.close(error => error ? reject(error) : resolve()));

    const child = spawn(process.execPath, ["dist-node/server.js"], {
        cwd: fileURLToPath(new URL("../", import.meta.url)),
        env: {
            ...process.env,
            NODE_ENV: "production",
            PORT: String(port),
            BACKEND_URL: "http://127.0.0.1:1",
            FRONTEND_BACKEND_API_KEY: "test-only-key",
            SESSION_KEY: "test-only-session-key",
            DISABLE_FRONTEND_AUTH: "false",
            ...overrides,
        },
        stdio: ["ignore", "pipe", "pipe"],
    });
    const stopped = new Promise<void>((resolve) => child.once("close", () => resolve()));
    t.after(async () => {
        child.kill("SIGKILL");
        await stopped;
    });
    let output = "";
    child.stderr.on("data", data => { output += data.toString(); });
    await new Promise<void>((resolve, reject) => {
        child.once("error", reject);
        child.once("exit", () => reject(new Error(`Server exited before startup: ${output}`)));
        child.stdout.on("data", data => {
            output += data.toString();
            if (output.includes("Server is running on")) resolve();
        });
    });
    return { port, child };
}

test("malformed request paths return 400 without terminating the production server", { timeout: 15_000 }, async (t) => {
    const { port, child } = await startServer(t);
    for (const path of ["/%zz", "/%", "/%ED%A0%80", "/api/%zz", "/assets/%zz"]) {
        const response = await fetch(`http://127.0.0.1:${port}${path}`);
        assert.equal(response.status, 400, path);
        await response.arrayBuffer();
        const healthy = await fetch(`http://127.0.0.1:${port}/`, { redirect: "manual" });
        assert.equal(healthy.status, 302);
        assert.equal(healthy.headers.get("location"), "/login");
        await healthy.arrayBuffer();
        assert.equal(child.exitCode, null);
    }
});

test("websocket subscriptions can be replaced and malformed frames cannot crash the server", { timeout: 15_000 }, async (t) => {
    const backend = new WebSocketServer({ host: "127.0.0.1", port: 0 });
    t.after(async () => {
        for (const socket of backend.clients) socket.terminate();
        await new Promise<void>(resolve => backend.close(() => resolve()));
    });
    await once(backend, "listening");
    const address = backend.address();
    assert.ok(address && typeof address === "object");
    const connected = once(backend, "connection");
    const { port, child } = await startServer(t, {
        DISABLE_FRONTEND_AUTH: "true",
        BACKEND_URL: `http://127.0.0.1:${address.port}`,
    });
    const [upstream] = await connected as [WebSocket];
    upstream.send(JSON.stringify({ Topic: "old", Message: "old-state" }));
    upstream.send(JSON.stringify({ Topic: "new", Message: "new-state" }));
    const client = new WebSocket(`ws://127.0.0.1:${port}`);
    t.after(() => client.terminate());
    await once(client, "open");
    const first = once(client, "message");
    client.send(JSON.stringify({ old: "state" }));
    assert.equal(JSON.parse(String((await first)[0])).Message, "old-state");

    const replaced = once(client, "message");
    client.send(JSON.stringify({ new: "state" }));
    assert.equal(JSON.parse(String((await replaced)[0])).Message, "new-state");
    const update = once(client, "message");
    upstream.send("malformed-json");
    upstream.send("null");
    upstream.send(JSON.stringify({ Topic: "old", Message: "must-not-arrive" }));
    upstream.send(JSON.stringify({ Topic: "new", Message: "" }));
    assert.deepEqual(JSON.parse(String((await update)[0])), { Topic: "new", Message: "" });

    const badClient = new WebSocket(`ws://127.0.0.1:${port}`);
    t.after(() => badClient.terminate());
    await once(badClient, "open");
    const closed = once(badClient, "close");
    badClient.send("invalid unmasked frame", { mask: false });
    await closed;
    const healthy = await fetch(`http://127.0.0.1:${port}/%zz`);
    assert.equal(healthy.status, 400);
    await healthy.arrayBuffer();
    assert.equal(child.exitCode, null);
});
