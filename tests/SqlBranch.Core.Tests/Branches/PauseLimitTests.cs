using SqlBranch.Core.Branches;
using SqlBranch.Core.Pools;

namespace SqlBranch.Core.Tests.Branches;

public class PauseLimitTests
{
    private const long MiB = 1L << 20;
    private const long GiB = 1L << 30;

    [Theory]
    [InlineData(CloneMode.Thin, 500 * GiB, 30)]
    [InlineData(CloneMode.Thin, 0L, 30)]
    [InlineData(CloneMode.Copy, 100 * MiB, 60)]
    [InlineData(CloneMode.Copy, 600 * MiB, 60)]
    [InlineData(CloneMode.Copy, 600 * MiB + 1, 61)]
    [InlineData(CloneMode.Copy, 10 * GiB, 1024)]
    public void The_limit_follows_the_clone_mode_and_the_size(CloneMode mode, long bytes, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), PauseLimit.For(mode, bytes));

    [Fact]
    public void In_copy_mode_the_message_names_size_limit_and_the_thin_pool() =>
        Assert.Equal(
            "Copying 10 GiB took longer than the copy limit of 1024 s, so the copy was discarded and writes to branch dev1 go on. " +
            "On a thin pool this takes seconds.",
            PauseLimit.Message(CloneMode.Copy, 10 * GiB, TimeSpan.FromSeconds(1024), "dev1"));

    [Fact]
    public void In_thin_mode_the_message_leaves_the_thin_pool_out() =>
        Assert.Equal(
            "Copying 500 GiB took longer than the copy limit of 30 s, so the copy was discarded and writes to branch dev1 go on.",
            PauseLimit.Message(CloneMode.Thin, 500 * GiB, TimeSpan.FromSeconds(30), "dev1"));
}
