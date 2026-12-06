import { Link } from "react-router";
import styles from "./live-tiles.module.css";
import { formatBytes, formatNumber } from "../../utils/format";

export type LiveTilesProps = {
    tiles: {
        activeReads: number,
        articlesPerMinute: number,
        errorsPerMinute: number,
        missingPerMinute: number,
        bytesServedPerMinute: number,
        bytesFetchedPerMinute: number,
    },
}

export function LiveTiles({ tiles }: LiveTilesProps) {
    const servedPerSec = tiles.bytesServedPerMinute / 60;
    const fetchedPerSec = tiles.bytesFetchedPerMinute / 60;
    const faultSub = tiles.missingPerMinute > 0
        ? `last min · ${formatNumber(tiles.missingPerMinute)} not found`
        : "last minute (excludes 430)";

    return (
        <div className={styles.grid}>
            <Tile
                label="Active reads"
                value={tiles.activeReads.toString()}
                sub="live · rolling 60s"
                accent={tiles.activeReads > 0 ? "live" : undefined}
                to="/playback"
            />
            <Tile
                label="Usenet throughput"
                value={`${formatBytes(fetchedPerSec)}/s`}
                sub={`${formatNumber(tiles.articlesPerMinute)} attempts / min`}
            />
            <Tile
                label="Client throughput"
                value={`${formatBytes(servedPerSec)}/s`}
                sub={`${formatBytes(tiles.bytesServedPerMinute)} / min`}
            />
            <Tile
                label="Fetch faults"
                value={formatNumber(tiles.errorsPerMinute)}
                sub={faultSub}
                accent={tiles.errorsPerMinute > 0 ? "danger" : undefined}
                to={tiles.errorsPerMinute > 0 ? "/logs?levels=Warning,Error,Fatal" : undefined}
            />
        </div>
    );
}

function Tile({ label, value, sub, accent, to }: {
    label: string,
    value: string,
    sub?: string,
    accent?: "live" | "danger",
    to?: string,
}) {
    const cls = `${styles.tile} ${accent === "live" ? styles.tileLive : ""} ${accent === "danger" ? styles.tileDanger : ""} ${to ? styles.tileLink : ""}`;
    const body = (
        <>
            <div className={styles.label}>{label}</div>
            <div className={styles.value}>{value}</div>
            {sub && <div className={styles.sub}>{sub}</div>}
        </>
    );
    if (to) {
        return <Link to={to} className={cls}>{body}</Link>;
    }
    return <div className={cls}>{body}</div>;
}
