import { useSearchParams } from "react-router";
import { HISTORY_ITEM_PARAM, isHistoryItemId } from "~/utils/deep-links";
import type { Route } from "./+types/route";
import styles from "./route.module.css"
import { backendClient, type HistorySlot, type QueueSlot } from "~/clients/backend-client.server";
import { HistoryTable } from "./components/history-table/history-table";
import { QueueTable } from "./components/queue-table/queue-table";
import { useState, useRef, useEffect, useCallback } from "react";
import { useHistoryEvents, useQueueEvents } from "./controllers/events-controller";
import { initializeQueueHistoryWebsocket } from "./controllers/websocket-controller";
import { initializeUploadController } from "./controllers/nzb-upload-controller";
import { useQueueDropzone } from "./controllers/dropzone-controller";
import {
    HISTORY_CATEGORY_PARAM,
    historyCategoryOptions,
    historyCategorySearchParams,
    normalizeHistoryCategory,
    STREAMING_HISTORY_CATEGORIES,
} from "./history-category-filter";

const pageSize = 100;

function parsePage(value: string | null): number {
    const page = parseInt(value ?? "1", 10);
    return Number.isFinite(page) && page > 0 ? page : 1;
}

export async function loader({ request }: Route.LoaderArgs) {
    const url = new URL(request.url);
    const queuePage = parsePage(url.searchParams.get("qp"));
    const historyPage = parsePage(url.searchParams.get("hp"));
    const historyCategory = normalizeHistoryCategory(url.searchParams.get(HISTORY_CATEGORY_PARAM));
    // Links from other pages can narrow history to one item.
    const rawHistoryItemId = url.searchParams.get(HISTORY_ITEM_PARAM);
    const historyItemId = isHistoryItemId(rawHistoryItemId) ? rawHistoryItemId : null;
    const queuePromise = backendClient.getQueue(pageSize, (queuePage - 1) * pageSize);
    const historyPromise = historyItemId
        ? backendClient.getHistory(1, 0, null, [historyItemId])
        : backendClient.getHistory(
            pageSize,
            (historyPage - 1) * pageSize,
            historyCategory,
        );
    const configPromise = backendClient.getConfig(["api.categories", "api.manual-category"])
    const queue = await queuePromise;
    const history = await historyPromise;
    const config = await configPromise;
    const categoriesValue = config
        .find(x => x.configName === "api.categories")
        ?.configValue ?? "uncategorized,audio,software,tv,movies";
    const manualCategory = config
        .find(x => x.configName === "api.manual-category")
        ?.configValue ?? "uncategorized";
    let categories = categoriesValue.split(',').map(x => x.trim());
    if (!categories.includes(manualCategory)) {
        categories = [manualCategory, ...categories];
    }
    const historyFilterCategories = historyCategoryOptions(
        [
            ...categories,
            ...STREAMING_HISTORY_CATEGORIES,
            ...(history?.categories ?? []),
        ],
        historyCategory,
    );
    const hasHistory = (history?.categories?.length ?? 0) > 0
        || (history?.noofslots ?? 0) > 0
        || historyCategory !== null
        || historyItemId !== null;

    return {
        queueSlots: queue?.slots || [],
        historySlots: history?.slots || [],
        totalQueueCount: queue?.noofslots || 0,
        totalHistoryCount: history?.noofslots || 0,
        categories: categories,
        historyFilterCategories: historyFilterCategories,
        hasHistory: hasHistory,
        manualCategory: manualCategory,
        historyCategory: historyCategory,
        historyItemId: historyItemId,
        queuePage: queuePage,
        historyPage: historyPage,
        pageSize: pageSize,
    }
}

