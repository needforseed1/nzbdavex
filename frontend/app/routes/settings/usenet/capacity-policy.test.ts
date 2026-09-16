import assert from "node:assert/strict";
import test from "node:test";
import { getPlaybackReservableConnections, type CapacityProvider } from "./capacity-policy";

const providers: CapacityProvider[] = [
    { Type: 1, MaxConnections: 10 },
    { Type: 1, MaxConnections: 3, PrepOnly: true },
    { Type: 2, MaxConnections: 5 },
    { Type: 3, MaxConnections: 2 },
    { Type: 4, MaxConnections: 4 },
    { Type: 0, MaxConnections: 99 },
];

test("playback reservation capacity follows provider roles", () => {
    assert.equal(getPlaybackReservableConnections(providers), 14);
});
