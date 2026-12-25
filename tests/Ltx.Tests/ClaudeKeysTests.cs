using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

/// <summary>The personal access keys of Claude.</summary>
public sealed class ClaudeKeysTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private ClaudeKeys Keys => _app.Services.GetRequiredService<ClaudeKeys>();

    [Fact]
    public void A_new_key_starts_with_ltx_and_is_known_by_its_name()
    {
        var (info, key) = Keys.Create("Ayşe");

        Assert.Matches("^ltx_[A-Za-z0-9_-]{43}$", key);
        Assert.Equal("Ayşe", info.Name);
        Assert.Equal(_app.Now(), info.CreatedAt);
        Assert.Null(info.UsedAt);
        Assert.Equal("Ayşe", Keys.NameFor(key));
    }

    [Fact]
    public void The_database_holds_only_the_hash_of_the_key()
    {
        var (_, key) = Keys.Create("Ayşe");

        Assert.Equal(Auth.HashToken(key), _app.Sql("SELECT hash FROM claude_keys"));
        var row = (string)_app.Sql(
            "SELECT id || '|' || hash || '|' || name || '|' || created_at || '|' || ifnull(used_at, '') FROM claude_keys")!;
        Assert.DoesNotContain(key[4..], row);
    }

    [Fact]
    public void The_name_is_trimmed() => Assert.Equal("Ali", Keys.Create("  Ali ").Info.Name);

    [Fact]
    public void A_name_of_40_characters_is_accepted() =>
        Assert.Equal(new string('ş', 40), Keys.Create(new string('ş', 40)).Info.Name);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    [InlineData("12345678901234567890123456789012345678901")]
    public void A_bad_name_is_refused(string name)
    {
        var error = Assert.Throws<StoreException>(() => Keys.Create(name));

        Assert.Equal("bad_request", error.Code);
        Assert.Equal("The request could not be read.", error.Message);
        Assert.Empty(Keys.List());
    }

    [Fact]
    public void Two_keys_with_the_same_name_both_work()
    {
        var first = Keys.Create("Ayşe");
        var second = Keys.Create("Ayşe");

        Assert.NotEqual(first.Key, second.Key);
        Assert.NotEqual(first.Info.Id, second.Info.Id);
        Assert.Equal("Ayşe", Keys.NameFor(first.Key));
        Assert.Equal("Ayşe", Keys.NameFor(second.Key));
        Assert.Equal(2, Keys.List().Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ltx_")]
    [InlineData("ltx_wrong")]
    public void An_unknown_key_has_no_name(string? key)
    {
        Keys.Create("Ayşe");

        Assert.Null(Keys.NameFor(key));
    }

    [Fact]
    public void A_revoked_key_has_no_name_and_the_others_stay()
    {
        var gone = Keys.Create("Ayşe");
        var kept = Keys.Create("Ali");

        Keys.Revoke(gone.Info.Id);
        Keys.Revoke(gone.Info.Id);
        Keys.Revoke("unknown");

        Assert.Null(Keys.NameFor(gone.Key));
        Assert.Equal("Ali", Keys.NameFor(kept.Key));
        Assert.Equal(kept.Info.Id, Assert.Single(Keys.List()).Id);
    }

    [Fact]
    public void The_time_of_use_is_written_at_most_once_an_hour()
    {
        var (_, key) = Keys.Create("Ayşe");
        _app.Clock.Advance(TimeSpan.FromMinutes(5));
        Keys.NameFor(key);
        var first = _app.Now();
        Assert.Equal(first, Assert.Single(Keys.List()).UsedAt);

        _app.Clock.Advance(TimeSpan.FromMinutes(59));
        Keys.NameFor(key);
        Assert.Equal(first, Assert.Single(Keys.List()).UsedAt);

        _app.Clock.Advance(TimeSpan.FromMinutes(2));
        Keys.NameFor(key);
        Assert.Equal(_app.Now(), Assert.Single(Keys.List()).UsedAt);
    }

    [Fact]
    public async Task A_password_change_deletes_all_keys()
    {
        var client = _app.LoggedInClient();
        var (_, key) = Keys.Create("Ayşe");

        var answer = await client.ChangePassword(_app.Password, TestApp.Secret());

        Assert.True(answer.IsSuccessStatusCode);
        Assert.Null(Keys.NameFor(key));
        Assert.Empty(Keys.List());
    }

    [Fact]
    public async Task A_refused_password_change_keeps_the_keys()
    {
        var client = _app.LoggedInClient();
        var (_, key) = Keys.Create("Ayşe");

        await client.ChangePassword(TestApp.Secret(), TestApp.Secret());

        Assert.Equal("Ayşe", Keys.NameFor(key));
    }

    [Fact]
    public void A_key_still_works_after_a_restart()
    {
        var (_, key) = Keys.Create("Ayşe");

        using var again = new TestApp(_app);

        Assert.Equal("Ayşe", again.Services.GetRequiredService<ClaudeKeys>().NameFor(key));
    }
}
