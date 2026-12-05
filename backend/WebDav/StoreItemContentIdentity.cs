using NWebDav.Server.Stores;

namespace NzbWebDAV.WebDav;

/// <summary>
/// Resolves the backing DavItem identity for any mounted WebDAV/HTTP file item,
/// covering both /.ids links and direct /content paths.
/// </summary>
internal static class StoreItemContentIdentity
{
    internal static (Guid? DavItemId, Guid? HistoryItemId, string? FriendlyName) Resolve(IStoreItem item) => item switch
    {
        DatabaseStoreIdFile id => (id.DavItemId, id.HistoryItemId, id.FriendlyName),
        DatabaseStoreNzbFile nzb => (nzb.DavItem.Id, nzb.DavItem.HistoryItemId, nzb.DavItem.Name),
        DatabaseStoreRarFile rar => (rar.DavItem.Id, rar.DavItem.HistoryItemId, rar.DavItem.Name),
        DatabaseStoreMultipartFile multi => (multi.DavItem.Id, multi.DavItem.HistoryItemId, multi.DavItem.Name),
        _ => (null, null, null),
    };
}
