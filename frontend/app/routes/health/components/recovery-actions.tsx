import React from "react";
import { Button } from "react-bootstrap";

export function RecoveryActions({ newRecoveryResultId, recovery, busy, onRecover, className }: {
    newRecoveryResultId: string | null;
    recovery?: { resultId: string; canRetry: boolean };
    busy: boolean;
    onRecover: (resultId: string) => void;
    className?: string;
}) {
    return <>
        {recovery?.canRetry && <Button size="sm" variant="secondary" className={className}
            title="Search Arr for a replacement again" disabled={busy}
            onClick={() => onRecover(recovery.resultId)}>
            Retry repair
        </Button>}
        {(!recovery?.canRetry || !!newRecoveryResultId) && <Button size="sm" variant="secondary"
            className={className}
            title={newRecoveryResultId ? "Find a replacement in Arr" : recovery ? "An existing repair prevents another search. Expand the row for details." : "No files currently available for replacement"}
            disabled={busy || !newRecoveryResultId}
            onClick={() => newRecoveryResultId && onRecover(newRecoveryResultId)}>
            Repair
        </Button>}
    </>;
}
