import React, { type ReactNode } from "react";
import { Button } from "react-bootstrap";

export function RecoveryActions({ newRecoveryResultId, recovery, busy, onRecover, className, retryChildren, children }: {
    newRecoveryResultId: string | null;
    recovery?: { resultId: string; canRetry: boolean };
    busy: boolean;
    onRecover: (resultId: string) => void;
    className?: string;
    retryChildren?: ReactNode;
    children: ReactNode;
}) {
    return <>
        {recovery?.canRetry && <Button size="sm" variant="secondary" className={className}
            aria-label="Retry replacement" title="Retry replacement" disabled={busy}
            onClick={() => onRecover(recovery.resultId)}>
            {retryChildren ?? "Retry replacement"}
        </Button>}
        {(!recovery?.canRetry || !!newRecoveryResultId) && <Button size="sm" variant="secondary"
            className={className} aria-label="Find replacement"
            title={newRecoveryResultId ? "Find replacement in Arr" : "No files currently available for replacement"}
            disabled={busy || !newRecoveryResultId}
            onClick={() => newRecoveryResultId && onRecover(newRecoveryResultId)}>
            {children}
        </Button>}
    </>;
}
