using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files for names and cursors. How they look and react is checked by hand.</summary>
public sealed class PeoplePageTests
{
    private static async Task<string> Read(string address)
    {
        using var app = new TestApp();
        var response = await app.Browser().GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        return await response.Content.ReadAsStringAsync();
    }

    [Theory]
    [InlineData("/js/people.js")]
    [InlineData("/js/cursors.js")]
    public async Task Script_sets_names_as_text_and_never_as_HTML(string address)
    {
        var script = await Read(address);

        Assert.Contains("textContent", script);
        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }

    [Fact]
    public async Task Top_bar_has_a_place_for_the_people_that_is_hidden_while_empty()
    {
        var page = await Read("/index.html");

        var bar = Regex.Match(page, "<header class=\"topbar\">.*?</header>", RegexOptions.Singleline).Value;
        var place = Regex.Match(bar, "<[a-z]+[^>]*\\sid=\"people\"[^>]*>").Value;
        Assert.True(place.Length > 0, "The top bar needs an element with id=\"people\".");
        Assert.True(Regex.IsMatch(place, "\\shidden[\\s>=]"), "The element must be hidden until others are there.");
    }

    [Fact]
    public async Task Eight_colours_are_different_and_readable_on_the_paper()
    {
        var css = await Read("/app.css");

        var paper = Colour(css, "paper");
        var colours = Enumerable.Range(0, 8).Select(number => Colour(css, $"person-{number}")).ToList();

        Assert.Equal(8, colours.Distinct().Count());
        for (var number = 0; number < 8; number++)
        {
            var contrast = (Light(paper) + 0.05) / (Light(colours[number]) + 0.05);
            Assert.True(contrast >= 4.5, $"--person-{number} has contrast {contrast:F1} on --paper, 4.5 is needed.");
        }
    }

    [Fact]
    public async Task Long_names_are_cut_in_the_page() =>
        Assert.Contains("text-overflow: ellipsis", await Read("/app.css"));

    private static int Colour(string css, string name)
    {
        var match = Regex.Match(css, $"--{name}:\\s*#([0-9a-fA-F]{{6}})\\s*;");
        Assert.True(match.Success, $"app.css needs --{name} as a colour of the form #RRGGBB.");
        return int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    // The relative luminance of WCAG 2.
    private static double Light(int colour)
    {
        static double Part(int value)
        {
            var share = value / 255.0;
            return share <= 0.04045 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Part((colour >> 16) & 255)) + (0.7152 * Part((colour >> 8) & 255))
            + (0.0722 * Part(colour & 255));
    }
}
