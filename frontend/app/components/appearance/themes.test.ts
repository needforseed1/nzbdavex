import assert from "node:assert/strict";
import test from "node:test";
import { runInNewContext } from "node:vm";
import { restoreTheme, themeInitScript, themes, themeStorageKey } from "./themes";

function themeDocument() {
    let color = "#0a0a0a";
    return {
        documentElement: { dataset: {} as Record<string, string> },
        querySelector: () => ({ setAttribute: (_name: string, value: string) => { color = value; } }),
        color: () => color,
    };
}

function withBrowser(document: ReturnType<typeof themeDocument>, localStorage: { getItem: (key: string) => string | null }, run: () => void) {
    const originalDocument = Object.getOwnPropertyDescriptor(globalThis, "document");
    const originalStorage = Object.getOwnPropertyDescriptor(globalThis, "localStorage");
    Object.defineProperty(globalThis, "document", { configurable: true, value: document });
    Object.defineProperty(globalThis, "localStorage", { configurable: true, value: localStorage });
    try { run(); }
    finally {
        for (const [name, original] of [["document", originalDocument], ["localStorage", originalStorage]] as const) {
            if (original) Object.defineProperty(globalThis, name, original);
            else Reflect.deleteProperty(globalThis, name);
        }
    }
}

test("each saved theme is restored after the document is rebuilt", () => {
    for (const theme of themes) {
        const storage = { getItem: (key: string) => { assert.equal(key, themeStorageKey); return theme.id; } };
        const initial = themeDocument();
        runInNewContext(themeInitScript, { document: initial, localStorage: storage });
        assert.equal(initial.documentElement.dataset.theme, theme.id);
        const rebuilt = themeDocument();
        withBrowser(rebuilt, storage, restoreTheme);
        assert.equal(rebuilt.documentElement.dataset.theme, theme.id);
        assert.equal(rebuilt.color(), theme.base);
    }
});

test("missing or invalid saved themes fall back to Graphite", () => {
    for (const saved of [null, "unknown", "<script>"]) {
        const document = themeDocument();
        withBrowser(document, { getItem: () => saved }, restoreTheme);
        assert.equal(document.documentElement.dataset.theme, "graphite");
        assert.equal(document.color(), "#0a0a0a");
    }
});

test("blocked storage does not crash startup or erase an applied theme", () => {
    const document = themeDocument();
    document.documentElement.dataset.theme = "ember";
    withBrowser(document, { getItem: () => { throw new Error("Storage blocked"); } }, () => {
        assert.doesNotThrow(restoreTheme);
    });
    assert.equal(document.documentElement.dataset.theme, "ember");
});
