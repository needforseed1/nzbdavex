import { useEffect, useState, type CSSProperties } from "react";
import { applyTheme, isThemeId, themes, themeStorageKey, type ThemeId } from "./themes";
import "./appearance.css";

export function Appearance() {
    const [selected, setSelected] = useState<ThemeId>("graphite");
    const [storageError, setStorageError] = useState(false);
    useEffect(() => {
        const current = document.documentElement.dataset.theme;
        if (isThemeId(current)) setSelected(current);
        const sync = (event: StorageEvent) => {
            if (event.key !== themeStorageKey && event.key !== null) return;
            const id = isThemeId(event.newValue) ? event.newValue : "graphite";
            applyTheme(id);
            setSelected(id);
        };
        window.addEventListener("storage", sync);
        return () => window.removeEventListener("storage", sync);
    }, []);
    function select(id: ThemeId) {
        applyTheme(id);
        setSelected(id);
        try { localStorage.setItem(themeStorageKey, id); setStorageError(false); }
        catch { setStorageError(true); }
    }
    return <section className="appearance">
        <h2>Make yourself at home.</h2>
        <p>Choose a palette for davex. Changes apply instantly and are remembered in this browser.</p>
        <div className="theme-grid" role="group" aria-label="Color theme">
            {themes.map(theme => <button key={theme.id} type="button" className="theme-card"
                aria-pressed={selected === theme.id} onClick={() => select(theme.id)}
                style={{ "--preview-base": theme.base, "--preview-surface": theme.surface, "--preview-accent": theme.accent } as CSSProperties}>
                <span className="theme-preview" aria-hidden="true">
                    <span className="theme-preview-sidebar"><img src="/logo.png?v=8" alt="" /><i /><i /><i /></span>
                    <span className="theme-preview-content"><span className="theme-preview-heading" /><span className="theme-preview-tiles"><i /><i /><i /></span><span className="theme-preview-chart"><i /><i /><i /><i /><i /><i /><i /><i /></span></span>
                </span>
                <span className="theme-card-title">{theme.name}<span className="theme-check" aria-hidden="true">{selected === theme.id ? "✓" : ""}</span></span>
                <span className="theme-card-description">{theme.description}</span>
            </button>)}
        </div>
        <p className="theme-feedback" role="status">{storageError ? "Theme applied. Browser storage is unavailable, so this choice may reset on reload." : `${themes.find(theme => theme.id === selected)!.name} selected.`}</p>
    </section>;
}
