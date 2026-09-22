import React, { useState } from "react";
import { Alert, Button, ButtonGroup, Modal, ToggleButton } from "react-bootstrap";
import { initialRecoverySelection, recoveryRequest,
    type RecoveryPreview, type RecoveryScope } from "../recovery-selection";

export function RecoveryScopeDetails({ preview, season }: { preview: RecoveryPreview; season: boolean }) {
    return <>
        <p className="mt-3 mb-1"><strong>{preview.damagedEpisodes} / {preview.totalEpisodes} remaining episodes in the original NZB have confirmed missing articles.</strong></p>
        <p className="small">{preview.name}</p>
        <Alert variant="warning">
            {season ? <>
                <strong>Replace the entire Arr season.</strong>{" "}
                All imported files for this season will be deleted before searching for a replacement,
                including healthy episodes, previously confirmed replacements, and files from other NZBs.
                The original NZB count above does not limit this deletion; more episodes may be affected.
            </> : <>
                <strong>Replace the selected damaged episodes.</strong>{" "}
                Their imported library files are deleted before searching for replacements.
            </>}
            {" "}If no eligible replacement is found, the deleted files remain unavailable.
            {preview.savedScope && <> This retry keeps the previously saved deletion scope.</>}
        </Alert>
    </>;
}

export function RecoveryModal({ preview, onClose, onRecovered }: {
    preview: RecoveryPreview; onClose: () => void; onRecovered: () => void;
}) {
    const [scope, setScope] = useState<RecoveryScope>(preview.savedScope ?? "episode");
    const [error, setError] = useState<string | null>(null);
    const [submitting, setSubmitting] = useState(false);
    const request = recoveryRequest(preview, scope, initialRecoverySelection(preview));
    const season = scope === "season-pack";
    const retry = !!preview.savedScope;

    const submit = async () => {
        if (!request || submitting) return;
        setSubmitting(true); setError(null);
        try {
            const response = await fetch("/api/health-recoveries", {
                method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(request),
            });
            const result = await response.json();
            if (!response.ok || result.status !== true) throw new Error(result.error || "Recovery request failed.");
            onRecovered();
        } catch (e) {
            setError(e instanceof Error ? e.message : "Recovery request failed.");
            setSubmitting(false);
        }
    };

    return <Modal show onHide={() => !submitting && onClose()} centered
        backdrop={submitting ? "static" : true} keyboard={!submitting} aria-labelledby="repair-modal-title">
        <Modal.Header closeButton={!submitting}>
            <Modal.Title id="repair-modal-title">{retry ? "Retry replacement" : "Repair season"}</Modal.Title>
        </Modal.Header>
        <Modal.Body aria-busy={submitting}>
            {error && <Alert variant="danger">{error}</Alert>}
            <ButtonGroup className="w-100" aria-label="Replacement scope">
                <ToggleButton type="radio" id="repair-scope-episodes" name="repair-scope" value="episode"
                    variant={season ? "outline-secondary" : "secondary"} checked={!season}
                    disabled={submitting || retry} onChange={() => setScope("episode")}>
                    Damaged episodes
                </ToggleButton>
                <ToggleButton type="radio" id="repair-scope-season" name="repair-scope" value="season-pack"
                    variant={season ? "secondary" : "outline-secondary"} checked={season}
                    disabled={submitting || retry || !preview.canReplaceSeason} onChange={() => setScope("season-pack")}>
                    Entire season
                </ToggleButton>
            </ButtonGroup>
            <RecoveryScopeDetails preview={preview} season={season} />
        </Modal.Body>
        <Modal.Footer>
            <Button variant="secondary" disabled={submitting} onClick={onClose}>Cancel</Button>
            <Button variant="danger" disabled={submitting || !request} onClick={submit}>
                {submitting ? "Starting…" : season ? retry ? "Retry entire season replacement" : "Replace entire season"
                    : retry ? "Retry replacement" : "Replace damaged episodes"}
            </Button>
        </Modal.Footer>
    </Modal>;
}