export default function Queue(props: Route.ComponentProps) {
    const {
        pageSize,
        queuePage,
        historyPage,
        totalQueueCount,
        totalHistoryCount,
        historyCategory,
        historyItemId,
    } = props.loaderData;
    const [queueSlots, setQueueSlots] = useState<PresentationQueueSlot[]>(props.loaderData.queueSlots);
    const [historySlots, setHistorySlots] = useState<PresentationHistorySlot[]>(props.loaderData.historySlots);
    const [uploadingFiles, setUploadingFiles] = useState<UploadingFile[]>([]);
    const uploadQueueRef = useRef<UploadingFile[]>([]);
    const manualCategoryRef = useRef<string>(props.loaderData.manualCategory);
    const isUploadingRef = useRef(false);
    const [, setSearchParams] = useSearchParams();

    useEffect(() => { setQueueSlots(props.loaderData.queueSlots); }, [props.loaderData.queueSlots]);
    useEffect(() => { setHistorySlots(props.loaderData.historySlots); }, [props.loaderData.historySlots]);

    const queueTotalPages = Math.max(1, Math.ceil(totalQueueCount / pageSize));
    const historyTotalPages = Math.max(1, Math.ceil(totalHistoryCount / pageSize));
    const isQueueLive = queuePage === 1;
    const isHistoryLive = historyPage === 1 && !historyItemId;

    const setPageParam = useCallback((key: string, page: number) => {
        setSearchParams(prev => {
            const next = new URLSearchParams(prev);
            next.set(key, String(page));
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);
    const onQueuePageSelected = useCallback((page: number) => setPageParam("qp", page), [setPageParam]);
    const onHistoryPageSelected = useCallback((page: number) => setPageParam("hp", page), [setPageParam]);
    const onHistoryCategoryChanged = useCallback((category: string) => {
        setSearchParams(
            prev => historyCategorySearchParams(prev, normalizeHistoryCategory(category)),
            { preventScrollReset: true },
        );
    }, [setSearchParams]);
    const onShowAllHistory = useCallback(() => {
        setSearchParams(prev => {
            const next = new URLSearchParams(prev);
            next.delete(HISTORY_ITEM_PARAM);
            return next;
        }, { preventScrollReset: true });
    }, [setSearchParams]);

    const combinedQueueSlots = isQueueLive
        ? [...uploadingFiles.map(file => file.queueSlot), ...queueSlots]
        : queueSlots;

    // queue/history events
    const queueEvents = useQueueEvents(setUploadingFiles, setQueueSlots, uploadQueueRef, pageSize);
    const historyEvents = useHistoryEvents(setHistorySlots, pageSize, historyCategory);

    // websocket
    initializeQueueHistoryWebsocket(queueEvents, historyEvents, isQueueLive, isHistoryLive);

    // uploads
    const dropzone = useQueueDropzone(setUploadingFiles, uploadQueueRef, manualCategoryRef);
    initializeUploadController(isUploadingRef, uploadQueueRef, uploadingFiles, setUploadingFiles);

    // view
    return (
        <div className={styles.container}>

            {/* queue */}
            <div className={styles.queueContainer}>
                <div className={styles.dropzone} {...dropzone.getRootProps()}>
                    {dropzone.isDragActive && <div className={styles.activeDropzone} />}
                    <input {...dropzone.getInputProps()} />
                    <QueueTable
                        queueSlots={combinedQueueSlots}
                        totalQueueCount={props.loaderData.totalQueueCount + uploadingFiles.length}
                        pageNumber={queuePage}
                        totalPages={queueTotalPages}
                        isLive={isQueueLive}
                        onPageSelected={onQueuePageSelected}
                        categories={props.loaderData.categories}
                        manualCategoryRef={manualCategoryRef}
                        onIsSelectedChanged={queueEvents.onSelectQueueSlots}
                        onIsRemovingChanged={queueEvents.onRemovingQueueSlots}
                        onRemoved={queueEvents.onRemoveQueueSlots}
                        onUploadClicked={dropzone.open}
                    />
                </div>
            </div>

            {/* history */}
            {props.loaderData.hasHistory &&
                <HistoryTable
                    historySlots={historySlots}
                    totalHistoryCount={props.loaderData.totalHistoryCount}
                    pageNumber={historyPage}
                    totalPages={historyTotalPages}
                    isLive={isHistoryLive}
                    onPageSelected={onHistoryPageSelected}
                    filterCategories={props.loaderData.historyFilterCategories}
                    selectedCategory={historyCategory}
                    onCategoryChanged={onHistoryCategoryChanged}
                    focusedItemId={historyItemId}
                    onShowAll={onShowAllHistory}
                    onIsSelectedChanged={historyEvents.onSelectHistorySlots}
                    onIsRemovingChanged={historyEvents.onRemovingHistorySlots}
                    onRemoved={historyEvents.onRemoveHistorySlots}
                />
            }
        </div >
    );
}

export type PresentationHistorySlot = HistorySlot & {
    isSelected?: boolean,
    isRemoving?: boolean,
}

export type PresentationQueueSlot = QueueSlot & {
    isUploading?: boolean,
    isSelected?: boolean,
    isRemoving?: boolean,
    error?: string,
}

export type UploadingFile = {
    file: File,
    queueSlot: PresentationQueueSlot,
}
