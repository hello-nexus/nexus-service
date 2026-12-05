using Nexus.Service.Platform.Displays;
using Xunit;

namespace Nexus.Service.Tests.Platform;

public class BrightnessWriteOrderTests
{
    [Fact]
    public void A_call_without_a_number_always_runs()
    {
        var order = new BrightnessWriteOrder();
        order.Run("k", 9, commit: true, () => 1, () => -1);

        Assert.Equal(2, order.Run("k", null, commit: false, () => 2, () => -1));
    }

    [Fact]
    public void A_call_older_than_the_last_commit_is_dropped_and_a_newer_one_runs()
    {
        var order = new BrightnessWriteOrder();
        order.Run("k", 5, commit: true, () => 1, () => -1);

        Assert.Equal(-1, order.Run("k", 4, commit: false, () => 2, () => -1));
        Assert.Equal(-1, order.Run("k", 3, commit: true, () => 2, () => -1));
        Assert.Equal(3, order.Run("k", 6, commit: false, () => 3, () => -1));
    }

    [Fact]
    public void A_drag_step_does_not_move_the_commit_mark()
    {
        var order = new BrightnessWriteOrder();
        order.Run("k", 2, commit: true, () => 1, () => -1);
        order.Run("k", 8, commit: false, () => 1, () => -1);

        Assert.Equal(4, order.Run("k", 5, commit: false, () => 4, () => -1));
    }
}
