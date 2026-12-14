import { useCallback, useEffect } from "react";
import type { HistoryEvents, QueueEvents } from "./events-controller";
import { connectWebsocket, receiveMessage } from "~/utils/websocket-util";

const topicNames = {
    queueItemStatus: 'qs',
    queueItemPercentage: 'qp',
    queueItemHealthPercentage: 'qhp',
    queueItemProviders: 'qpv',
    queueItemRecoveryNotice: 'qrn',
    queueItemAdded: 'qa',
    queueItemRemoved: 'qr',
    historyItemAdded: 'ha',
    historyItemRemoved: 'hr',
    healthItemStatus: 'hs',
};

const topicSubscriptions = {
    [topicNames.queueItemStatus]: 'state',
    [topicNames.queueItemPercentage]: 'state',
    [topicNames.queueItemHealthPercentage]: 'state',
    [topicNames.queueItemProviders]: 'state',
    [topicNames.queueItemRecoveryNotice]: 'state',
    [topicNames.queueItemAdded]: 'event',
    [topicNames.queueItemRemoved]: 'event',
    [topicNames.historyItemAdded]: 'event',
    [topicNames.historyItemRemoved]: 'event',
    [topicNames.healthItemStatus]: 'state',
};

export function initializeQueueHistoryWebsocket(
    queueEvents: QueueEvents,
    historyEvents: HistoryEvents,
    isQueueLive: boolean,
    isHistoryLive: boolean,
    onHealthItemStatus?: (itemId: string) => void,
) {
    const onWebsocketMessage = useCallback((topic: string, message: string) => {
        if (topic == topicNames.queueItemAdded) {
            if (isQueueLive) queueEvents.onAddQueueSlot(JSON.parse(message));
        }
        else if (topic == topicNames.queueItemRemoved) {
            if (isQueueLive) queueEvents.onRemoveQueueSlots(new Set<string>(message.split(',')));
        }
        else if (topic == topicNames.queueItemStatus)
            queueEvents.onChangeQueueSlotStatus(message);
        else if (topic == topicNames.queueItemPercentage)
            queueEvents.onChangeQueueSlotPercentage(message);
        else if (topic == topicNames.queueItemHealthPercentage)
            queueEvents.onChangeQueueSlotHealthPercentage(message);
        else if (topic == topicNames.queueItemProviders)
            queueEvents.onChangeQueueSlotProviders(message);
        else if (topic == topicNames.queueItemRecoveryNotice)
            queueEvents.onChangeQueueSlotRecoveryNotice(message);
        else if (topic == topicNames.historyItemAdded) {
            if (isHistoryLive) historyEvents.onAddHistorySlot(JSON.parse(message));
        }
        else if (topic == topicNames.historyItemRemoved) {
            if (isHistoryLive) historyEvents.onRemoveHistorySlots(new Set<string>(message.split(',')));
        }
        else if (topic == topicNames.healthItemStatus) {
            const itemId = message.split('|')[0];
            if (itemId) onHealthItemStatus?.(itemId);
        }
    }, [
        queueEvents,
        historyEvents,
        isQueueLive,
        isHistoryLive,
        onHealthItemStatus,
    ]);

    useEffect(() => {
        return connectWebsocket((ws) => {
            ws.onmessage = receiveMessage(onWebsocketMessage);
            ws.onopen = () => { ws.send(JSON.stringify(topicSubscriptions)); }
        });
    }, [onWebsocketMessage]);
}
