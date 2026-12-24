using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

public sealed class AttemptsTests
{
    private static Attempts Of(TestApp app) => app.Services.GetRequiredService<Attempts>();

    private static int Wait(Attempts attempts, string key, bool countsInTotal = false) =>
        attempts.Begin(key, countsInTotal).WaitSeconds;

    private static void Fail(Attempts attempts, string key, int count, bool countsInTotal = false)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(0, Wait(attempts, key, countsInTotal));
        }
    }

    /// <summary>Attempts from different keys, all counted in total.</summary>
    private static void FailFromMany(Attempts attempts, string group, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(0, Wait(attempts, $"ip:{group}-{i}", countsInTotal: true));
        }
    }

    [Fact]
    public void Three_attempts_are_free_and_the_fourth_waits_10_seconds()
    {
        using var app = new TestApp();
        var attempts = Of(app);

        Fail(attempts, "a", 3);

        Assert.Equal(10, Wait(attempts, "a"));
        app.Clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(1, Wait(attempts, "a"));
        app.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, Wait(attempts, "a"));
    }

    [Fact]
    public void Refused_attempts_are_not_stored_and_do_not_make_the_wait_longer()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        Fail(attempts, "a", 3);

        for (var i = 0; i < 50; i++)
        {
            Assert.Equal(10, Wait(attempts, "a"));
        }

        Assert.Equal(3L, app.Sql("SELECT count(*) FROM attempts"));
    }

    [Fact]
    public void Wait_doubles_up_to_one_hour_and_after_20_attempts_lasts_until_the_first_is_24_hours_old()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        var start = app.Clock.GetUtcNow();
        Fail(attempts, "a", 3);
        int[] waits =
        [
            10, 20, 40, 80, 160, 320, 640, 1280, 2560,
            3600, 3600, 3600, 3600, 3600, 3600, 3600, 3600,
        ];

        foreach (var wait in waits) // the attempts 4 to 20
        {
            Assert.Equal(wait, Wait(attempts, "a"));
            app.Clock.Advance(TimeSpan.FromSeconds(wait));
            Assert.Equal(0, Wait(attempts, "a"));
        }

        app.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(Wait(attempts, "a") > 0, "No attempt 21 while the first one is younger than 24 hours.");
        app.Clock.Advance(start + TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1) - app.Clock.GetUtcNow());
        Assert.True(Wait(attempts, "a") > 0, "Still refused one second before the first one is 24 hours old.");
        app.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(0, Wait(attempts, "a"));
    }

    [Fact]
    public void Each_key_has_its_own_limit()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        Fail(attempts, "a", 3);

        Assert.Equal(0, Wait(attempts, "b"));
    }

    [Fact]
    public void Success_removes_the_attempts_of_this_key_only()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        Fail(attempts, "a", 3);
        Fail(attempts, "b", 3);

        attempts.Succeeded("a");

        Fail(attempts, "a", 3);
        Assert.Equal(10, Wait(attempts, "b"));
    }

    [Fact]
    public void At_most_30_attempts_in_total_within_one_hour()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        FailFromMany(attempts, "x", 30);

        Assert.True(Wait(attempts, "ip:new", countsInTotal: true) > 0, "Attempt 31 within an hour is refused.");
        app.Clock.Advance(TimeSpan.FromMinutes(59));
        Assert.True(Wait(attempts, "ip:new", countsInTotal: true) > 0, "Still refused after 59 minutes.");
        app.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(0, Wait(attempts, "ip:new", countsInTotal: true));
    }

    [Fact]
    public void At_most_100_attempts_in_total_within_24_hours()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        foreach (var (group, count) in new[] { ("a", 30), ("b", 30), ("c", 30), ("d", 10) })
        {
            FailFromMany(attempts, group, count);
            app.Clock.Advance(TimeSpan.FromSeconds(3601));
        }

        Assert.True(Wait(attempts, "ip:new", countsInTotal: true) > 0, "Attempt 101 within 24 hours is refused.");
        app.Clock.Advance(TimeSpan.FromHours(20));
        Assert.Equal(0, Wait(attempts, "ip:new", countsInTotal: true));
    }

    [Fact]
    public void Keys_that_do_not_count_in_total_are_neither_counted_nor_stopped_by_the_total()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        for (var i = 0; i < 40; i++)
        {
            Fail(attempts, $"setup:{i}", 1);
        }

        FailFromMany(attempts, "x", 30);

        Assert.Equal(0, Wait(attempts, "browser:abc"));
    }

    [Fact]
    public void Success_also_frees_the_total()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        FailFromMany(attempts, "x", 30);

        attempts.Succeeded("ip:x-0");

        Assert.Equal(0, Wait(attempts, "ip:new", countsInTotal: true));
    }

    [Fact]
    public void Attempts_older_than_24_hours_are_removed()
    {
        using var app = new TestApp();
        var attempts = Of(app);
        Fail(attempts, "a", 3);
        app.Clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));

        Fail(attempts, "b", 1);

        Assert.Equal(1L, app.Sql("SELECT count(*) FROM attempts"));
    }

    [Fact]
    public void Limits_survive_a_restart()
    {
        using var app = new TestApp();
        Fail(Of(app), "a", 3);
        FailFromMany(Of(app), "x", 30);

        using var restarted = new TestApp(app);

        Assert.Equal(10, Wait(Of(restarted), "a"));
        Assert.True(Wait(Of(restarted), "ip:new", countsInTotal: true) > 0, "The total survives a restart.");
    }
}
