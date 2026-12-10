using Taiverns.Client;

namespace Taiverns.Worker.Tests;

public sealed class ProgressOutboxTests
{
    private static Progress At(string stage, int step, int steps = 4) => new(stage, step, steps);

    [Fact]
    public void A_stage_that_begins_and_ends_between_two_heartbeats_is_sent_with_its_last_step_before_the_next()
    {
        var outbox = new ProgressOutbox();
        var sampled = At("sampling", 4);

        outbox.Report(At("sampling", 1));
        outbox.Report(At("sampling", 2));
        outbox.Report(At("sampling", 3));
        outbox.Report(sampled);
        var decoding = At("decoding", 1);
        outbox.Report(decoding);

        Assert.Equal([sampled, decoding], outbox.Take());
    }

    [Fact]
    public void Within_a_stage_only_the_latest_waits()
    {
        var outbox = new ProgressOutbox();
        var latest = At("sampling", 3);

        outbox.Report(At("sampling", 1));
        outbox.Report(At("sampling", 2));
        outbox.Report(latest);

        Assert.Equal([latest], outbox.Take());
    }

    [Fact]
    public void The_first_progress_and_each_change_of_stage_are_to_be_sent_at_once_and_steps_within_a_stage_are_not()
    {
        var outbox = new ProgressOutbox();

        Assert.True(outbox.Report(At("loading", 1)));
        Assert.False(outbox.Report(At("loading", 2)));
        Assert.True(outbox.Report(At("sampling", 1)));
        Assert.False(outbox.Report(At("sampling", 2)));
        outbox.Take();
        Assert.False(outbox.Report(At("sampling", 3)));
        Assert.True(outbox.Report(At("loading", 1)));
    }

    [Fact]
    public void The_same_stage_of_the_next_todo_is_another_stage_sent_at_once_with_the_last_of_the_todo_before()
    {
        var outbox = new ProgressOutbox();
        var first = At("sampling", 4) with { Todo = 1, Todos = 2 };
        var next = At("sampling", 1) with { Todo = 2, Todos = 2 };

        outbox.Report(At("sampling", 1) with { Todo = 1, Todos = 2 });
        outbox.Report(first);
        var sentAtOnce = outbox.Report(next);

        Assert.True(sentAtOnce);
        Assert.Equal([first, next], outbox.Take());
    }

    [Fact]
    public void A_stage_the_plugin_comes_back_to_is_sent_again_in_its_place()
    {
        var outbox = new ProgressOutbox();
        var first = At("sampling", 4);
        var between = At("decoding", 1);
        var again = At("sampling", 2);

        outbox.Report(first);
        outbox.Report(between);
        outbox.Report(At("sampling", 1));
        outbox.Report(again);

        Assert.Equal([first, between, again], outbox.Take());
    }

    [Fact]
    public void What_a_closed_connection_did_not_take_goes_back_ahead_of_what_came_since_each_stage_with_its_latest()
    {
        var outbox = new ProgressOutbox();
        var sampled = At("sampling", 4);

        outbox.Report(sampled);
        outbox.Report(At("decoding", 1));
        var taken = outbox.Take();
        var decoded = At("decoding", 2);
        outbox.Report(decoded);
        var saving = At("saving", 1);
        outbox.Report(saving);
        outbox.PutBack(taken);

        Assert.Equal([sampled, decoded, saving], outbox.Take());
    }

    [Fact]
    public void What_was_taken_is_not_sent_again_and_steps_after_it_are()
    {
        var outbox = new ProgressOutbox();
        var sent = At("sampling", 1);
        var next = At("sampling", 2);

        outbox.Report(sent);
        Assert.Equal([sent], outbox.Take());
        Assert.Empty(outbox.Take());
        outbox.Report(next);

        Assert.Equal([next], outbox.Take());
        Assert.Equal(next, outbox.Latest);
    }
}
