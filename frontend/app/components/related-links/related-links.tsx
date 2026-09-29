import { Link } from "react-router";
import styles from "./related-links.module.css";
import { classNames } from "~/utils/styling";

export type RelatedLink = {
    label: string,
    to: string | null | undefined,
    title?: string,
};

/** A compact row of links to the same record on other troubleshooting pages. */
export function RelatedLinks({ links, className }: { links: RelatedLink[], className?: string }) {
    const available = links.filter((link): link is RelatedLink & { to: string } => !!link.to);
    if (available.length === 0) return null;
    return (
        <nav className={classNames([styles.related, className])} aria-label="Related pages">
            <span className={styles.label}>Open in</span>
            {available.map(link => (
                <Link key={link.label} to={link.to} className={styles.link} title={link.title}
                    onClick={event => event.stopPropagation()}>
                    {link.label}
                </Link>
            ))}
        </nav>
    );
}
