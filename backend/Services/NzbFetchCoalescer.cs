using NzbWebDAV.Config;

namespace NzbWebDAV.Services;

public class NzbFetchCoalescer : FetchCoalescer<byte[]>
{
    public NzbFetchCoalescer(ConfigManager configManager) : base(configManager) { }

    internal NzbFetchCoalescer(ConfigManager configManager, TimeProvider timeProvider)
        : base(configManager, timeProvider) { }
}
