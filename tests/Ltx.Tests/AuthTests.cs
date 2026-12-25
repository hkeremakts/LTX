using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Ltx.Tests;

public sealed class AuthTests
{
    private const string Ip = "203.0.113.1";

    private static Auth Of(TestApp app) => app.Services.GetRequiredService<Auth>();

    /// <summary>Does the setup and returns the token of the first session.</summary>
    private static string SetUp(TestApp app, string? password = null)
    {
        var result = Of(app).SetUp(app.Code, password ?? app.Password, Ip);
        Assert.Null(result.Error);
        Assert.NotNull(result.Token);
        return result.Token;
    }

    private static void FailThreeTimes(Auth auth, string ip)
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("wrong_password", auth.Login(TestApp.Secret(), ip, null).Error);
        }
    }

    [Fact]
    public void New_token_is_32_random_bytes_in_base64url()
    {
        var first = Auth.NewToken();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", first);
        Assert.NotEqual(first, Auth.NewToken());
    }

    [Fact]
    public void Hash_of_a_token_is_SHA_256_in_lower_case_hex()
    {
        var token = Auth.NewToken();

        Assert.Equal(TestApp.Sha256(token), Auth.HashToken(token));
    }

    [Fact]
    public void State_is_locked_before_the_setup_and_ready_after_it()
    {
        using var app = new TestApp();
        Assert.Equal("locked", Of(app).State());

        SetUp(app);

        Assert.Equal("ready", Of(app).State());
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void Empty_or_malformed_setup_hash_means_unprepared_for_every_code(string hash)
    {
        using var app = new TestApp { SetupHash = hash };

        Assert.Equal("unprepared", Of(app).State());
        Assert.Equal("unprepared", Of(app).SetUp(app.Code, app.Password, Ip).Error);
        Assert.Equal("unprepared", Of(app).SetUp("", app.Password, Ip).Error);
        Assert.Null(Of(app).SetUp(app.Code, app.Password, Ip).Token);
    }

    [Fact]
    public void Setup_hash_may_be_in_upper_case_and_the_code_is_trimmed()
    {
        using var app = new TestApp();
        app.SetupHash = app.SetupHash.ToUpperInvariant();

        var result = Of(app).SetUp($"  {app.Code}\n", app.Password, Ip);

        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wrong_or_empty_code_is_refused(bool empty)
    {
        using var app = new TestApp();

        var result = Of(app).SetUp(empty ? "" : TestApp.Secret(), app.Password, Ip);

        Assert.Equal("wrong_code", result.Error);
        Assert.Null(result.Token);
        Assert.Equal("locked", Of(app).State());
    }

    [Fact]
    public void Setup_answers_closed_from_then_on_even_after_a_restart_with_another_hash()
    {
        using var app = new TestApp();
        SetUp(app);
        Assert.Equal("closed", Of(app).SetUp(app.Code, app.Password, Ip).Error);
        var code = TestApp.Secret();

        using var restarted = new TestApp(app) { SetupHash = TestApp.Sha256(code) };

        Assert.Equal("closed", Of(restarted).SetUp(code, TestApp.Secret(), Ip).Error);
        Assert.Equal("closed", Of(restarted).SetUp(app.Code, app.Password, Ip).Error);
        Assert.Null(Of(restarted).Login(app.Password, Ip, null).Error);
    }

    [Fact]
    public void Setup_is_closed_after_a_setup_even_with_an_empty_hash()
    {
        using var app = new TestApp();
        SetUp(app);

        using var restarted = new TestApp(app) { SetupHash = "" };

        Assert.Equal("closed", Of(restarted).SetUp(app.Code, app.Password, Ip).Error);
        Assert.Equal("ready", Of(restarted).State());
    }

    [Theory]
    [InlineData("password")]
    [InlineData("setup_done")]
    public void Setup_stays_closed_while_either_entry_of_the_setup_is_in_the_database(string removed)
    {
        using var app = new TestApp();
        SetUp(app);
        Assert.Equal(2L, app.Sql("SELECT count(*) FROM settings WHERE key IN ('password', 'setup_done')"));
        app.Sql($"DELETE FROM settings WHERE key = '{removed}'");

        Assert.Equal("closed", Of(app).SetUp(app.Code, app.Password, Ip).Error);
    }

    [Fact]
    public void Without_a_password_login_is_locked_and_no_session_is_valid()
    {
        using var app = new TestApp();

        Assert.Equal("locked", Of(app).Login(app.Password, Ip, null).Error);
        Assert.False(Of(app).SessionIsValid(Auth.NewToken()), "No session is valid before the setup.");
    }

    [Fact]
    public void Password_is_stored_as_a_salted_PBKDF2_hash()
    {
        using var app = new TestApp();
        SetUp(app);

        var parts = ((string)app.Sql("SELECT value FROM settings WHERE key = 'password'")!).Split('$');

        Assert.Equal(4, parts.Length);
        Assert.Equal("pbkdf2-sha256", parts[0]);
        Assert.Equal("600000", parts[1]);
        var salt = Convert.FromBase64String(parts[2]);
        Assert.Equal(16, salt.Length);
        var expected = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(app.Password), salt, 600_000, HashAlgorithmName.SHA256, 32);
        Assert.Equal(expected, Convert.FromBase64String(parts[3]));
    }

    [Fact]
    public void Each_stored_password_has_a_new_salt()
    {
        using var app = new TestApp();
        var token = SetUp(app);
        const string Query = "SELECT value FROM settings WHERE key = 'password'";
        var first = (string)app.Sql(Query)!;

        Assert.Null(Of(app).ChangePassword(app.Password, app.Password, token).Error);

        Assert.NotEqual(first.Split('$')[2], ((string)app.Sql(Query)!).Split('$')[2]);
    }

    [Fact]
    public void Password_is_trimmed_and_normalised_at_setup_login_and_change()
    {
        using var app = new TestApp();
        var secret = TestApp.Secret();
        var composed = secret + "\u00e9";
        var decomposed = secret + "e\u0301";
        var token = SetUp(app, $"  {decomposed} ");

        Assert.Null(Of(app).Login(composed, Ip, null).Error);
        Assert.Null(Of(app).Login($"\t{decomposed}\n", Ip, null).Error);
        var changed = Of(app).ChangePassword($" {decomposed}", $" {decomposed}2 ", token);
        Assert.Null(changed.Error);
        Assert.Null(Of(app).Login(composed + "2", Ip, null).Error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(1000)]
    public void Password_of_1_to_1000_characters_is_accepted(int length)
    {
        using var app = new TestApp();
        var password = TestApp.Secret(length);

        SetUp(app, password);

        Assert.Null(Of(app).Login(password, Ip, null).Error);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("spaces")]
    [InlineData("too long")]
    [InlineData("line break")]
    [InlineData("null character")]
    public void Other_passwords_are_bad_at_setup_and_change(string kind)
    {
        var password = kind switch
        {
            "empty" => "",
            "spaces" => "   ",
            "too long" => TestApp.Secret(1001),
            "line break" => TestApp.Secret() + "\n" + TestApp.Secret(),
            _ => TestApp.Secret() + "\0" + TestApp.Secret(),
        };
        using var app = new TestApp();

        Assert.Equal("bad_password", Of(app).SetUp(app.Code, password, Ip).Error);
        Assert.Equal("locked", Of(app).State());

        var token = SetUp(app);
        Assert.Equal("bad_password", Of(app).ChangePassword(app.Password, password, token).Error);
        Assert.Null(Of(app).Login(app.Password, Ip, null).Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public void Empty_or_too_long_login_password_is_wrong(int length)
    {
        using var app = new TestApp();
        SetUp(app);

        var result = Of(app).Login(TestApp.Secret(length), Ip, null);

        Assert.Equal("wrong_password", result.Error);
        Assert.Null(result.Token);
    }

    [Fact]
    public void Empty_login_password_counts_as_a_wrong_attempt()
    {
        using var app = new TestApp();
        SetUp(app);
        for (var i = 0; i < 3; i++)
        {
            Of(app).Login("", Ip, null);
        }

        Assert.Equal("wait", Of(app).Login(app.Password, Ip, null).Error);
    }

    [Fact]
    public void Right_password_is_refused_during_a_wait_and_sessions_stay_valid()
    {
        using var app = new TestApp();
        var token = SetUp(app);
        FailThreeTimes(Of(app), Ip);

        var result = Of(app).Login(app.Password, Ip, null);

        Assert.Equal(new LoginResult(null, "wait", 10), result);
        Assert.True(Of(app).SessionIsValid(token), "A wait does not touch sessions.");
        app.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(Of(app).Login(app.Password, Ip, null).Error);
    }

    [Fact]
    public void Right_password_removes_the_wrong_attempts()
    {
        using var app = new TestApp();
        SetUp(app);
        var auth = Of(app);
        auth.Login(TestApp.Secret(), Ip, null);
        auth.Login(TestApp.Secret(), Ip, null);
        Assert.Null(auth.Login(app.Password, Ip, null).Error);

        FailThreeTimes(auth, Ip);
    }

    [Theory]
    [InlineData("203.0.113.7", "::ffff:203.0.113.7")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:aaaa:bbbb:cccc:dddd")]
    public void Addresses_of_the_same_visitor_share_the_limit(string first, string second)
    {
        using var app = new TestApp();
        SetUp(app);
        FailThreeTimes(Of(app), first);

        Assert.Equal("wait", Of(app).Login(app.Password, second, null).Error);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.8")]
    [InlineData("::ffff:203.0.113.7", "::ffff:203.0.113.8")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1")]
    public void Different_visitors_have_their_own_limit(string first, string second)
    {
        using var app = new TestApp();
        SetUp(app);
        FailThreeTimes(Of(app), first);

        Assert.Null(Of(app).Login(app.Password, second, null).Error);
    }

    [Fact]
    public void Browser_signed_out_by_a_new_password_is_not_blocked_by_its_address_or_the_total()
    {
        using var app = new TestApp();
        var auth = Of(app);
        var token = SetUp(app);
        var old = auth.Login(app.Password, Ip, null).Token!;
        var next = TestApp.Secret();
        Assert.Null(auth.ChangePassword(app.Password, next, token).Error);
        FailThreeTimes(auth, Ip);
        for (var i = 0; i < 27; i++)
        {
            auth.Login(TestApp.Secret(), $"198.51.100.{i}", null);
        }

        Assert.Equal("wait", auth.Login(next, "192.0.2.1", null).Error);
        Assert.Null(auth.Login(next, Ip, old).Error);
    }

    [Fact]
    public void Wrong_attempts_of_a_signed_out_browser_do_not_count_in_total()
    {
        using var app = new TestApp();
        var auth = Of(app);
        var token = SetUp(app);
        var old = auth.Login(app.Password, Ip, null).Token!;
        var next = TestApp.Secret();
        Assert.Null(auth.ChangePassword(app.Password, next, token).Error);
        for (var i = 0; i < 29; i++)
        {
            auth.Login(TestApp.Secret(), $"198.51.100.{i}", null);
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("wrong_password", auth.Login(TestApp.Secret(), Ip, old).Error);
        }

        Assert.Equal("wait", auth.Login(next, Ip, old).Error);
        Assert.Null(auth.Login(next, "192.0.2.1", null).Error);
    }

    [Fact]
    public void A_made_up_cookie_does_not_escape_the_limit()
    {
        using var app = new TestApp();
        SetUp(app);
        FailThreeTimes(Of(app), Ip);

        Assert.Equal("wait", Of(app).Login(app.Password, Ip, Auth.NewToken()).Error);
    }

    [Fact]
    public void Wrong_codes_do_not_block_the_setup_from_other_addresses()
    {
        using var app = new TestApp();
        var auth = Of(app);
        for (var i = 0; i < 35; i++)
        {
            Assert.Equal("wrong_code", auth.SetUp(TestApp.Secret(), app.Password, $"198.51.100.{i}").Error);
        }

        SetUp(app);
    }

    [Fact]
    public void Right_code_is_refused_during_a_wait_of_its_address()
    {
        using var app = new TestApp();
        var auth = Of(app);
        for (var i = 0; i < 3; i++)
        {
            auth.SetUp(TestApp.Secret(), app.Password, Ip);
        }

        var result = auth.SetUp(app.Code, app.Password, Ip);

        Assert.Equal(new LoginResult(null, "wait", 10), result);
    }

    [Fact]
    public void Password_change_needs_the_current_password_and_counts_wrong_ones()
    {
        using var app = new TestApp();
        var auth = Of(app);
        var token = SetUp(app);
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("wrong_password", auth.ChangePassword(TestApp.Secret(), TestApp.Secret(), token).Error);
        }

        Assert.Equal("wait", auth.ChangePassword(app.Password, TestApp.Secret(), token).Error);
        Assert.Null(auth.Login(app.Password, Ip, null).Error);
    }

    [Fact]
    public void Password_change_without_a_valid_session_changes_nothing()
    {
        using var app = new TestApp();
        SetUp(app);

        var result = Of(app).ChangePassword(app.Password, TestApp.Secret(), Auth.NewToken());

        Assert.Null(result.Token);
        Assert.NotNull(result.Error);
        Assert.Null(Of(app).Login(app.Password, Ip, null).Error);
    }

    [Fact]
    public void Password_change_signs_out_all_sessions_and_signs_this_browser_in_again()
    {
        using var app = new TestApp();
        var auth = Of(app);
        var mine = SetUp(app);
        var other = auth.Login(app.Password, Ip, null).Token!;
        var next = TestApp.Secret();
        var raised = 0;
        auth.AllSignedOut += () => raised++;

        var result = auth.ChangePassword(app.Password, next, mine);

        Assert.Null(result.Error);
        Assert.Equal(1, raised);
        Assert.False(auth.SessionIsValid(mine), "The old session of this browser ends.");
        Assert.False(auth.SessionIsValid(other), "Sessions of others end.");
        Assert.True(auth.SessionIsValid(result.Token), "This browser gets a new session.");
        Assert.Equal("wrong_password", auth.Login(app.Password, Ip, null).Error);
        Assert.Null(auth.Login(next, Ip, null).Error);
    }

    [Fact]
    public void Failed_password_change_signs_nobody_out()
    {
        using var app = new TestApp();
        var auth = Of(app);
        var token = SetUp(app);
        var raised = 0;
        auth.AllSignedOut += () => raised++;

        auth.ChangePassword(TestApp.Secret(), TestApp.Secret(), token);

        Assert.Equal(0, raised);
        Assert.True(auth.SessionIsValid(token), "The session stays.");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void Missing_or_unknown_token_is_no_session(string? token)
    {
        using var app = new TestApp();
        SetUp(app);

        Assert.False(Of(app).SessionIsValid(token), "Only a token from a sign-in is a session.");
    }

    [Fact]
    public void Session_used_on_day_89_lives_on_and_ends_after_90_unused_days()
    {
        using var app = new TestApp();
        var token = SetUp(app);

        app.Clock.Advance(TimeSpan.FromDays(89));
        Assert.True(Of(app).SessionIsValid(token), "Valid on day 89.");
        app.Clock.Advance(TimeSpan.FromDays(89));
        Assert.True(Of(app).SessionIsValid(token), "Valid 89 days after the last use.");
        app.Clock.Advance(TimeSpan.FromDays(90) + TimeSpan.FromSeconds(1));
        Assert.False(Of(app).SessionIsValid(token), "Not valid after 90 unused days.");
    }

    [Fact]
    public void Time_of_use_is_written_at_most_once_a_day()
    {
        using var app = new TestApp();
        var created = app.Now();
        var token = SetUp(app);
        const string Query = "SELECT used_at FROM sessions";
        Assert.Equal(created, app.Sql(Query));

        app.Clock.Advance(TimeSpan.FromHours(23));
        Assert.True(Of(app).SessionIsValid(token), "Valid after 23 hours.");
        Assert.Equal(created, app.Sql(Query));

        app.Clock.Advance(TimeSpan.FromHours(2));
        Assert.True(Of(app).SessionIsValid(token), "Valid after 25 hours.");
        Assert.Equal(app.Now(), app.Sql(Query));
    }

    [Fact]
    public void Database_has_the_tables_of_the_task_with_times_of_the_clock()
    {
        using var app = new TestApp();
        var token = SetUp(app);
        Of(app).Login(TestApp.Secret(), Ip, null);

        Assert.True((long)(app.Sql("PRAGMA user_version"))! >= 1); // later tasks add migrations
        Assert.Equal(app.Now(), app.Sql($"SELECT created_at FROM sessions WHERE hash = '{Auth.HashToken(token)}'"));
        Assert.Equal(1L, app.Sql("SELECT count(*) FROM sessions WHERE ended_at IS NULL"));
        Assert.Equal(app.Now(), app.Sql("SELECT at FROM attempts WHERE in_total = 1 AND key LIKE 'ip:%'"));
    }

    [Fact]
    public void Logout_removes_the_session_and_may_be_repeated()
    {
        using var app = new TestApp();
        var token = SetUp(app);

        Of(app).Logout(token);
        Of(app).Logout(token);
        Of(app).Logout(null);

        Assert.False(Of(app).SessionIsValid(token), "The session is gone.");
        Assert.Equal(0L, app.Sql("SELECT count(*) FROM sessions"));
    }

    [Fact]
    public async Task Password_change_is_refused_if_the_session_is_removed_meanwhile()
    {
        // On a slow machine the change can end before the test signs out. Then it tries again.
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            using var app = new TestApp();
            var token = SetUp(app);
            var auth = Of(app);

            var change = Task.Run(() => auth.ChangePassword(app.Password, TestApp.Secret(), token));

            // The attempt is noted before the passwords are hashed, which takes a while.
            while ((long)app.Sql("SELECT count(*) FROM attempts")! == 0 && !change.IsCompleted)
            {
                await Task.Delay(1);
            }

            auth.Logout(token);
            var result = await change;
            if (result.Error is null)
            {
                continue;
            }

            Assert.Equal("wrong_password", result.Error);
            Assert.Null(auth.Login(app.Password, Ip, null).Error);
            return;
        }

        Assert.Fail("Every change ended before the test could sign out.");
    }

    [Fact]
    public void Data_folder_holds_no_password_code_or_token()
    {
        using var app = new TestApp();
        var token = SetUp(app);
        var next = TestApp.Secret();
        var changed = Of(app).ChangePassword(app.Password, next, token).Token!;

        var files = Directory.GetFiles(app.DataDir, "*", SearchOption.AllDirectories);
        var data = string.Concat(files.Select(file => Encoding.Latin1.GetString(File.ReadAllBytes(file))));

        foreach (var secret in new[] { app.Password, next, app.Code, token, changed })
        {
            Assert.DoesNotContain(secret, data);
        }
    }
}
