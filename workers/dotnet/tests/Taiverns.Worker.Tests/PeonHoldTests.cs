namespace Taiverns.Worker.Tests;

/// <summary>One peon runs from a home at a time: the one that holds it (CONTEXT.md, decision 65).</summary>
public sealed class PeonHoldTests : IDisposable
{
    private readonly DirectoryInfo homes = Directory.CreateTempSubdirectory("taiverns-homes-");

    public void Dispose() => homes.Delete(recursive: true);

    private DirectoryInfo Home(string name) => new(Path.Combine(homes.FullName, name));

    [Fact]
    public void A_second_peon_doesnt_hold_a_home_another_holds_and_holds_it_once_that_one_lets_go()
    {
        var home = Home("a peon's home");

        using (var first = PeonHold.TryTake(home))
        {
            Assert.NotNull(first);
            Assert.Null(PeonHold.TryTake(home));
        }
        using var next = PeonHold.TryTake(home);

        Assert.NotNull(next);
    }

    [Fact]
    public void A_peon_turned_away_learns_which_process_holds_the_home()
    {
        var home = Home("a held home");
        var before = DateTimeOffset.Now;

        using var hold = PeonHold.TryTake(home);
        var holder = PeonHold.Holder(home);

        Assert.Equal(Environment.ProcessId, holder?.ProcessId);
        Assert.InRange(holder!.Since, before, DateTimeOffset.Now);
    }

    [Fact]
    public void Peons_with_homes_of_their_own_each_hold_their_own()
    {
        using var first = PeonHold.TryTake(Home("the first peon's home"));
        using var second = PeonHold.TryTake(Home("the second peon's home"));

        Assert.NotNull(first);
        Assert.NotNull(second);
    }

    [Fact]
    public void A_home_let_go_of_says_nobody_holds_it()
    {
        var home = Home("a home let go of");

        PeonHold.TryTake(home)!.Dispose();

        Assert.Null(PeonHold.Holder(home));
    }
}
