using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Queue.PostProcessors;

public class RenameDuplicatesPostProcessor(DavDatabaseClient dbClient)
{
    public void RenameDuplicates()
    {
        var entries = dbClient.Ctx.ChangeTracker.Entries<DavItem>()
            .Where(x => x.State == EntityState.Added)
            .Select(x => x.Entity)
            .GroupBy(x => x.ParentId);
        foreach (var siblings in entries)
        {
            // Independent archives may already contain "episode (2).mkv".
            // Reserve every original name before assigning any new suffixes.
            var reserved = siblings.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            var nextSuffix = siblings.Where(x => x.Type == DavItem.ItemType.Directory)
                .ToDictionary(x => x.Name, _ => 2, StringComparer.Ordinal);
            foreach (var file in siblings.Where(x => x.Type != DavItem.ItemType.Directory))
            {
                if (nextSuffix.TryAdd(file.Name, 2)) continue;
                var suffix = nextSuffix[file.Name];
                var name = Path.GetFileNameWithoutExtension(file.Name);
                var extension = Path.GetExtension(file.Name);
                string candidate;
                do { candidate = $"{name} ({suffix++}){extension}"; }
                while (!reserved.Add(candidate));
                nextSuffix[file.Name] = suffix;
                file.Name = candidate;
                file.Path = Path.Join(Path.GetDirectoryName(file.Path), candidate);
            }
        }
    }
}
