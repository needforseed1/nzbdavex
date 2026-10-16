import React from "react";

export type HealthAction = "check" | "retry" | "replacement" | "remove";

export function HealthActionIcon({ action, size = 18 }: { action: HealthAction; size?: number }) {
    return <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor"
        strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
        {action === "check" && <>
            <path d="M22 11.1V12a10 10 0 1 1-5.9-9.1" />
            <path d="m22 4-10 10-3-3" />
        </>}
        {action === "retry" && <>
            <path d="M20 7h-5m5 0V2M4 17h5m-5 0v5" />
            <path d="M20 7a9 9 0 0 0-15-2M4 17a9 9 0 0 0 15 2" />
        </>}
        {action === "remove" && <>
            <path d="M3 6h18M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2" />
            <path d="M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6M10 11v6M14 11v6" />
        </>}
        {action === "replacement" &&
            <path d="M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.77-3.77a6 6 0 0 1-7.94 7.94l-6.91 6.91a2.12 2.12 0 0 1-3-3l6.91-6.91a6 6 0 0 1 7.94-7.94L14.7 6.3Z" />}
    </svg>;
}
