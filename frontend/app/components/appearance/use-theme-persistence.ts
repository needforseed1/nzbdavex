import { useLayoutEffect } from "react";
import { restoreTheme } from "./themes";

/** Hydration recovery may replace the html node modified by the early script. */
export function useThemePersistence() {
    useLayoutEffect(() => {
        restoreTheme();
    }, []);
}
