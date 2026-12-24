namespace Ltx.Tests;

public sealed class DataFolderTests
{
    private static void Same(string expected, string actual) =>
        Assert.Equal(Path.GetFullPath(expected), Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)));

    private static void Fails(string reason, Action action) =>
        Assert.Equal(reason, Assert.Throws<StartException>(action).Reason);

    [Fact]
    public void New_site_uses_an_empty_folder_beside_the_site()
    {
        using var site = new TempSite();

        var choice = DataFolder.Choose(site.Root);

        Same(site.Beside, choice.Folder);
        Assert.Equal("beside", choice.Place);
        Assert.False(choice.Remembered);
        Assert.True(Directory.Exists(site.Beside), "The chosen folder must exist.");
        Assert.Empty(Directory.EnumerateFileSystemEntries(site.Beside));
    }

    [Fact]
    public void New_site_uses_the_folder_inside_when_beside_cannot_be_created()
    {
        using var site = new TempSite();
        using var locked = new ReadOnlyFolder(site.Parent);

        var choice = DataFolder.Choose(site.Root);

        Same(site.Inside, choice.Folder);
        Assert.Equal("inside", choice.Place);
        Assert.False(choice.Remembered);
        Assert.True(Directory.Exists(site.Inside), "The chosen folder must exist.");
    }

    [Fact]
    public void New_site_uses_the_folder_inside_when_beside_exists_but_is_read_only()
    {
        using var site = new TempSite();
        Directory.CreateDirectory(site.Beside);
        using var locked = new ReadOnlyFolder(site.Beside);

        Assert.Equal("inside", DataFolder.Choose(site.Root).Place);
    }

    [Fact]
    public void New_site_fails_when_neither_folder_can_be_written()
    {
        using var site = new TempSite();
        using var lockedParent = new ReadOnlyFolder(site.Parent);
        using var lockedSite = new ReadOnlyFolder(site.Root);

        Fails("folder_not_writable", () => DataFolder.Choose(site.Root));
    }

    [Theory]
    [InlineData("web.config")]
    [InlineData("index.html")]
    [InlineData("index.php")]
    public void Beside_is_not_chosen_when_the_parent_is_a_website(string file)
    {
        using var site = new TempSite();
        File.WriteAllText(Path.Combine(site.Parent, file), "");

        Assert.Equal("inside", DataFolder.Choose(site.Root).Place);
        Assert.False(Directory.Exists(site.Beside), "Nothing may be created where another website serves it.");
    }

    [Theory]
    [InlineData("httpdocs")]
    [InlineData("httpsdocs")]
    [InlineData("wwwroot")]
    [InlineData("httpdocs/sub")]
    [InlineData("wwwroot/a/b")]
    public void Beside_is_not_chosen_below_a_web_folder(string parent)
    {
        using var site = new TempSite(parent);

        Assert.Equal("inside", DataFolder.Choose(site.Root).Place);
        Assert.False(Directory.Exists(site.Beside), "Nothing may be created where another website serves it.");
    }

    [Theory]
    [InlineData("beside")]
    [InlineData("inside")]
    public void Without_a_note_the_folder_that_holds_the_database_is_taken(string place)
    {
        using var site = new TempSite();
        var folder = place == "beside" ? site.Beside : site.Inside;
        TempSite.PutDatabase(folder);

        var choice = DataFolder.Choose(site.Root);

        Same(folder, choice.Folder);
        Assert.Equal(place, choice.Place);
        Assert.False(choice.Remembered);
    }

    [Fact]
    public void Existing_database_beside_is_taken_even_if_the_parent_is_a_website()
    {
        using var site = new TempSite();
        TempSite.PutDatabase(site.Beside);
        File.WriteAllText(Path.Combine(site.Parent, "web.config"), "");

        Assert.Equal("beside", DataFolder.Choose(site.Root).Place);
    }

    [Fact]
    public void Without_a_note_two_databases_stop_the_start()
    {
        using var site = new TempSite();
        TempSite.PutDatabase(site.Beside);
        TempSite.PutDatabase(site.Inside);

        Fails("two_databases", () => DataFolder.Choose(site.Root));
    }

    [Theory]
    [InlineData("beside")]
    [InlineData("inside")]
    public void Note_decides_the_place(string place)
    {
        using var site = new TempSite();
        TempSite.PutDatabase(site.Beside);
        TempSite.PutDatabase(site.Inside);
        site.WriteNote(place);

        var choice = DataFolder.Choose(site.Root);

        Same(place == "beside" ? site.Beside : site.Inside, choice.Folder);
        Assert.Equal(place, choice.Place);
        Assert.True(choice.Remembered);
    }

    [Theory]
    [InlineData("beside")]
    [InlineData("inside")]
    public void Noted_folder_that_is_missing_stops_the_start_and_nothing_is_created(string place)
    {
        using var site = new TempSite();
        TempSite.PutDatabase(place == "beside" ? site.Inside : site.Beside); // the other place
        site.WriteNote(place);
        var before = site.Snapshot();

        Fails("folder_missing", () => DataFolder.Choose(site.Root));
        Assert.Equal(before, site.Snapshot());
    }

    [Fact]
    public void Noted_folder_that_is_read_only_stops_the_start_and_nothing_is_created()
    {
        using var site = new TempSite();
        TempSite.PutDatabase(site.Beside);
        site.WriteNote("beside");
        var before = site.Snapshot();

        using (new ReadOnlyFolder(site.Beside))
        {
            Fails("folder_not_writable", () => DataFolder.Choose(site.Root));
        }

        Assert.Equal(before, site.Snapshot());
        Assert.Equal("beside", DataFolder.Choose(site.Root).Place); // writable again
    }

    [Theory]
    [InlineData("beside")]
    [InlineData("inside")]
    public void Noted_folder_without_database_stops_the_start_and_nothing_is_created(string place)
    {
        using var site = new TempSite();
        Directory.CreateDirectory(place == "beside" ? site.Beside : site.Inside);
        site.WriteNote(place);
        var before = site.Snapshot();

        Fails("database_missing", () => DataFolder.Choose(site.Root));
        Assert.Equal(before, site.Snapshot());
    }

    [Theory]
    [InlineData("")]
    [InlineData("elsewhere")]
    [InlineData("beside inside")]
    public void Note_with_other_content_stops_the_start_and_nothing_is_created(string content)
    {
        using var site = new TempSite();
        TempSite.PutDatabase(site.Beside);
        site.WriteNote(content);
        var before = site.Snapshot();

        Fails("bad_note", () => DataFolder.Choose(site.Root));
        Assert.Equal(before, site.Snapshot());
    }

    [Theory]
    [InlineData("beside")]
    [InlineData("inside")]
    public void Remember_writes_the_single_word_and_leaves_no_temporary_file(string place)
    {
        using var site = new TempSite(); // App_Data does not exist yet

        DataFolder.Remember(site.Root, place);

        Assert.Equal(place, File.ReadAllText(site.Note));
        Assert.Equal([site.Note], Directory.GetFileSystemEntries(site.AppData));
    }

    [Fact]
    public void Remember_fails_with_cannot_remember_when_the_note_cannot_be_written()
    {
        using var site = new TempSite();
        Directory.CreateDirectory(site.AppData);
        using var locked = new ReadOnlyFolder(site.AppData);

        Fails("cannot_remember", () => DataFolder.Remember(site.Root, "beside"));
    }

    [Fact]
    public void Second_start_uses_the_same_folder_and_is_remembered()
    {
        using var site = new TempSite();
        var first = DataFolder.Choose(site.Root);
        TempSite.PutDatabase(first.Folder);
        DataFolder.Remember(site.Root, first.Place);

        var second = DataFolder.Choose(site.Root);

        Assert.Equal(first with { Remembered = true }, second);
    }

    [Fact]
    public void Started_inside_stays_inside_when_beside_becomes_writable()
    {
        using var site = new TempSite();
        using (new ReadOnlyFolder(site.Parent))
        {
            var first = DataFolder.Choose(site.Root);
            TempSite.PutDatabase(first.Folder);
            DataFolder.Remember(site.Root, first.Place);
        }

        var second = DataFolder.Choose(site.Root);

        Same(site.Inside, second.Folder);
        Assert.False(Directory.Exists(site.Beside), "The other place must not be created.");
    }

    [Fact]
    public void Lock_works_on_a_new_site_and_can_be_taken_again_after_release()
    {
        using var site = new TempSite();

        DataFolder.Lock(site.Root, TimeSpan.Zero).Dispose();
        using var again = DataFolder.Lock(site.Root, TimeSpan.Zero);

        Assert.True(File.Exists(Path.Combine(site.AppData, "ltx-data.lock")), "App_Data/ltx-data.lock is the lock.");
    }

    [Fact]
    public void Lock_held_by_another_start_fails_with_lock_timeout()
    {
        using var site = new TempSite();
        using var held = DataFolder.Lock(site.Root, TimeSpan.Zero);

        Fails("lock_timeout", () => DataFolder.Lock(site.Root, TimeSpan.FromMilliseconds(200)).Dispose());
    }

    [Fact]
    public async Task Lock_waits_until_the_other_start_is_done()
    {
        using var site = new TempSite();
        var held = DataFolder.Lock(site.Root, TimeSpan.Zero);
        var waiting = Task.Run(() => DataFolder.Lock(site.Root, TimeSpan.FromSeconds(10)));

        await Task.Delay(300);
        Assert.False(waiting.IsCompleted, "The second start must wait while the lock is held.");
        held.Dispose();

        (await waiting.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
    }

    [Fact]
    public void Lock_fails_with_cannot_remember_when_App_Data_cannot_be_created()
    {
        using var site = new TempSite();
        using var locked = new ReadOnlyFolder(site.Root);

        Fails("cannot_remember", () => DataFolder.Lock(site.Root, TimeSpan.Zero).Dispose());
    }

    [Fact]
    public async Task Two_first_starts_at_once_end_with_one_note_and_one_database()
    {
        using var site = new TempSite();
        using var together = new Barrier(2);

        DataChoice Start()
        {
            together.SignalAndWait(TimeSpan.FromSeconds(10));
            using var held = DataFolder.Lock(site.Root, TimeSpan.FromSeconds(10));
            var choice = DataFolder.Choose(site.Root);
            using (new Db(new AppPaths(choice.Folder, choice.Place, "dev")).Open())
            {
            }

            if (!choice.Remembered)
            {
                DataFolder.Remember(site.Root, choice.Place);
            }

            return choice;
        }

        var choices = await Task.WhenAll(Task.Run(Start), Task.Run(Start));

        Assert.Equal(choices[0].Folder, choices[1].Folder);
        Assert.Single(choices, choice => choice.Remembered);
        Assert.Equal("beside", File.ReadAllText(site.Note));
        Assert.True(File.Exists(Path.Combine(site.Beside, "ltx.db")), "The database is beside the site.");
        Assert.False(Directory.Exists(site.Inside), "No second data folder may appear.");
    }
}
