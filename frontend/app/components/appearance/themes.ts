export const themes = [
    { id: "graphite", name: "Graphite", description: "The original. Quiet charcoal and clean white.", base: "#0a0a0a", surface: "#161616", accent: "#fafafa" },
    { id: "catppuccin", name: "Catppuccin Mocha", description: "Soft mauve, pastel accents, and a cozy midnight base.", base: "#1e1e2e", surface: "#313244", accent: "#cba6f7" },
    { id: "tidal", name: "Tidal", description: "Deep ocean blues with a fresh sea-glass accent.", base: "#0b1720", surface: "#162c39", accent: "#72d6ce" },
    { id: "ember", name: "Ember", description: "Warm charcoal, copper, and a little golden-hour glow.", base: "#1b1513", surface: "#302521", accent: "#f0b482" },
] as const;
export type ThemeId = typeof themes[number]["id"];
export const themeStorageKey = "davex.theme";
export function isThemeId(value: unknown): value is ThemeId {
    return themes.some(theme => theme.id === value);
}
export function applyTheme(id: ThemeId) {
    document.documentElement.dataset.theme = id;
    document.querySelector('meta[name="theme-color"]')?.setAttribute("content", themes.find(theme => theme.id === id)!.base);
}
/** Reapply the browser preference after React mounts or recovers hydration. */
export function restoreTheme() {
    try {
        const saved = localStorage.getItem(themeStorageKey);
        applyTheme(isThemeId(saved) ? saved : "graphite");
    } catch {
        // Storage restrictions must not prevent the application from mounting.
    }
}
// Runs before styles paint; storage can be unavailable in private/locked-down browsers.
export const themeInitScript = `try{var t=localStorage.getItem(${JSON.stringify(themeStorageKey)});var themes=${JSON.stringify(themes)};var theme=themes.find(function(x){return x.id===t});if(theme){document.documentElement.dataset.theme=theme.id;document.querySelector('meta[name="theme-color"]').setAttribute('content',theme.base)}}catch(e){}`;
