import { useEffect, useState, type ComponentProps } from "react";
import { Alert, Button } from "react-bootstrap";
import type { HealthCheckResult } from "~/clients/backend-client.server";
import { loadHealthDetails } from "../health-data";
import { HealthResultDetails } from "./health-result-details";
import { RelatedLinks } from "~/components/related-links/related-links";
import { filesFolderLink, logsLink, mountedNzbName } from "~/utils/deep-links";

export function HealthResultExpansion(props: ComponentProps<typeof HealthResultDetails> & { revision: number }) {
    const { item, replaced, revision, id } = props;
    const [loaded, setLoaded] = useState<HealthCheckResult | null>(null);
    const [error, setError] = useState<string | null>(null);
    const [retry, setRetry] = useState(0);

    useEffect(() => {
        const controller = new AbortController();
        let timer: ReturnType<typeof setTimeout>;
        const update = () => {
            setError(null);
            loadHealthDetails(item.id, replaced, AbortSignal.any([controller.signal, AbortSignal.timeout(30000)]))
                .then(result => { if (!controller.signal.aborted) setLoaded(result); })
                .catch(error => {
                    if (!controller.signal.aborted) setError(error instanceof Error ? error.message : "Could not load details.");
                })
                .finally(() => {
                    // Catch missed events while this row is open, without polling hidden diagnostics.
                    if (!controller.signal.aborted) timer = setTimeout(update, 30000);
                });
        };
        update();
        return () => { controller.abort(); clearTimeout(timer); };
    }, [item.id, item.latestCheck?.id, replaced, revision, retry]);

    const details = loaded?.id === item.id ? loaded : null;
    return <div id={id}>
        <RelatedLinks className="m-2" links={[
            { label: "Files", to: replaced ? null : filesFolderLink(item.path), title: "Open the folder in Files" },
            { label: "Logs", to: logsLink(mountedNzbName(item.path)), title: "Log entries that mention this NZB" },
        ]} />
        {error && <Alert variant="warning" className="mb-2">
            {error}{" "}<Button size="sm" variant="outline-secondary" onClick={() => setRetry(value => value + 1)}>Retry loading details</Button>
        </Alert>}
        {details ? <HealthResultDetails {...props} id={`${id}-content`} item={details} />
            : !error && <p className="m-2" role="status">Loading details…</p>}
    </div>;
}
