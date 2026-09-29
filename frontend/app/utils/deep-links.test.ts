import { test } from "node:test";
import assert from "node:assert/strict";
import { filesFolderLink, healthRecheckLink, historyItemLink, logsLink, mountedNzbName } from "./deep-links";

test("logs links use the Logs page's own filter parameters", () => {
    assert.equal(logsLink("Show.S01E01 & more"), "/logs?q=Show.S01E01+%26+more");
    assert.equal(logsLink("  "), "/logs");
    assert.equal(
        logsLink("news.example.com", { levels: ["Warning", "Error"] }),
        "/logs?levels=Warning%2CError&q=news.example.com");
});

test("files links open the folder containing the path, encoding each segment", () => {
    assert.equal(
        filesFolderLink("/content/tv/Show #1 (2024)/episode.mkv"),
        "/explore/content/tv/Show%20%231%20(2024)");
    assert.equal(filesFolderLink("/file.mkv"), null);
    assert.equal(filesFolderLink(null), null);
});

test("history links only accept item ids the history API can parse", () => {
    assert.equal(
        historyItemLink("0b3c6d2e-1f4a-4c1b-9a77-5e2f3d4c5b6a"),
        "/queue?hid=0b3c6d2e-1f4a-4c1b-9a77-5e2f3d4c5b6a#history");
    assert.equal(historyItemLink("not-a-guid"), null);
    assert.equal(historyItemLink(undefined), null);
});

test("health links need something to search for", () => {
    assert.equal(healthRecheckLink("Movie 2024"), "/health?q=Movie%202024");
    assert.equal(healthRecheckLink(""), null);
});

test("mounted paths name the NZB folder, not the file inside it", () => {
    assert.equal(mountedNzbName("/content/tv/Show.S01E01/Show.S01E01.mkv"), "Show.S01E01");
    assert.equal(mountedNzbName("/content/tv/Show.S01E01"), "Show.S01E01");
});
