import assert from "node:assert/strict";
import test from "node:test";
import { loadHealthDetails, loadHealthSnapshot, type HealthSnapshotOptions } from "./health-data";
import { loadRecheckProgress, mergePendingRechecks, reconcilePendingRechecks, type RecheckRun } from "./recheck-data";

const options: HealthSnapshotOptions = {
    offset: 0, issueOffset: 0, repairedOffset: 0, search: "", queueVisible: false, repairedVisible: false,
};

function requests() {
    const urls: URL[] = [];
    const fetcher: typeof fetch = async (input, init) => {
        const url = new URL(String(input), "http://test");
        urls.push(url);
        assert.ok(init?.signal);
        let body: object;
        if (url.pathname === "/api/health-recoveries") body = { items: [{ runId: "repair-a" }] };
        else if (url.pathname === "/api/get-health-check-queue") body = { totalCount: 1, uncheckedCount: 1, items: [] };
        else body = { totalCount: 1, stats: [], items: url.searchParams.get("countOnly") === "true" ? []
            : [{ id: url.searchParams.get("resultId") ?? "failed-a", davItemId: "file-a" }] };
        return Response.json(body);
    };
    return { urls, fetcher };
}

test("closed sections fetch summaries and replacement count, not library pages or diagnostics", async () => {
    const { urls, fetcher } = requests();
    const result = await loadHealthSnapshot(options, new AbortController().signal, fetcher);
    assert.equal(result.queue, null);
    assert.deepEqual(result.repaired.items, []);
    assert.equal(urls.length, 3); // Issues, replacement count, current recovery status.
    assert.ok(urls.every(url => url.pathname !== "/api/get-health-check-queue"));
    assert.equal(urls[0].searchParams.get("summaryOnly"), "true");
    assert.equal(urls[1].searchParams.get("countOnly"), "true");
    assert.equal(urls[1].searchParams.get("includeStats"), "false");
    assert.equal(result.recoveries[0].runId, "repair-a");
});

test("opening sections fetches their requested pages and preserves search encoding", async () => {
    const { urls, fetcher } = requests();
    await loadHealthSnapshot({ ...options, queueVisible: true, repairedVisible: true,
        offset: 30, issueOffset: 50, repairedOffset: 100, search: "show & season" }, new AbortController().signal, fetcher);
    assert.equal(urls[0].searchParams.get("offset"), "30");
    assert.equal(urls[0].searchParams.get("search"), "show & season");
    assert.equal(urls[1].searchParams.get("offset"), "50");
    assert.equal(urls[2].searchParams.get("offset"), "100");
    assert.equal(urls[2].searchParams.get("summaryOnly"), "true");
    assert.equal(urls[2].searchParams.get("countOnly"), "false");
    assert.equal(urls[3].searchParams.get("itemIds"), "file-a"); // Duplicate owners are deduplicated.
});

test("expanding a saved anchor requests only that exact check with full evidence", async () => {
    const { urls, fetcher } = requests();
    const result = await loadHealthDetails("saved-result", true, new AbortController().signal, fetcher);
    assert.equal(result.id, "saved-result");
    assert.equal(urls.length, 1);
    assert.equal(urls[0].searchParams.get("resultId"), "saved-result");
    assert.equal(urls[0].searchParams.get("repairedOnly"), "true");
    assert.equal(urls[0].searchParams.get("includeStats"), "false");
    assert.equal(urls[0].searchParams.has("summaryOnly"), false);
});

test("missing details and failed requests do not appear as an empty successful check", async () => {
    const signal = new AbortController().signal;
    await assert.rejects(loadHealthDetails("gone", false, signal, async () => Response.json({ items: [] })), /no longer available/);
    await assert.rejects(loadHealthSnapshot(options, signal, async () => new Response(null, { status: 500 })), /500/);
});

test("empty lists skip recovery lookups and cancellation is passed through", async () => {
    const controller = new AbortController();
    let calls = 0;
    await loadHealthSnapshot(options, controller.signal, async (_input, init) => {
        calls++;
        assert.equal(init?.signal, controller.signal);
        return Response.json({ items: [], stats: [], totalCount: 0 });
    });
    assert.equal(calls, 2);
    controller.abort();
    await assert.rejects(loadHealthDetails("cancelled", false, controller.signal, async (_input, init) => {
        init?.signal?.throwIfAborted();
        return Response.json({ items: [] });
    }), { name: "AbortError" });
});

test("recheck feedback resolves completed and cancelled runs even when active progress was never observed", async () => {
    const runs: RecheckRun[] = [
        { davItemId: "quick", runId: "quick-run", state: "Pending" },
        { davItemId: "cancelled", runId: "cancelled-run", state: "Pending" },
    ];
    const result = await loadRecheckProgress(runs, new AbortController().signal, async input => {
        assert.equal(new URL(String(input), "http://test").searchParams.get("runIds"), "quick-run,cancelled-run");
        return Response.json({ activeJob: null, jobs: [
            { ...runs[0], state: "Completed" }, { ...runs[1], state: "Cancelled" },
        ] });
    });
    assert.equal(result.progress.activeJob, null);
    assert.deepEqual(reconcilePendingRechecks(runs, result.requestedRunIds, result.jobs), []);
});

test("recheck polling batches large selections and keeps every still-pending run", async () => {
    const runs = Array.from({ length: 205 }, (_, index) => ({
        davItemId: `file-${index}`, runId: `run-${index}`, state: "Pending",
    }));
    const requests: string[][] = [];
    const result = await loadRecheckProgress(runs, new AbortController().signal, async input => {
        const url = new URL(String(input), "http://test");
        assert.equal(url.searchParams.get("progressOnly"), "true");
        const ids = url.searchParams.get("runIds")!.split(",");
        assert.deepEqual(url.searchParams.get("itemIds")!.split(","),
            runs.filter(run => ids.includes(run.runId)).map(run => run.davItemId));
        requests.push(ids);
        return Response.json({ activeJob: null, jobs: runs.filter(run => ids.includes(run.runId)) });
    });
    assert.deepEqual(requests.map(ids => ids.length), [100, 100, 5]);
    assert.equal(new Set(requests.flat()).size, 205);
    assert.equal(reconcilePendingRechecks(runs, result.requestedRunIds, result.jobs), runs);
});

test("older recheck responses cannot clear newer requests and missing runs stop pending feedback", () => {
    const previous = { davItemId: "file", runId: "old", state: "Pending" };
    const latest = { ...previous, runId: "new" };
    const other = { davItemId: "other", runId: "other-run", state: "Pending" };
    const current = mergePendingRechecks([previous, other], [latest]);
    assert.deepEqual(current, [latest, other]);
    assert.equal(reconcilePendingRechecks(current, [previous.runId], []), current);
    assert.deepEqual(reconcilePendingRechecks(current, [latest.runId], []), [other]);
});

test("idle progress polling does not request history, and failed polling cannot imply completion", async () => {
    await loadRecheckProgress([], new AbortController().signal, async input => {
        assert.equal(String(input), "/api/health-rechecks?progressOnly=true");
        return Response.json({ activeJob: null, jobs: [] });
    });
    await assert.rejects(loadRecheckProgress([{ davItemId: "file", runId: "run", state: "Pending" }],
        new AbortController().signal, async () => new Response(null, { status: 503 })), /Progress unavailable/);
});
