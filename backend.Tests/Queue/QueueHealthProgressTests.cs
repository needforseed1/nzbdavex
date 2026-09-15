using NzbWebDAV.Extensions;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Tests.Queue;

public class QueueHealthProgressTests
{
    [Fact]
    public void SubPercentageHealthProgressSignalsActivityWithoutRegressing()
    {
        var activity = 0;
        var percentages = new List<int?>();
        var progress = new QueueHealthProgress(1_000_000,
            new InlineProgress<int?>(percentages.Add), () => activity++);

        progress.Report(1);
        progress.Report(2);
        progress.Report(2);
        progress.Report(1);
        progress.Report(0);

        Assert.Equal(2, activity);
        Assert.Equal(new int?[] { 0, 0 }, percentages);
        progress.Report(1_000_000);
        Assert.Equal(3, activity);
        Assert.Equal(100, percentages.Last());
    }

    [Fact]
    public void LargeHealthCountDoesNotOverflowPercentage()
    {
        int? percentage = null;
        var progress = new QueueHealthProgress(int.MaxValue,
            new InlineProgress<int?>(value => percentage = value), null);

        progress.Report(int.MaxValue);

        Assert.Equal(100, percentage);
    }
}
