import assert from "node:assert/strict";
import test from "node:test";
import { PlaybackRequest, refreshPlaybackData } from "./playback-refresh";

test("automatic refresh updates the visible retained Playback page", async () => {
    let recent = 0, retained = 0;
    const refreshRecent = async () => { recent++; };
    const refreshRetained = async () => { retained++; };
    await refreshPlaybackData(true, refreshRecent, refreshRetained);
    assert.deepEqual([recent, retained], [1, 1]);
    await refreshPlaybackData(false, refreshRecent, refreshRetained);
    assert.deepEqual([recent, retained], [2, 1]);
});

test("refresh waits for both datasets before scheduling another poll", async () => {
    let finish!: () => void;
    let complete = false;
    const pending = refreshPlaybackData(true, async () => {}, () => new Promise<void>(resolve => { finish = resolve; }))
        .then(() => { complete = true; });
    await Promise.resolve();
    assert.equal(complete, false);
    finish();
    await pending;
    assert.equal(complete, true);
});

test("paging, clear, and unmount invalidate responses already in flight", () => {
    const requests = new PlaybackRequest();
    const oldPage = requests.start();
    const newPage = requests.start();
    assert.equal(oldPage.signal.aborted, true);
    assert.equal(oldPage.isCurrent(), false);
    assert.equal(newPage.isCurrent(), true);
    requests.cancel();
    assert.equal(newPage.signal.aborted, true);
    assert.equal(newPage.isCurrent(), false);
});
