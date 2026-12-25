using System.Net;
using System.Text.RegularExpressions;

namespace Ltx.Tests;

/// <summary>The page files of the PDF column. How it looks and reacts is checked by hand.</summary>
public sealed class PdfPageTests
{
    private static async Task<string> Read(string address)
    {
        using var app = new TestApp();
        var response = await app.Browser().GetAsync(address);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        return await response.Content.ReadAsStringAsync();
    }

    private static async Task<string> Column()
    {
        var column = Regex.Match(
            await Read("/index.html"), "<section id=\"pdf\".*?</section>", RegexOptions.Singleline).Value;
        Assert.True(column.Length > 0, "index.html needs <section id=\"pdf\">.");
        return column;
    }

    [Theory]
    [InlineData("/js/pdf.js", "text/javascript")]
    [InlineData("/js/pdf-place.js", "text/javascript")]
    [InlineData("/lib/pdf_viewer.mjs", "text/javascript")]
    [InlineData("/lib/pdf.worker.mjs", "text/javascript")]
    [InlineData("/lib/pdf_viewer.css", "text/css")]
    public async Task File_is_served(string address, string type)
    {
        using var app = new TestApp();

        var response = await app.Browser().GetAsync(address);

        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{address} is missing.");
        Assert.Equal(type, response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("pdf-page")]
    [InlineData("pdf-pages")]
    [InlineData("pdf-zoom-out")]
    [InlineData("pdf-zoom-in")]
    [InlineData("pdf-fit")]
    [InlineData("pdf-download")]
    [InlineData("pdf-state")]
    [InlineData("pdf-note")]
    [InlineData("pdf-view")]
    public async Task PDF_column_has_the_element(string id) =>
        Assert.True(
            (await Column()).Contains($"id=\"{id}\"", StringComparison.Ordinal),
            $"section#pdf needs an element with id=\"{id}\".");

    [Theory]
    [InlineData("pdf-zoom-out", "Zoom out")]
    [InlineData("pdf-zoom-in", "Zoom in")]
    public async Task Zoom_button_has_a_name(string id, string name)
    {
        var button = Regex.Match(await Column(), $"<button[^>]*\\sid=\"{id}\"[^>]*>").Value;

        Assert.Contains($"aria-label=\"{name}\"", button);
    }

    [Fact]
    public async Task Fit_width_button_says_so() =>
        Assert.Matches("<button[^>]*\\sid=\"pdf-fit\"[^>]*>\\s*Fit width\\s*</button>", await Column());

    [Fact]
    public async Task Download_link_downloads_a_pdf_file()
    {
        var link = Regex.Match(await Column(), "<a[^>]*\\sid=\"pdf-download\"[^>]*>").Value;

        Assert.Matches("\\sdownload=\"[^\"]+\\.pdf\"", link);
    }

    [Fact]
    public async Task Page_loads_the_style_of_the_viewer() =>
        Assert.Matches("<link[^>]*href=\"lib/pdf_viewer\\.css\"", await Read("/index.html"));

    [Fact]
    public async Task App_makes_the_PDF_pane_and_hands_it_to_the_build_script()
    {
        var script = await Read("/js/app.js");

        Assert.Contains("new PdfPane(", script);
        Assert.Contains("setPdfPane(", script);
    }

    [Theory]
    [InlineData("/lib/pdf.mjs")]
    [InlineData("/lib/pdf_viewer.mjs")]
    [InlineData("/lib/pdf.worker.mjs")]
    [InlineData("pdfjsLib")]
    [InlineData("workerSrc")]
    [InlineData("PDFViewer")]
    [InlineData("EventBus")]
    [InlineData("PDFLinkService")]
    [InlineData("externalLinkTarget")]
    [InlineData("noopener noreferrer")]
    [InlineData("page-width")]
    [InlineData("The PDF could not be loaded.")]
    [InlineData("Try again")]
    public async Task PDF_script_has(string text) => Assert.Contains(text, await Read("/js/pdf.js"));

    [Theory]
    [InlineData("isEvalSupported")]
    [InlineData("enableXfa")]
    public async Task Documents_are_opened_with_the_option_off(string option) =>
        Assert.Matches($"{option}\\s*:\\s*false", await Read("/js/pdf.js"));

    [Fact]
    public async Task Scripting_in_PDFs_stays_off()
    {
        var script = await Read("/js/pdf.js");

        Assert.DoesNotContain("PDFScriptingManager", script);
        Assert.DoesNotContain("pdf.sandbox", script);
    }

    [Fact]
    public async Task Libraries_are_loaded_only_when_needed()
    {
        var script = await Read("/js/pdf.js");

        Assert.Contains("import(", script);
        Assert.DoesNotMatch("(?m)^\\s*(import|export)\\b[^(\\n]*[\"']/?lib/pdf", script);
        Assert.DoesNotMatch("<script[^>]*lib/pdf", await Read("/index.html"));
    }

    [Theory]
    [InlineData("/js/pdf.js")]
    [InlineData("/js/pdf-place.js")]
    public async Task Script_never_inserts_text_as_HTML(string address)
    {
        var script = await Read(address);

        Assert.DoesNotContain("innerHTML", script);
        Assert.DoesNotContain("outerHTML", script);
        Assert.DoesNotContain("insertAdjacentHTML", script);
    }
}
