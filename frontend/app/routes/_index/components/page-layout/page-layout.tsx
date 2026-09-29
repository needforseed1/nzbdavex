import { useCallback, useEffect, useState } from "react";
import styles from "./page-layout.module.css";
import { useNavigation } from "react-router";

export type PageLayoutProps = {
    topNavComponent: (props: RequiredTopNavProps) => React.ReactNode,
    version?: string,
    leftNavChild: React.ReactNode,
    bodyChild: React.ReactNode,
    isLoading?: boolean,
}

export type RequiredTopNavProps = {
    isHamburgerMenuOpen: boolean,
    onHamburgerMenuClick: () => void,
    version?: string,
}

export function PageLayout(props: PageLayoutProps) {
    // data
    const [isHamburgerMenuOpen, setIsHamburgerMenuOpen] = useState(false);
    const isNavigating = Boolean(useNavigation().location);

    // close hamburger-menu when done navigating
    useEffect(() => {
        !isNavigating && setIsHamburgerMenuOpen(false);
    }, [isNavigating, setIsHamburgerMenuOpen]);

    // events
    const onHamburgerMenuClick = useCallback(function () {
        setIsHamburgerMenuOpen(!isHamburgerMenuOpen)
    }, [setIsHamburgerMenuOpen, isHamburgerMenuOpen]);

    const onBodyClick = useCallback(function () {
        setIsHamburgerMenuOpen(false);
    }, [setIsHamburgerMenuOpen]);

    let containerClassName = styles["container"];
    if (isHamburgerMenuOpen) containerClassName += " " + styles["hamburger-open"];

    return (
        <>
            <div className={containerClassName}>
                {props.isLoading &&
                    <div className={styles["nav-progress"]} role="progressbar" aria-label="Loading page" />
                }
                <div className={styles["top-navigation"]}>
                    <props.topNavComponent
                        isHamburgerMenuOpen={isHamburgerMenuOpen}
                        onHamburgerMenuClick={onHamburgerMenuClick}
                        version={props.version} />
                </div>
                <div className={styles["page"]}>
                    <div className={styles["left-navigation"]}>
                        {props.leftNavChild}
                    </div>
                    <div className={styles["body"]} onClick={onBodyClick} aria-busy={props.isLoading || undefined}>
                        {props.bodyChild}
                    </div>
                </div>
            </div>
        </>
    );
}
