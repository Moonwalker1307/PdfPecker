using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfPecker.Css;
using PdfPecker.Fonts;
using PdfPecker.Html;
using PdfPecker.Images;
using PdfPecker.Rendering.Fonts;
using PdfPecker.Rendering.Graphics;
using PdfPecker.Rendering.Images;
using PdfPecker.Rendering.Parsing;
using static PdfPecker.Tests.PdfTestHelpers;

namespace PdfPecker.Tests;

/// <summary>
/// Small inputs that used to make the converter run for hours, exhaust memory or crash: each must now finish quickly
/// (the cancellation token fails the test instead of hanging the run) or stop at a limit.
/// </summary>
/// <remarks>
/// Several of these run up to a work budget, such as twenty million drawing operations, against a wall-clock bound.
/// On a busy CI runner that also tests three target frameworks at once, competing with the rest of the suite made them
/// miss that bound, so they run in their own collection after the parallel tests instead of alongside them.
/// </remarks>
[Collection(HostileInputCollection.Name)]
public class HostileInputTests
{
    private static string Repeat(string s, int n) => new StringBuilder(s.Length * n).Insert(0, s, n).ToString();

    private static byte[] Bounded(string html, PdfOptions? options = null)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return HtmlToPdf.Convert(html, options, cts.Token);
    }

    private static T Bounded<T>(Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Did not finish in time");
        return task.Result;
    }

    [Theory]
    [InlineData("&#xFFFFFFFF;")]
    [InlineData("&#x80000000;")]
    [InlineData("<a title='&#xFFFFFFFF;'>x</a>")]
    public void Character_references_that_overflow_become_the_replacement_character(string html)
    {
        // Eight hex digits overflowed the decoder's int into a negative code point, which passed the range check and
        // escaped as an ArgumentException from char.ConvertFromUtf32. Browsers decode them as U+FFFD.
        Assert.NotEmpty(Bounded("<p>" + html + "</p>"));
        Assert.Equal("\uFFFD", HtmlEntities.Decode("&#xFFFFFFFF;"));
    }

    [Fact]
    public void Rounded_boxes_split_over_columns_on_many_pages_stay_linear()
    {
        // Each column holds its part of every rounded box around it, drawn whole and clipped to the column. The parts
        // of a box as tall as a hundred pages must not each be split over every page the box reaches, and a page must
        // not redraw the parts of all the pages before it.
        const int depth = 200;
        string html = "<style>.c { columns: 3 } .b { border: 1pt solid #888; border-radius: 2pt; padding: 0 1pt }</style><div class=\"c\">"
            + Repeat("<div class=\"b\">", depth) + Repeat("x<br>", 24_000) + Repeat("</div>", depth) + "</div>";
        Assert.NotEmpty(Bounded(html));
    }

    [Fact]
    public void Content_moved_out_of_tables_stays_linear()
    {
        // Each stray node between rows goes in front of its table; inserting at the table's place must not search or
        // shift its parent's children for every node. Tables nested in the moved content repeat it at every level.
        var parse = Bounded(() => Html.HtmlParser.Parse("<table>" + Repeat("<b>x</b>y<input>", 100_000) + "<tr><td>1</table>", impliedStructure: false));
        Assert.Equal("table", ((Html.Element)parse.Children[^1]).Name);
        AssertStructurallyValid(Bounded("<table>" + Repeat("<div>a<table>b<tr>", 200) + "<td>c</table>"));
    }

    [Fact]
    public void Repeated_body_and_html_tags_merge_a_bounded_number_of_attributes()
    {
        var doc = Bounded(() => Html.HtmlParser.Parse(
            string.Concat(Enumerable.Range(0, 50_000).Select(i => $"<body k{i}=1><html m{i}=1>"))));
        Assert.True(doc.FindFirst("body")!.Attributes.Count <= 1000);
        Assert.Single(doc.Children.OfType<Html.Element>());
    }

    [Fact]
    public void A_tag_of_many_thousands_of_attributes_parses_in_linear_time()
    {
        // Each attribute was checked against all the ones before it for a duplicate: 300,000 attributes on one tag, a
        // 3 MB document, took minutes. The first of two attributes of the same name still counts.
        string html = "<div a=first " + string.Join(" ", Enumerable.Range(0, 300_000).Select(i => $"a{i}=x")) + " a=second>x</div>";
        var doc = Bounded(() => Html.HtmlParser.Parse(html));
        var div = doc.FindFirst("div")!;
        Assert.Equal(300_001, div.Attributes.Count);
        Assert.Equal("first", div.GetAttribute("a"));
        Assert.Equal("x", div.GetAttribute("a299999"));
    }

    [Fact]
    public void Attribute_selectors_on_a_tag_of_many_attributes_take_linear_time()
    {
        // Every attribute selector looked the attribute up in the element's list: 40,000 selectors against a tag of
        // 300,000 attributes took about half a minute and ignored cancellation, as one element's style is not cancelled.
        string html = "<style>" + string.Concat(Enumerable.Range(0, 40_000).Select(i => $"[b{i}]{{color:red}}")) + "[a5]{color:#00f}</style>"
            + "<p " + string.Join(" ", Enumerable.Range(0, 300_000).Select(i => $"a{i}=x")) + ">x</p>";
        Assert.NotEmpty(Bounded(() => HtmlToPdf.Convert(html)));
    }

    [Fact]
    public void A_head_opened_again_and_again_stays_linear()
    {
        // Head content after </head> opens the head again; that must not move the children it already has each time.
        var doc = Bounded(() => Html.HtmlParser.Parse("<head>" + Repeat("<meta></head>", 200_000)));
        Assert.Equal(200_000, doc.FindFirst("head")!.Children.Count);
    }

    // 3D transform lists multiply 4x4 matrices: huge, tiny, NaN-making and behind-the-viewer values must end in a drawn
    // or hidden box, never an exception, and a long list stays capped.
    [Theory]
    [InlineData("transform:perspective(1px) translateZ(1e38px) rotateX(1e30deg)")]
    [InlineData("transform:perspective(0.0001px) rotate3d(1e38,1e38,1e38,720deg) scale3d(1e38,1e-38,1e38)")]
    [InlineData("transform:matrix3d(1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38,1e38)")]
    [InlineData("transform:matrix3d(0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0)")]
    [InlineData("transform:perspective(100px) translateZ(150px)")]
    [InlineData("transform:rotate3d(0,0,0,45deg) rotateY(90deg) rotateX(90deg)")]
    [InlineData("perspective:1e38px;perspective-origin:-1e38px 1e38px")]
    [InlineData("perspective:0;transform:rotateY(45deg)")]
    public void Transforms_in_3D_with_extreme_values_stay_finite(string declarations)
    {
        AssertStructurallyValid(Bounded($"<div style='perspective:50px'><div style='width:100px;height:50px;background:red;{declarations}'>text</div></div>"));
        AssertStructurallyValid(Bounded($"<div style='{declarations}'><div style='width:100px;height:50px;background:red;transform:rotateY(80deg)'>text</div></div>"));
    }

    [Fact]
    public void Long_3D_transform_lists_are_capped()
    {
        AssertStructurallyValid(Bounded("<div style='width:10px;height:10px;background:red;transform:" + Repeat("rotate3d(1,2,3,10deg) ", 100_000) + "'>x</div>"));
    }

    [Fact]
    public void Deeply_nested_writing_modes_stay_bounded()
    {
        // Each turned box is laid out to measure it and again to place it; alternating writing modes nest that work.
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append(i % 2 == 0 ? "<div style='writing-mode:vertical-rl'>x " : "<div style='writing-mode:horizontal-tb'>y ");
        AssertStructurallyValid(Bounded(sb.Append(Repeat("</div>", 5000)).ToString()));
    }

    [Fact]
    public void Text_autospace_in_one_long_word_stays_linear()
    {
        // keep-all leaves the alternating letters one word, which every space splits.
        AssertStructurallyValid(Bounded("<p style='text-autospace:normal;word-break:keep-all'>" + Repeat("日a", 100_000) + "</p>"));
    }

    [Fact]
    public void Deeply_nested_math_stays_bounded()
    {
        // Fractions nested deeper than the math layout goes are left out; math inside the text of math is a formula of
        // its own laid out inside the token, each level as an inline-block. Both run on a thread with the 1.5 MB stack
        // of Windows' thread pool.
        byte[]? fractions = null, inText = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                fractions = Bounded("<math>" + Repeat("<mfrac><mi>a</mi><mrow>", 3000) + "<mi>b</mi>" + Repeat("</mrow></mfrac>", 3000) + "</math>");
                inText = Bounded(Repeat("<math><mtext>a", 3000) + Repeat("</mtext></math>", 3000));
            }
            catch (Exception e) { error = e; }
        }, 1536 * 1024);
        thread.Start();
        thread.Join();
        if (error != null) throw new AggregateException(error);
        AssertStructurallyValid(fractions!);
        AssertStructurallyValid(inText!);
    }

    [Theory]
    [InlineData("<math><mspace width='1e30em' height='1e30em' depth='-1e30em'/><mi>x</mi></math>")]
    [InlineData("<math><mfrac linethickness='1e30'><mi>a</mi><mi>b</mi></mfrac></math>")]
    [InlineData("<math><mpadded width='-1e30em' voffset='1e30em' lspace='nanem'><mi>x</mi></mpadded></math>")]
    [InlineData("<math><mstyle scriptlevel='-999999'><mi>x</mi></mstyle><mstyle scriptlevel='99999999999'><mi>y</mi></mstyle></math>")]
    [InlineData("<math><mmultiscripts><mi>x</mi><mprescripts/><mprescripts/><none/></mmultiscripts><mtable><mtr></mtr><mlabeledtr/></mtable></math>")]
    [InlineData("<math><mo lspace='1e38em' rspace='-1e38em' stretchy=true symmetric=true>(</mo><mspace height=1e9px /></math>")]
    public void Extreme_math_sizes_end_in_a_limit_or_a_bounded_document(string html)
    {
        try
        {
            AssertStructurallyValid(Bounded(html));
        }
        catch (PdfLimitException)
        {
        }
    }

    [Fact]
    public void Deeply_nested_ruby_stays_bounded()
    {
        // Each ruby pair is an inline-block whose annotation and base are measured; a base holding the next ruby nests
        // that work. It runs on a thread with the 1.5 MB stack of Windows' thread pool, which rubies nested as deep as the
        // parser allows overflowed while every level stacked its annotation.
        byte[]? pdf = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { pdf = Bounded(Repeat("<ruby>a", 3000) + Repeat("<rt>b</rt></ruby>", 3000)); }
            catch (Exception e) { error = e; }
        }, 1536 * 1024);
        thread.Start();
        thread.Join();
        if (error != null) throw new AggregateException(error);
        AssertStructurallyValid(pdf!);
    }

    [Fact]
    public void Many_ruby_pairs_stay_linear()
    {
        AssertStructurallyValid(Bounded("<p>" + Repeat("<ruby>漢<rp>(</rp><rt>かん</rt><rp>)</rp>字<rt>じ</rt></ruby>の", 20_000) + "</p>"));
        // Annotations under their bases are column flex boxes, and annotations after the first of a base have empty bases.
        AssertStructurallyValid(Bounded("<p style='ruby-position: under; ruby-align: space-between'>" + Repeat("<ruby>漢<rt>か ん</rt>" + Repeat("<rt>x</rt>", 10) + "</ruby>", 5_000) + "</p>"));
    }

    [Fact]
    public void Font_relative_units_stay_linear()
    {
        // A value with thousands of ex, ch and lh lengths is rewritten only up to a limit, and every element with such a
        // length measures its font.
        var sb = new StringBuilder("<style>p{font-family:Courier;margin:0 0 0 1ch} .w{width:calc(");
        for (int i = 0; i < 5000; i++) sb.Append("1ex + 2ch + ");
        sb.Append("1lh)}</style>");
        for (int i = 0; i < 2000; i++) sb.Append("<p class=w style='line-height:").Append(i % 7).Append("lh;font-size:").Append(10 + i % 20).Append("ex'>x</p>");
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Justifying_long_lines_between_characters_stays_fast()
    {
        // Letters with combining marks cannot be spaced out with letter spacing: each becomes a piece of its own.
        string word = Repeat("e\u0301", 20_000);
        var pdf = Bounded("<style>p { text-align: justify; text-justify: inter-character; width: 300pt }</style>"
            + "<p>" + word + " " + word + " x</p><p>" + Repeat("漢字 ", 20_000) + "</p>");
    }

    [Fact]
    public void Thousands_of_marks_on_one_base_shape_in_linear_time()
    {
        // Found by the fuzzer: target html, timeout-522fb4dc. Each mark searched back over every mark before it for its
        // base, and then summed the advances between them, so a long run of marks took the square of its length.
        var options = new PdfOptions();
        options.Fonts.Add(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansHebrew-Subset.ttf")), "He");
        AssertStructurallyValid(Bounded("<p style='font-family:He'>\u05E9" + Repeat("\u05B9", 80_000) + "</p>", options));
    }

    [Fact]
    public void Long_runs_of_marks_out_of_order_shape_in_linear_time()
    {
        // Marks above and below in turn: putting them in canonical order by insertion moved every mark below past all the
        // marks above before it, the square of the run's length. Runs over 32 marks now keep their order, as in HarfBuzz.
        var options = new PdfOptions();
        options.Fonts.Add(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf")), "Ar");
        AssertStructurallyValid(Bounded("<p>a" + Repeat("\u0301\u0323", 40_000) + "</p><p dir=rtl style='font-family:Ar'>\u0628"
            + Repeat("\u0654\u064E", 40_000) + "</p>", options));
    }

    [Fact]
    public void Thousands_of_nested_multi_column_boxes_stay_fast()
    {
        // Found by the fuzzer: target html, timeout-36981e1b. Each multi-column box divides the width again, and each
        // level copied all the content inside it into its columns; columns narrower than a pixel are now one column.
        string level = "<h2>Multi-column</h2><div class=cols><h3>column-span: all heading</h3><p>Column rules sit in the gaps between columns.";
        AssertStructurallyValid(Bounded("<style>.cols { columns: 3; column-gap: 14pt } .cols h3 { column-span: all }</style>" + Repeat(level, 2400)));
    }

    [Fact]
    public void Svg_text_with_a_position_for_every_character_stays_bounded()
    {
        // Each character with a value of its own is a shape of its own, which the drawing's budget pays for.
        string values = string.Join(" ", Enumerable.Repeat("1", 200_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded($"<svg width='400' height='100'><text x='0' y='50' dx='{values}' rotate='{values}'>{Repeat("ab", 100_000)}"
            + $"<tspan dy='{values}'>{Repeat("c", 200_000)}</tspan></text></svg>"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void Spanners_deep_in_nested_blocks_stay_linear()
    {
        // Each block around a spanner is split once for each spanner in it: thousands of spanners at the bottom of
        // hundreds of nested blocks, and a spanner at every level, are lifted only from a few blocks deep.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded("<style>h2 { column-span: all; margin: 0 } div { padding: 1px }</style><section style='columns: 2'>"
            + Repeat("<div>a<h2>s</h2>", 250) + Repeat("b<h2>t</h2>", 3000) + Repeat("</div>", 250) + "</section>"));
        AssertStructurallyValid(Bounded("<section style='columns: 3'><ol>" + Repeat("<li>a<h2 style='column-span: all'>s</h2>b</li>", 5000) + "</ol></section>"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void Columns_full_of_footnote_calls_stay_bounded()
    {
        // Columns are laid out again to leave room for the footnotes called in them, a few times at most.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded("<style>.fn { float: footnote }</style><div style='columns: 3'>"
            + Repeat("<p>a<span class='fn'>note</span> b c d e f g h</p>", 2000) + "</div>"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void Balancing_lines_of_thousands_of_tiny_words_stays_fast()
    {
        // Choosing breaks again costs the square of a line's break opportunities: tiny words on wide lines keep their
        // greedy breaks, and balance falls back to a few more greedy passes.
        string paragraph = "<p>" + Repeat("a ", 5000) + "</p>";
        var pdf = Bounded("<style>@page { size: 1000pt 1000pt } body { font-size: 1pt } p { text-wrap: balance } div p { text-wrap: pretty }</style>"
            + Repeat(paragraph, 20) + "<div>" + Repeat(paragraph, 20) + "</div>");
        Assert.NotEmpty(pdf);
    }

    [Fact]
    public void Skipping_ink_under_long_underlined_text_stays_fast()
    {
        // Every glyph is measured against the line; the gaps are sorted and merged once per run of text.
        string text = Repeat("gyp jq ", 30_000);
        var pdf = Bounded("<style>p { text-decoration: underline double; text-decoration-skip-ink: all; font-size: 6pt }"
            + " p.o { text-decoration: overline wavy }</style><p>" + text + "</p><p class=o>" + Repeat("ÅÉÎ ", 30_000) + "</p>");
        Assert.NotEmpty(pdf);
    }

    [Fact]
    public void Custom_property_expansion_is_capped()
    {
        // Each variable uses the previous one four times: 4^40 characters if expanded.
        var sb = new StringBuilder("<style>:root{--a0:x;");
        for (int i = 1; i < 40; i++) sb.Append($"--a{i}:var(--a{i - 1}) var(--a{i - 1}) var(--a{i - 1}) var(--a{i - 1});");
        sb.Append("} p{font-family:var(--a39)}</style><p>text</p>");
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Custom_function_expansion_is_capped()
    {
        // Each function calls the previous one four times (4^40 calls if expanded), one calls itself forever, and
        // locals use each other four times over.
        var sb = new StringBuilder("<style>@function --f0(--x) { result: var(--x) }");
        for (int i = 1; i < 40; i++) sb.Append($"@function --f{i}(--x) {{ result: --f{i - 1}(var(--x)) --f{i - 1}(var(--x)) --f{i - 1}({{var(--x), var(--x)}}) --f{i - 1}(var(--x)) }}");
        sb.Append("@function --self(--x) { result: --self(--self(var(--x))) }");
        sb.Append("@function --locals() { --l0: x;");
        for (int i = 1; i < 40; i++) sb.Append($"--l{i}: var(--l{i - 1}) var(--l{i - 1}) var(--l{i - 1}) var(--l{i - 1});");
        sb.Append("result: var(--l39) }");
        sb.Append("p { font-family: --f39(x); margin: --self(1px); --v: --locals(); width: var(--v) }</style>").Append(Repeat("<p>text</p>", 2000));
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    // Lengths near the float range overflowed to infinity once added or scaled in layout, and the box geometry built from
    // them reached the painters as NaN, where rounding it threw ArithmeticException.
    [Theory]
    [InlineData("h2{margin:x -1e38;border-bottom-style:dotted;border-radius:4px}")]
    [InlineData("h2{margin:0 -1e38px;border:3px solid;border-bottom:5px double red;border-radius:4px}")]
    [InlineData("h2{margin:0 -3e38px;border:9px groove;border-left-style:dashed;border-radius:1e38px}")]
    [InlineData("h2{margin:0 -1e38em;border:2px solid;border-top-color:red;border-radius:4px}")]
    [InlineData("h2{width:1e38em;padding:1e38px;outline:3px dotted;outline-offset:1e38px;border-radius:4px}")]
    [InlineData("h2{margin-left:-1e38px;box-shadow:1e38px 1e38px 1e38px 1e38px red, inset 0 0 4px 1e38px blue;border-radius:4px}")]
    [InlineData("h2{font-size:1e38px;border:1em dotted;border-radius:1em;text-indent:-1e38em}")]
    [InlineData("h2{margin:0 calc(-1e38px * 4);border:1px solid;border-bottom-style:dotted;border-radius:4px}")]
    [InlineData("div{width:1e30%;margin-left:-1e30%;border:1px solid;border-left-style:dotted;border-radius:4px}",
        "<div><div><div><div><div><div><div><div><div><div>x</div></div></div></div></div></div></div></div></div></div>")]
    public void Huge_lengths_give_finite_box_geometry(string css, string body = "<h2>title</h2><p>text</p>")
    {
        // A font millions of points tall can make the document longer than the page limit, which is a documented outcome.
        byte[]? pdf = null;
        var ex = Record.Exception(() => pdf = Bounded($"<style>{css}</style>{body}"));
        if (ex != null) Assert.IsType<PdfLimitException>(ex);
        else AssertStructurallyValid(pdf!);
    }

    // Lower-case words, which small capitals keep whole; the test texts add words that bidi and small capitals each cut
    // in two, in different places (aB|א and A|Bא).
    private const string Lower = "lorem ipsum dolor sit amet consectetur adipiscing elit sed do eiusmod tempor";

    // Small capitals and bidi levels cut a ::first-line's words into other pieces than the usual lines' words. The
    // first-line pieces were resolved for bidi only after their count had been compared with the usual pieces', so
    // when the counts happened to match before that, the line breaker read past the end of the usual list once the
    // first line was full.
    [Theory]
    [InlineData("font-variant: small-caps", Lower + " aBא")]
    [InlineData("font-variant: small-caps", "aBא " + Lower + " aBא aBא")]
    [InlineData("font-variant: small-caps; letter-spacing: 3px", Lower + " aBא")]
    [InlineData("font-variant: small-caps; word-spacing: 9px", Lower + " aBא")]
    [InlineData("font-variant: small-caps; font-size: 30px", Lower + " aBא")]
    [InlineData("font-variant: small-caps; font-weight: bold", "123年4月5日 اللَّهِ תל־אביב elit " + Lower + " aBא")]
    [InlineData("font-variant: small-caps; text-transform: uppercase", Lower + " aBא")]
    [InlineData("font-variant: all-small-caps", "lorem <bdi>ipsum aBא</bdi> <span dir=rtl>dolor aBא</span> " + Lower + " aBא")]
    [InlineData("font-variant: small-caps", "lorem aBא<br>" + Lower + " aBא")]
    [InlineData("font-variant: small-caps", "loremipsumdolorsitametconsecteturadipiscingelit aBא " + Lower + " aBא")]
    [InlineData("text-transform: lowercase", "Hyphenation Extraordinarily Complicated Hyphenation Extraordinarily Complicated aBא")]
    [InlineData("text-transform: uppercase; font-size: 20px", "hyphenation extraordinarily complicated hyphenation extraordinarily complicated aBא")]
    public void First_line_cut_into_other_pieces_than_the_usual_lines_renders(string firstLine, string text)
    {
        foreach (string block in new[] { "", "direction: rtl;", "overflow-wrap: anywhere;", "unicode-bidi: plaintext;", "hyphens: auto;" })
            foreach (string firstLetter in new[] { "", "p::first-letter { color: red }" })
            {
                var html = $"<style>p::first-line {{ {firstLine} }} {firstLetter}</style>"
                    + $"<p lang=en style='width: 120px; {block}'>{text}</p>";
                AssertStructurallyValid(Bounded(html));
            }
    }

    [Theory]
    [InlineData("\u05A7\uFFFD")]
    [InlineData("\u0301hyphenation")]
    [InlineData("\u0301\u0302\u0303")]
    public void Hyphenating_a_word_that_starts_with_a_combining_mark_does_not_recurse(string word)
    {
        // Found by the fuzzer: target html, crash-fc14afb8. A word with combining marks is composed letter by letter
        // for the patterns, but a mark with no letter before it stays a mark, so the composed word was composed again
        // until the stack overflowed and the process died.
        AssertStructurallyValid(Bounded($"<p lang=en style='hyphens: auto'>{word}</p>"));
    }

    [Fact]
    public void Hyphenating_a_decomposed_word_with_a_letter_beyond_the_basic_plane_does_not_throw()
    {
        // Found by the fuzzer: target html, exception-1f68b0e4. Composing a decomposed word letter by letter took each
        // half of a surrogate pair as a letter of its own, and normalising half a pair throws ArgumentException.
        AssertStructurallyValid(Bounded("<p lang=en style='hyphens: auto; width: 40pt'>Lorem cafe\u0301\U0001D400hyphenation ipsum</p>"));
    }

    [Fact]
    public void Many_custom_properties_on_many_elements_stay_linear()
    {
        var sb = new StringBuilder("<style>:root{");
        for (int i = 0; i < 20000; i++) sb.Append($"--v{i}:{i}px;");
        sb.Append("} *{--x:1} p{margin-left:var(--v19999)}</style>").Append(Repeat("<p>x</p>", 20000));
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Custom_properties_still_inherit_and_override()
    {
        var doc = Styled("<style>:root{--c:red} .b{--c:blue} p{color:var(--c)} .n{--c:initial}</style>"
            + "<p id=a>a</p><div class=b><p id=b>b</p><div class=n><p id=n style='color:var(--c, lime)'>n</p></div></div>");
        Assert.Equal(0xFFFF0000u, ById(doc, "a").Style.Color);
        Assert.Equal(0xFF0000FFu, ById(doc, "b").Style.Color);
        Assert.Equal(0xFF00FF00u, ById(doc, "n").Style.Color);
    }

    // revert-layer in every one of many layers rolls back through all of them to the first. A revert that meets another
    // goes on from there instead of recursing, so the cost is one look back per element and the stack stays flat.
    [Fact]
    public void Revert_layer_in_many_layers_stays_linear()
    {
        var sb = new StringBuilder("<style>@layer base { p { margin-top: 3px; color: red } }");
        for (int i = 0; i < 400; i++) sb.Append($"@layer l{i} {{ p {{ margin-top: revert-layer; color: revert-layer; font-size: revert-layer }} }}");
        sb.Append("p { margin-top: revert-layer; color: revert-layer; font-size: revert-layer }</style>");
        for (int i = 0; i < 2000; i++) sb.Append($"<p style='--i:{i}'>x</p>");
        var html = sb.ToString();
        var doc = Bounded(() => Styled(html));
        var p = doc.FindFirst("p")!.Style;
        Assert.Equal(2.25f, p.MarginTop.Resolve(0));
        Assert.Equal(0xFFFF0000u, p.Color);
        AssertStructurallyValid(Bounded(html));
    }

    // Fuzz finding (html, timeout-ef577db1): hundreds of copies of one rule with sibling-index() substituted and parsed
    // every copy for every element, though only the last one counts. An overridden substitution is now skipped.
    [Fact]
    public void Many_overridden_substituted_declarations_stay_linear()
    {
        var sb = new StringBuilder("<style>");
        for (int i = 0; i < 2000; i++) sb.Append("*{margin-left:calc(sibling-index() * 1pt)} p{color:var(--c, red)}");
        sb.Append("p{color:var(--c, lime)}</style>");
        for (int i = 0; i < 3000; i++) sb.Append(i == 2 ? "<p id=c>x</p>" : "<p>x</p>");
        var html = sb.ToString();
        var doc = Bounded(() => Styled(html));
        var third = ById(doc, "c").Style;
        Assert.Equal(3f, third.MarginLeft.Resolve(0));
        Assert.Equal(0xFF00FF00u, third.Color);
        AssertStructurallyValid(Bounded(html));
    }

    // A later declaration whose substitution fails still overrides an earlier one: the property is unset.
    [Fact]
    public void Failed_substitution_after_a_substituted_declaration_unsets_the_property()
    {
        var doc = Styled("<style>p{margin-left:5pt} p{margin-left:calc(sibling-index() * 1pt)} p{margin-left:var(--none)}"
            + " p{color:var(--c, lime)} p{color:var(--none)}</style><div style='color:blue'><p id=a>a</p></div>");
        var a = ById(doc, "a").Style;
        Assert.Equal(0f, a.MarginLeft.Resolve(0));
        Assert.Equal(0xFF0000FFu, a.Color);
    }

    // Fuzz finding (css, timeout-d0d017cf): a variable that names itself in its reference and again in each nested
    // fallback was resolved twice per level down to the depth limit, about 2^32 substitutions.
    [Fact]
    public void Self_referencing_custom_property_with_nested_fallbacks_is_linear()
    {
        var value = new StringBuilder();
        for (int i = 0; i < 40; i++) value.Append("var(--a, ");
        value.Append("10px").Append(')', 40);
        var doc = Bounded(() => Styled($"<style>:root{{--a:{value}}} p{{color:var(--a, lime)}}</style><p id=a>a</p>"));
        Assert.Equal(0xFF00FF00u, ById(doc, "a").Style.Color);
    }

    // The same blow-up without a cycle: each variable names the next one twice, and every one ends up empty.
    [Fact]
    public void Custom_properties_that_resolve_to_nothing_are_resolved_once()
    {
        var sb = new StringBuilder("<style>:root{");
        for (int i = 0; i < 40; i++) sb.Append($"--a{i}:var(--a{i + 1},)var(--a{i + 1},);");
        sb.Append("--a40:var(--none,)} p{margin-left:var(--a0) 1pt}</style><p>text</p>");
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    // Attribute values are untrusted text that attr() type(*) reads as CSS: each attribute names the next one twice, in
    // its value and its fallback, which without a budget is 2^40 lookups; a self-reference in every fallback is a cycle.
    [Fact]
    public void Attr_references_between_attributes_are_bounded()
    {
        var p = new StringBuilder("<style>p{width:attr(data-a0 type(*), 1px);margin-left:attr(data-a0 type(*));--x:attr(data-a0 type(*))}</style><p");
        for (int i = 0; i < 40; i++) p.Append($" data-a{i}='attr(data-a{i + 1} type(*), attr(data-a{i + 1} type(*))) attr(data-a{i + 1} type(*))'");
        p.Append(" data-a40='attr(data-a0 type(*), attr(data-a0 type(*), 2px))'>text</p>");
        p.Append("<p style='width:attr(data-v px)' data-v='").Append('9', 200_000).Append("'>long</p>");
        AssertStructurallyValid(Bounded(Repeat(p.ToString(), 20)));
    }

    // Review finding: the check of attr() calls found each one's closing parenthesis and copied its arguments, so attr()
    // nested 20,000 deep in its own fallback took 14 s and 19 GB to parse (and 137 s in content).
    [Theory]
    [InlineData("p{width:", "attr(a px, ", "1px")]
    [InlineData("p::before{content:", "attr(a, ", "\"x\"")]
    [InlineData("p{--x:", "attr(a type(<length>), ", "1px")]
    public void Deeply_nested_attr_fallbacks_parse_in_linear_time(string start, string call, string end)
    {
        const int depth = 20_000;
        var html = $"<style>{start}{Repeat(call, depth)}{end}{new string(')', depth)}}}</style><p data-b=1>text</p>";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Took {sw.Elapsed}");
    }

    // Review finding: attributes that each name the next one twice built about a megabyte per declaration, which the
    // lookup budget alone allowed; the characters an attr() builds are now budgeted too.
    [Fact]
    public void Attr_results_that_double_are_capped_in_size()
    {
        var p = new StringBuilder("<p class=d");
        for (int i = 0; i < 16; i++) p.Append($" data-a{i}='attr(data-a{i + 1} type(*)) attr(data-a{i + 1} type(*))'");
        p.Append(" data-a16='xxxxxxxxxxxxxxxxxxxxxxxxxxxxxx'>text</p>");
        var html = "<style>.d{font-family:attr(data-a0 type(*));--x:attr(data-a0 type(*));--y:attr(data-a1 type(*))}</style>" + Repeat(p.ToString(), 100);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Took {sw.Elapsed}");
    }

    [Fact]
    public void Custom_properties_on_a_reference_cycle_take_the_fallback()
    {
        var doc = Styled("<style>:root{--a:var(--b, red); --b:var(--a, red); --c:var(--a, blue)} #a{color:var(--a, lime)}"
            + " #b{color:var(--b, lime)} #c{color:var(--c)}</style><p id=a>a</p><p id=b>b</p><p id=c>c</p>");
        Assert.Equal(0xFF00FF00u, ById(doc, "a").Style.Color);
        Assert.Equal(0xFF00FF00u, ById(doc, "b").Style.Color);
        Assert.Equal(0xFF0000FFu, ById(doc, "c").Style.Color);
    }

    // Fuzz finding (html, memory-0aab5f6e): a huge negative padding made the line billions of points wide, and its
    // leader built a string of a billion dots.
    [Fact]
    public void Leader_on_a_huge_line_is_capped()
    {
        AssertStructurallyValid(Bounded("<style>\"\"{}ul{padding:-1e38}:after{content:leader(dotted)target-counter(,)</style><ul"));
    }

    [Fact]
    public void Nested_rules_that_repeat_the_parent_selector_stay_small()
    {
        // Four "&" per level would make selectors 4^16 characters long at the deepest nesting level.
        var css = ".a { " + Repeat("& & & & { color: red; ", 15) + Repeat("} ", 16);
        AssertStructurallyValid(Bounded($"<style>{css} p {{ color: blue }}</style><p class=a>x</p>"));
        var doc = Styled("<style>.a { & .b { color: lime } & + & { color: blue } }</style>"
            + "<div class=a><p id=x class=b>x</p></div><p id=y class=a>y</p><p id=z class=a>z</p>");
        Assert.Equal(0xFF00FF00u, ById(doc, "x").Style.Color);
        Assert.Equal(0xFF0000FFu, ById(doc, "z").Style.Color);
    }

    [Fact]
    public void Long_descendant_selectors_do_not_backtrack_exponentially()
    {
        var html = "<style>" + Repeat("div ", 300) + "p{color:red}</style>" + Repeat("<div>", 250) + Repeat("<p>x</p>", 500);
        AssertStructurallyValid(Bounded(html));
    }

    [Theory]
    [InlineData("<h2>text-shadow</h2>\n<di</span>\n")] // the fuzz finding: each malformed tag opens an inline element
    [InlineData("<h2>Heading</h2><div>")]
    // A later fuzz finding (html, timeout-d2edd0b0): the box after each heading starts with another box, here the
    // anonymous block of a div inside a span, so the heading's box only contains the next heading one level down.
    [InlineData("<h1>Heading</h1><span><div>")]
    [InlineData("<h1>Heading</h1><div><div>")]
    public void Headings_kept_with_nested_boxes_do_not_lay_out_each_level_twice(string level)
    {
        // Each heading must stay with the box after it, whose first content is the next heading. Where a heading moves
        // to the next page, every heading above it has to move too, and each level used to lay out everything below it
        // once more for that: 30 levels took seconds, and 40 would take hours.
        AssertStructurallyValid(Bounded(Repeat(level, 40)));
    }

    [Fact]
    public void Headings_kept_with_their_boxes_move_to_the_next_page_within_the_relayout_budget()
    {
        // The fuzz finding (html, timeout-d2edd0b0 of 2026-10-25): headings left open, each holding the next level, inside
        // and around boxes of closed headings. Moving a heading with the box after it to the next page lays everything in
        // the chain out again, and only eight levels of such chains may move, but the levels below them still moved at
        // every one of those eight, with no regard to the relayout budget. These 578 levels took 48 s; 0.2 s within it.
        const string css = "<style>@page{size:148mm 210mm;margin:12mm}body{font:10pt/1.4 sans-serif;margin:0}"
                           + "h2{font-size:10pt;margin:8pt 0 3pt}</style>";
        const string closed = "<div><h2>Heading</h2><div>text</div>";
        AssertStructurallyValid(Bounded(css + Repeat(closed, 47) + Repeat("<div><h2>Heading", 131) + Repeat(closed, 400)));
    }

    [Theory]
    // The fuzz finding (html, timeout-b4187992): each unterminated href swallows the next line, so two lines make one
    // level of nav, heading, list and item. Sixty lines took 13 s.
    [InlineData("<nav><h3>Contents</h3><ul>\n<li><a href=\"</div>\n", 80)]
    [InlineData("<nav><h3>Contents</h3><ul><li>", 40)]
    [InlineData("<h3>Contents</h3><ul><li>", 40)]
    [InlineData("<h3>Contents</h3><ol><li style=\"list-style-position: inside\">", 40)]
    [InlineData("<h3>Contents</h3><ul style=\"list-style-image: url('data:image/svg+xml;utf8,<svg xmlns=%22http://www.w3.org/2000/svg%22 width=%226%22 height=%226%22/>')\"><li>", 40)]
    [InlineData("<h3>Contents</h3><ul><li>", 200)]
    public void Headings_kept_with_nested_list_items_do_not_lay_out_each_level_twice(string level, int count)
    {
        // As above, but the box after each heading is a list whose first item holds the next heading. The item's layout
        // could not stop early once its first content was placed, so each level laid out the levels below it twice:
        // 28 levels took two seconds, and each further level doubled that.
        AssertStructurallyValid(Bounded(Repeat(level, count) + "<p>end</p>"));
    }

    [Theory]
    [InlineData("<h3>Contents</h3><table><tr><td>", "<p>end</p>")]
    [InlineData("<h3>Contents</h3><table><tr><td>", "<p style='margin-top:900pt'>end</p>")]
    // Vertical alignment, borders and backgrounds are applied to a cell after its content, and can only move the first
    // content down.
    [InlineData("<h3>Contents</h3><table style='border-collapse:collapse;background:#eee'><tr><td style='vertical-align:middle;border:1pt solid'>", "<p>end</p>")]
    [InlineData("<h3>Contents</h3><table><tr><td style='overflow:hidden'></td><td>", "<p style='margin-top:900pt'>end</p>")]
    public void Headings_kept_with_nested_tables_do_not_lay_out_each_level_twice(string level, string end)
    {
        // As above, but the box after each heading is a table whose first cell holds the next heading. A table was laid
        // out in full before it was clear that its heading has to move to the next page, and then again after the move,
        // so each level laid out the levels below it twice: 16 levels took 70 ms, and each further level nearly doubled it.
        AssertStructurallyValid(Bounded(Repeat(level, 50) + end));
    }

    [Theory]
    [InlineData("<style>table{border-collapse:collapse</style><table><tr")]
    [InlineData("<table style='border-collapse:collapse; border:1pt solid'><tr></tr><tr></tr></table><p>end</p>")]
    public void Collapsed_table_whose_rows_hold_no_cells_converts(string html)
    {
        // Rows without cells give a table no columns. Its left and right sides then looked for the cell beside them
        // in column -1, which threw IndexOutOfRangeException.
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_wrapping_column_flex_boxes_stay_bounded()
    {
        // A wrapping column flex box lays its items out to break them into lines and again in their lines, so each
        // level of them inside each other doubled the work below it: 12 levels took 110 ms, and 40 would take hours.
        const string level = "<div style='display:flex; flex-direction:column; flex-wrap:wrap; height:500px'>"
            + "<div style='height:300px'>a</div><div style='height:300px'>b</div>";
        AssertStructurallyValid(Bounded(Repeat(level, 200) + "x"));
    }

    [Fact]
    public void Deeply_nested_subgrids_with_huge_spans_stay_bounded()
    {
        // Two hundred subgrids inside each other, each spanning a thousand of its parent's columns on both axes, with
        // items spanning them all and name lists repeated to the limit. A row subgrid is laid out twice (measured,
        // then placed at the parent's rows); it must reuse the measured boxes or each level would double the work.
        var sb = new StringBuilder("<div style='display:grid; grid-template-columns: repeat(1000, 1pt); grid-auto-rows: 1pt'>");
        for (int i = 0; i < 200; i++)
        {
            sb.Append("<div style='display:grid; grid-column: span 1000; grid-row: span 20; gap: 1pt; padding: 1pt;")
              .Append(" grid-template-columns: subgrid repeat(1000, [a] [b]) repeat(auto-fill, [c]); grid-template-rows: subgrid repeat(auto-fill, [r] [s])'>")
              .Append("<div style='grid-column: a / span 1000 b; grid-row: 1 / 1000'>x</div>");
        }
        sb.Append(Repeat("</div>", 201));
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Long_sibling_selectors_do_not_backtrack_exponentially()
    {
        var html = "<style>" + Repeat("b ~ ", 60) + "i{color:red}</style>" + Repeat("<b></b>", 3000) + "<i>x</i>";
        AssertStructurallyValid(Bounded(html));
    }

    [Theory]
    // .a > .b .c: the nearest .b is not a child of .a, the outer one is.
    [InlineData(".a > .b .c", "<div class=a><div class=b><div><div class=b><p id=t class=c>x</p></div></div></div></div>", true)]
    [InlineData(".a > .b .c", "<div class=a><div><div class=b><p id=t class=c>x</p></div></div></div>", false)]
    [InlineData(".a .b > .c", "<div class=a><div class=b><div class=b><p id=t class=c>x</p></div></div></div>", true)]
    [InlineData(".a .b > .c", "<div class=b><div class=a><p id=t class=c>x</p></div></div>", false)]
    [InlineData(".x ~ .y + .z", "<span class=x></span><span class=y></span><span></span><span class=y></span><span id=t class=z></span>", true)]
    [InlineData(".x + .y ~ .z", "<span class=y></span><span class=x></span><span id=t class=z></span>", false)]
    [InlineData(".x + .y ~ .z", "<span class=w></span><span class=x></span><span class=y></span><span></span><span id=t class=z></span>", true)]
    [InlineData(".s ~ .a .c", "<div class=s></div><div class=a><div><p id=t class=c>x</p></div></div>", true)]
    [InlineData(".s ~ .a .c", "<div class=a><div class=s></div><p id=t class=c>x</p></div>", false)]
    public void Combinators_still_match_like_browsers(string selector, string body, bool matches)
    {
        var doc = Styled($"<style>{selector} {{ color: red }}</style>{body}");
        Assert.Equal(matches, ById(doc, "t").Style.Color == 0xFFFF0000u);
    }

    [Fact]
    public void Deeply_nested_selectors_and_media_blocks_are_cheap()
    {
        var html = "<style>" + Repeat(":not(", 50000) + "p" + Repeat(")", 50000) + "{color:red}"
            + Repeat("@media print{", 100000) + "</style><p>x</p>";
        AssertStructurallyValid(Bounded(html));
        AssertStructurallyValid(Bounded("<style>" + Repeat("@font-face{}", 200000) + "</style>x"));
    }

    [Fact]
    public void Extreme_nth_child_arguments_do_not_throw()
    {
        var doc = Styled("<style>p:nth-child(-n+-2147483647){color:red} p:nth-last-child(-1n-2147483648){color:blue}</style><p id=t>x</p>");
        Assert.NotEqual(0u, ById(doc, "t").Style.Color);
    }

    [Fact]
    public void Root_matches_without_scanning_every_top_level_element()
    {
        AssertStructurallyValid(Bounded("<style>:root{color:red}</style>" + Repeat("<b>x</b>", 50000)));
    }

    [Fact]
    public void Long_unbreakable_words_break_in_linear_time()
    {
        var pdf = Bounded("<p style='width:30px; overflow-wrap:anywhere'>" + Repeat("x", 300000) + "</p>");
        AssertStructurallyValid(pdf);
        // The word is cut into lines that each hold a few characters.
        Assert.True(PageCount(pdf) > 10);
    }

    [Fact]
    public void Nested_floats_that_paginate_are_laid_out_once_per_level()
    {
        // Found by the fuzzer: target html, timeout-1abcdf31. A float that holds a forced break cannot be moved into
        // place as measured, so it is laid out again on the page, and so was every float nested in it, once per level
        // above it. The parser stops nesting at 256 levels, so the rest of the floats are siblings in the innermost one.
        var html = Repeat("<div style='float:left'>", 250) + Repeat("<div style='float:left'></div>", 8000)
                   + "<p>before the break</p><h2 style='page-break-before:always'>after the break</h2>";
        var pdf = Bounded(html);
        AssertStructurallyValid(pdf);
        Assert.Equal(2, PageCount(pdf));
    }

    [Fact]
    public void Floats_stacked_one_below_the_other_look_only_at_the_floats_beside_them()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (daily run 89). Cards nested until they left no width put
        // thousands of floats one below the other, and placing each one went through every float before it to find the
        // room beside it: 60,000 floats took 7 seconds once, and the cards laid them out again and again.
        var html = "<style>i { float: left; width: 10pt; height: 1pt }</style><div style='width:0'>" + Repeat("<i></i>", 120_000) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_lone_table_parts_get_bounded_anonymous_tables()
    {
        // Each lone cell, row or text in a display: table box gets anonymous table boxes around it, so nesting them as
        // deep as the parser allows, with thousands of siblings, must stay as cheap as nesting real tables.
        var html = Repeat("<div style='display:table-cell'>x", 300) + Repeat("<div style='display:table'>t", 300)
                   + "<div style='display:table-row'>" + Repeat("<span>s</span><div style='display:table-cell'>c</div>", 5000) + "</div>"
                   + Repeat("<details>", 300) + "d";
        var pdf = Bounded(html);
        AssertStructurallyValid(pdf);
    }

    [Fact]
    public void Nested_display_contents_stays_bounded()
    {
        // Each display: contents element is looked through to its children, and inline-only ones are checked to the
        // bottom: nesting them as deep as the parser allows, in flex, grid, tables and text, with thousands of
        // children, must stay cheap.
        var html = "<div style='display:flex'>" + Repeat("<div style='display:contents'><b>x</b>", 300) + "</div>"
                   + "<div style='display:grid'>" + Repeat("<span style='display:contents'>", 300) + Repeat("<i>i</i>", 5000) + "</div>"
                   + "<div style='display:table'>" + Repeat("<div style='display:contents'><div style='display:table-row'>r</div>", 300) + "</div>"
                   + "<p>" + Repeat("<a href='#x' style='display:contents'>a", 300) + "<div>block</div></p>";
        var pdf = Bounded(html);
        AssertStructurallyValid(pdf);
    }

    [Theory]
    // The boxes fit in the measuring width, so every level measures the ones inside it at the same width.
    [InlineData("", 50000)]
    // The innermost boxes together are wider than the measuring width, so each level offers them a narrower width.
    [InlineData("margin: 0 3pt; padding: 0 3pt", 20000)]
    public void Nested_inline_blocks_are_measured_once_per_level(string box, int siblings)
    {
        // Found by the fuzzer: target html, timeout-b4187992. Measuring an inline-block's intrinsic widths lays out the
        // inline-blocks in it, and laying out each of those measures the ones inside it again, so the boxes of the
        // innermost level were measured once for every level above them and their drawing was copied up through every
        // level each time. The parser stops nesting at 256 levels, so the rest of the boxes are siblings in the innermost.
        var html = $"<style>span {{ display: inline-block; {box} }}</style>" + Repeat("<span>", 300) + Repeat("<span></span>", siblings);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_tables_with_percentage_heights_are_measured_a_bounded_number_of_levels_deep()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A table with a percentage height measures its rows before
        // sharing that height out, and a row whose cells have percentage heights inside is laid out once to measure it,
        // so each of 300 nested tables measured all the tables inside it again: 359 MB.
        var html = "<style>html, body { height: 100% } .page { height: 100% } table { height: 20%; width: 100% }"
                   + " td.fixed { height: 10mm } .fill { height: 100% }</style><div class=page>"
                   + Repeat("<table><tr><td class=fixed><div class=fill></div></td><td>The table is 20% of the page", 300);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 160L << 20);
    }

    [Fact]
    public void Tables_nested_without_cells_count_against_the_relayout_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (another one). Tables written straight inside each other's
        // header rows, with a thousand more at the parser's depth limit, have no cells. Each level moved to the next page
        // whole and laid out all the levels inside it again, but only cells and text counted against the relayout budget,
        // so the work doubled level by level: 2.3 GB.
        var html = "<style>@page { size: 120mm 170mm } table { border-collapse: collapse; width: 100% } .sub { margin-top: 3pt; width: 90% }</style>"
                   + "<h1>Nested tables</h1><p>Before the tables.</p>"
                   + Repeat("<table class=sub><thead><tr>", 30) + Repeat("<table class=sub>", 2000);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 400L << 20);
    }

    [Fact]
    public void Positioned_boxes_carried_up_through_nested_flex_rows_count_against_the_relayout_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (a third one). Flex rows nested in each other's unclosed
        // items reach the parser's depth limit, where the positioned boxes lose the positioned parent that would have
        // been their containing block. Every level laid out on its own then carried all of them up and queued them
        // again at each of its many placements, which the relayout budget did not count: 2.3 GB.
        var html = "<style>@page { size: A5 } html, body { height: 100% } .row { display: flex; height: 35% }"
                   + " .side { width: 30mm; height: 100%; position: relative } .main { flex: 1 }"
                   + " .badge { position: absolute; top: 3mm; bottom: 3mm; width: 8mm; background: #e9c46a }</style>"
                   + Repeat("<div class=row><div class=side><div class=badge></div></div><div class=main>", 800);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 600L << 20);
    }

    [Fact]
    public void Row_subgrids_nested_across_pages_count_against_the_relayout_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Each level is a grid with a row and column subgrid inside a
        // row and column subgrid. A row subgrid is laid out again at its parent's row edges, and the levels that cross a
        // page lay out everything inside them again, so the work doubled with every level past the first page break.
        var html = "<style>.t { display: grid; grid-template-columns: 2fr repeat(3, 1fr) }"
                   + " .s { display: grid; grid-column: 1 / -1; grid-row: span 2; grid-template-columns: subgrid; grid-template-rows: subgrid }</style>"
                   + Repeat("<div class=t><div class=s><div class=s><div>a</div><div>b</div>", 70);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1L << 30);
    }

    [Fact]
    public void Balanced_lines_millions_of_pixels_wide_end_their_width_search()
    {
        // Found by the fuzzer: target html, timeout-d0d017cf. text-wrap: balance looks for the narrowest width that keeps
        // as many lines, to a CSS pixel. Widths of millions of pixels lie further apart than that as floats, so the middle
        // of the range was always one of its ends and the search never ended, nor looked at the cancellation.
        var html = "<p style='width: 30000000px; text-wrap: balance; letter-spacing: 50000px'>" + Repeat("ab ", 600) + "</p>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Fact]
    public void Columns_in_a_row_split_above_a_repeated_footer_end_with_their_content()
    {
        // Found by the fluent fuzzer: seed 1351569302, case 8076448. Columns in a cell of a table row split across
        // pages above a thick repeated footer took the footer's room off every column, as the column's fragment number
        // stands for the page inside them. No column then had room, and a line moved on through millions of them:
        // 3.6 GB and 5 s, 29 GB in the fuzzer's own document.
        var html = "<style>*{box-sizing:border-box} body{margin:0} table{width:100%;table-layout:fixed;border-spacing:0} td{padding:0}"
                   + "@page{size:1373pt auto;margin:0} .flex{display:flex;flex-wrap:wrap;align-items:center} .pad{padding:20000pt}"
                   + ".cols{column-count:2;column-gap:0} .b{border:68.8641pt solid} .foot{border:116.2236pt solid}</style>"
                   + "<table><tbody><tr><td><div class=flex><div><div class=pad><div class=cols><div class=b>x</div></div></div></div></div></td></tr></tbody>"
                   + "<tfoot><tr><td class=foot>foot</td></tr></tfoot></table>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 100L << 20);
    }

    [Fact]
    public void Tables_nested_in_headers_taller_than_a_page_stay_bounded()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Nineteen tables, each in the header of the one around
        // it, ended in a header of 514 empty rows, taller than a page. Each table's header crossed the page end, so the
        // table moved to the next page and laid out the tables in it again, which did the same: the work doubled per
        // level, times the rows of the innermost header: 3.8 GB and 6 s, and more with 72 tables and 8,000 rows.
        var html = Repeat("<table><thead><tr><th>Language\n", 16) + "<table><thead>" + Repeat("<tr>", 2000);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 100L << 20);
    }

    [Fact]
    public void A_font_variant_as_long_as_a_page_of_text_is_looked_up_once_per_style()
    {
        // Found by the fuzzer: target html, timeout-b4187992. An unclosed quote turned the rest of a document into the
        // value of font-variant-numeric in a style attribute. Text layout looked the OpenType feature key up on every
        // measurement, hashing the 112,000-character value each time: 7.5 s for a table in balanced columns.
        var html = "<p style=\"font-variant-numeric: tabular-nums " + new string('x', 100_000) + "\">" + Repeat("word ", 10_000) + "</p>";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html));
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Hundreds_of_copies_of_one_rule_are_matched_once()
    {
        // Found by the fuzzer: target html, timeout-ef577db1. A style sheet repeated one td rule 738 times over a row
        // of 7,900 cells, and every cell collected, sorted and compared the declarations of every copy, in each of two
        // style passes. A rule that a later one repeats changes no style, so the index keeps only the last copy.
        var sheet = new Stylesheet { ShareDeclarations = true };
        CssParser.ParseStylesheet(Repeat("td { border: 1px : 12px sans-serif } p { color: red }\n", 700) + "td { padding: 3px }", sheet);
        var index = new RuleIndex(sheet);
        Assert.Equal(2, index.ByTag["td"].Count);
        Assert.Single(index.ByTag["p"]);

        var options = new PdfOptions { CreationDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var cells = "<table><tr>" + Repeat("<td>", 2000) + "</tr></table>";
        var once = HtmlToPdf.Convert("<style>td { border: 1px solid; padding: 3px } td { border: 2px solid }</style>" + cells, options);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var repeated = Bounded("<style>" + Repeat("td { border: 1px solid; padding: 3px } td { border: 2px solid }\n", 700) + "</style>" + cells, options);
        watch.Stop();
        Assert.Equal(once, repeated);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void A_jpeg_with_hundreds_of_frame_headers_allocates_its_coefficients_once()
    {
        // Found by the fuzzer: target image-to-pixels, timeout-53278b52. A JPEG repeated its frame header for a
        // 2199 x 40961 CMYK image about 200 times, and each header allocated the coefficients of the whole image again:
        // over 100 GB before the file ran out without a scan.
        var jpeg = new List<byte> { 0xFF, 0xD8 };
        byte[] frame = [0xFF, 0xC0, 0, 20, 8, 0x0F, 0xA0, 0x0F, 0xA0, 4, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0, 4, 0x11, 0];
        for (int i = 0; i < 200; i++) jpeg.AddRange(frame);
        var image = jpeg.ToArray();
        var (_, allocated) = Allocating(() =>
        {
            try { return ImageToPixels.Convert(image).Width; }
            catch (InvalidDataException) { return 0; }
        });
        Assert.InRange(allocated, 0, 1L << 30);
    }

    [Fact]
    public void Grids_nested_until_their_widths_overflow_paint_borders_at_finite_positions()
    {
        // Found by the fuzzer: target html, exception-b889eeb4. Each grid of two fr columns is twice as wide as its
        // widest item at max-content, so 128 nested ones measured at an unbounded width overflowed the float. Its fr
        // columns then shared infinite space, the second column started at infinity, and the rule painted in it reached
        // its corners at NaN, where Math.Sign threw ArithmeticException.
        var html = "<style>.g { display: grid; grid-template-columns: 1fr 1fr }</style>"
                   + Repeat("<div class=g>grid<div></div>", 130) + "<hr>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Boxes_kept_whole_nested_deep_across_pages_stay_bounded()
    {
        // Found by the fuzzer: target html, timeout-b4187992. A hundred boxes kept whole, each a little lower than the
        // one around it, crossed the page end. Each was laid out where it was and again on the next page, with the
        // boxes inside it doing the same, so the work grew by more than half per level until the relayout budget ran
        // out: 2 GB and 6 s.
        var html = "<style>@page { size: 148mm 105mm; margin: 10mm } .tall { height: 72mm; border: 0.5pt solid; padding: 3pt; break-inside: avoid }</style>"
                   + "<h1>Kept whole</h1><p>Text before the boxes.</p>" + Repeat("<div class=tall>This page", 40);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 30L << 20);
    }

    [Fact]
    public void Flex_rows_with_percentage_heights_nested_deep_lay_out_each_row_once()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Each flex row with a percentage height inside a page of
        // definite height was laid out once at its content height and again at its percentage height, so each level
        // of nesting doubled the work of the levels inside it until the relayout budget ran out: 1.5 GB and 7 s.
        var html = "<style>html, body, .page { height: 100% } .row { display: flex; height: 35%; margin-top: 4mm; border: 1pt solid }</style>"
                   + "<div class=page>" + Repeat("<div class=row>", 250) + "x";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 100L << 20);
    }

    [Fact]
    public void Wrapped_columns_in_a_row_split_below_a_repeated_header_end_with_their_content()
    {
        // Found by the fuzzer: target html, timeout-530035d2. Rows of columns 2em tall, in a cell of a table row split
        // across pages below a repeated header, took the header's room off every column after the first. Columns shorter
        // than the header held nothing, so the content went on in new rows until the fragments ran out: 4 GB and 6 s.
        var html = "<style>@page { size: A5 } td { border: 1px solid }</style><table><thead><tr><td>H</td><td>H</td></tr></thead>"
                   + Repeat("<tr><td>Row</td><td>v</td></tr>", 30)
                   + "<tr><td rowspan=2>a<div style='columns: 3 / 2em'>" + Repeat("Long text in a row that has a spanning cell. ", 40)
                   + "</div></td><td>x</td></tr><tr><td>y</td></tr></table>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Fact]
    public void A_row_split_in_vertical_columns_with_no_room_below_the_footer_ends()
    {
        // Found by the fuzzer: target fluent. A table row split across the columns of a vertical box, inside a table
        // whose footer is taller than those columns, was given room for the repeated header and footer on every page
        // it crossed. Its columns had no height, so each page added more than it took and the loop never ended.
        const string html = "<table><tbody><tr><td><table><thead><tr></tr></thead><tbody><tr><td>"
                            + "<div style='writing-mode: vertical-rl; column-count: 2'><div style='column-count: 97'>"
                            + "<input type=radio style='display: block' checked></div></div></td></tr></tbody></table></td></tr></tbody>"
                            + "<tfoot><tr><td><div style='height: 75pt'></div></td></tr></tfoot></table>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_cells_spanning_rows_with_percentage_heights_are_laid_out_a_bounded_number_of_times()
    {
        // A definite cell spanning rows is laid out again once its rows end, which lays out everything inside it again,
        // with its own cells spanning rows, so 300 such tables nested in each other must stay within the relayout budget.
        var html = Repeat("<table><tr><td rowspan=2 style='height: 1px'><div style='height: 100%; border-top: 1pt solid'>", 300)
                   + "x" + Repeat("</div></td><td>a</td></tr><tr><td>b</td></tr></table>", 300);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 160L << 20);
    }

    [Fact]
    public void Content_deep_in_nested_flex_items_is_not_copied_at_every_level()
    {
        // Found by the fuzzer: target html, a card in columns around 250 nested flex rows. Each flex item is laid out
        // on its own and then placed in its container, which copied everything drawn inside it, so the content at the
        // bottom was copied once for every level above it, in every layout of them: 285 MB for twenty thousand boxes.
        var html = "<style>.f { display: flex } .b { border-top: 1pt solid; height: 1pt }</style>"
                   + Repeat("<div class=f>", 250) + "<div>" + Repeat("<div class=b></div>", 20_000) + "</div>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 80L << 20);
    }

    [Fact]
    public void Stretched_grid_items_reuse_the_measurements_inside_them()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A grid item stretched to a taller row is laid out again at
        // that height, and the grids inside it measured all their items again instead of taking what they measured
        // the first time, so each level of nested grids multiplied the work: 16 levels allocated 1.7 GB.
        var html = new StringBuilder("<style>.grid { display: grid; grid-template-columns: 1fr 1fr; gap: 2pt }</style><div style='height:700pt'></div>");
        for (int i = 0; i < 16; i++) html.Append("<div class=grid><div style='height:").Append(280 - 5 * i).Append("pt'></div>");
        var (pdf, allocated) = Allocating(() => Bounded(html.ToString()));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Fact]
    public void Paginated_grid_rows_go_through_the_items_once()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (daily run 85). Nested past the parser's depth limit, an
        // application form became one grid of thousands of items, laid out again by the fieldsets kept whole around it.
        // Positioning the rows on the pages went through every item for each row, so 60,000 items took 7 seconds once.
        var html = "<div style='display:grid; grid-template-columns: 1fr 1fr'>" + Repeat("<div>x</div>", 120_000) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Grids_far_above_the_first_page_are_not_stretched_by_rounding()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A heading with a margin of -1e6pt puts what follows a
        // million points above the page, where a float keeps only an eighth of a point. The grid areas' heights came
        // out a little apart from their items', so every item of 400 nested grids was stretched and laid out again:
        // 24 GB and 45 s.
        var html = "<style>h1 { margin: -1e6pt 0 6pt } .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 6mm }"
                   + " figure { margin: 0; border: 0.5pt solid #ccc; padding: 4pt }</style><h1>T</h1>"
                   + Repeat("<div class=grid><figure><figcaption>terns</h1>", 3) + Repeat("<div class=grid>", 400);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Fact]
    public void Nested_inline_blocks_wider_than_the_measuring_width_are_measured_once()
    {
        // Found by the fuzzer: target html, timeout-b4187992. Text in 250 nested inline-blocks is wider than the
        // 100,000 points intrinsic widths are measured at, so each box wraps, and each level measured the boxes inside
        // it again at its own slightly narrower width: 533 MB and 3.5 s. Widths that large reach no page, so they share
        // one measurement. The boxes reach past the page, which shrinking to fit lays out a second time; the bound is
        // for one layout.
        var html = "<style>span { display: inline-block; padding: 0 4pt }</style>" + Repeat("<span>" + Repeat("lorem ipsum ", 30), 250);
        var (pdf, allocated) = Allocating(() => Bounded(html, new PdfOptions { ShrinkToFit = false }));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 150L << 20);
    }

    [Theory]
    // A table with a height measures its rows before sharing that height out over them, and a row whose cells have
    // percentage heights inside is laid out once to find its height and again with the percentages resolved: with
    // tables nested in each other, each level doubled the work of the levels inside it (25 levels took minutes).
    [InlineData("<table style='height:400pt'><tr><td style='height:100pt'><div>", "</div></td></tr></table>", 50)]
    [InlineData("<table style='height:400pt'><tr><td style='height:100pt'><div style='height:100%'>", "</div></td></tr></table>", 50)]
    [InlineData("<table style='height:90%'><tr><td><div style='height:100%'>", "</div></td></tr></table>", 50)]
    // Stretched flex and grid items with percentage heights inside are laid out again at their stretched size.
    [InlineData("<div style='display:flex;height:90%'><div>", "</div></div>", 120)]
    [InlineData("<div style='display:grid;height:90%'><div>", "</div></div>", 120)]
    [InlineData("<div style='height:100%;aspect-ratio:1;max-height:90%'>", "</div>", 250)]
    public void Nested_percentage_heights_lay_out_each_level_a_bounded_number_of_times(string open, string close, int levels)
    {
        var html = "<style>html, body { height: 100% }</style><div style='height:500pt'>" + Repeat(open, levels) + "x" + Repeat(close, levels) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Theory]
    // The fuzz finding (html, timeout-1abcdf31 of a later run): unclosed cards nest flex rows of 50% and pages of 100%
    // with padding, on a first page whose margins leave no room, so every percentage height comes to zero.
    [InlineData("<div style='display:flex;height:50%'><div style='box-sizing:border-box;height:100%;padding-top:4mm'>", 100)]
    [InlineData("<div style='display:flex;height:100%'><div style='box-sizing:border-box;height:100%;border-top:1pt solid'>", 100)]
    [InlineData("<div style='display:flex;height:100%'><div style='box-sizing:border-box;height:100%;padding-top:5%'>", 100)]
    public void Nested_flex_items_whose_percentage_height_is_below_their_frame_are_laid_out_once(string open, int levels)
    {
        // A flex item with a percentage height is laid out again at that height when it came out a different height,
        // but a box cannot be shorter than its padding and borders, so one whose percentage comes to less than those
        // came out the same and was laid out again for nothing, and so was every level of flex rows inside it, once
        // per level above it: 25 levels took 38 s.
        var html = "<style>html, body { height: 100%; margin: 0 }</style><div style='height:0'>" + Repeat(open, levels) + "x"
                   + Repeat("</div></div>", levels) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_stretched_flex_items_with_percentage_heights_inside_stay_within_the_relayout_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (local round after daily run 94). An item stretched by a
        // flex row of 30% is laid out again at the stretched height, because the next row's 30% now resolves, and each
        // level does that for every level inside it: 21 unclosed cards took 5 s, and 22 levels here allocate 2 GB.
        var html = "<style>html, body { height: 100%; margin: 0 }</style>" + Repeat("<div style='display:flex;height:30%'>x<div>", 22);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(allocated < 800_000_000, $"{allocated:N0} bytes allocated");
    }

    [Fact]
    public void Columns_inside_columns_split_a_clipped_shape_only_where_the_clip_shows_it()
    {
        // Found by the fuzzer: target html, timeout-d0d017cf (local round after daily run 94). The inner columns draw
        // each tall card's border whole and clipped in every column it reaches, and the outer columns split each of
        // those copies again over all of theirs, where the clip hid it: a thousand nested cards took 30 s and 3.9 GB.
        var card = "<div style='border:1px solid;border-radius:3px;break-inside:avoid'>Lorem ipsum dolor sit amet ";
        var html = "<style>@page { size: A5; margin: 12mm }</style><div style='columns:2'><div style='columns:3'>" + Repeat(card, 1000);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(allocated < 1_200_000_000, $"{allocated:N0} bytes allocated");
    }

    [Fact]
    public void Broken_words_keep_every_character()
    {
        var pdf = ConvertUncompressed("<p style='width:40pt;font-family:Courier;font-size:10pt;overflow-wrap:break-word'>ABCDEFGHIJKLMNOPQRSTUVWXYZ</p>");
        var text = string.Concat(System.Text.RegularExpressions.Regex.Matches(Latin1(pdf), @"\(([A-Z]+)\) ?Tj").Select(m => m.Groups[1].Value));
        Assert.Equal("ABCDEFGHIJKLMNOPQRSTUVWXYZ", text);
    }

    [Fact]
    public void Huge_svg_dash_arrays_are_ignored()
    {
        // A million dash lengths on each of many strokes would be written out again for every one of them.
        var dashes = Repeat("1 ", 1_000_000);
        var pdf = Bounded($"<svg width='400' height='400'><g stroke-dasharray='{dashes}'>{Repeat("<line x2='400' y2='400' stroke='red'/>", 200)}</g></svg>",
            new PdfOptions { Compress = false });
        AssertStructurallyValid(pdf);
        Assert.DoesNotContain("[1 1 ", Latin1(pdf));
    }

    [Fact]
    public void Svg_text_paths_are_bounded()
    {
        // A path of more commands than text is laid along is not measured, and long text along a long curved path is
        // placed glyph by glyph within the drawing's budget.
        var huge = "<path id='h' d='M0 0 " + Repeat("L400 400 L0 0 ", 15_000) + "'/>";
        var curvy = "<path id='c' d='M0 200 " + Repeat("q 2 -50 4 0 t 4 0 ", 2_000) + "'/>";
        var text = Repeat("text on a path ", 20_000);
        var pdf = Bounded($"<svg width='600' height='400'>{huge}{curvy}{Repeat("<text><textPath href='#h'>x</textPath></text>", 1_000)}"
            + Repeat($"<text font-size='4'><textPath href='#c'>{text}</textPath></text>", 20) + "</svg>", new PdfOptions { Compress = false });
        AssertStructurallyValid(pdf);
        Bounded(() => PdfRenderer.Open(pdf).RenderPage(0, new ImageOptions { Dpi = 72 }));
    }

    [Theory]
    [InlineData("<text id='t'><textPath id='tp' href='#tp'>self</textPath></text>")]
    [InlineData("<text id='t'><textPath href='#t'>its own text</textPath></text>")]
    [InlineData("<text><textPath href='#nothing'>missing</textPath></text>")]
    [InlineData("<path id='p' d='M0 0'/><text><textPath href='#p'>no length</textPath></text>")]
    [InlineData("<path id='p' d='M0 0 L1e38 1e38 L-1e38 -1e38'/><text><textPath href='#p' startOffset='1e38'>far</textPath></text>")]
    [InlineData("<path id='p' d='M0 0 L100 100'/><text><textPath href='#p'><textPath href='#p'><textPath href='#p'>nested</textPath></textPath></textPath></text>")]
    public void Svg_text_paths_with_broken_references_draw_nothing_or_little(string content)
        => AssertStructurallyValid(Bounded($"<svg width='200' height='200'>{content}</svg>"));

    [Fact]
    public void Tiny_svg_dashes_on_a_long_stroke_render_within_bounds()
    {
        // Dashes far below a pixel would make the renderer stroke hundreds of millions of segments.
        var pdf = Bounded("<svg width='600' height='600'><path d='M0 0 " + Repeat("L600 600 L0 0 ", 500) + "' stroke='red' stroke-width='2' stroke-dasharray='0.001 0.001'/></svg>");
        AssertStructurallyValid(pdf);
        Bounded(() => PdfRenderer.Open(pdf).RenderPage(0, new ImageOptions { Dpi = 300 }));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(100_000)]
    public void A_split_row_with_collapsed_borders_adds_no_breaks_past_the_page_limit(int maxPages)
    {
        // The fuzz finding (css, memory-c058a39b of 2026-10-31): a cell's padding of 1e96px makes its row reach millions of
        // pages. A split row with collapsed borders adds a break for each page it may reach before laying out its cells,
        // and each cell paints its borders once per break, so the row took 22 s and 4 GB before the page limit stopped
        // it. The pages past the limit are never reached, so their breaks are no longer added.
        const string html = "<style>table{border-collapse:collapse}td{border:1px solid #aaa;padding:2px 2px 1e96px}</style>"
                            + "<table><thead><tr><th>A<th>B<tbody><tr><td>cell<td>cell</table>";
        var (_, allocated) = Allocating(() => Assert.Throws<PdfLimitException>(() => Bounded(html, new PdfOptions { MaxPages = maxPages })));
        Assert.InRange(allocated, 0, 256L << 20);
    }

    [Fact]
    public void Page_count_is_limited()
    {
        Assert.Throws<PdfLimitException>(() => Bounded("<div style='height:100000000px'>x</div>", new PdfOptions { MaxPages = 1000 }));
        // A top margin that reaches past the end of a page is cut off at the break, as in Chrome: the paragraph starts
        // the second page instead of one far down the document.
        Assert.Equal(2, PageCount(Bounded("<p style='margin-top:1e30px'>x</p>")));
        Assert.Throws<PdfLimitException>(() => Bounded("<div style='border-radius:1e30px;border:1e30px solid red'>x</div>"));
        Assert.Throws<PdfLimitException>(() => Bounded(Repeat("<div style='page-break-before:always'>x</div>", 50), new PdfOptions { MaxPages = 20 }));
        Assert.Equal(20, PageCount(Bounded(Repeat("<div style='page-break-before:always'>x</div>", 20), new PdfOptions { MaxPages = 20 })));
    }

    [Fact]
    public void Cancellation_stops_a_conversion()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => HtmlToPdf.Convert("<p>x</p>", null, cts.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => HtmlToPdf.ConvertAsync("<p>x</p>", null, cts.Token).GetAwaiter().GetResult());
    }

    [Fact]
    public void Deeply_nested_svg_transform_boxes_are_worked_out_once_per_element()
    {
        // Each element with a transform-box needs the bounds of what it holds, which include those of its descendants
        // with a transform-box: without a cache the work doubled with every level, and a second drawing after the
        // nested one was left out because the shared budget was gone.
        const int depth = 400;
        string nested = Repeat("<g transform='translate(1 0)'>", depth) + "<rect width='5' height='5' fill='red'/>" + Repeat("</g>", depth);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var pdf = Bounded("<style>svg * { transform-box: fill-box; transform-origin: center }</style>"
            + $"<svg width='100' height='100'>{nested}</svg><svg width='20' height='20'><rect width='20' height='20' fill='blue'/></svg>",
            new PdfOptions { Compress = false });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Took {sw.Elapsed}");
        Assert.Contains("0 0 1 rg", System.Text.Encoding.Latin1.GetString(pdf)); // the second drawing is still there
    }

    [Fact]
    public void Nested_svg_viewports_and_huge_unit_lengths_stay_bounded()
    {
        // Each nested svg clips to its viewport, but only the first levels write a clip, so the PDF's save and restore
        // depth stays small; a length whose unit overflows a float is invalid, not infinite.
        const int depth = 400;
        string nested = Repeat("<svg x='1mm' width='99%' height='99%' viewBox='0 0 100 100' preserveAspectRatio='xMaxYMax slice'>", depth)
            + "<rect width='1e38in' height='3.4e38pc' fill='red'/><circle cx='1e38cm' r='1e38em' fill='red'/>" + Repeat("</svg>", depth);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var pdf = Bounded($"<svg width='100' height='100'>{nested}</svg><svg width='20' height='20'><rect width='20' height='20' fill='blue'/></svg>",
            new PdfOptions { Compress = false });
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Took {sw.Elapsed}");
        Assert.Contains("0 0 1 rg", System.Text.Encoding.Latin1.GetString(pdf));
    }

    [Fact]
    public void Svg_use_references_cannot_expand_exponentially()
    {
        var sb = new StringBuilder("<svg width=100 height=100><defs><g id=g0><rect width=1 height=1/></g>");
        for (int i = 1; i < 30; i++)
        {
            sb.Append($"<g id=g{i}>");
            for (int k = 0; k < 10; k++) sb.Append($"<use href='#g{i - 1}'/>");
            sb.Append("</g>");
        }
        sb.Append("</defs><use href='#g29'/></svg>");
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Svg_symbol_of_many_uses_of_itself_stays_within_the_drawing_budget()
    {
        // Found by the fuzzer (target svg, timeout|uncancellable): a symbol whose two thousand children each use the
        // symbol again. The uses nest until the depth limit, where every visit the budget counted looped over all the
        // children for free, so the drawing ran for billions of calls and did not react to cancellation.
        var svg = "<svg width='40' height='40'><symbol id='s' viewBox='0 0 24 24'>" + Repeat("<use href='#s'/>", 2000)
            + "</symbol><use href='#s'/></svg>";
        AssertStructurallyValid(Bounded(() => Bounded(svg)));
    }

    [Fact]
    public void Svg_marker_that_uses_itself_is_left_out_inside_itself()
    {
        // Found by the fuzzer (target html, timeout-522fb4dc): a marker whose own path uses it at both ends drew copies of
        // itself 24 levels deep, until the drawing budget ran out after 15 s and 18 MB of PDF.
        const string path = "<path d='M20 40 L120 40 L150 100' fill='none' stroke='#333' marker-start='url(#arrow)' marker-end='url(#arrow)'/>";
        var pdf = Bounded("<svg width='760' height='230'><marker id='arrow' viewBox='0 0 10 10' refX='10' refY='5' markerWidth='6' markerHeight='6' "
            + "orient='auto-start-reverse'>" + path + "</marker>" + Repeat(path, 4) + "</svg>");
        AssertStructurallyValid(pdf);
        Assert.True(pdf.Length < 100_000, $"{pdf.Length} bytes");
    }

    [Theory]
    [InlineData("<defs><pattern id='p' width='5' height='5'><circle r='8'/><circle r='8'/><foreignObject width='6' height='6'><p>x</p></foreignObject></pattern></defs><circle r='5' fill='url(#p)'/>")]
    [InlineData("<defs><mask id='m'><rect width='9' height='9' fill='white'/><rect width='9' height='9'/><foreignObject width='6' height='6'><p>x</p></foreignObject></mask></defs><circle r='5' mask='url(#m)'/>")]
    [InlineData("<defs><filter id='f'><feImage href='#g'/></filter><g id='g'><rect width='9' height='9'/><rect width='9' height='9'/><foreignObject width='6' height='6'><p>x</p></foreignObject></g></defs><circle r='5' filter='url(#f)'/>")]
    public void Svg_foreign_objects_inside_patterns_masks_and_filter_images_are_left_out(string content)
    {
        // Found by the fuzzer: target svg, exception-927917ba (daily run 90). A foreignObject in a pattern noted its place
        // among the pattern's shapes, and the drawing was then split at that place in its own, shorter list of shapes,
        // which threw ArgumentException.
        AssertStructurallyValid(Bounded("<svg width='20' height='20'>" + content + "</svg>"));
    }

    [Fact]
    public void Svg_foreign_objects_drawn_again_by_use_elements_count_against_the_drawing_budget()
    {
        // Found by the fuzzer (target svg, memory-b7e7c7f7): a group that uses itself twice doubles its foreignObject at
        // every level, and each copy was laid out as HTML on its own, until the heap had grown by 1.5 GB.
        var html = "<svg width='120' height='50'><g id='s'><use href='#s' x='5'/><use href='#s' x='35'/><foreignObject x='62' width='56' height='46'>"
            + "<div style='font:7pt sans-serif;height:40px'>" + Repeat("HTML", 1200) + "</div></foreignObject></g></svg>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(allocated < 1_000_000_000, $"{allocated:N0} bytes allocated");
    }

    [Fact]
    public void Svg_inside_its_own_foreign_object_lays_it_out_within_the_relayout_budget()
    {
        // Found by the fuzzer: target svg, memory-b7e7c7f7 again (daily run 94). The group and foreignObject are outside
        // any svg, so the svg after them is inside the foreignObject, and its use element draws the group that holds
        // it: the drawing has 16 copies of the foreignObject, each of which lays out the svg again, four levels deep,
        // 65,536 layouts of 4,000 characters and 2.5 GB.
        var html = "<g id='shape'><use href='#shape' x='5' y='5'/><foreignObject x='62' y='2' width='56' height='46'>" + Repeat("HTML", 983)
            + "<svg width='120' height='50' viewBox='0 0 120 50'><use href='#shape' x='35' y='5'/>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(allocated < 300_000_000, $"{allocated:N0} bytes allocated");
    }

    [Fact]
    public void Svg_markers_that_use_other_markers_stay_within_the_drawing_budget()
    {
        // Thirty markers, each drawing the next one at both ends of its path, double at every level. Every copy counts
        // against the drawing budget, so the copies stop long before the budget's worth of clips and states is written.
        var sb = new StringBuilder("<svg width='760' height='230'>");
        for (int i = 0; i < 30; i++)
            sb.Append($"<marker id='m{i}' markerWidth='6' markerHeight='6'><path d='M1 1' stroke='#333'")
                .Append(i < 29 ? $" marker-start='url(#m{i + 1})' marker-end='url(#m{i + 1})'" : "").Append("/></marker>");
        sb.Append("<path d='M1 1' stroke='#333' marker-start='url(#m0)' marker-end='url(#m0)'/></svg>");
        var pdf = Bounded(sb.ToString());
        AssertStructurallyValid(pdf);
        Assert.True(pdf.Length < 1_000_000, $"{pdf.Length} bytes");
    }

    [Fact]
    public void Svg_text_in_deeply_nested_translucent_groups_has_its_font()
    {
        // Found by the fuzzer (target svg, nightly run 70): each translucent group wraps its content in a child list, and
        // the pass that registers the fonts of SVG text stopped 16 lists deep while the writer drew all of them, so text
        // needing an embedded font 17 or more groups deep was written with a font that had no subset.
        var pdf = Bounded("<svg width='100' height='50'>" + Repeat("<g opacity='.5'>", 20)
            + "<text x='5' y='20'>\u05D0\u05A5 %</text>" + Repeat("</g>", 20) + "</svg>");
        AssertStructurallyValid(pdf);
    }

    [Fact]
    public void Iframes_nested_in_srcdoc_stay_bounded()
    {
        // Each level of srcdoc is a whole document, laid out again for every layout of the level around it: frames
        // inside frames are drawn only a few levels deep.
        string html = "<p>x</p>";
        for (int i = 0; i < 8; i++) html = "<iframe srcdoc=\"" + System.Net.WebUtility.HtmlEncode(Repeat(html, 2)) + "\"></iframe>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Svg_path_numbers_after_a_closepath_end_the_path()
    {
        // A closepath reads no numbers, so numbers after it were taken as one more closepath that never moved past
        // them, adding close verbs until memory ran out. Like any other error in path data, they now end the path.
        var path = Bounded(() => Svg.PathParser.Parse("M0 0 L10 0 L10 10 z 5 5 L0 10"));
        Assert.NotNull(path);
        Assert.Equal(new[] { Svg.SvgShape.MoveTo, Svg.SvgShape.LineTo, Svg.SvgShape.LineTo, Svg.SvgShape.Close }, path.Verbs);
        AssertStructurallyValid(Bounded("<svg width=20 height=20><path d='M0 0 L10 0 L10 10 Z 5'/></svg>"
            + "<div style=\"width:20px;height:20px;background:red;clip-path:path('M0 0 L10 0 L10 10 z,1')\"></div>"));
    }

    [Theory]
    // Every line paints a fragment for each decorated inline box open on it, so deep nesting multiplied the work by
    // depth times lines: the first of these ran out of memory, and background-clip: text copied the line's text into
    // every fragment.
    [InlineData("background:linear-gradient(red,blue);border-radius:3px;box-shadow:0 0 2px #000;outline:1px solid red", 50_000)]
    [InlineData("background:linear-gradient(red,blue);background-clip:text;color:transparent", 20_000)]
    [InlineData("box-shadow:0 0 2px #000", 20_000)]
    [InlineData("background:linear-gradient(red,blue)", 20_000)]
    public void Deeply_nested_decorated_inline_boxes_stay_bounded(string style, int words)
    {
        string html = "<p>" + Repeat($"<span style=\"{style}\">", 250) + Repeat("word ", words) + Repeat("</span>", 250) + "</p>";
        var pdf = Bounded(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(pdf.Length < 16 << 20, $"{pdf.Length} bytes");
    }

    [Fact]
    public void Inline_boxes_inside_the_depth_limit_still_paint_their_backgrounds()
    {
        string html = "<p>" + Repeat("<span style=\"background:#00ff00\">", 15) + "word</span></p>";
        var text = Latin1(Bounded(html, new PdfOptions { Compress = false }));
        Assert.Contains("0 1 0 rg", text);
    }

    [Fact]
    public void Svg_filter_work_is_bounded()
    {
        // Ten-thousand-fold kernels on four million pixels: tens of billions of operations for each primitive.
        string kernel = string.Join(" ", Enumerable.Repeat("1", 64 * 64));
        var sb = new StringBuilder("<body style='margin:0'><svg width=1000 height=1000><filter id=f x=0 y=0 width=1000 height=1000 filterUnits=userSpaceOnUse>");
        for (int i = 0; i < 20; i++) sb.Append($"<feConvolveMatrix order=64 kernelMatrix='{kernel}'/><feMorphology radius=200/>");
        sb.Append("</filter><rect width=1000 height=1000 fill='#ff0000' filter='url(#f)'/></svg></body>");
        var pdf = Bounded(() => Bounded(sb.ToString(), new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        // A filter beyond the budget is left out, and the element drawn as it would be without it.
        var text = Latin1(pdf);
        Assert.DoesNotContain("/Subtype /Image", text);
        Assert.Contains("1 0 0 rg", text);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("img")]
    [InlineData("background")]
    public void Svg_filter_region_far_longer_than_wide_stays_within_the_pixel_cap(string use)
    {
        // Found by the fuzzer: target html, memory-36949edf. The filtered group reaches 10¹¹ units down, so its filter
        // region is about 66 × 10¹¹ units; scaled to the pixel cap it kept one pixel across and became 84 million
        // pixels long, and its buffers took gigabytes.
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='600' height='200'><defs><filter id='hue'><feColorMatrix/></filter></defs>"
            + "<g filter='url(#hue)'><rect x='540' width='5' height='8'/><rect x='590' y='99999999999' width='5' height='8'/></g></svg>";
        string uri = "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
        string html = use switch
        {
            "inline" => svg,
            "img" => $"<img src='{uri}'>",
            _ => $"<div style='width:600px;height:200px;background-image:url({uri})'></div>",
        };
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.True(allocated < 1L << 30, $"allocated {allocated >> 20} MB");
    }

    [Theory]
    // html, timeout-1f7d8566: a thousand blurred circles, each filter well within its own budget.
    [InlineData("<svg width='760' height='760'><filter id='blur'><feGaussianBlur stdDeviation='4'/></filter>",
        "<circle cx='160' cy='160' r='160' fill='#cc3333' filter='url(#blur)'/>", "</svg>")]
    [InlineData("<body style='margin:0'>", "<div style='width:400px;height:300px;background:#cc3333;filter:blur(4px)'></div>", "</body>")]
    public void Many_small_filters_share_one_work_budget(string before, string element, string after)
    {
        // Every filter renders its content through a page of its own and compresses its result, and each one here is
        // well within its own budget, so the filters of the page ran for minutes before they shared one budget.
        var pdf = Bounded(() => Bounded(before + Repeat(element, 2000) + after, new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        var text = Latin1(pdf);
        // The first filters run, each an image with an alpha mask; the elements after the document's budget is spent
        // are drawn without them.
        Assert.InRange(CountOf(text, "/Subtype /Image") / 2, 1, 1999);
        Assert.Contains("0.8 0.2 0.2 rg", text);
    }

    [Fact]
    public void Filters_over_many_translucent_gradients_count_the_soft_mask_of_each()
    {
        // Found by the fuzzer: target css, timeout-b1715c82. A gradient with translucent stops is drawn through a soft
        // mask, which the renderer paints on a canvas the size of the whole filtered image, and the work budget did not
        // count those, nor the shading of any gradient, so these forty boxes took 40 s.
        var layers = string.Join(",", Enumerable.Repeat("radial-gradient(red 10%, rgba(0,0,255,.5) 90%)", 300));
        var html = Repeat($"<div style='height:40px;background:{layers};filter:blur(2px)'></div>", 40);
        var pdf = Bounded(() => Bounded(html, new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        // The first filters run; the boxes after the document's budget is spent are drawn without them.
        Assert.InRange(CountOf(Latin1(pdf), "/Subtype /Image") / 2, 1, 39);
    }

    [Fact]
    public void Filters_over_many_inset_shadows_count_the_rings_they_fill()
    {
        // Found by the fuzzer: target css, timeout-78eeadf2 (daily run 93). Every blurred inset shadow is a few rings as
        // large as the box, which the renderer fills one after the other inside the box's clip, and the work budget did
        // not count those fills, so these twenty boxes of 700 shadows each took 30 s.
        var shadows = string.Join(",", Enumerable.Repeat("inset 2px 3px 4px #0003", 700));
        var html = Repeat($"<div style='height:40px;border-radius:10px;box-shadow:{shadows};filter:blur(2px)'></div>", 20);
        var pdf = Bounded(() => Bounded(html, new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        // Each box is beyond the document's budget on its own, so all of them are drawn without the filter.
        Assert.Equal(0, CountOf(Latin1(pdf), "/Subtype /Image"));
    }

    [Fact]
    public void Mask_layers_are_capped()
    {
        // Each mask layer nests a soft mask in the one below it, so the declaration is dropped beyond sixteen layers.
        string Layers(int n) => string.Join(",", Enumerable.Repeat("linear-gradient(#000, transparent)", n));
        var capped = Latin1(Bounded($"<div style='height:10px;background:red;mask-image:{Layers(5000)}'></div>", new PdfOptions { Compress = false }));
        Assert.DoesNotContain("/SMask <<", capped);
        var kept = Latin1(Bounded($"<div style='height:10px;background:red;mask-image:{Layers(16)};mask-composite:intersect'></div>", new PdfOptions { Compress = false }));
        Assert.Contains("/SMask <<", kept);
    }

    [Fact]
    public void Tiny_mask_tiles_are_bounded()
    {
        var pdf = Bounded(() => Bounded(Repeat("<div style='width:2000px;height:2000px;background:red;mask:radial-gradient(#000,#0000) 0 0 / 0.01px 0.01px'></div>", 20)));
        AssertStructurallyValid(pdf);
        Assert.InRange(pdf.Length, 1, 64 << 20);
    }

    [Theory]
    [InlineData("backdrop-filter:blur(4px)", 1)]
    [InlineData("-webkit-backdrop-filter:invert(1) blur(99999px)", 0)] // each beyond the pixel cap on its own
    public void Many_backdrop_filters_share_one_budget(string filter, int least)
    {
        // Each backdrop renders everything painted before it, so a page of them would grow with the square of their count.
        var html = "<body style='margin:0;background:linear-gradient(red, blue)'>" + Repeat($"<div style='height:20px;{filter}'>x</div>", 3000) + "</body>";
        var (pdf, allocated) = Allocating(() => Bounded(html, new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1024L << 20);
        Assert.InRange(CountOf(Latin1(pdf), "/Subtype /Image"), least, 2 * PdfPecker.Pdf.PdfDocumentWriter.MaxBackdrops);
    }

    [Fact]
    public void Backdrop_filters_stacked_on_each_other_count_the_backdrops_they_redraw()
    {
        // Found by the fuzzer: target html, timeout-fc51c4c5. Each backdrop's rendering decodes and draws the filtered
        // backdrops behind it again, which the budget did not count, so boxes stacked on one place grew with the square of
        // their number: 64 of them allocated 1.5 GB.
        var html = "<div style='position:relative;height:120mm;background:linear-gradient(90deg, red, blue)'>"
                   + Repeat("<div style='position:absolute;inset:0;backdrop-filter:grayscale(1);background:#ffffff1a'></div>", 64) + "</div>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 768L << 20);
    }

    [Fact]
    public void Nested_and_huge_backdrop_filters_are_bounded()
    {
        var nested = Repeat("<div style='padding:1px;backdrop-filter:invert(1)'>", 400) + "x" + Repeat("</div>", 400);
        AssertStructurallyValid(Bounded(() => Bounded(nested)));
        var huge = "<div style='position:absolute;width:1e7px;height:3000px;background:red'></div>"
                   + "<div style='position:absolute;width:1e7px;height:3000px;backdrop-filter:blur(500px) drop-shadow(0 0 500px red)'></div>";
        AssertStructurallyValid(Bounded(() => Bounded(huge)));
    }

    [Fact]
    public void Backdrop_filters_over_many_masked_boxes_are_drawn_without_rendering_each_mask()
    {
        // The renderer paints every mask behind the backdrop on a canvas the size of the whole backdrop: 200 small masked
        // boxes under one tall backdrop took 7.7 s and 4 GB.
        var html = Repeat("<div style='mask:radial-gradient(#000,#0000);height:4px'>x</div>", 200)
                   + "<div style='backdrop-filter:invert(1);height:900px'></div>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 512L << 20);
    }

    [Fact]
    public void Nested_masked_backdrop_filters_over_many_pages_are_written_once_per_page_they_paint()
    {
        // Each box with a backdrop-filter is drawn on every page it reaches; 300 of them nested in two columns wrote a
        // masked group for each on each of the pages, 338 MB, in 10 s and 3.5 GB.
        var text = "<p>" + Repeat("lorem ipsum dolor sit amet ", 40) + "</p>";
        var html = "<div style='column-count:2'>" + Repeat(text, 3)
                   + Repeat("<div style='backdrop-filter:invert(1);mask:radial-gradient(#000,#0000)'>", 300) + Repeat(text, 80)
                   + Repeat("</div>", 301);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(pdf.Length, 1, 64 << 20);
        Assert.InRange(allocated, 0, 1024L << 20);
    }

    [Theory]
    [InlineData("isolation:isolate")]
    [InlineData("opacity:.99")]
    [InlineData("mask:linear-gradient(#000,#000)")]
    [InlineData("backdrop-filter:invert(1)")]
    [InlineData("position:relative;top:1pt")]
    public void Nested_boxes_with_effects_break_across_pages_as_plain_boxes_do(string effect)
    {
        // A box with an effect or a relative offset did not hand the probe for its first content to the box inside it, so each level probed
        // and was laid out again on its own: 140 levels used up the relayout budget, ended on 3 pages instead of 38
        // and took over a second.
        static string Nested(string style) => Repeat($"<div style='padding:4pt;background:#eee;{style}'>", 140) + "end" + Repeat("</div>", 140);
        int plain = PdfToImage.GetPageCount(Bounded(Nested("")));
        Assert.Equal(plain, PdfToImage.GetPageCount(Bounded(Nested(effect))));
    }

    [Fact]
    public void Nested_tables_of_percentage_height_measure_their_rows_within_the_relayout_budget()
    {
        // Each table of percentage height measures its rows before it lays them out, and a row across the page break
        // moves to the next page: at every level, both laid out everything inside again. A fuzzed page of nested tables
        // around a row of 7,000 cells laid that row out 790 times; this one allocated 1 GB.
        const string css = "@page{size:A5;margin:15mm}html,body{height:100%;margin:0}.page{height:100%;page-break-before:always}"
                           + ".top{height:65%}table{height:20%;width:100%;margin-top:4mm;border-collapse:collapse}td{border:1px solid #999}";
        var html = "<style>" + css + "</style><p>cover<div class=page><div class=top></div>" + Repeat("<table><td>", 16)
                   + Repeat("<td>", 7000) + "<table><td>x";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 512L << 20);
    }

    [Fact]
    public void Long_text_in_nested_boxes_counts_toward_the_relayout_budget()
    {
        // Each box laid the boxes inside it out again to keep its bottom edge with the content, and with them the word of
        // 80,000 characters at their centre, which the budget let through because it counted the word as one layout:
        // a fuzzed page of 46 boxes laid it out 2,300 times. These 60 boxes took 6.9 s and 1.2 GB.
        var html = "<style>@page{size:148mm 190mm;margin:12mm}body{font:8pt sans-serif;margin:0;line-height:1.3}"
                   + ".card{break-inside:avoid;border:0.5pt solid #888;padding:4pt;margin-bottom:4pt}</style>"
                   + Repeat("<div class=card>", 60) + "<p>Lorem " + Repeat("Integer", 11_500) + " nec odio</p>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 128L << 20);
    }

    [Fact]
    public void Layouts_of_named_page_runs_share_the_base_of_the_relayout_budget()
    {
        // Each run of a named page, and each layout again for target-counter() or to shrink to fit, had the 250,000 box
        // layouts at the base of the relayout budget to itself, so a small document's work grew with its number of
        // layouts: a fuzzed page of 460 nested boxes kept whole in columns used most of it in each of its twelve layouts,
        // for 4 s. These 16 runs of boxes around a long word took 1.6 s and 520 MB; sharing the base, 0.16 s and 40 MB.
        const string css = "@page{size:148mm 190mm;margin:12mm}@page wide{size:190mm 148mm}.w{page:wide}"
                           + "body{font:8pt sans-serif;margin:0;line-height:1.3}"
                           + ".card{break-inside:avoid;border:0.5pt solid #888;padding:4pt;margin-bottom:4pt}";
        var nest = Repeat("<div class=card>", 60) + "<p>Lorem " + Repeat("Integer", 11_500) + " nec odio</p>" + Repeat("</div>", 60);
        var html = "<style>" + css + "</style>" + Repeat("<div>" + nest + "</div><div class=w>" + nest + "</div>", 8);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 128L << 20);
    }

    [Fact]
    public void Nested_grid_items_kept_whole_across_pages_go_to_the_next_page_without_a_trial_layout()
    {
        // The fuzz finding (html, timeout-5baedb4b of 2026-10-28): grids of figures kept whole, each holding the next grid.
        // A grid item taller than the page was laid out where it landed, and then again on the next page, at every level
        // of figures inside it too, so the work doubled with each level until the relayout budget ran out. These eight
        // levels around a long text allocated 194 MB; going straight to the next page, 13 MB.
        const string css = "<style>@page{size:A4;margin:15mm}body{font:9pt sans-serif;margin:0}"
                           + ".grid{display:grid;grid-template-columns:1fr 1fr;gap:6mm}"
                           + "figure{margin:0;border:0.5pt solid #ccc;padding:4pt;break-inside:avoid}</style>";
        var html = css + Repeat("<h1>Charts</h1><div class=\"grid\"><figure><figcaption>Bar chart", 8) + Repeat(" Lorem ipsum dolor sit amet", 600);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 64L << 20);
    }

    [Fact]
    public void Nested_flex_rows_across_a_page_break_lay_out_their_content_a_constant_number_of_times()
    {
        // A flex line whose item grew on the pages was placed again even when that item was its only one, and boxes
        // captured inside two levels of boxes laid out again on the pages were laid out again with everything inside
        // them: each level of nested rows did both for all the levels inside it. A fuzzed page of 250 nested flex rows
        // around 5,000 bordered boxes laid each of those out 82 times per layout, for 5 s. These 120 rows around 2,000
        // boxes allocated 124 MB, and 36 MB now.
        const string css = ".f{display:flex;gap:6pt}.f div{border:0.5pt solid #888;padding:4pt}";
        var html = "<style>" + css + "</style><h2>Flex</h2>" + Repeat("<div class=f>", 120) + Repeat("<div class=f></div>", 2000)
                   + "<div>text</div>" + Repeat("</div>", 120);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 64L << 20);
    }

    [Fact]
    public void Boxes_with_footnote_calls_count_toward_the_relayout_budget()
    {
        // The fuzz finding (html, timeout-d2edd0b0 of 2026-10-28): a box with a footnote call is laid out again rather
        // than reusing what it measured, so that its footnote is registered where it lands, and it did so after the
        // relayout budget was spent too. Past the nesting limit the open flex boxes become empty items of the deepest
        // one, beside the paragraph with the call, and each layout of that flex box laid the paragraph out again. These
        // 2,000 boxes took 8.9 s and 3.4 GB; 1.3 s and 650 MB within the budget.
        const string lorem = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Integer nec odio praesent libero sed cursus "
                             + "ante dapibus diam. Sed nisi nulla quis sem at nibh elementum imperdiet. Duis sagittis ipsum praesent mauris.";
        var html = "<style>@page{size:148mm 105mm;margin:12mm}body{font:10pt/13pt serif}h2{break-before:page}.fn{float:footnote}</style>"
                   + Repeat("<div style=\"display:flex\">", 2000) + lorem + "<p>Notes below the columns continue in a single column.</div>"
                   + "<h3>A heading at the bottom of a page stays with its text</h3><p>1. " + lorem
                   + "<p>2. Lorem ipsum dolor sit amet, consectetur adipiscing elit. Integer nec odio praesent lidatat non proident<span class=\"fn\">Footnote numbers continue across pages.</span>"
                   + "<h2>Results and discussion</h2><p>Sed ut perspiciatis unde omnis iste natus error sit voluptatem accusantium.";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1536L << 20);
    }

    [Fact]
    public void A_line_with_thousands_of_footnotes_hands_them_on_in_linear_time()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0 (daily run 88). The footnotes of one line that do not fit
        // on its page go on to the next pages, each past the pages the ones before it filled. Each of those pages went
        // through every part handed on so far and added up its area again: 10,000 footnotes took 21 s and 8.5 GB.
        var html = "<style>.fn { float: footnote }</style><p>x" + Repeat("<span class=fn>note</span>", 10_000) + "</p>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1024L << 20);
    }

    [Fact]
    public void Content_in_overflow_columns_beside_every_page_is_not_split_between_them()
    {
        // The inner box starts half a point above the end of the outer box's column, so its overflow columns are half a
        // point tall: each 40 mm box in them was split into 150 copies, 450,000 in all, a 3.5 MB page in 4.5 s. All but
        // the first few columns are further beside the page than any page is wide.
        var fill = "<div style='column-count:2;column-fill:auto;height:40mm;border:0.5pt solid #ccc'>";
        var html = Repeat(fill, 2) + Repeat(fill + "</div>", 3000) + "x</div></div>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(pdf.Length, 1, 256 << 10);
        Assert.InRange(allocated, 0, 256L << 20);
    }

    [Fact]
    public void Columns_inside_nested_flex_rows_in_columns_do_not_make_each_level_lay_out_the_rest_again()
    {
        // Every multi-column box counted as laid out differently at another depth, so no box around the inner columns
        // could be reused in a column pass: each of the eight levels laid out again where it landed in the outer columns
        // laid out everything below it again. A fuzzed page of 250 nested flex rows took 7.5 s and 1.3 GB.
        const string text = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Integer nec odio praesent libero sed cursus ante dapibus diam.";
        var html = "<style>@page{size:148mm 190mm;margin:12mm}body{font:8pt sans-serif;margin:0}.c3{columns:3}.c2{columns:2}"
                   + ".card{break-inside:avoid;border:.5pt solid #888}</style><div class=c3><div class=card>" + text + "</div><div class=card>"
                   + Repeat("<div style='display:flex'>", 100) + Repeat("<div style='display:flex'></div>", 1500)
                   + "<div>" + Repeat(text + " ", 20) + "</div><div class=c2>" + Repeat("<p>" + text + "</p>", 30) + "</div>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 192L << 20);
    }

    [Fact]
    public void A_header_taller_than_the_page_is_not_laid_out_and_written_again_on_every_page()
    {
        // A header whose padding leaves no room for its text puts each letter on a line of its own, far below the page.
        // It was laid out again for every page and all of it written on each: a fuzzed page of 500 pages and a word of
        // 18,000 letters took 57 s and 8 GB. A header without page numbers is now laid out once, and only what lands on
        // the paper is written.
        var html = "<style>@page{size:300pt 300pt;margin:0}body{overflow-wrap:break-word}</style>"
                   + "<header data-sticky-pdf-header style='padding:0 200pt'><p>" + new string('y', 6000) + "</p></header>"
                   + "<main style='padding-top:90000pt'></main>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(pdf.Length, 0, 1L << 20);
        Assert.InRange(allocated, 0, 128L << 20);
    }

    [Fact]
    public void Thousands_of_named_pages_with_bands_of_their_own_stay_bounded()
    {
        // Each named page with a band gets a page setup of its own, and its bands are measured and laid out for it, so
        // the work grows with the number of names, not with names times pages.
        var html = new System.Text.StringBuilder("<style>@page{size:200pt 200pt;margin:10pt}</style>");
        for (int i = 0; i < 2000; i++)
            html.Append("<header data-sticky-pdf-header data-sticky-pdf-page='p").Append(i).Append("'>Page {page} of p").Append(i).Append("</header>")
                .Append("<header data-sticky-pdf-first-header data-sticky-pdf-page='p").Append(i).Append("'>First</header>");
        for (int i = 0; i < 2000; i++) html.Append("<section style='page:p").Append(i).Append("'><p>x</p></section>");
        var (pdf, allocated) = Allocating(() => Bounded(html.ToString()));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1L << 30);
    }

    [Fact]
    public void A_band_full_of_opening_braces_is_read_in_linear_time()
    {
        // Placeholders such as {page:upper-roman} are read from an opening brace to the closing one. Reading from every
        // opening brace would be quadratic, 20 billion character reads on every page for 200,000 braces, so only the
        // last one before a closing brace is read.
        var html = "<div data-sticky-pdf-footer>{page} " + new string('{', 200_000) + "}</div><p style='height:3000pt'>x</p>";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 20);
    }

    [Fact]
    public void A_footer_with_braces_that_are_not_page_numbers_is_laid_out_once()
    {
        // The fluent package writes a caller's brace as "{<span></span>" so that its text stays as written. Any brace
        // made a band count as numbered, so a footer with a table of 3,000 rows was laid out again for each of 625
        // pages, which took 11 s and allocated 2.7 GB. Only {page}, {pages} and {total-pages} now do, and this footer
        // is laid out once.
        var html = "<style>@page{size:300pt 300pt;margin:0}</style>"
                   + "<footer data-sticky-pdf-footer height='40pt'><table>" + Repeat("<tr><td>{a}</td><td>b</td></tr>", 3000)
                   + "</table><p>Total {<span></span>page} of {net}</p></footer>"
                   + "<main style='padding-top:75000pt'></main>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.Equal(625, PageCount(pdf));
        Assert.Contains("Total {page} of {net}", PdfText.ExtractPage(pdf, 625).Text, StringComparison.Ordinal);
        Assert.InRange(allocated, 0, 256L << 20);
    }

    [Fact]
    public void A_footer_with_page_numbers_and_a_huge_table_stops_at_a_limit()
    {
        // A footer with {page} is laid out again for every page. A fuzzed one held a table of 85,000 rows, laid out
        // 350 times for over five minutes while its ops grew by 70 MB a second. That work is now charged to a budget
        // for the whole document, and a band that would take too much of it stops the document.
        var html = "<style>@page{size:300pt 300pt;margin:0}</style>"
                   + "<footer data-sticky-pdf-footer height='40pt'><table>" + Repeat("<tr><td></td><td>x</td></tr>", 20_000)
                   + "</table><p>Page {page} of {total-pages}</p></footer>"
                   + "<main style='padding-top:90000pt'></main>";
        var e = Assert.Throws<PdfLimitException>(() => Bounded(html));
        Assert.Contains("{page}", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_transformed_header_with_page_numbers_numbers_only_its_own_boxes()
    {
        // A transformed box is a layer, and layers are put in document order by numbering the tree. The header laid out
        // for every page numbered the whole document each time, so a fuzzed fluent document of 6,400 pages with a table
        // of 280,000 empty cells took 268 s. The header now numbers only its own boxes.
        var html = "<style>@page{size:300pt 300pt;margin:0}</style>"
                   + "<header data-sticky-pdf-header><p style='transform:translate(0,10pt)'>Page {page} of {total-pages}</p></header>"
                   + "<main style='padding-top:90000pt'><table>" + Repeat("<tr><td></td><td></td></tr>", 20_000) + "</table></main>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.Equal(523, PageCount(pdf));
        Assert.Contains("Page 523 of 523", PdfText.ExtractPage(pdf, 523).Text, StringComparison.Ordinal);
        Assert.InRange(allocated, 0, 128L << 20);
    }

    [Fact]
    public void Tables_with_one_wide_row_among_many_rows_store_only_the_cells_they_have()
    {
        // A grid of every row and column of this table is 18 million places, 144 MB, almost all of them empty; a fuzzed
        // page of 8,938 rows and one row of 13,002 cells took 930 MB.
        var html = "<table style='border-collapse:collapse'><tr>" + Repeat("<td>c", 6000) + Repeat("<tr><td>r<td>b", 3000) + "</table>";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 64L << 20);
    }

    [Fact]
    public void Measured_flex_items_placed_in_stretched_items_reuse_what_they_measured()
    {
        // Each flex box holds a fixed-size box that overflows into the next flex box, so the items in between are
        // stretched and laid out again. Placing a measured item there laid all of its content out again, twice as much
        // at each level: 40 levels allocated 9.7 GB, and a fuzzed page of 20 levels took 15 seconds.
        const string flex = "<div style='display:flex;gap:20px'>", box = "<div style='width:120px;height:80px;border:9px solid'>";
        var html = Repeat(flex + box + "</div><div style='width:120px;height:80px;border:12px solid'></div>" + flex + box + box
                          + "</div><div style='width:120px;height:80px;border:12px solid'></div>", 20);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 64L << 20);
    }

    [Fact]
    public void Balancing_columns_of_expensive_content_tries_fewer_heights()
    {
        // Each height that balancing tries lays the columns' content out again. Here that is five nested tables around
        // 250 nested flex boxes, the last with 2,270 items (the parser stops nesting at 256 levels), tens of thousands of
        // box layouts per try: 17 tries allocated 3.3 GB, and the fuzzed page they came from took 4 seconds.
        var html = "<p style='columns:2'><td>" + Repeat("<table><tr><td>", 5) + Repeat("<div style='display:flex'>", 2521) + "x";
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 1L << 30);
    }

    [Fact]
    public void Repeating_gradients_share_one_tiling_budget()
    {
        // Each box tiles twenty repeating gradients over 250 periods, about 33 KB of PDF each: four kilobytes of HTML
        // wrote 440 MB and took 2.3 GB of memory before the document's gradients shared one budget.
        var gradient = "repeating-linear-gradient(red 0 0.06px,blue 0.06px 0.12px)";
        var html = "<style>i{display:block;height:30px;background:" + string.Join(",", Enumerable.Repeat(gradient, 20)) + "}</style>"
                   + Repeat("<i></i>", 400);
        var (pdf, allocated) = Allocating(() => Bounded(html, new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        Assert.InRange(pdf.Length, 1, 64 << 20);
        Assert.InRange(allocated, 0, 512L << 20);
        // The first boxes are tiled; once the budget is spent, the rest are painted once, padded.
        var text = Latin1(pdf);
        Assert.Contains("/FunctionType 3 /Domain [0 250]", text);
        Assert.Contains("/Domain [0 1] /Extend [true true]", text);

        // A gradient with thousands of stops is not tiled at all: each period would copy all of them.
        var stops = string.Join(",", Enumerable.Range(0, 2000).Select(i => $"#{i % 256:x2}0000 {i * 0.001:0.###}px"));
        pdf = Bounded($"<div style='height:30px;background:repeating-linear-gradient({stops})'></div>", new PdfOptions { Compress = false });
        Assert.DoesNotContain("/Domain [0 15]", Latin1(pdf));
    }

    [Fact]
    public void Svg_morphology_with_a_wide_radius_runs_in_linear_time()
    {
        var sb = new StringBuilder("<body style='margin:0'><svg width=1000 height=1000><filter id=f x=0 y=0 width=1000 height=1000 filterUnits=userSpaceOnUse>");
        for (int i = 0; i < 8; i++) sb.Append($"<feMorphology operator='{(i % 2 == 0 ? "dilate" : "erode")}' radius=200/>");
        sb.Append("</filter><rect x=300 y=300 width=400 height=400 fill='#ff0000' filter='url(#f)'/></svg></body>");
        var pdf = Bounded(() => Bounded(sb.ToString(), new PdfOptions { Compress = false }));
        AssertStructurallyValid(pdf);
        Assert.Contains("/Subtype /Image", Latin1(pdf));
    }

    [Fact]
    public void Text_split_by_many_ignored_tags_is_merged_in_linear_time()
    {
        AssertStructurallyValid(Bounded("<p>" + Repeat("a</em>", 200000) + "</p>"));
        var doc = HtmlParser.Parse("a<!--x-->b</i>c", impliedStructure: false);
        Assert.Equal("abc", Assert.IsType<TextNode>(Assert.Single(doc.Children)).Text);
    }

    [Fact]
    public void Tabs_in_preformatted_text_do_not_multiply_memory()
    {
        var pdf = ConvertUncompressed("<pre>a\tb\t\tc</pre>");
        Assert.Contains("(a       b               c) Tj", Latin1(pdf));
        AssertStructurallyValid(Bounded("<pre>" + Repeat("\t", 1000000) + "</pre>"));
    }

    [Fact]
    public void Markdown_nesting_is_capped()
    {
        var html = Bounded(() => MarkdownToHtml.ConvertDocument(Repeat("- ", 200000) + "x"));
        Assert.Equal(Markdown.BlockParser.MaxNesting, CountOf(html, "<ul>"));
        Bounded(() => MarkdownToHtml.ConvertDocument(Repeat(">", 200000) + " x"));
        // Ordinary nesting is untouched.
        Assert.Equal(3, CountOf(MarkdownToHtml.ConvertDocument("- a\n  - b\n    - c\n"), "<ul>"));
    }

    [Fact]
    public void Markdown_autolinks_after_many_email_addresses_are_found_in_linear_time()
    {
        // The search for the next URL used to run to the end of the text again after every e-mail address.
        const int n = 60000;
        var html = Bounded(() => MarkdownToHtml.Convert(Repeat("a.b-c_d+e@f.gh ", n) + "www.example.com and x@y.z"));
        Assert.Equal(n + 1, CountOf(html, "href=\"mailto:"));
        Assert.Contains("<a href=\"http://www.example.com\">www.example.com</a> and <a href=\"mailto:x@y.z\">x@y.z</a>", html);
    }

    [Fact]
    public void Markdown_links_after_many_unclosed_brackets_close_in_linear_time()
    {
        // Every link used to deactivate all the brackets before it again, though a link before it had done so already.
        const int n = 100000;
        var html = Bounded(() => MarkdownToHtml.Convert(Repeat("![ [ ", n) + Repeat("[a](/u) ", n) + "[b]](/v) ![c](/i)"));
        Assert.Equal(n, CountOf(html, "<a href=\"/u\">a</a>"));
        // The last "]" closes an inactive bracket, which stays literal, and the image after it is still an image.
        Assert.Contains("<a href=\"/u\">a</a> [b]](/v) <img src=\"/i\" alt=\"c\" />", html);
    }

    [Fact]
    public void Markdown_footnotes_by_the_thousand_stay_linear()
    {
        // Each footnote cites the next, around in a circle, and one footnote has thousands of references, each with a
        // link back: every footnote's text is still rendered once.
        const int n = 5000;
        var md = Repeat("a[^1] ", n) + "\n\n" + string.Concat(Enumerable.Range(0, n).Select(i => $"b[^n{i}]\n"))
                 + "\n[^1]: one\n" + string.Concat(Enumerable.Range(0, n).Select(i => $"[^n{i}]: Note {i} [^n{(i + 1) % n}]\n"));
        var html = Bounded(() => MarkdownToHtml.Convert(md));
        Assert.Equal(n + 1, CountOf(html, "<li id=\"fn-"));
        Assert.Equal(n - 1, CountOf(html, "href=\"#fnref-1-"));

        // In a PDF every footnote floats to the bottom of a page.
        const int m = 1000;
        var notes = string.Concat(Enumerable.Range(0, m).Select(i => $"b[^n{i}]\n")) + "\n"
                    + string.Concat(Enumerable.Range(0, m).Select(i => $"[^n{i}]: Note {i} [^n{(i + 1) % m}]\n"));
        AssertStructurallyValid(Bounded(() => MarkdownToPdf.Convert(notes)));
    }

    [Fact]
    public void Markdown_definition_and_footnote_nesting_is_capped()
    {
        var nestedTerms = string.Concat(Enumerable.Range(0, 1000).Select(i => new string(' ', 2 * i) + "t\n" + new string(' ', 2 * i) + ": d\n"));
        var html = Bounded(() => MarkdownToHtml.Convert(nestedTerms));
        // A list and its definition are two levels of nesting.
        Assert.Equal(Markdown.BlockParser.MaxNesting / 2, CountOf(html, "<dl>"));
        html = Bounded(() => MarkdownToHtml.Convert(Repeat("[^a]: ", 200000) + "x [^a]\n\nText [^a]"));
        Assert.Equal(1, CountOf(html, "<li id=\"fn-"));
        AssertStructurallyValid(Bounded(() => MarkdownToPdf.Convert(nestedTerms + Repeat("[^a]: ", 20000) + "x [^a]\n\nText [^a]")));
    }

    private static int CountOf(string s, string part)
    {
        int n = 0;
        for (int i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + 1, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void Png_decompression_bombs_are_dropped()
    {
        // A 16x16 RGBA image whose pixel data inflates to 64 MB.
        var png = Png(16, 16, colorType: 6, new byte[64 * 1024 * 1024]);
        Assert.Throws<FormatException>(() => Images.PdfImage.FromBytes(png));
        var pdf = Bounded($"<p>before</p><img src='data:image/png;base64,{Convert.ToBase64String(png)}'><p>after</p>");
        AssertStructurallyValid(pdf);
        Assert.DoesNotContain("/Subtype /Image", Latin1(pdf));
    }

    [Fact]
    public void Png_with_huge_dimensions_is_dropped()
    {
        var png = Png(100000, 100000, colorType: 6, new byte[16]);
        Assert.Null(Images.PdfImage.FromBytes(png));
    }

    [Fact]
    public void Woff_tables_cannot_claim_gigabytes()
    {
        var woff = new byte[44 + 20 + 8];
        BinaryPrimitives.WriteUInt32BigEndian(woff, 0x774F4646); // wOFF
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(8), (uint)woff.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(44), 0x676C7966); // glyf
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(48), 64); // offset
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(52), 8); // compressed length
        BinaryPrimitives.WriteUInt32BigEndian(woff.AsSpan(56), 0x7FFFFFFF); // claimed original length
        Assert.Throws<FormatException>(() => FontProgram.Load(woff));
        var html = $"<style>@font-face{{font-family:f;src:url(data:font/woff;base64,{Convert.ToBase64String(woff)})}}</style><p style='font-family:f'>x</p>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Woff2_tables_cannot_claim_gigabytes()
    {
        var woff2 = new byte[48 + 7 + 8];
        "wOF2"u8.CopyTo(woff2);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(8), (uint)woff2.Length);
        BinaryPrimitives.WriteUInt16BigEndian(woff2.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32BigEndian(woff2.AsSpan(20), 8); // compressed size
        woff2[48] = 7; // post
        new byte[] { 0x87, 0xFF, 0xFF, 0xFF, 0x7F }.CopyTo(woff2, 49); // claims 2 GB
        Assert.Throws<FormatException>(() => FontProgram.Load(woff2));
        var html = $"<style>@font-face{{font-family:f;src:url(data:font/woff2;base64,{Convert.ToBase64String(woff2)})}}</style><p style='font-family:f'>x</p>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Damaged_woff2_glyph_data_fails_cleanly()
    {
        // Damage the decompressed table data (where the glyf reconstruction reads its streams), not just the
        // Brotli bytes, which would only fail decompression.
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "WorkSans-Regular.woff2"));
        int numTables = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(12));
        int compressedSize = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(20));
        int at = 48;
        for (int i = 0; i < numTables; i++)
        {
            int flags = file[at++];
            if ((flags & 63) == 63) at += 4;
            int numbers = (flags & 63) is 10 or 11 ? (flags >> 6 == 3 ? 1 : 2) : (flags >> 6 == 0 ? 1 : 2);
            for (int k = 0; k < numbers; k++) while ((file[at++] & 0x80) != 0) { }
        }
        var header = file.AsSpan(0, at).ToArray();
        var stream = new MemoryStream();
        using (var b = new BrotliStream(new MemoryStream(file, at, compressedSize), CompressionMode.Decompress)) b.CopyTo(stream);
        var clean = stream.ToArray();

        var random = new Random(1234);
        for (int round = 0; round < 300; round++)
        {
            var data = (byte[])clean.Clone();
            for (int k = 0, n = random.Next(1, 8); k < n; k++) data[random.Next(data.Length)] = (byte)random.Next(256);
            var packed = new MemoryStream();
            using (var b = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true)) b.Write(data);
            var damaged = header.Concat(packed.ToArray()).ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(damaged.AsSpan(20), (uint)packed.Length);
            BinaryPrimitives.WriteUInt32BigEndian(damaged.AsSpan(8), (uint)damaged.Length);
            try { Bounded(() => FontProgram.Load(damaged)); }
            catch (AggregateException ex) when (ex.InnerException is FormatException) { }
        }
    }

    [Fact]
    public void Overlapping_cmap_ranges_stop_at_the_code_limit()
    {
        // Every segment of a format 4 subtable and every group of a format 12 or 13 one covers all its codes again:
        // billions of mappings from a few hundred kilobytes, unless a subtable stops at its limit of codes.
        var regular = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "WorkSans-Regular.ttf"));
        var fonts = new[]
        {
            CmapFonts.With(regular, 3, 1, CmapFonts.Segments(Enumerable.Repeat((0, 0xFFFE, 1), 30_000).ToList())),
            CmapFonts.With(regular, 3, 10, CmapFonts.Groups(12, Enumerable.Repeat((0, 0x10FFFF, 1), 30_000))),
            CmapFonts.With(regular, 3, 10, CmapFonts.Groups(13, Enumerable.Repeat((0, 0x10FFFF, 1), 30_000))),
        };
        foreach (var font in fonts)
        {
            var program = Bounded(() => Assert.Single(FontProgram.Load(font)));
            Assert.NotEqual(0, Bounded(() => program.GlyphId('A')));
            var trueType = TrueTypeFont.Parse(font)!;
            var map = Bounded(() => trueType.GetCmap(3, 10) ?? trueType.GetCmap(3, 1));
            Assert.InRange(map!.Count, 1, 200_000);
            var options = new PdfOptions();
            options.Fonts.Add(font);
            AssertStructurallyValid(Bounded("<p style='font-family: \"Work Sans\"'>A \U0001F600</p>", options));
        }
    }

    [Fact]
    public void Tricky_font_programs_stop_within_their_budget()
    {
        // A glyph program that jumps back to itself forever, a function that calls itself, and 30,000 loop calls of
        // IUP over 2,000 points: each stops at the interpreter's budget or call depth, and the glyph is still drawn.
        var font = TrueTypeFont.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "TrickyHostile.ttf")))!;
        Assert.True(font.IsTricky);
        var cmap = font.GetCmap(3, 1)!;
        foreach (char c in "ABC")
        {
            var glyph = Bounded(() => font.GetGlyph(cmap[c]));
            Assert.False(glyph!.IsEmpty);
        }
    }

    [Fact]
    public void Glyph_programs_of_one_font_share_a_budget()
    {
        // 3,000 glyphs whose programs all loop forever: each run stops at its own budget, but without a budget for the
        // whole font drawing them all took about 12 ms a glyph, so a small PDF could keep one page busy for minutes.
        var font = TrueTypeFont.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "TrickyMany.ttf")))!;
        Assert.True(font.IsTricky);
        var cmap = font.GetCmap(3, 1)!;
        Bounded(() =>
        {
            for (int c = 0x4E00; c < 0x4E00 + 3000; c++) Assert.False(font.GetGlyph(cmap[c])!.IsEmpty);
            return 0;
        });
    }

    [Fact]
    public void Variation_sequence_tables_stop_at_their_limits()
    {
        // 240 selector records that all point at one table of 20,000 mappings and one of 20,000 ranges would be almost
        // ten million entries unless the subtable stops at its limit; counts, a length and offsets past the end of the
        // table are cut to what it holds; glyphs the font lacks are ignored.
        var regular = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "WorkSans-Regular.ttf"));
        var latin = CmapFonts.Segments(new[] { (0x20, 0x7E, 0) });
        var selectors = Enumerable.Range(0xE0100, 240);
        var ranges = Enumerable.Range(0, 20_000).Select(i => (i * 3, 2)).ToList();
        var mappings = Enumerable.Range(0, 20_000).Select(i => (0x4E00 + i, i % 2 == 0 ? 0x41 - 0x1D : 0xFFFF)).ToList();
        var fonts = new[]
        {
            CmapFonts.VariationSequences(selectors, ranges, 20_000, mappings, 20_000),
            CmapFonts.VariationSequences(selectors, ranges, uint.MaxValue, mappings, uint.MaxValue),
            CmapFonts.VariationSequences(new[] { 0xFE00 }, ranges, uint.MaxValue, mappings, uint.MaxValue, length: uint.MaxValue),
            CmapFonts.VariationSequences(new[] { 0xFE00 }, ranges, 20_000, mappings, 20_000, length: 30),
        }.Select(sequences => CmapFonts.With(regular, (3, 1, latin), (0, 5, sequences))).ToList();
        foreach (var font in fonts)
        {
            var program = Bounded(() => Assert.Single(FontProgram.Load(font)));
            Assert.NotEqual(0, program.GlyphId('A'));
            Assert.InRange(Bounded(() => program.VariationGlyphId(0x4E02, 0xE01EF)), -1, program.NumGlyphs - 1);
            var options = new PdfOptions();
            options.Fonts.Add(font);
            AssertStructurallyValid(Bounded("<p style='font-family: \"Work Sans\"'>A\uFE00 B\U000E0100 \u4E00\U000E01EF</p>", options));
        }
    }

    private static PdfOptions ColorFont(byte[] font) => new() { Fonts = new FontCollection().Add(font, "C") };

    [Fact]
    public void Colour_glyph_paint_graphs_stop_at_their_limits()
    {
        // A paint graph that doubles at each of 60 levels, 300 nested transforms and a glyph that paints itself: each
        // draws what it can within the limits, or nothing, in bounded time.
        var font = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "ColorHostile.ttf"));
        var pdf = Bounded("<p style='font:20px C'>\uE000 \uE001 \uE002</p>", ColorFont(font));
        AssertStructurallyValid(pdf);
        Assert.True(pdf.Length < 4_000_000, $"{pdf.Length} bytes");
    }

    [Fact]
    public void Scope_limits_over_deep_markup_stay_bounded()
    {
        // Every element is a scope root, and every limit is looked for between each element and each root above it:
        // 100 blocks over 50 chains of 200 nested elements walked about 8,000 limit checks for each block and element.
        string chain = string.Concat(Enumerable.Repeat("<div>", 200)) + "x" + string.Concat(Enumerable.Repeat("</div>", 200));
        var sb = new StringBuilder("<style>");
        for (int i = 0; i < 50; i++) sb.Append(CultureInfo.InvariantCulture, $"@scope (div) to (span.n{i}) {{ div:not(div) {{ color: red }} }}");
        for (int i = 0; i < 50; i++) sb.Append(CultureInfo.InvariantCulture, $"@scope (div) to (:scope > span.n{i}) {{ div:not(div) {{ color: red }} }}");
        sb.Append("</style>").Insert(sb.Length, string.Concat(Enumerable.Repeat(chain, 50)));
        AssertStructurallyValid(Bounded(sb.ToString()));
    }

    [Fact]
    public void Colour_glyphs_in_many_text_colours_stay_bounded()
    {
        // 100 glyphs of 32,768 paints each, all in the text colour, written in 300 colours: each colour gets its own
        // subset and so its own drawing of every glyph, which the limit on the paints of the document keeps bounded.
        var font = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "ColorHostile.ttf"));
        var glyphs = new string(Enumerable.Range(0xE100, 100).Select(c => (char)c).ToArray());
        var sb = new StringBuilder("<div style='font:4px C'>");
        for (int i = 0; i < 300; i++) sb.Append(CultureInfo.InvariantCulture, $"<span style='color:#{i:x6}'>{glyphs}</span>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long before = GC.GetTotalAllocatedBytes(true);
        var pdf = Bounded(sb.Append("</div>").ToString(), ColorFont(font));
        long allocated = GC.GetTotalAllocatedBytes(true) - before;
        AssertStructurallyValid(pdf);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
        Assert.True(allocated < 4L << 30, $"{allocated} bytes allocated");
    }

    [Theory]
    [InlineData("COLRv1-TestGlyphs.ttf")]
    [InlineData("Nabla-Subset.ttf")] // variable, so the variation store is read too
    public void Damaged_colour_tables_draw_nothing_instead_of_failing(string file)
    {
        var clean = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", file));
        var tables = new List<(int Offset, int Length)>();
        for (int i = 0, n = BinaryPrimitives.ReadUInt16BigEndian(clean.AsSpan(4)); i < n; i++)
        {
            var record = clean.AsSpan(12 + i * 16);
            if (record[..4].SequenceEqual("COLR"u8) || record[..4].SequenceEqual("CPAL"u8))
                tables.Add(((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..])));
        }
        Assert.Equal(2, tables.Count);
        var sb = new StringBuilder("<p style='font:8px C;font-variation-settings:\"wght\" 600, \"HLGT\" 3'>ABC");
        for (int cp = 0xF0000; cp < 0xF1200; cp++) sb.Append(char.ConvertFromUtf32(cp));
        string html = sb.Append("</p>").ToString();

        var random = new Random(4321);
        for (int round = 0; round < 60; round++)
        {
            var data = (byte[])clean.Clone();
            for (int k = 0, n = random.Next(1, 8); k < n; k++)
            {
                var (offset, length) = tables[random.Next(tables.Count)];
                data[offset + random.Next(length)] = (byte)random.Next(256);
            }
            AssertStructurallyValid(Bounded(html, ColorFont(data)));
        }
    }

    [Fact]
    public void Many_font_feature_values_stay_linear()
    {
        // 100,000 names in unterminated and nested blocks, and an alternates value that names thousands of them.
        var sb = new StringBuilder("<style>@font-feature-values A, B, C { ");
        for (int i = 0; i < 100_000; i++) sb.Append(CultureInfo.InvariantCulture, $"@styleset {{ n{i}: 1 2 3 }} @character-variant {{ c{i}: 99 7 }} @x {{ ");
        sb.Append("} ");
        var names = string.Join(", ", Enumerable.Range(0, 5_000).Select(i => "n" + i.ToString(CultureInfo.InvariantCulture)));
        sb.Append($"</style><p style='font-family: A, B, C; font-variant-alternates: styleset({names}) historical-forms'>x</p>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(sb.ToString()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public void Damaged_palettes_draw_the_first_palette_or_nothing()
    {
        // The palette types and palette records of a version 1 CPAL table, damaged, under every kind of font-palette.
        var clean = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "COLRv1-TestGlyphs.ttf"));
        (int Offset, int Length) cpal = default;
        for (int i = 0, n = BinaryPrimitives.ReadUInt16BigEndian(clean.AsSpan(4)); i < n; i++)
        {
            var record = clean.AsSpan(12 + i * 16);
            if (record[..4].SequenceEqual("CPAL"u8))
                cpal = ((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
        }
        Assert.NotEqual(0, cpal.Length);
        string glyphs = char.ConvertFromUtf32(0xF0100) + char.ConvertFromUtf32(0xF0200);
        string html = "<style>@font-palette-values --p { font-family: C; base-palette: 2; override-colors: 0 red, 9 blue }</style>"
            + $"<p style='font:8px C'>{glyphs}<span style='font-palette:light'>{glyphs}</span><span style='font-palette:dark'>{glyphs}</span>"
            + $"<span style='font-palette:--p'>{glyphs}</span></p>";

        var random = new Random(8765);
        for (int round = 0; round < 60; round++)
        {
            var data = (byte[])clean.Clone();
            for (int k = 0, n = random.Next(1, 6); k < n; k++)
                data[cpal.Offset + random.Next(Math.Min(cpal.Length, 64))] = (byte)random.Next(256);
            AssertStructurallyValid(Bounded(html, ColorFont(data)));
        }
    }

    [Fact]
    public void Many_font_palettes_stay_bounded()
    {
        // Every rule makes a palette of its own; past the limit, text draws in the font's own palette.
        var sb = new StringBuilder("<style>");
        for (int i = 0; i < 2000; i++)
            sb.Append(CultureInfo.InvariantCulture, $"@font-palette-values --p{i} {{ font-family: C; override-colors: 0 #{i:x6}; }}");
        sb.Append("</style><p style='font:8px C'>");
        for (int i = 0; i < 2000; i++) sb.Append(CultureInfo.InvariantCulture, $"<span style='font-palette:--p{i}'>{char.ConvertFromUtf32(0xF0100)}</span>");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var font = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "COLRv1-TestGlyphs.ttf"));
        var pdf = Bounded(sb.Append("</p>").ToString(), new PdfOptions { Compress = false, Fonts = new FontCollection().Add(font, "C") });
        AssertStructurallyValid(pdf);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
        // 64 palettes of its own and the font's own, each a Type 3 font of its own.
        Assert.Equal(65, Regex.Count(Encoding.Latin1.GetString(pdf), "/Subtype /Type3"));
    }

    [Fact]
    public void Pdf_with_unterminated_streams_opens_in_linear_time()
    {
        var sb = new StringBuilder("%PDF-1.7\n1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj 2 0 obj << /Type /Pages /Kids [] /Count 0 >> endobj\n");
        for (int i = 3; sb.Length < 4 * 1024 * 1024; i++) sb.Append(i).Append(" 0 obj << /Length 999999999 >> stream\nxx\n");
        var bytes = Encoding.Latin1.GetBytes(sb.ToString());
        var renderer = Bounded(() => PdfRenderer.Open(bytes));
        Assert.Equal(0, renderer.PageCount);
    }

    // A PDF without pages used to reach the TIFF encoder and fail with an ArgumentException naming its internal
    // parameter; it is malformed input, so every TIFF entry point reports it as InvalidDataException.
    [Fact]
    public async Task Pdf_without_pages_cannot_become_a_tiff()
    {
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [] /Count 0 >>",
        });

        Assert.Throws<InvalidDataException>(() => PdfToImage.ConvertToTiff(pdf));
        Assert.Throws<InvalidDataException>(() => PdfToImage.ConvertToTiff(pdf, null, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => PdfToImage.ConvertToTiffAsync(pdf));
        Assert.Throws<InvalidDataException>(() => PdfRenderer.Open(pdf).RenderAllToTiff());
        var output = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => PdfToImage.ConvertToTiff(new MemoryStream(pdf), output));
        Assert.Equal(0, output.Length);

        var dir = Directory.CreateTempSubdirectory("pdfpecker-tiff-");
        try
        {
            var pdfPath = Path.Combine(dir.FullName, "empty.pdf");
            var tiffPath = Path.Combine(dir.FullName, "empty.tif");
            File.WriteAllBytes(pdfPath, pdf);
            Assert.Throws<InvalidDataException>(() => PdfToImage.ConvertFileToTiff(pdfPath, tiffPath));
            Assert.False(File.Exists(tiffPath));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("2147483647")]
    [InlineData("2147483500")]
    [InlineData("99999999999")]
    public void Stream_whose_length_overflows_the_file_offset_is_still_read(string length)
    {
        // The /Length added to the stream's offset no longer fits in an int; the stream must be found by its
        // "endstream" like any other wrong /Length instead of being dropped.
        const string content = "BT /F1 24 Tf 20 20 Td (Hello) Tj ET 0 0 1 rg 50 50 100 100 re f";
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>",
            $"<< /Length {length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        });

        var image = Bounded(() => PdfRenderer.Open(pdf).RenderPage(0, new ImageOptions { Dpi = 72 }));
        int center = (100 * image.Width + 100) * 4;
        Assert.True(image.Rgba[center] < 64 && image.Rgba[center + 2] > 192, "the blue square is not painted");
        Assert.Contains("Hello", Bounded(() => PdfText.Extract(pdf)));
    }

    [Fact]
    public void Nested_form_xobjects_cannot_multiply_drawing_work()
    {
        // Twelve forms, each drawing the previous one ten times: 10^11 rectangles from under 2 KB.
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /F11 16 0 R >> >> >>",
            Stream("<<", "/F11 Do"),
        };
        for (int k = 0; k < 12; k++)
        {
            var body = k == 0 ? "0 0 1 1 re f" : Repeat($"/F{k - 1} Do ", 10);
            var res = k == 0 ? "<< >>" : $"<< /XObject << /F{k - 1} {4 + k} 0 R >> >>";
            objects.Add(Stream($"<< /Type /XObject /Subtype /Form /BBox [0 0 600 800] /Resources {res}", body));
        }
        var renderer = PdfRenderer.Open(SimplePdf(objects));
        var ex = Bounded(() => Record.Exception(() => renderer.RenderPage(0, new ImageOptions { Dpi = 36 })));
        Assert.IsType<InvalidDataException>(ex);
        Assert.Contains("too complex", ex.Message);

        // The same nesting with fewer repeats renders normally.
        objects[3] = Stream("<<", "/F3 Do");
        objects[2] = objects[2].Replace("/F11 16", "/F3 8");
        Assert.True(PdfRenderer.Open(SimplePdf(objects)).RenderPage(0, new ImageOptions { Dpi = 36 }).Width > 0);

        static string Stream(string dict, string data) => $"{dict} /Length {data.Length} >>\nstream\n{data}\nendstream";
    }

    [Fact]
    public void A_gradient_of_thousands_of_translucent_stops_gains_a_bounded_number_of_stops()
    {
        // Each span between stops of different colours and alphas gains stops for premultiplied interpolation, and each
        // stop writes a function into the PDF: 5,000 such stops made 40,000, eight times the output and memory.
        var stops = new StringBuilder("linear-gradient(90deg");
        for (int k = 0; k < 5000; k++)
            stops.Append(CultureInfo.InvariantCulture, $", rgba({k % 255}, 0, {k % 7}, 0.{k % 9 + 1}) {k / 50.0}%");
        stops.Append(')');
        var g = CssGradient.Parse(stops.ToString(), CssColor.Black, 12, 12, 5, 8)!.Resolve(200, 10, 0xFFFFFFFF);
        Assert.InRange(g.Offsets.Length, 5000, 5000 + 4096);
        Assert.Equal(g.Offsets.Length, g.Alphas!.Length);
    }

    [Fact]
    public void Long_lines_repeated_through_a_form_are_charged_by_the_rows_they_cross()
    {
        // A form strokes 20,000 lines from the bottom of the page to the top, and the page draws it a thousand times:
        // 40 million operators' worth of segments is within reach of the budget, but each one crosses every pixel row,
        // which took minutes from a file of a few kilobytes.
        var lines = new StringBuilder("1 w");
        for (int i = 0; i < 20_000; i++) lines.Append(CultureInfo.InvariantCulture, $" {i % 600} 0 m {i % 600} 792 l");
        lines.Append(" S");
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /XObject << /F 5 0 R >> >> >>",
            Stream("<<", Repeat("/F Do ", 1000)),
            Stream("<< /Type /XObject /Subtype /Form /BBox [0 0 612 792]", lines.ToString()),
        };
        var renderer = PdfRenderer.Open(SimplePdf(objects));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ex = Bounded(() => Record.Exception(() => renderer.RenderPage(0, new ImageOptions { Dpi = 36 }, cts.Token)));
        Assert.IsType<InvalidDataException>(ex);
        Assert.Contains("too complex", ex.Message);

        // Drawn a few times, the same form renders.
        objects[3] = Stream("<<", Repeat("/F Do ", 3));
        Assert.True(PdfRenderer.Open(SimplePdf(objects)).RenderPage(0, new ImageOptions { Dpi = 36 }).Width > 0);

        static string Stream(string dict, string data) => $"{dict} /Length {data.Length} >>\nstream\n{data}\nendstream";
    }

    [Fact]
    public void Soft_mask_whose_group_sets_the_same_mask_cannot_double_the_work_per_level()
    {
        // The mask's group sets that same mask twice, so each level of nesting builds two full-page masks: millions of
        // them before the content depth limit stops it.
        var objects = SoftMaskPage();
        objects.Add("<< /Type /ExtGState /SMask << /S /Luminosity /G 6 0 R >> >>");
        objects.Add(SoftMaskGroup("<< /ExtGState << /GS0 5 0 R >> >>", "/GS0 gs /GS0 gs"));
        AssertSoftMaskedPageIsRed(objects);
    }

    [Fact]
    public void Chain_of_distinct_nested_soft_masks_cannot_double_the_work_per_level()
    {
        // Twenty-two different masks without a cycle, each one's group setting the next one twice: 2^22 masks.
        var objects = SoftMaskPage();
        for (int k = 0; k < 22; k++)
        {
            int group = objects.Count + 2;
            objects.Add($"<< /Type /ExtGState /SMask << /S /Luminosity /G {group} 0 R >> >>");
            objects.Add(k < 21
                ? SoftMaskGroup($"<< /ExtGState << /GS0 {group + 1} 0 R >> >>", "/GS0 gs /GS0 gs")
                : SoftMaskGroup("<< >>", ""));
        }
        AssertSoftMaskedPageIsRed(objects);
    }

    [Fact]
    public void Many_soft_masks_on_one_page_are_charged_by_their_area()
    {
        // Each operator sets a soft mask, and each mask is a full-page canvas: a few hundred thousand of them are well
        // within the operator budget but would fill and read billions of pixels.
        var objects = SoftMaskPage(Repeat("/GS0 gs ", 300_000));
        objects.Add("<< /Type /ExtGState /SMask << /S /Luminosity /G 6 0 R >> >>");
        objects.Add(SoftMaskGroup("<< >>", ""));
        var renderer = PdfRenderer.Open(SimplePdf(objects));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ex = Bounded(() => Record.Exception(() => renderer.RenderPage(0, new ImageOptions { Dpi = 36 }, cts.Token)));
        Assert.IsType<InvalidDataException>(ex);
        Assert.Contains("too complex", ex.Message);
    }

    [Fact]
    public void Cancellation_stops_a_page_of_soft_masks()
    {
        // Two hundred masks, with their groups, run fewer operators than the interval at which the content loop looks at
        // the token, so only a check where each mask is built stops them. At print resolution that interval is a few
        // hundred full-page masks, seconds of work.
        var objects = SoftMaskPage(Repeat("/GS0 gs ", 200));
        objects.Add("<< /Type /ExtGState /SMask << /S /Luminosity /G 6 0 R >> >>");
        objects.Add(SoftMaskGroup("<< >>", ""));
        var renderer = PdfRenderer.Open(SimplePdf(objects));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = Bounded(() => Record.Exception(() => renderer.RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token)));
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public void Dashes_finer_than_a_pixel_are_stroked_solid()
    {
        // A dash period of a few millionths of a point used to be cut into every one of its dashes: tens of millions
        // per line, a second and close to a gigabyte each, so a hundred lines ran for minutes.
        var renderer = PdfRenderer.Open(StrokePage("0.001 0 0 0.001 0 0 cm 2000 w [0.011] 0 d " + Repeat("0 100000 m 100000 100000 l S ", 100)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var image = Bounded(() => renderer.RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token));
        AssertStrokedSolid(image);
    }

    [Theory]
    // Visible dashes, but along lines that run far off the page: millions of dashes each, nearly all of them outside
    // the page, and a second of work and close to a gigabyte for each line.
    [InlineData("2 w [4] 0 d ", "0 100 m 30000000 100 l S ", 30)]
    // Fewer dashes, but each with two round caps of about a hundred points: half a second and half a gigabyte a line.
    [InlineData("1 J 3000 w [0.5] 0 d ", "0 100 m 99000 100 l S ", 100)]
    public void Dashes_along_a_very_long_line_are_stroked_solid(string style, string line, int lines)
    {
        var renderer = PdfRenderer.Open(StrokePage(style + Repeat(line, lines)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var image = Bounded(() => renderer.RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token));
        AssertStrokedSolid(image);
    }

    [Fact]
    public void Many_dashed_lines_on_one_page_are_charged_by_their_dashes()
    {
        // Each line has fewer dashes than one stroke may draw, but each is one operator: a thousand of them are well
        // within the operator budget and draw ninety million dashes.
        var renderer = PdfRenderer.Open(StrokePage("1 w [1] 0 d " + Repeat("0 100 m 180000 100 l S ", 1000)));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ex = Bounded(() => Record.Exception(() => renderer.RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token)));
        Assert.IsType<InvalidDataException>(ex);
        Assert.Contains("too complex", ex.Message);

        // A few such lines render, dashed.
        var image = PdfRenderer.Open(StrokePage("2 w [4] 0 d 0 100 m 180000 100 l S")).RenderPage(0, new ImageOptions { Dpi = 72 });
        Assert.True(image.Rgba[(99 * image.Width + 2) * 4] < 64, "the first dash is not painted");
        Assert.True(image.Rgba[(99 * image.Width + 6) * 4] > 192, "the first gap is painted");
    }

    // Balancing lays a multi-column box's content out again for each height it tries, and a multi-column box inside
    // it each time again: nested deeply, that would multiply. Below two levels the columns keep their boxes whole.
    [Fact]
    public void Deeply_nested_multicolumn_boxes_are_bounded()
    {
        string text = Repeat("lorem ipsum dolor sit amet ", 40);
        string html = Repeat("<div style='columns: 3; column-gap: 2pt'><p>" + text + "</p>", 60) + Repeat("</div>", 60);
        AssertStructurallyValid(Bounded(html));
    }

    // Columns one pixel wide in a wide page make hundreds of columns, and a box taller than many pages in them would
    // be split between millions of columns; the split stops at a limit.
    [Theory]
    [InlineData("<div style='column-width: 1px; column-gap: 0'>{0}</div>")]
    [InlineData("<div style='columns: 100; column-gap: 0'><div style='height: 10000000px; background: red'></div>{0}</div>")]
    [InlineData("<div style='columns: 100; column-gap: 0; height: 100000px'>{0}</div>")]
    [InlineData("<div style='columns: 2'>" + "<div style='columns: 2; column-span: all'><p style='column-span: all; break-before: column'>{0}</p></div>" + "</div>")]
    public void Many_or_huge_columns_are_bounded(string template)
    {
        string text = Repeat("<p>lorem ipsum dolor sit amet consectetur</p>", 300);
        AssertStructurallyValid(Bounded("<style>@page { size: 2000pt 800pt }</style>" + string.Format(template, text)));
    }

    // A box with a height smaller than its own borders has columns of no height, and columns nested in them went on
    // through as many rows of no height as the arithmetic allows: seconds of searching for the row a position is in,
    // and a note for each row that ran out of memory. Those columns now overflow beside their first row.
    [Theory]
    [InlineData("<div style='column-count:2'><div></div></div>")]
    [InlineData("<div style='column-count:2'><p>Some text in nested columns</p></div>")]
    [InlineData("<div style='column-count:2'><div style='position:relative;border:100pt solid'><div style='height:60pt;break-before:page'></div></div></div>")]
    public void Columns_inside_columns_of_no_height_are_bounded(string inner)
    {
        string html = "<div style='height:8pt;border-bottom:93pt solid;box-sizing:border-box;column-count:4'>" + inner + "</div>";
        AssertStructurallyValid(Bounded(html));
        AssertStructurallyValid(Bounded("<header data-sticky-pdf-header>" + html + "</header><main>x</main>"));
    }

    // Each row of columns but the last is laid out once; only the last row is balanced.
    [Fact]
    public void Long_multicolumn_content_balances_only_its_last_row()
    {
        string html = "<div style='columns: 3'>" + Repeat("<h2>Section</h2><p>" + Repeat("lorem ipsum dolor sit amet ", 60) + "</p>", 400) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    /// <summary>A 200 by 200 point page that runs <paramref name="content"/>.</summary>
    private static byte[] StrokePage(string content) => SimplePdf(new List<string>
    {
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R >>",
        $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
    });

    /// <summary>
    /// Asserts that a black line two points wide along y = 100 of a <see cref="StrokePage"/> at 72 dpi, from the left
    /// edge to at least x = 100, is painted without gaps: the gaps of its dash pattern are too fine, or too many, to draw.
    /// </summary>
    private static void AssertStrokedSolid(RenderedImage image)
    {
        for (int x = 0; x < 100; x += 3)
            Assert.True(image.Rgba[(99 * image.Width + x) * 4] < 64, $"pixel {x} of the line is {image.Rgba[(99 * image.Width + x) * 4]}");
    }

    /// <summary>
    /// A page whose content sets the soft mask of object 5 (the first object added after these) and fills the page red,
    /// after <paramref name="prefix"/>, if given, instead of a single <c>/GS0 gs</c>.
    /// </summary>
    private static List<string> SoftMaskPage(string prefix = "/GS0 gs ")
    {
        var content = prefix + "1 0 0 rg 0 0 612 792 re f";
        return new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /ExtGState << /GS0 5 0 R >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        };
    }

    /// <summary>A soft mask group that runs <paramref name="content"/> and then fills the page white.</summary>
    private static string SoftMaskGroup(string resources, string content)
    {
        var data = content + " 1 g 0 0 612 792 re f";
        return $"<< /Type /XObject /Subtype /Form /BBox [0 0 612 792] /Group << /S /Transparency /CS /DeviceRGB >> /Resources {resources} /Length {data.Length} >>\nstream\n{data}\nendstream";
    }

    /// <summary>
    /// Renders the page within the time bound. Every mask paints white, the innermost one whose nesting is cut off
    /// included, so the red fill shows through them all; each level of masking rounds its coverage down a little, so
    /// the red is not quite pure.
    /// </summary>
    private static void AssertSoftMaskedPageIsRed(List<string> objects)
    {
        var renderer = PdfRenderer.Open(SimplePdf(objects));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var image = Bounded(() => renderer.RenderPage(0, new ImageOptions { Dpi = 36 }, cts.Token));
        var rgba = image.Rgba;
        Assert.True(rgba[0] == 255 && rgba[1] < 16 && rgba[2] < 16 && rgba[3] == 255, $"pixel is {rgba[0]},{rgba[1]},{rgba[2]},{rgba[3]}");
    }

    [Fact]
    public void PostScript_function_with_many_rolls_does_not_overflow_the_stack()
    {
        // A tint transform that rolls 99 entries 33,000 times, within the calculator's step limit. The calculator used
        // to take a fresh stack buffer for every roll, so this crashed the process with a stack overflow.
        var program = "{ " + Repeat("0.5 ", 99) + Repeat("99 1 roll ", 33_000) + "}";
        const string content = "/CS0 cs 0.5 scn 0 0 612 792 re f";
        var renderer = PdfRenderer.Open(SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /ColorSpace << /CS0 [/Separation /Spot /DeviceGray 5 0 R] >> >> >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            $"<< /FunctionType 4 /Domain [0 1] /Range [0 1] /Length {program.Length} >>\nstream\n{program}\nendstream",
        }));
        var image = Bounded(() => renderer.RenderPage(0, new ImageOptions { Dpi = 36 }));
        // Every entry is 0.5, so the page is filled with mid grey.
        Assert.Equal(128, image.Rgba[0]);
    }

    [Fact]
    public void Text_extraction_of_a_letter_with_a_million_combining_marks_stays_linear()
    {
        // Code 1 is a combining acute accent drawn with no width, so every mark sits on the letter before it. The
        // trailing letters make the marks a minority, so they are joined to that letter rather than kept on their own.
        var pdf = TextPdf("BT /F1 12 Tf 72 700 Td (C" + new string('\x01', 999_999) + ") Tj 0 -20 Td (" + new string('B', 1_000_000) + ") Tj ET", 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var page = Bounded(() => PdfText.ExtractPage(pdf, 1, null, cts.Token));
        Assert.Equal(2, page.Lines.Count);
        Assert.Equal("C" + new string('\u0301', 999_999), page.Lines[0].Text);
        Assert.Equal(new string('B', 1_000_000), page.Lines[1].Text);
    }

    [Fact]
    public void Text_extraction_of_a_million_combining_marks_away_from_any_letter_stays_linear()
    {
        // Here the marks have a width, so they run on past their letter and each is kept as a character of its own.
        var pdf = TextPdf("BT /F1 12 Tf 72 700 Td (C" + new string('\x01', 999_999) + ") Tj 0 -20 Td (" + new string('B', 1_000_000) + ") Tj ET", 600);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var page = Bounded(() => PdfText.ExtractPage(pdf, 1, null, cts.Token));
        Assert.Equal(2, page.Lines.Count);
        Assert.Equal(999_999, page.Lines[0].Text.Count(c => c == '\u0301'));
    }

    [Fact]
    public void Text_extraction_of_a_right_to_left_letter_and_a_million_spaces_stays_linear()
    {
        // Code A is a Hebrew alef: one right-to-left letter makes the line go through bidi ordering, where every space
        // is a neutral that looks for its nearest strong neighbours.
        var pdf = TextPdf("BT /F1 12 Tf 72 700 Td (A" + new string(' ', 1_000_000) + "A) Tj ET", 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var page = Bounded(() => PdfText.ExtractPage(pdf, 1, null, cts.Token));
        Assert.Equal("\u05D0 \u05D0", page.Text);
    }

    [Fact]
    public void Cid_width_ranges_at_the_end_of_the_int_range_or_in_great_numbers_are_bounded()
    {
        // A W range ending at int.MaxValue wrapped its loop counter and filled memory without end, and one spanning the
        // whole int range passed the range limit through overflow. Thousands of ranges each within the limit took
        // unbounded time too, so an array now sets a bounded number of entries in all. W2 ranges are read the same way.
        const string edges = "2147483647 2147483647 500 -2147483648 2147483647 500 ";
        var w = "[0 [600 600] " + edges + Repeat("0 65535 500 ", 5_000) + "]";
        var w2 = "[0 [-1000 300 880] " + edges.Replace("500", "-1000 300 880", StringComparison.Ordinal) + Repeat("0 65535 -1000 300 880 ", 5_000) + "]";
        const string content = "BT /F1 12 Tf 72 700 Td <00000001> Tj ET";
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << /Font << /F1 4 0 R >> >> /Contents 6 0 R >>",
            "<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [5 0 R] >>",
            $"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /W {w} /W2 {w2} >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
        });

        var (image, allocated) = Allocating(() => PdfRenderer.Open(pdf).RenderPage(0, new ImageOptions { Dpi = 36 }));
        Assert.Equal(100, image.Width);
        Assert.True(allocated < 256L << 20, $"rendering allocated {allocated} bytes");
        Bounded(() => PdfText.Extract(pdf));
        Assert.NotEmpty(Bounded(() => PdfToHtml.Convert(pdf)));
    }

    /// <summary>
    /// A one-page PDF showing <paramref name="content"/>, compressed, in a font mapping code 1 to U+0301, drawn
    /// <paramref name="markWidth"/> wide, and A to U+05D0.
    /// </summary>
    private static byte[] TextPdf(string content, int markWidth)
    {
        const string cmap = "/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /Test def\n"
            + "1 begincodespacerange <00> <FF> endcodespacerange\n"
            + "5 beginbfchar <01> <0301> <20> <0020> <41> <05D0> <42> <0042> <43> <0043> endbfchar\n"
            + "endcmap CMapName currentdict /CMap defineresource pop end end";
        var widths = markWidth + " " + string.Join(" ", Enumerable.Repeat("600", 66));
        using var ms = new MemoryStream();
        using (var zs = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) zs.Write(Encoding.Latin1.GetBytes(content));
        var data = Encoding.Latin1.GetString(ms.ToArray());
        return SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 6 0 R >>",
            $"<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /FirstChar 1 /LastChar 67 /Widths [{widths}] /ToUnicode 5 0 R >>",
            $"<< /Length {cmap.Length} >>\nstream\n{cmap}\nendstream",
            $"<< /Length {data.Length} /Filter /FlateDecode >>\nstream\n{data}\nendstream",
        });
    }

    [Theory]
    [InlineData("<div style='display: flex'><aside style='width: 2px'>x</aside><div>", "</div></div>")]
    [InlineData("<div style='display: grid; grid-template-columns: 2px 1fr'><aside>x</aside><div>", "</div></div>")]
    public void Nested_flex_and_grid_items_across_pages_are_laid_out_again_a_bounded_number_of_times(string open, string close)
    {
        // An item that lands across a page boundary is laid out again there, and a flex line that grows lays out its
        // stretched items once more; at every level of nesting that doubled the work below it.
        var table = "<table>" + Repeat("<tr><td style='height: 40pt'>row</td></tr>", 200) + "</table>";
        AssertStructurallyValid(Bounded(Repeat(open, 30) + table + Repeat(close, 30)));
    }

    /// <summary>A one-page form whose AcroForm lists object 4 as its only field and asks for every appearance.</summary>
    private static byte[] FormPdf(string field, IEnumerable<string>? more = null)
    {
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /NeedAppearances true /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 14400 14400] >>",
            field,
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        };
        if (more != null) objects.AddRange(more);
        return SimplePdf(objects);
    }

    [Fact]
    public void Long_values_in_a_wide_multiline_field_wrap_in_linear_time()
    {
        // Wrapping measured the whole line again for every word, up to 17 times while finding the automatic size, so a
        // box as wide as a page that holds thousands of words per line took minutes.
        var pdf = FormPdf("<< /FT /Tx /Subtype /Widget /T (t) /Ff 4096 /DA (/Helv 0 Tf 0 g) /Rect [0 0 14400 100] /V (" + Repeat("a ", 400_000) + ") >>");
        Assert.NotEmpty(Bounded(() => PdfForm.Fill(pdf, new Dictionary<string, string>())));
    }

    [Fact]
    public void A_list_box_with_a_tiny_font_draws_a_bounded_number_of_rows()
    {
        // A font size of a hundredth of a point drew every one of the options in every widget, and each option was
        // looked up in the list of selected values one by one.
        var options = string.Concat(Enumerable.Range(0, 20_000).Select(i => "(o" + i + ") "));
        var widgets = Enumerable.Range(0, 50).Select(_ => "<< /Type /Annot /Subtype /Widget /Parent 4 0 R /Rect [0 0 100 14000] >>").ToList();
        var kids = string.Concat(Enumerable.Range(6, widgets.Count).Select(i => i + " 0 R "));
        var pdf = FormPdf($"<< /FT /Ch /T (l) /DA (/Helv 0.01 Tf 0 g) /Opt [{options}] /V [{options}] /Kids [{kids}] >>", widgets);

        var filled = Bounded(() => PdfForm.Fill(pdf, new Dictionary<string, string>()));
        var file = PdfFile.Open(filled, null);
        var widget = file.Resolve(file.GetArray(file.Resolve(file.GetArray(file.GetDict(file.Catalog, "AcroForm"), "Fields")![0]) as PdfDict, "Kids")![0]) as PdfDict;
        var appearance = Encoding.Latin1.GetString(file.DecodeStream(file.GetStream(file.GetDict(widget, "AP"), "N")!));
        Assert.InRange(System.Text.RegularExpressions.Regex.Count(appearance, " Tj"), 1, 1_000);
    }

    [Fact]
    public void Rendering_a_form_with_very_many_fields_to_draw_stays_bounded()
    {
        // The renderer lays out every field the form asks it to draw, at some tens of microseconds each, so a small file
        // with the most fields the form reader takes would spend seconds on them before the first page.
        var widgets = Enumerable.Range(0, 60_000)
            .Select(i => $"<< /Type /Annot /Subtype /Widget /Parent 4 0 R /Rect [{i % 500} {i % 700} {i % 500 + 100} {i % 700 + 20}] >>").ToList();
        var kids = string.Concat(Enumerable.Range(6, widgets.Count).Select(i => i + " 0 R "));
        var pdf = FormPdf($"<< /FT /Tx /T (t) /Ff 4096 /DA (/Helv 0 Tf 0 g) /V (a value that wraps over lines) /Kids [{kids}] >>", widgets);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Single(Bounded(() => PdfToImage.Convert(pdf, new ImageOptions { Width = 100 })));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public void A_drawn_field_whose_fonts_refer_to_its_own_appearance_is_copied_once()
    {
        // Found by the fuzzer: pdf-text, pdf-render and the other PDF reading targets, timeout-d0d017cf. The fonts of
        // the field's stored appearance name object 8, which the file lacks. Drawing the field adds a font (7) and a
        // new appearance, which takes number 8, so its resources refer to it. Copying the drawn appearance followed
        // each of those references afresh, three at every level of the nested font dictionaries, which took minutes
        // and did not notice cancellation.
        var fonts = new StringBuilder("<< /Helv 5 0 R");
        for (int i = 0; i < 30; i++) fonts.Append(" /F1 8 0 R /F2 8 0 R /F3 8 0 R /F <<");
        fonts.Append(Repeat(" >>", 31));
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /NeedAppearances true >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Annots [4 0 R] >>",
            "<< /FT /Tx /Type /Annot /Subtype /Widget /T (t) /V (text) /DA (/Helv 12 Tf 0 g) /Rect [10 10 110 30] /P 3 0 R /AP << /N 6 0 R >> >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 100 20] /Resources << /Font " + fonts + " >> /Length 0 >>\nstream\n\nendstream",
        });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Contains("text", Bounded(() => PdfText.Extract(pdf)), StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"{watch.Elapsed}");
    }

    [Fact]
    public void Long_field_names_repeated_over_many_kids_stay_bounded()
    {
        // Each kid's fully qualified name repeats its parent's, so a two-megabyte name over a thousand kids made two
        // gigabytes of names when listing the fields or looking for signatures.
        var kids = Enumerable.Range(0, 1_000).Select(i => "<< /T (k" + i + ") /FT /Tx /Parent 4 0 R >>").ToList();
        var refs = string.Concat(Enumerable.Range(6, kids.Count).Select(i => i + " 0 R "));
        var pdf = FormPdf("<< /T (" + Repeat("n", 2 * 1024 * 1024) + ") /Kids [" + refs + "] >>", kids);

        Assert.InRange(Bounded(() => PdfForm.GetFields(pdf)).Count, 1, 10);
        Assert.Empty(Bounded(() => PdfSignatureVerifier.Verify(pdf)));
    }

    [Fact]
    public void Signature_fields_that_share_one_signature_are_verified_once()
    {
        // A thousand fields pointing at one signature dictionary each hashed the file and built a chain again.
        // Object 6 is the shared signature, and the fields follow it.
        var more = new List<string> { "<< /Type /Sig /ByteRange [0 10 20 5] /Contents <00> >>" };
        more.AddRange(Enumerable.Range(0, 1_000).Select(i => "<< /FT /Sig /T (s" + i + ") /V 6 0 R >>"));
        var refs = string.Concat(Enumerable.Range(7, 1_000).Select(i => i + " 0 R "));
        var pdf = FormPdf("<< /T (p) /Kids [" + refs + "] >>", more);

        Assert.Single(Bounded(() => PdfSignatureVerifier.Verify(pdf)));
    }

    [Fact]
    public void Long_names_in_a_pdf_are_not_kept_for_the_process()
    {
        var name = Repeat("n", 1_000);
        Assert.NotSame(PdfName.Get(name), PdfName.Get(name));
        Assert.Same(PdfName.Get("Type"), PdfName.Get("Type"));
    }

    [Fact]
    public void Compacting_keeps_a_stream_that_decodes_past_the_limit_as_it_is()
    {
        // 300 MB of zeros deflate to a few hundred kilobytes; the decoder stops at its 256 MB limit, and the cut data
        // must not replace the stream.
        var zeros = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(zeros, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            var block = new byte[1 << 20];
            for (int i = 0; i < 300; i++) z.Write(block);
        }
        var bomb = zeros.ToArray();
        var head = Encoding.Latin1.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"
            + "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /Contents 4 0 R >>\nendobj\n4 0 obj\n<< /Length " + bomb.Length
            + " /Filter /FlateDecode >>\nstream\n");
        var pdf = head.Concat(bomb).Concat(Encoding.Latin1.GetBytes("\nendstream\nendobj\ntrailer << /Root 1 0 R >>\n%%EOF")).ToArray();
        var compact = Bounded(() => PdfCompactor.Compact(pdf));
        var file = PdfFile.Open(compact, null);
        var page = (PdfDict)file.Resolve(file.GetArray(file.GetDict(file.Catalog, "Pages"), "Kids")![0])!;
        Assert.Equal(bomb, file.GetStream(page, "Contents")!.RawData);
    }

    [Fact]
    public void Compacting_leaves_out_an_information_dictionary_behind_a_reference_to_a_reference()
    {
        // Found by the fuzzer: target pdf-compact, exception-e70c3742. The trailer's /Info is object 4, which holds only a
        // reference to the dictionary in object 7, so it resolved to a dictionary but was not collected as one, and
        // writing the trailer threw KeyNotFoundException.
        var pdf = Encoding.Latin1.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n2 0 obj\n<< /Type /Pages /Kids [] /Count 0 >>\nendobj\n"
            + "4 0 obj\n7 0 R\nendobj\n7 0 obj\n<< /Title (T) >>\nendobj\ntrailer << /Root 1 0 R /Info 4 0 R >>\n%%EOF");
        var file = PdfFile.Open(Bounded(() => PdfCompactor.Compact(pdf)), null);
        Assert.NotNull(file.Catalog);
        var fuzzed = Convert.FromBase64String("CjEgMCBvYmo8PDQgMCBvYmogNyAwIFIgNyAwIG9iajw8dHJhaWxlcjw8L1Jvb3QgMSAwIFIvSW5mbyA0IDAgUg==");
        try { Bounded(() => PdfCompactor.Compact(fuzzed)); }
        catch (InvalidDataException) { }
    }

    [Fact]
    public void Compacting_gives_up_finding_image_sizes_in_forms_that_fan_out()
    {
        // Twelve levels of forms, each drawing the next ten times, would be drawn 10^12 times. The walk that finds how
        // large images are drawn stops at its limit, and then no image is downsampled on what it saw so far.
        const int Levels = 12;
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Resources << /XObject << /F 5 0 R >> >> /Contents 4 0 R >>",
            Stream("q 100 0 0 100 0 0 cm /F Do Q"),
        };
        for (int level = 0; level < Levels; level++)
        {
            int next = objects.Count + 2;
            string draw = level == Levels - 1 ? "/I Do" : Repeat("/F Do ", 10);
            string resources = level == Levels - 1 ? $"/XObject << /I {next} 0 R >>" : $"/XObject << /F {next} 0 R >>";
            objects.Add(Stream(draw, $"/Type /XObject /Subtype /Form /BBox [0 0 1 1] /Resources << {resources} >>"));
        }
        objects.Add(Stream(Repeat("A", 600 * 600), "/Type /XObject /Subtype /Image /Width 600 /Height 600 /ColorSpace /DeviceGray /BitsPerComponent 8"));
        var compact = Bounded(() => PdfCompactor.Compact(SimplePdf(objects), new PdfCompactOptions { MaxImageDpi = 10 }));
        var file = PdfFile.Open(compact, null);
        var image = Enumerable.Range(1, file.MaxObjectNumber).Select(file.GetObject).OfType<PdfStream>().Single(s => file.GetName(s, "Subtype") == "Image");
        Assert.Equal(600, file.GetInt(image, "Width", 0));

        static string Stream(string data, string entries = "") => $"<< {entries} /Length {data.Length} >>\nstream\n{data}\nendstream";
    }

    [Fact]
    public void Removing_many_active_annotations_stays_linear()
    {
        // A million annotations alternating between a media annotation, which is removed, and a link, which stays.
        var annots = new StringBuilder("[");
        for (int i = 0; i < 1_000_000; i++) annots.Append(i % 2 == 0 ? "5 0 R " : "6 0 R ");
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots 4 0 R >>",
            annots.Append(']').ToString(),
            "<< /Type /Annot /Subtype /Screen /Rect [0 0 1 1] >>",
            "<< /Type /Annot /Subtype /Link /Rect [0 0 1 1] >>",
        });
        var clean = Bounded(() => PdfSanitizer.RemoveActiveContent(pdf));
        var file = PdfFile.Open(clean, null);
        var page = (PdfDict)file.Resolve(file.GetArray(file.GetDict(file.Catalog, "Pages"), "Kids")![0])!;
        Assert.Equal(500_000, file.GetArray(page, "Annots")!.Count);
        Assert.False(PdfSanitizer.HasActiveContent(clean));
    }

    [Fact]
    public void A_long_run_of_marks_no_font_has_lays_out_in_bounded_time()
    {
        // One Khmer letter followed by 200,000 signs is a single cluster. No bundled font has Khmer, so finding a font for
        // the whole cluster fails, and every character of it then looked for its cluster to the end of the run again.
        var marks = new StringBuilder("<p>\u1780");
        var signs = new[] { '\u17D2', '\u17B6', '\u17C1', '\u17CB', '\u17C9' };
        for (int i = 0; i < 200_000; i++) marks.Append(signs[i * 7 % signs.Length]);
        marks.Append("</p>");
        var pdf = Bounded(marks.ToString());
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public void Redacting_a_word_a_page_repeats_many_times_stays_bounded()
    {
        // 200,000 copies of one word at scattered places: every match is an area, and each glyph was compared with
        // every area.
        var random = new Random(1);
        var content = new StringBuilder("BT /F1 1 Tf ");
        for (int i = 0; i < 200_000; i++)
            content.Append(CultureInfo.InvariantCulture, $"1 0 0 1 {random.NextDouble() * 612:F2} {random.NextDouble() * 792:F2} Tm (ab) Tj ");
        content.Append("ET");
        var pdf = SimplePdf(new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        });
        var redacted = Bounded(() => PdfRedactor.RedactText(pdf, "ab"));
        Assert.Empty(PdfRedactor.FindText(redacted, "ab"));
    }

    // ------------------------------------------------------------------ helpers

    private static byte[] SimplePdf(List<string> objects)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(sb.Length);
            sb.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        int xref = sb.Length;
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append(o.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer << /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static byte[] Png(int width, int height, byte colorType, byte[] raw)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        Chunk(ms, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Fastest, leaveOpen: true)) zs.Write(raw);
            Chunk(ms, "IDAT", z.ToArray());
        }
        Chunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            s.Write(len);
            s.Write(Encoding.ASCII.GetBytes(type));
            s.Write(data);
            s.Write(new byte[4]); // CRC: not checked by the decoder
        }
    }

    /// <summary>Runs <paramref name="work"/> on one thread and returns its result with the bytes that thread allocated.</summary>
    [Fact]
    public void Made_up_predefined_cmap_names_are_not_kept()
    {
        // Fonts name their predefined CMap by /Encoding, and every name was kept for the life of the process: documents
        // of tens of thousands of made-up names each kept megabytes that were never freed.
        int before = Rendering.Fonts.PredefinedCMaps.KeptCount;
        for (int i = 0; i < 10_000; i++)
            Assert.Null(Rendering.Fonts.PredefinedCMaps.Get($"UniJISMadeUp{i}-H"));
        // Other tests running at the same time may add the few real CMaps they use.
        Assert.True(Rendering.Fonts.PredefinedCMaps.KeptCount - before < 100);
        Assert.NotNull(Rendering.Fonts.PredefinedCMaps.Get("UniJIS-UTF16-H"));
    }

    [Fact]
    public void Icc_profiles_that_claim_huge_tables_or_point_outside_themselves_are_not_used()
    {
        static byte[] B(params int[] values) => values.Select(v => (byte)v).ToArray();
        byte[] u32Max = B(0xFF, 0xFF, 0xFF, 0xFF);
        var profiles = new[]
        {
            // A lut16 table of four inputs with 255 grid points a side: 12 billion values in a few bytes.
            IccProfileTests.Profile("CMYK", "Lab ", 0x02100000, ("A2B0", Encoding.ASCII.GetBytes("mft2").Concat(new byte[4]).Concat(B(4, 3, 255, 0)).Concat(new byte[40]).Concat(B(0, 2, 0, 2)).ToArray())),
            // A lutAtoB table whose curves and table lie past the end of the profile.
            IccProfileTests.Profile("CMYK", "Lab ", 0x04300000, ("A2B0", Encoding.ASCII.GetBytes("mAB ").Concat(new byte[4]).Concat(B(4, 3, 0, 0)).Concat(u32Max).Concat(new byte[8]).Concat(u32Max).Concat(u32Max).ToArray())),
            // A gray curve of four billion entries.
            IccProfileTests.Profile("GRAY", "XYZ ", 0x02100000, ("kTRC", Encoding.ASCII.GetBytes("curv").Concat(new byte[4]).Concat(u32Max).ToArray())),
        };
        foreach (var profile in profiles)
        {
            int components = profile[16] == (byte)'C' ? 4 : 1; // the header's colour space, CMYK or GRAY
            var (space, allocated) = Allocating(() => Rendering.Content.IccSpace.Create(profile, components));
            Assert.Null(space);
            Assert.True(allocated < 1 << 20, $"allocated {allocated} bytes");
        }
        // A tag table that claims more tags than the profile has room for.
        var header = IccProfileTests.Profile("GRAY", "XYZ ", 0x02100000);
        u32Max.CopyTo(header, 128);
        Assert.Null(Rendering.Content.IccSpace.Create(header, 1));
    }

    [Fact]
    public void Inline_images_taking_turns_among_many_icc_profiles_render_in_bounded_time()
    {
        // Each profile is sampled on a grid, which takes some milliseconds, and the profiles shared between documents
        // are few: 20,000 inline images that took turns among 20 profiles sampled one for every image, so a 23 KB file
        // kept the page busy for minutes. A document's profiles are now read once each, and only the first 16 apply.
        static byte[] Profile(int seed)
        {
            // A lut8 ('mft1') of four inputs with a grid of two points a side, its table different for each seed.
            var lut = new List<byte>(Encoding.ASCII.GetBytes("mft1"));
            lut.AddRange(new byte[4]);
            lut.AddRange(new byte[] { 4, 3, 2, 0 });
            foreach (int v in new[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }) lut.AddRange(new byte[] { 0, (byte)v, 0, 0 });
            for (int i = 0; i < 4; i++) lut.AddRange(Enumerable.Range(0, 256).Select(b => (byte)b));
            lut.AddRange(Enumerable.Range(0, 48).Select(i => (byte)((i * 37 + seed * 53) % 256)));
            for (int i = 0; i < 3; i++) lut.AddRange(Enumerable.Range(0, 256).Select(b => (byte)b));
            return IccProfileTests.Profile("CMYK", "Lab ", 0x02100000, ("A2B0", lut.ToArray()));
        }
        var pdf = new FixturePdf();
        string spaces = string.Concat(Enumerable.Range(0, 20).Select(k => $"/C{k} [/ICCBased {pdf.AddStream("/N 4", Profile(k))} 0 R] "));
        var content = new StringBuilder();
        for (int i = 0; i < 20_000; i++) content.Append("BI /W 1 /H 1 /CS /C").Append(i % 20).Append(" /BPC 8 ID \u0010\u0020\u0030\u0040 EI\n");
        var bytes = pdf.Build(10, 10, content.ToString(), $"/ColorSpace << {spaces}>>");
        Assert.NotNull(Bounded(() => FixturePdf.Render(bytes)));
    }

    private static (T Result, long Allocated) Allocating<T>(Func<T> work) => Bounded(() =>
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var result = work();
        return (result, GC.GetAllocatedBytesForCurrentThread() - before);
    });

    /// <summary>A little-endian TIFF of one image directory whose tags all hold one LONG, followed by <paramref name="data"/>.</summary>
    private static byte[] Tiff((int Tag, uint Value)[] tags, byte[] data, int dataOffsetTag)
    {
        int dataAt = 8 + 2 + tags.Length * 12 + 4;
        var d = new byte[dataAt + data.Length];
        "II*\0"u8.CopyTo(d);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(8), (ushort)tags.Length);
        int at = 10;
        foreach (var (tag, value) in tags.OrderBy(t => t.Tag))
        {
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at), (ushort)tag);
            BinaryPrimitives.WriteUInt16LittleEndian(d.AsSpan(at + 2), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at + 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(at + 8), tag == dataOffsetTag ? (uint)dataAt : value);
            at += 12;
        }
        data.CopyTo(d, dataAt);
        return d;
    }

    [Theory]
    [InlineData(32773)] // PackBits
    [InlineData(8)] // Deflate
    [InlineData(1)] // uncompressed
    public void Tiff_tile_far_larger_than_the_image_is_not_allocated(int compression)
    {
        // A 1 x 1 image of eight 16-bit samples in one 10000 x 10000 tile: 1.6 GB for the tile from a few bytes.
        var tiff = Tiff(new[]
        {
            (256, 1u), (257, 1u), (258, 16u), (259, (uint)compression), (262, 1u), (277, 8u),
            (322, 10000u), (323, 10000u), (324, 0u), (325, 16u),
        }, new byte[16], 324);
        var (_, allocated) = Allocating(() => TiffDecoder.Decode(tiff, 100_000_000));
        Assert.True(allocated < 64 << 20, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Tiff_strips_sharing_one_lzw_blob_decode_only_their_own_size()
    {
        // 1000 strips of one row each all point at the same LZW data, which decodes to about 256 KB of zeros: each strip
        // needs 16 bytes, so decoding the whole blob for each would be over ten thousand times the image.
        var lzw = new List<byte>();
        int bits = 0, count = 0;
        void Code(int c) { bits = bits << 9 | c; count += 9; while (count >= 8) { lzw.Add((byte)(bits >> (count - 8))); count -= 8; } }
        for (int cycle = 0; cycle < 8; cycle++)
        {
            Code(256);
            Code(0);
            for (int c = 258; c < 510; c++) Code(c); // each code is the previous one plus another zero, still 9 bits wide
        }
        Code(257);
        if (count > 0) lzw.Add((byte)(bits << (8 - count)));
        var data = lzw.ToArray();

        const int rows = 1000;
        var tiff = Tiff(new[]
        {
            (256, 16u), (257, (uint)rows), (258, 8u), (259, 5u), (262, 1u), (277, 1u), (278, 1u), (273, 0u), (279, 0u),
        }, data, 273);
        // Point every strip at the one blob through offset and byte-count arrays appended after it.
        int blobAt = tiff.Length - data.Length, offsetsAt = tiff.Length, countsAt = offsetsAt + rows * 4;
        Array.Resize(ref tiff, tiff.Length + rows * 8);
        for (int i = 0; i < rows; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(offsetsAt + i * 4), (uint)blobAt);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(countsAt + i * 4), (uint)data.Length);
        }
        // The directory holds the tags in order: 273 is the sixth entry and 279 the ninth.
        foreach (var (index, at) in new[] { (5, offsetsAt), (8, countsAt) })
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(10 + index * 12 + 4), rows);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(10 + index * 12 + 8), (uint)at);
        }

        // Refusing the file and decoding each strip only as far as its own 16 bytes are both fine.
        var (_, allocated) = Allocating(() => TiffDecoder.Decode(tiff, 100_000_000));
        Assert.True(allocated < 200 << 20, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Animated_webp_with_a_huge_canvas_and_a_tiny_frame_is_not_allocated()
    {
        // The lossless frame of a small fixture as the first frame of an animation on a 10000 x 10000 canvas.
        var source = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "images", "lossless-palette.webp"));
        int vp8l = Encoding.ASCII.GetString(source).IndexOf("VP8L", StringComparison.Ordinal);
        var frame = source.AsSpan(vp8l, 8 + BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(vp8l + 4))).ToArray();
        if (frame.Length % 2 == 1) Array.Resize(ref frame, frame.Length + 1);

        var webp = new MemoryStream();
        void Chunk(string fourCc, byte[] body)
        {
            webp.Write(Encoding.ASCII.GetBytes(fourCc));
            webp.Write(BitConverter.GetBytes(body.Length));
            webp.Write(body);
        }
        webp.Write("RIFF\0\0\0\0WEBP"u8);
        var vp8x = new byte[10];
        vp8x[0] = 0x02; // animation
        vp8x[4] = (9999 & 0xFF); vp8x[5] = 9999 >> 8; vp8x[7] = (9999 & 0xFF); vp8x[8] = 9999 >> 8;
        Chunk("VP8X", vp8x);
        Chunk("ANIM", new byte[6]);
        Chunk("ANMF", new byte[16].Concat(frame).ToArray()); // offset 0, frame size and timing left at zero
        var bytes = webp.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);

        var (_, allocated) = Allocating(() => WebPDecoder.Decode(bytes, 100_000_000));
        Assert.True(allocated < 64 << 20, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Device_files_and_pipes_are_not_read_as_images_or_stylesheets()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("pdfpecker-fifo");
        try
        {
            // A pipe nobody writes to blocks whoever opens it; /dev/zero never ends.
            var fifo = Path.Combine(dir.FullName, "pipe.css");
            using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", fifo)) mkfifo.WaitForExit();
            Assert.True(File.Exists(fifo));
            var html = $"<link rel=stylesheet href='{fifo}'><link rel=stylesheet href='/dev/zero'>"
                + $"<img src='/dev/zero'><img src='file:///dev/zero'><img src='pipe.css'><p>text</p>";
            var options = new PdfOptions { BaseDirectory = dir.FullName, AllowFileAccess = true };
            var (pdf, allocated) = Allocating(() => HtmlToPdf.Convert(html, options));
            AssertStructurallyValid(pdf);
            Assert.True(allocated < 256 << 20, $"Allocated {allocated:N0} bytes");
            // Without AllowFileAccess the pipe inside the base directory is still in reach.
            AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert("<img src='pipe.css'><link rel=stylesheet href='pipe.css'>",
                new PdfOptions { BaseDirectory = dir.FullName })));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static Element Styled(string html)
    {
        var doc = HtmlParser.Parse(html);
        var sheet = new Stylesheet();
        foreach (var style in Descendants(doc).Where(e => e.Name == "style")) CssParser.ParseStylesheet(style.InnerText(), sheet);
        new StyleResolver(sheet).ResolveTree(doc, new ComputedStyle { Display = Display.Block });
        return doc;
    }

    private static Element ById(Element root, string id) => Descendants(root).First(e => e.Id == id);

    private static IEnumerable<Element> Descendants(Element e)
    {
        foreach (var c in e.Children.OfType<Element>())
        {
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    [Fact]
    public void Inflating_a_large_stream_allocates_little_more_than_its_output()
    {
        // A growing buffer doubled past the output and was then copied: five times the output in allocations, and three
        // times at the peak. Pooled segments copied once into the result stay near twice the output.
        const int size = 64 << 20;
        var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(new byte[size]);
        var data = packed.ToArray();
        var (result, allocated) = Allocating(() => Filters.Inflate(data));
        Assert.Equal(size, result.Length);
        Assert.InRange(allocated, size, 3L * size);
    }

    [Fact]
    public void Many_certificate_store_entries_pointing_at_one_compression_bomb_are_decoded_once_within_a_budget()
    {
        // Two hundred megabytes of zeros compress to a few hundred kilobytes; a thousand references to it would decode
        // two hundred gigabytes if every entry were decoded on its own.
        var bomb = new MemoryStream();
        using (var z = new ZLibStream(bomb, CompressionLevel.SmallestSize, leaveOpen: true))
            for (int i = 0; i < 200; i++) z.Write(new byte[1 << 20]);
        static byte[] L(string t) => Encoding.Latin1.GetBytes(t);
        var refs = new StringBuilder();
        for (int i = 0; i < 1000; i++) refs.Append("4 0 R ");
        var objects = new List<byte[]>
        {
            L("1 0 obj\n<< /Type /Catalog /Pages 2 0 R /DSS 5 0 R >>\nendobj\n"),
            L("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"),
            L("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>\nendobj\n"),
            L("4 0 obj\n<< /Length " + bomb.Length + " /Filter /FlateDecode >>\nstream\n").Concat(bomb.ToArray()).Concat(L("\nendstream\nendobj\n")).ToArray(),
            L("5 0 obj\n<< /Certs [" + refs + "] >>\nendobj\n"),
        };
        var ms = new MemoryStream();
        ms.Write(L("%PDF-1.7\n"));
        var offsets = new List<long>();
        foreach (var o in objects) { offsets.Add(ms.Position); ms.Write(o); }
        long xref = ms.Position;
        var sb = new StringBuilder("xref\n0 " + (offsets.Count + 1) + "\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append(o.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size " + (offsets.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
        ms.Write(L(sb.ToString()));
        var pdf = ms.ToArray();

        Assert.Empty(Bounded(() => PdfSignatureVerifier.Verify(pdf)));
    }

    [Fact]
    public void Many_object_stream_bombs_stay_within_a_total_budget()
    {
        // Each page's resources sit in an object stream of their own that decodes to 64 MB of padding. Decoded object
        // streams stay cached, so before the total budget a 4 MB file of such streams held 9 GB once every page was read.
        const int pages = 8;
        var pdf = ObjectStreamBombs(pages, 64 << 20);

        var file = PdfFile.Open(pdf, null);
        var kids = file.GetArray(file.GetDict(file.Catalog, "Pages"), "Kids")!;
        int readable = 0;
        for (int i = 0; i < pages; i++)
            if (file.GetDict((PdfDict)file.Resolve(kids[i])!, "Resources") != null) readable++;
        Assert.InRange(file.ObjectStreamBytes, 1, 256L << 20);
        Assert.InRange(readable, 1, pages - 1); // the first streams within the budget still read

        Assert.NotNull(Bounded(() => PdfText.Extract(pdf)));
        Assert.NotNull(Bounded(() => PdfSignatureVerifier.Verify(pdf)));
    }

    /// <summary>
    /// A PDF of <paramref name="pages"/> pages whose resources and text fields sit in one object stream per page, each
    /// padded with spaces to <paramref name="streamSize"/> bytes. The streams share one compressed payload pattern.
    /// </summary>
    private static byte[] ObjectStreamBombs(int pages, int streamSize)
    {
        static byte[] L(string t) => Encoding.Latin1.GetBytes(t);
        var ms = new MemoryStream();
        var offsets = new SortedDictionary<int, long>();
        void Add(int num, byte[] body)
        {
            offsets[num] = ms.Position;
            ms.Write(L(num + " 0 obj\n"));
            ms.Write(body);
            ms.Write(L("\nendobj\n"));
        }
        ms.Write(L("%PDF-1.7\n"));
        var kids = string.Join(" ", Enumerable.Range(0, pages).Select(i => (10 + i) + " 0 R"));
        var fields = string.Join(" ", Enumerable.Range(0, pages).Select(i => (3000 + i) + " 0 R"));
        Add(1, L("<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [" + fields + "] >> >>"));
        Add(2, L("<< /Type /Pages /Count " + pages + " /Kids [" + kids + "] >>"));
        var content = "BT /F1 12 Tf 72 720 Td (Hello) Tj ET";
        Add(5, L("<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream"));
        Add(6, L("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"));
        for (int i = 0; i < pages; i++)
        {
            Add(10 + i, L($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources {2000 + i} 0 R /Contents 5 0 R >>"));
            var resources = "<< /Font << /F1 6 0 R >> >>";
            var field = $"<< /FT /Tx /T (f{i}) /V (x) >>";
            var data = new byte[streamSize];
            Array.Fill(data, (byte)' ');
            L($"{2000 + i} 0 {3000 + i} {resources.Length + 1}".PadRight(64) + resources + " " + field).CopyTo(data, 0);
            var packed = new MemoryStream();
            using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true)) z.Write(data);
            Add(1000 + i, L($"<< /Type /ObjStm /N 2 /First 64 /Filter /FlateDecode /Length {packed.Length} >>\nstream\n")
                .Concat(packed.ToArray()).Concat(L("\nendstream")).ToArray());
        }

        // A cross-reference stream, which is what can point into object streams.
        int xrefNum = 3000 + pages;
        var rows = new MemoryStream();
        void Row(int type, long a, int b)
        {
            rows.WriteByte((byte)type);
            Span<byte> buf = stackalloc byte[6];
            BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)a);
            BinaryPrimitives.WriteUInt16BigEndian(buf[4..], (ushort)b);
            rows.Write(buf);
        }
        offsets[xrefNum] = ms.Position;
        for (int num = 0; num <= xrefNum; num++)
        {
            if (offsets.TryGetValue(num, out long at)) Row(1, at, 0);
            else if (num is >= 2000 and < 3000 + 1000 && num % 1000 < pages) Row(2, 1000 + num % 1000, num / 1000 - 2);
            else Row(0, 0, num == 0 ? 65535 : 0);
        }
        long xref = ms.Position;
        ms.Write(L($"{xrefNum} 0 obj\n<< /Type /XRef /Size {xrefNum + 1} /W [1 4 2] /Root 1 0 R /Length {rows.Length} >>\nstream\n"));
        ms.Write(rows.ToArray());
        ms.Write(L($"\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n"));
        return ms.ToArray();
    }

    /// <summary>A PDF whose embedded-files list has many entries, all pointing at one stream of 200 MB of zeros.</summary>
    private static byte[] SharedAttachmentBomb(int entries, string extension)
    {
        var bomb = new MemoryStream();
        using (var z = new ZLibStream(bomb, CompressionLevel.SmallestSize, leaveOpen: true))
            for (int i = 0; i < 200; i++) z.Write(new byte[1 << 20]);
        static byte[] L(string t) => Encoding.Latin1.GetBytes(t);
        var names = new StringBuilder();
        for (int i = 0; i < entries; i++) names.Append($"(f{i:D5}{extension}) {6 + i} 0 R ");
        var objects = new List<byte[]>
        {
            L("1 0 obj\n<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles 5 0 R >> >>\nendobj\n"),
            L("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"),
            L("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>\nendobj\n"),
            L("4 0 obj\n<< /Type /EmbeddedFile /Length " + bomb.Length + " /Filter /FlateDecode >>\nstream\n").Concat(bomb.ToArray()).Concat(L("\nendstream\nendobj\n")).ToArray(),
            L("5 0 obj\n<< /Names [" + names + "] >>\nendobj\n"),
        };
        // Each entry has a file specification of its own, so de-duplicating specifications does not help.
        for (int i = 0; i < entries; i++)
            objects.Add(L($"{6 + i} 0 obj\n<< /Type /Filespec /F (f{i:D5}{extension}) /EF << /F 4 0 R >> >>\nendobj\n"));
        var ms = new MemoryStream();
        ms.Write(L("%PDF-1.7\n"));
        var offsets = new List<long>();
        foreach (var o in objects) { offsets.Add(ms.Position); ms.Write(o); }
        long xref = ms.Position;
        var sb = new StringBuilder("xref\n0 " + (offsets.Count + 1) + "\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append(o.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size " + (offsets.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
        ms.Write(L(sb.ToString()));
        return ms.ToArray();
    }

    [Fact]
    public void Many_attachments_sharing_one_compression_bomb_share_one_decode_budget()
    {
        // Each entry would decode the 200 MB stream again: 80 GB in all.
        var pdf = SharedAttachmentBomb(400, ".bin");
        var task = Task.Run(() => PdfAttachments.List(pdf));
        Assert.True(((IAsyncResult)task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(20)), "Did not finish in time");
        Assert.IsType<InvalidDataException>(task.Exception?.InnerException);
    }

    [Fact]
    public void Decoding_outside_a_render_scope_stays_within_the_file_budget()
    {
        // Code that opened no render scope used to be limited only per stream: a stream of 200 MB of zeros, a few
        // hundred kilobytes in the file, could be decoded again and again without bound. Now all such decoding of one
        // file shares a budget of its own.
        const int size = 200 << 20;
        var file = PdfFile.Open(SingleStreamBomb(size), null);
        var stream = (PdfStream)file.GetObject(4)!;
        int decoded = Bounded(() =>
        {
            int count = 0;
            var ex = Assert.Throws<InvalidDataException>(() =>
            {
                for (int i = 0; i < 100; i++)
                {
                    Assert.Equal(size, file.DecodeStream(stream).Length);
                    count++;
                }
            });
            Assert.Contains("document", ex.Message, StringComparison.Ordinal);
            return count;
        });
        Assert.Equal((int)(file.UnscopedBudget / size), decoded);
        Assert.InRange(file.UnscopedDecoded, file.UnscopedBudget, file.UnscopedBudget + (1 << 20));

        // A render scope keeps its own budget, which the file's spent one does not touch.
        using (PdfFile.BeginRender(CancellationToken.None)) Assert.Equal(size, file.DecodeStream(stream).Length);
        Assert.Throws<InvalidDataException>(() => file.DecodeStream(stream));
    }

    [Fact]
    public void Decoding_outside_a_render_scope_on_many_threads_shares_one_file_budget()
    {
        // Thread-local scopes do not reach worker threads, so work handed to them without a scope of its own falls back
        // to the file's budget, which every thread draws from.
        const int size = 64 << 20, threads = 4;
        var file = PdfFile.Open(SingleStreamBomb(size), null);
        var stream = (PdfStream)file.GetObject(4)!;
        int decoded = 0, stopped = 0;
        Bounded(() => Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
        {
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    file.DecodeStream(stream);
                    Interlocked.Increment(ref decoded);
                }
            }
            catch (InvalidDataException)
            {
                Interlocked.Increment(ref stopped);
            }
        }));
        Assert.Equal(threads, stopped);
        // Threads that start a decode at the same time may each pass the budget by up to one stream.
        Assert.InRange(decoded, 1, (int)(file.UnscopedBudget / size) + threads);
        Assert.InRange(file.UnscopedDecoded, file.UnscopedBudget, file.UnscopedBudget + threads * (size + (1L << 20)));
    }

    /// <summary>A PDF whose object 4 is a Flate stream of <paramref name="size"/> zero bytes that nothing refers to.</summary>
    private static byte[] SingleStreamBomb(int size)
    {
        var bomb = new MemoryStream();
        using (var z = new ZLibStream(bomb, CompressionLevel.SmallestSize, leaveOpen: true))
            for (int i = 0; i < size >> 20; i++) z.Write(new byte[1 << 20]);
        static byte[] L(string t) => Encoding.Latin1.GetBytes(t);
        var objects = new List<byte[]>
        {
            L("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n"),
            L("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n"),
            L("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] >>\nendobj\n"),
            L("4 0 obj\n<< /Length " + bomb.Length + " /Filter /FlateDecode >>\nstream\n").Concat(bomb.ToArray()).Concat(L("\nendstream\nendobj\n")).ToArray(),
        };
        var ms = new MemoryStream();
        ms.Write(L("%PDF-1.7\n"));
        var offsets = new List<long>();
        foreach (var o in objects) { offsets.Add(ms.Position); ms.Write(o); }
        long xref = ms.Position;
        var sb = new StringBuilder("xref\n0 " + (offsets.Count + 1) + "\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append(o.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size " + (offsets.Count + 1) + " /Root 1 0 R >>\nstartxref\n" + xref + "\n%%EOF\n");
        ms.Write(L(sb.ToString()));
        return ms.ToArray();
    }

    [Fact]
    public void Many_einvoice_candidates_sharing_one_compression_bomb_are_cheap()
    {
        var pdf = SharedAttachmentBomb(400, ".xml");
        Assert.Null(Bounded(() => PdfEInvoice.Read(pdf)));
    }

    [Fact]
    public void Xmp_properties_that_never_close_are_matched_in_linear_time()
    {
        var xmp = Repeat("<x:DocumentFileName>", 1) + Repeat("y:DocumentFileName>abc ", 100_000);
        Assert.Null(Bounded(() => PdfPecker.Pdf.EmbeddedFiles.XmpProperty(xmp, "DocumentFileName")));
        Assert.Equal("factur-x.xml", PdfPecker.Pdf.EmbeddedFiles.XmpProperty(
            "<rdf:Description fx:DocumentFileName=\"factur-x.xml\"/>", "DocumentFileName"));
        Assert.Equal("EN 16931", PdfPecker.Pdf.EmbeddedFiles.XmpProperty(
            "<fx:ConformanceLevel> EN 16931 </fx:ConformanceLevel>", "ConformanceLevel"));
    }

    [Fact]
    public void Deep_long_and_repetitive_xmp_metadata_is_read_in_bounded_time()
    {
        const string head = "<rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description xmlns:dc='http://purl.org/dc/elements/1.1/'>";
        var deep = head + "<dc:title>" + Repeat("<a>", 200_000) + Repeat("</a>", 200_000) + "</dc:title><dc:subject>s</dc:subject></rdf:Description></rdf:RDF>";
        Assert.Equal("s", Bounded(() => PdfPecker.Pdf.XmpReader.Properties(deep))["http://purl.org/dc/elements/1.1/subject"]);
        var items = head + "<dc:creator><rdf:Seq>" + Repeat("<rdf:li>x</rdf:li>", 200_000) + "</rdf:Seq></dc:creator></rdf:Description></rdf:RDF>";
        Assert.Equal(200_000 * 3 - 2, Bounded(() => PdfPecker.Pdf.XmpReader.Properties(items))["http://purl.org/dc/elements/1.1/creator"].Length);
        // Past the character limit the packet stops being read; what came before stays.
        var huge = head + "<dc:subject>s</dc:subject><dc:title>" + new string('x', 17 << 20) + "</dc:title></rdf:Description></rdf:RDF>";
        var read = Bounded(() => PdfPecker.Pdf.XmpReader.Properties(huge));
        Assert.Equal("s", read["http://purl.org/dc/elements/1.1/subject"]);
        Assert.False(read.ContainsKey("http://purl.org/dc/elements/1.1/title"));
    }

    [Fact]
    public void Xmp_metadata_that_decodes_to_more_than_its_budget_is_left_out()
    {
        var zeros = new MemoryStream();
        using (var z = new ZLibStream(zeros, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var chunk = new byte[1 << 20];
            for (int i = 0; i < 64; i++) z.Write(chunk);
        }
        var ms = new MemoryStream();
        void W(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        W("%PDF-1.7\n1 0 obj << /Type /Catalog /Pages 2 0 R /Metadata 4 0 R >> endobj\n2 0 obj << /Type /Pages /Kids [3 0 R] /Count 1 >> endobj\n"
            + "3 0 obj << /Type /Page /Parent 2 0 R /MediaBox [0 0 10 10] >> endobj\n5 0 obj << /Title (Bomb) >> endobj\n"
            + "4 0 obj << /Type /Metadata /Subtype /XML /Filter /FlateDecode /Length " + zeros.Length + " >> stream\n");
        zeros.WriteTo(ms);
        W("\nendstream endobj\ntrailer << /Root 1 0 R /Info 5 0 R >>\n%%EOF\n");
        var pdf = ms.ToArray();
        var properties = Bounded(() => PdfDocumentProperties.Read(pdf));
        Assert.Equal("Bomb", properties.Title);
        Assert.Null(properties.XmpMetadata);
    }

    [Fact]
    public void Narrow_column_width_on_a_huge_box_is_capped_at_a_hundred_columns()
    {
        var html = "<div style='width:1e9px;column-width:1px'>"
            + Repeat("<p style='break-before:column'>x</p>", 400) + "</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Failed_imports_count_towards_the_import_limit()
    {
        int calls = 0;
        var options = new PdfOptions { ResourceResolver = _ => { Interlocked.Increment(ref calls); return null; } };
        var css = string.Concat(Enumerable.Range(0, 1000).Select(i => $"@import url(https://example.invalid/{i}.css);"));
        AssertStructurallyValid(Bounded($"<style>{css}</style><p>x</p>", options));
        Assert.InRange(calls, 1, 128); // at most 64 per stylesheet read; the styles are read again once the page size is known
    }

    [Theory]
    [InlineData("line-height:Infinity")]
    [InlineData("line-height:1e38")]
    [InlineData("font-size:1e38px")]
    public void Infinite_or_huge_line_heights_do_not_make_border_corners_NaN(string css)
    {
        // Found by the fuzzer: target html, exception-b889eeb4. "Infinity" parsed as a line-height factor, and a huge
        // finite one overflowed, so an inline box's height became NaN and splitting its rounded border threw.
        var html = $"<style>p{{{css}}}.ring{{border:solid #c00;border-right-color:2;border-radius:4px}}</style><p><span class=ring>x</span>";
        try
        {
            AssertStructurallyValid(Bounded(html));
        }
        catch (PdfLimitException)
        {
            // A line taller than the page limit is a documented failure.
        }
    }

    [Fact]
    public void Merging_a_tagged_pdf_whose_catalog_changes_when_the_damaged_file_is_rebuilt_works()
    {
        // Found by the fuzzer: target pdf-merge, exception-13f9fba8. A wrong offset found while copying the pages made
        // the file rebuild its object table, which took a later copy of the catalog without a structure tree, and
        // writing the structure looked the catalog up again and got null.
        var text = Encoding.Latin1.GetString(HtmlToPdf.Convert("<h1>Title</h1><p>Text</p>", new PdfOptions { Accessibility = PdfAccessibility.Tagged }));
        int root = int.Parse(Regex.Match(text, @"/Root (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        string pages = Regex.Match(text, @"/Pages (\d+) 0 R").Groups[1].Value;
        int contents = int.Parse(Regex.Match(text, @"/Contents (\d+) 0 R").Groups[1].Value, CultureInfo.InvariantCulture);
        // The content stream's xref entry points at the header, and a second catalog with the same number follows the end.
        int xref = text.LastIndexOf("\nxref\n", StringComparison.Ordinal) + 6;
        int entry = text.IndexOf('\n', xref) + 1 + contents * 20;
        text = text[..entry] + "0000000001" + text[(entry + 10)..] + $"\n{root} 0 obj\n<< /Type /Catalog /Pages {pages} 0 R >>\nendobj\n";
        var merged = PdfMerger.Merge(new[] { Encoding.Latin1.GetBytes(text), HtmlToPdf.Convert("<p>Second</p>") });
        Assert.Equal(2, PdfRenderer.Open(merged).PageCount);
    }

    [Fact]
    public void Object_number_too_large_for_an_int_in_a_damaged_pdf_is_invalid_data()
    {
        // Found by the fuzzer: targets pdf-text, pdf-verify and pdf-merge, exception-0d3075ba. Rebuilding the object
        // table read a ten-digit object number with int.Parse.
        var pdf = Encoding.ASCII.GetBytes("9999999999 0obj ");
        Assert.Throws<InvalidDataException>(() => PdfText.Extract(pdf));
        Assert.Throws<InvalidDataException>(() => PdfMerger.Merge(new[] { pdf }));
        Assert.Throws<InvalidDataException>(() => PdfForm.GetFields(pdf));
        Assert.Throws<InvalidDataException>(() => PdfSignatureVerifier.Verify(pdf));
    }

    [Fact]
    public void Nested_svg_filters_do_not_double_their_resolution_at_each_level()
    {
        // Found by the fuzzer: targets svg and html, timeout-1ab0d4a5, four filtered groups inside each other. Each
        // level rendered its content at twice the pixels per point of the level around it, so the innermost of four
        // ran at 64 times the pixels of the outermost, up to the four-million-pixel cap.
        var chain = Repeat("<g filter='url(#f)'>", 4) + "<rect x='10' y='10' width='200' height='150' fill='red'/>" + Repeat("</g>", 4);
        var svg = "<svg width='800' height='600' viewBox='0 0 800 600'><defs><filter id='f'><feGaussianBlur stdDeviation='2'/></filter></defs>"
            + Repeat(chain, 16) + "</svg>";
        AssertStructurallyValid(Bounded("<p>before</p>" + svg + "<p>after</p>"));
    }

    [Fact]
    public void Svg_filter_content_counts_the_pixels_each_shape_fills()
    {
        // Found by the fuzzer: target svg, timeout-78eeadf2. A filtered group scaled to the four-million-pixel cap held
        // 1,451 star polygons filled with a gradient, each covering most of the region. The budget counted the region's
        // pixels once for rendering the content, though every shape is filled over its own bounds.
        string Group(int stars) => "<svg width='800' height='480' viewBox='0 0 200 120'><defs><radialGradient id='r'><stop offset='0' stop-color='#fff'/>"
            + "<stop offset='1' stop-color='#000'/></radialGradient><filter id='f'><feGaussianBlur stdDeviation='2'/></filter></defs>"
            + "<g transform='scale(4)'><g filter='url(#f)'>"
            + Repeat("<polygon points='100,10 40,198 190,78 10,78 160,198' fill-rule='evenodd' fill='url(#r)'/>", stars) + "</g></g></svg>";
        var options = new PdfOptions { Compress = false };
        var pdf = Bounded(() => Bounded(Group(4000), options));
        AssertStructurallyValid(pdf);
        // Beyond the budget the group is drawn without the filter; a few shapes keep it.
        Assert.DoesNotContain("/Subtype /Image", Latin1(pdf));
        Assert.Contains("/Subtype /Image", Latin1(Bounded(Group(3), options)));
    }

    [Fact]
    public void Nested_boxes_kept_whole_in_columns_are_not_tried_again_at_every_level()
    {
        // Found by the fuzzer: target html, timeout-14fbab57, 1.4 KB. A box with break-inside: avoid that crosses a
        // column is tried at the top of the next one and, if it does not fit there either, laid out again where it
        // was, and so is every such box inside it. Each level of nesting doubled the work: 18 levels took 8 s and 30
        // did not finish.
        var html = "<style>@page{size:148mm 190mm;margin:12mm}.c2{column-count:2}"
            + ".card{break-inside:avoid;border:0.5pt solid #888;padding:4pt;margin-bottom:4pt}</style>"
            + "<h1>Columns</h1><div class=\"c2\"><p>Lorem ipsum dolor sit amet, consectetur adipiscing elit.</p>"
            + Repeat("<div class=\"card\"><b>Card</b>Lorem ipsum", 30);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void A_box_taller_than_the_page_limit_on_pages_of_different_widths_is_rejected()
    {
        // Found by the nightly fuzz run: target css, timeout-d0d017cf. A line 99,999,999,999 times the font size made
        // its paragraph billions of pages tall, and on pages of different widths its background was painted page by
        // page, which ran for minutes without checking for cancellation. Only the line's top was checked against the
        // page limit.
        var html = "<!doctype html><html><head><style>@page :right { margin-left: 14mm } body { font: 10.5pt/99999999999 serif }"
            + "</style></head><body><div><h1>Heading</h1><p>Text <span>span</span> <a href=\"#c\">link</a></p><ul><li>One<li>Two</ul>"
            + "<table><thead><tr><th>A<th>B<tbody><tr><td>cell<td>cell</table><img alt=x><input type=text value=v></div><p>After</p></body></html>";
        Assert.Throws<PdfLimitException>(() => Bounded(html));
    }

    [Fact]
    public void Nested_flex_rows_across_pages_are_not_measured_again_at_every_level()
    {
        // Found by the fuzzer: target html, timeout-1abcdf31 and timeout-79c23971. A flex item that crosses a page is
        // laid out again there, and a stretched one again at its new height; each time, every flex item nested in it
        // was measured once more, so the work grew with the square of the depth: this took 22 s.
        var html = Repeat("<div style=\"display:flex\"><div>side</div><div style=\"display:flex\">", 120)
            + Repeat("<h3>Title</h3><p>" + Repeat("Lorem ipsum dolor sit amet, consectetur adipiscing elit. ", 20) + "</p>", 40);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_grids_across_pages_are_not_measured_again_at_every_level()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0, 40 KB. The same as for flex rows, with grids nested in
        // a grid area.
        var html = Repeat("<h3>Named grid areas</h3><div style=\"display:grid;grid-template-areas:'head head' 'side main' 'foot foot';"
            + "grid-template-columns:100px 1fr;gap:4px\"><div style=\"grid-area:main\">main</div><div style=\"grid-area:head\">head</div>"
            + "<div style=\"grid-area:foot\">foot", 127);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_boxes_kept_whole_in_balanced_columns_are_bounded()
    {
        // Found by the nightly fuzz run: target html, timeout-14fbab57, 3.2 KB. With three columns to balance, each
        // nested box kept whole was tried in the next column once for every box around it, at every height balancing
        // tried: 80 levels took 7 s and 130 more than 30 s. Boxes nested in more than eight such boxes now break where
        // they fall.
        var html = "<style>@page{size:148mm 190mm;margin:12mm}.c3{columns:3 30mm;column-gap:4mm}"
            + ".card{break-inside:avoid;border:0.5pt solid #888;border-radius:3pt;padding:4pt;margin-bottom:4pt}</style>"
            + "<h1>Columns</h1><div class=\"c3\"><p>Lorem ipsum dolor sit amet.</p>"
            + Repeat("<div class=\"card\"><b>Card</b>Lorem ipsum dolor sit amet, consectetur ", 130);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_boxes_in_columns_find_their_first_page_once()
    {
        // Found by the fuzzer: target html, timeout-14fbab57. Every box in a flow looked up the page of its first content
        // among all the ops below it, in case the next box had to stay with it, so 2,800 nested boxes in balanced
        // columns took 4.5 s. The page is now only looked up when a box does start such a chain.
        var html = "<style>@page{size:148mm 190mm;margin:12mm}.c3{columns:3 30mm;column-gap:4mm}"
            + ".card{break-inside:avoid;border:0.5pt solid #888;border-radius:3pt;padding:4pt;margin-bottom:4pt}</style>"
            + "<h1>Columns</h1><div class=\"c3\"><p>Lorem ipsum dolor sit amet.</p>" + Repeat("<div class=\"card\">", 3000);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_grids_on_the_pages_reuse_their_measured_items()
    {
        // Found by the fuzzer: target html, timeout-1b5a0815. A grid area's width is the difference of two track
        // positions, which rounds differently when the grid is laid out again lower on the page, so the items measured
        // before were not found and every nested grid was measured again in full: 1,500 nested grids took 6 s.
        var html = "<style>.kpis{display:grid;grid-template-columns:repeat(4,1fr);gap:4mm;margin:4mm 0}</style>"
            + Repeat("<div class=\"kpis\"><span>Week 42</span><span>Draft</span>", 1500);
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Fact]
    public void Nested_flex_boxes_across_columns_are_laid_out_again_to_a_bounded_depth()
    {
        // Found by the nightly fuzz run: target html, timeout-1b5a0815. In columns the boxes measured inside a flex
        // item could not be reused, so each nested item laid out again where it crossed a column laid out everything
        // below it again, in every balancing pass: 150 levels took 3 s. Items nested deeper than eight keep their
        // measured layout.
        const string lorem = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Integer nec odio praesent libero sed cursus ante. ";
        var html = "<style>@page{size:148mm 190mm;margin:12mm}body{font-size:8pt}.c2{column-count:2;column-gap:6mm}</style>"
            + "<div class=\"c2\"><p>" + Repeat(lorem, 2) + Repeat("<div style=\"display:flex\">", 200) + Repeat(lorem, 4)
            + "</p><p>" + Repeat(lorem, 3);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_flex_items_across_columns_reuse_what_they_measured_in_the_same_pass()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A flex item laid out again where it crossed a column
        // measured everything inside it afresh, though it had been measured in the same balancing pass, so the eight
        // nested flex rows that are laid out again each laid out the wide row below them again, in every pass: 1,350
        // empty flex boxes beside a paragraph took 5 s, and 24,000 took about 30 s.
        var html = "<style>@page{size:A5}</style><div style='column-count:2'>" + Repeat("<div style='display:flex'>", 9)
                   + Repeat("<div style='display:flex'></div>", 24_000) + "</div><p>"
                   + Repeat("Lorem ipsum dolor sit amet, consectetur adipiscing elit. ", 30) + "</p>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Content_too_tall_for_the_later_columns_of_nested_columns_stops_moving_on()
    {
        // Found by the fuzzer: target html. The inner columns overflow into the short overflow columns of a
        // fixed-height box, which they took to be as tall as its first, so a heading taller than them moved on from
        // column to column until the flow position lost its precision. The next column then started where the last
        // one did, and the columns kept whole looped there without end, past cancellation too.
        var html = "<style>@page { size: 300px }</style><div style='column-count:3;column-fill:auto;height:300px'>"
                   + "<p style='break-before:column'>" + Repeat("Lorem ipsum ", 8) + "</p><div style='column-count:2'>"
                   + "<div style='display:flex'><div style='column-count:2'><h3>Dolor sit <pre>amet <p>consectetur</p></pre></h3>"
                   + "</div></div></div></div>";
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
    }

    [Fact]
    public void Columns_nested_in_table_cells_are_not_laid_out_again_in_every_balancing_pass()
    {
        // Found by the fuzzer: target html, timeout-c201378d of 2026-10-25. A stray end tag in a cell nests the next
        // heading and two-column box in it, 780 levels deep. Below the two levels that balance, the columns keep their
        // children whole, and those were laid out against the columns they were not in yet: their lines counted as
        // orphans there, which made balancing try taller columns, and every pass laid out all the levels below again.
        // 400 levels took 770 MB and 3 s.
        var html = "<style>@page{size:148mm 190mm;margin:12mm}body{font-size:8pt;line-height:1.3}"
            + "h2{font-size:10pt;margin:10pt 0 4pt;background:#eef2f7;padding:2pt 4pt}.c2{column-count:2;column-gap:6mm}"
            + "table{border-collapse:collapse;width:100%}td,th{border:0.5pt solid #aaa;padding:1pt 2pt}</style>"
            + Repeat("<h2>Tables and lists inside columns</h2><div class=\"c2\"><table><tr><th>Key</th><th>Value</th></tr>"
                + "<tr><td>K1</td><td>1</td></tr><tr><td>K2</td><td>4</p></div>", 400);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Theory]
    [InlineData("<div style='height:690px'></div>", "<div class=\"c\">", "text")]
    [InlineData("<div style='height:300px'></div>", "<div class=\"c\">", "text<br>text<br>text<br>text<br>text")]
    [InlineData("", "<div style='height:37px'></div><div class=\"c\">text<br>text", "")]
    [InlineData("<div style='height:470px'></div>", "<div style='border-bottom:1px solid'>", "text")]
    public void Nested_boxes_at_page_ends_are_moved_without_laying_out_each_level_again(string before, string level, string after)
    {
        // A box whose first content moves to the next page moves with it, and a bottom border that does not fit takes
        // the last lines along. Each move lays the box out again; deciding it only after the boxes inside were laid out
        // in full made every level lay out all the levels inside it again, which took exponential time.
        var html = "<style>@page{size:A5;margin:12mm}.c{border:1px solid #888;padding:0 2px}</style>" + before
            + Repeat(level, 3000) + after;
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Theory]
    [InlineData("<h3>Named grid areas</h3><div style=\"display:grid; grid-template-areas:'head head' 'side main'; grid-template-columns:100px 1fr\"><div style=\"grid-area:main\">main</div><div style=\"grid-area:head\">head", 30)]
    [InlineData("<h2>WebP and GIF</h2><div style=\"display:flex; flex-wrap:wrap; gap:10px\"><figurev>", 40)]
    public void Headings_nested_in_boxes_kept_with_headings_move_to_a_bounded_depth(string level, int depth)
    {
        // Found by the nightly fuzz run: target html, timeout-1b5a0815, timeout-14fbab57 and timeout-b4187992. Each
        // level is a heading kept with a box that holds the next level, and where its first text fell on a later page
        // the heading moved to the next page and everything in the box was laid out again, at every level, so the work
        // doubled with each one: 31 levels took 15 s. Headings nested deeper than eight such boxes stay where they are.
        var html = "<p style='height: 600pt'>Before</p>" + Repeat(level, depth) + "end";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Tables_beside_initial_letters_of_their_headings_move_to_a_bounded_depth()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Each level is a heading with an initial letter, kept with
        // a table that holds the next level and starts beside the letter. Tables beside floats did not count towards
        // the depth that chains move to, so where a heading ended a page every level was laid out in full and then
        // again on the next page, and the work doubled with each level: 30 levels did not finish in 30 s.
        var html = "<style>h2::first-letter{initial-letter:3}</style>"
            + Repeat("<div style='height:500pt'></div><h2>Heading</h2><table><tr><td>", 30);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Headings_nested_deeper_than_chains_move_are_laid_out_once()
    {
        // Found by the nightly fuzz run: target html, timeout-b4187992. Each level is a box holding an empty bordered box
        // and a heading kept with the next level. Deeper than chains move to the next page, each box was still laid out
        // until its first text was placed, then again in full, so the work doubled with each page: 147 levels took 4 s.
        var html = "<style>h2{margin:14px 0 6px}.b{height:90px;border:1px solid}</style><div style='margin-top:16px'>x"
            + Repeat("<div><div class=b></div><h2>WebP and GIF</h2>", 250);
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Fact]
    public void Nested_painted_boxes_across_a_page_keep_their_edges_in_bounded_time()
    {
        // Found by the nightly fuzz run: target html, timeout-d2edd0b0. Nested boxes with a background and padding end
        // their content at two places in turn, so room kept at the page end for their bottom edges, found not to move
        // that content, was tried again at every other level: once they crossed a page, 116 levels did not finish.
        var html = "<style>.op{background:#111;padding:8px;border-radius:6px;width:200px}</style><h2>border-radius</h2>"
            + Repeat("<div class=op style='opacity:1'>", 150);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_boxes_kept_whole_across_pages_move_to_the_next_page_to_a_bounded_depth()
    {
        // Found by the nightly fuzz run: target html, timeout-b4187992. Empty nested boxes kept whole and taller than
        // a page leave only their top edges at each page end; each moved to the next page, the boxes around it followed
        // one by one, and boxes inside moved again from the next page, four levels deep: 53 levels did not finish.
        var html = "<style>@page{size:A5;margin:18mm 14mm}.box{break-inside:avoid;border:0.75pt solid;background:#eef8f6;"
            + "padding:5pt;margin:6pt 0}</style>" + Repeat("<div class=box>", 120);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_figures_kept_whole_across_pages_are_laid_out_again_within_a_budget()
    {
        // Found by the nightly fuzz run: target html, timeout-c201378d. Each figure kept whole that crossed a page and fit
        // on the next moved there, and so did each figure around it, every one laying out all the figures inside again,
        // which top and bottom edges kept with their content repeated: 200 levels took 6 s, three stacks of 300 32 s.
        var html = "<style>@page{size:A6}figure{margin:0;border:0.5pt solid #ccc;padding:4pt;break-inside:avoid}</style>"
            + Repeat("<h1>SVG charts</h1><div>" + Repeat("<figure>", 300) + Repeat("</figure>", 300) + "</div>", 3);
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Fact]
    public void Nested_cards_kept_whole_in_a_wrapping_flex_row_are_laid_out_again_within_a_budget()
    {
        // Found by the nightly fuzz run: target html, timeout-d2edd0b0. The same nesting as above, inside a card of a
        // wrapping flex row: 200 levels took 10 s, 800 levels 27 s.
        var html = "<style>@page{size:140mm 180mm;margin:10mm}.wrap{display:flex;flex-wrap:wrap;gap:4pt}.card{flex:1 1 35mm;"
            + "border:0.5pt solid;border-radius:3pt;padding:4pt;background:#f7fbfc;break-inside:avoid}</style>"
            + "<h1>Flex and grid</h1><h2>Wrapping flex cards</h2><div class=wrap><div class=card><h3>Card 1</h3>"
            + "<p>Lorem ipsum dolor sit amet.</p></div>" + Repeat("<div class=card>", 800);
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Fact]
    public void Nested_translucent_boxes_before_text_on_a_later_page_are_probed_within_the_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Each painted box whose first text lands on a later page
        // stops its layout there and is laid out again, once the budget for such layouts was spent too: 132 levels took
        // 6 s, 200 levels more than a minute.
        var html = "<style>.op{background:#111;color:white;padding:8px;border-radius:6px;width:200px}</style>"
            + Repeat("<div class=op style='opacity:0.6'>", 200) + "the right edge.";
        AssertStructurallyValid(Bounded(html));
    }

    [Theory]
    [InlineData("grid-column: 99999999999 / -1")]
    [InlineData("grid-column: 5000 / span 3; grid-row: span 2")]
    public void Grid_items_placed_past_the_column_limit_are_placed(string placement)
    {
        // Found by the fuzzer: target html, timeout-d0d017cf. A grid keeps at most 1,000 columns, and an item placed
        // after them never found a free cell, so placement looped for good and cancellation could not stop it.
        var html = "<div style='display:grid; grid-template-columns: 2fr repeat(16777216, 1fr)'><div style='" + placement
            + "'>x</div><div>y</div></div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_flex_rows_find_their_measured_items_in_linear_time()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A flex row laid out on the pages looks up the items it
        // measured, and a miss scanned every box measured inside it, so 12,000 nested rows took 26 s.
        var html = "<!doctype html><html><head><style>\nbody { font-family: Helvetica, Arial, sans-serif; margin: 0; padding: 20px; }\n"
            + ".row { display: flex; gap: 12px; margin-bottom: 12px; }\n</style></head><body>\n"
            + Repeat("<div class=\"row\">", 12000) + "<di\"glow\">Soft glow</div>\n<h2>aspect-ratio</h2>\n<div class=\"ratio\">16 / 9</div>\n</body>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_flex_boxes_reuse_their_measurements_in_a_document_with_footnotes()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A box laid out again where it lands on the pages takes the
        // measurements of the flex items inside it, but not in a document with footnotes, so each of 250 nested flex
        // boxes measured everything inside it again: eight such nests allocated 1.1 GB. Only boxes that hold footnote
        // calls need laying out again, because their calls are placed then.
        var nest = Repeat("<div style='display:flex'>", 250) + Repeat("lorem ipsum ", 300) + Repeat("</div>", 250);
        var html = "<style>@page { size: 148mm 105mm } .fn { float: footnote }</style><p>Text<span class='fn'>A footnote.</span></p>"
                   + Repeat(nest, 8);
        var (pdf, allocated) = Allocating(() => Bounded(html));
        AssertStructurallyValid(pdf);
        Assert.InRange(allocated, 0, 200L << 20);
    }

    [Fact]
    public void Nested_boxes_kept_whole_around_a_long_table_stay_within_the_layout_budget()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Boxes kept whole around a table on a named page are laid
        // out again many times, and the work budget counted only block boxes, not the table's cells or the lines of
        // text, so it was spent long after the time was: 110 boxes around a 720-row table took 26 s.
        var rows = new StringBuilder();
        for (int i = 0; i < 720; i++) rows.Append("<tr><td>Measure ").Append(i).Append("</td><td>1.").Append(i).Append("</td><td>2.").Append(i).Append("</td></tr>");
        var html = "<style>@page { size: A5 } @page landscape { size: A5 landscape } .wide { page: landscape }"
            + " .box { break-inside: avoid; border: 1px solid #2a9d8f; background: #eef8f6; padding: 5pt; margin: 6pt 0 }</style>"
            + Repeat("<div class=box><h4>Kept together</h4><p>Lorem ipsum dolor sit amet</p>", 110)
            + "<div class=wide><h2>Key figures</h2><table>" + rows + "</table></div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_grids_far_from_the_page_origin_reuse_their_measured_items()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. A margin of 2,147,483,647 px puts the grids where a float
        // steps in 128 px, so their column positions, and the area widths taken from them, never matched the widths
        // the items were measured at, and every level measured all of its content again: 14,000 grids took more than 20 s.
        var html = "<style>body { margin: 0 2147483647px } .grid { display: grid; grid-template-columns: 1fr 1fr; gap: 3mm 6mm }</style><body>"
            + Repeat("<div class=grid>", 14000);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Headings_before_tables_nested_in_split_header_cells_are_laid_out_once()
    {
        // Found by the fuzzer: target html, timeout-c201378d. Each level is a heading kept with a table whose header row
        // holds the next level. The header cells were centred in their rows, which span pages, so each table's first
        // text ended on a later page than its heading after the table was laid out in full; the heading then moved to
        // the next page and the table was laid out again, at every level: 17 levels took 7 s.
        var html = Repeat("<h2>A table</h2><table><thead><tr><th>Language</th><th>Sample</th><th>", 22)
            + "<table><tr><td>end</td></tr></table>" + Repeat("<p>Lorem ipsum dolor sit amet.</p>", 80);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_tables_in_columns_move_to_the_next_column_to_a_bounded_depth()
    {
        // Found by the nightly fuzz run: target html, timeout-14fbab57. In columns each nested table that did not fit
        // moved whole to the next column and laid out every table inside it again, in every balancing pass, so the work
        // grew with the cube of the depth: 60 levels took 10 s. Tables nested deeper than eight break where they fall.
        var nest = Repeat("<table><tr><td>", 60) + "quis nostrud exercitation ullamco laboris nisi ut aliquip ex ea commodo"
            + Repeat("</td></tr></table>", 60);
        var html = "<style>.cols{columns:3;column-gap:14pt;font-size:9pt}</style>"
            + Repeat("<div class=\"cols\"><p>Column rules sit in the gaps between columns.</p>" + nest + "</div>", 6);
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Deeply_nested_flex_boxes_in_columns_are_measured_to_a_bounded_depth()
    {
        // Found by the fuzzer: target html, timeout-1b5a0815. Each flex box in columns measures its content by laying it
        // out, and every level measured the levels inside it afresh, so the work grew with the square of the depth:
        // flex boxes nested to the parser's depth limit, twice over, took 6.5 s.
        const string text = "Lorem ipsum dolor sit amet consectetur adipiscing elit sed do eiusmod tempor incididunt. ";
        var html = "<style>body{font-size:9pt}h4{break-after:avoid}</style><div style='columns:3'><p>" + Repeat(text, 12)
            + "<h4>Heading</h4><p>" + text + Repeat("<div style='display:flex'>", 500) + Repeat("</div>", 250)
            + Repeat("<div style='display:flex'>", 200) + "end</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_boxes_kept_whole_in_columns_are_tried_in_the_next_column_to_a_bounded_depth()
    {
        // Found by the fuzzer: target html, timeout-14fbab57. Each break-inside: avoid box in columns that did not fit
        // was laid out again in the next column, together with every box inside it, so the work doubled with each
        // level: 33 levels of boxes holding empty headings took 6 s.
        const string text = "Lorem ipsum dolor sit amet, consectetur adipiscing elit. Integer nec odio praesent libero. ";
        var html = "<style>@page{size:A5;margin:18mm 14mm 16mm}.cols{column-count:2;column-gap:8mm}"
            + ".box{break-inside:avoid;border:0.75pt solid;padding:5pt;margin:6pt 0}h4{margin:0 0 3pt}td{padding:2pt 3pt}</style>"
            + "<li><a href='#x'>Contents<div class=cols>" + Repeat("<p>" + text + text + "</p>", 5)
            + Repeat("<div class=box><h4></p>", 40) + Repeat("<table><tr><td>", 20) + "end</div>";
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Nested_flex_columns_across_pages_are_measured_once()
    {
        // Found by the fuzzer: target html, timeout-d2edd0b0. Each flex column that spread its items measured them and,
        // where they crossed a page, laid them out again with everything inside measured afresh, at every level, so the
        // work grew with the square of the depth: grids of flex columns nested to the parser's depth limit took 6 s.
        var html = "<style>body{font:8pt sans-serif}.nest{display:grid;grid-template-columns:repeat(auto-fill,minmax(28mm,1fr))}"
            + ".nest>div{display:flex;flex-direction:column;justify-content:space-between;min-height:14mm}</style><p>Lorem "
            + Repeat("<div class=nest><div>Cell<b>7</b></div> consectetur adipiscing elit. Integer nec odio praesent libero. ", 300);
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
    }

    [Fact]
    public void Anchors_in_nested_flex_boxes_are_noted_once_per_level()
    {
        // Found by the fuzzer: target html, memory-c058a39b. Content placed twice in a capture noted its anchors twice,
        // so a heading's anchor was noted 2^n times n boxes up: 25 levels of positioned flex boxes in a grid ran out of
        // memory.
        var html = "<style>.g{display:grid}.g div{padding:4pt}.l div{position:absolute;width:80pt;height:24pt}</style>"
            + "<div class=g><div class=l>" + Repeat("<div style='display:flex'>", 40) + "<h2>Heading";
        AssertStructurallyValid(Bounded(html));
    }

    [Theory]
    [InlineData("<style>td{border:solid</style><table ><tr><td rowspan=2><tfoot><tr")]
    [InlineData("<style>td{border:1px solid}</style><table><thead><tr><td rowspan=3>h</td></tr></thead><tr><td>a</td></tr><tr><td>b</td></tr></table>")]
    [InlineData("<style>td{border:1px solid}</style><table><tr><td rowspan=0>a</td></tr><tr><td>b</td></tr><tfoot><tr><td>f</td></tr></tfoot></table>")]
    public void Cells_spanning_rows_into_another_table_part_do_not_throw(string html)
    {
        // Found by the fuzzer: target html, exception-0ed0ecfb. A body cell's rowspan reached into the footer, whose
        // rows are laid out on their own to repeat on every page, so the cell was finished there without having been
        // laid out and painting its borders threw NullReferenceException.
        AssertStructurallyValid(Bounded(html));
    }

    [Fact]
    public void Rebuilding_the_object_table_late_without_finding_a_catalog_keeps_the_table_that_worked()
    {
        // Found by the fuzzer: targets pdf-merge and pdf-form, exception-d2faeb46. The catalog opens through the
        // cross-reference stream, but the page tree entry is wrong, so the table is rebuilt by scanning for object
        // headers. That scan finds none and used to throw the reader's internal exception from deep inside the call.
        var pdf = HiddenHeaderPdf("");
        Assert.Empty(PdfForm.GetFields(pdf));
        Assert.Throws<InvalidDataException>(() => PdfMerger.Merge(new[] { pdf }));
        Assert.Equal("", PdfText.Extract(pdf));
    }

    [Fact]
    public void A_registered_font_is_not_kept_alive_after_its_conversion()
    {
        // The fuzzer's font targets ran out of heap after a few thousand inputs, at whatever font method happened to
        // be running (memory-2506a272, memory-ff834f82, memory-de8e202b), and no single input reproduced it: every
        // font that shaped Arabic or Indic text stayed reachable from a static cache of shaping plans.
        var weak = ConvertWithOwnFont(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf")));
        for (int i = 0; i < 5 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive, "The font program is still reachable after the conversion and its font collection are gone.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference ConvertWithOwnFont(byte[] font)
    {
        var fonts = new FontCollection();
        fonts.Add(font, "Ar");
        AssertStructurallyValid(Bounded("<p style='font-family:Ar'>العربية</p>", new PdfOptions { Fonts = fonts }));
        var program = fonts.GetSnapshot().All[0].Program;
        Assert.NotNull(program);
        return new WeakReference(program);
    }

    [Fact]
    public void Form_whose_catalog_disappears_when_the_object_table_is_rebuilt_is_invalid_data()
    {
        // Found by the fuzzer: target pdf-form, exception-1abf4c6e. Here the scan finds a trailer, in a comment, that
        // names the catalog by a number the scan has no object for, so the catalog the form editor checked when it
        // opened the file now reads as null, and casting it to a dictionary threw InvalidCastException.
        var pdf = HiddenHeaderPdf("%trailer<</Root 1 0 R>>\n");
        Assert.Throws<InvalidDataException>(() => PdfForm.GetFields(pdf));
        Assert.Throws<InvalidDataException>(() => PdfForm.Flatten(pdf));
    }

    /// <summary>
    /// A PDF whose catalog and cross-reference stream follow a regular character, so that a scan for "n g obj" headers
    /// misses them while the cross-reference stream still finds them, and whose page tree entry points nowhere.
    /// <paramref name="extra"/> is inserted after the catalog.
    /// </summary>
    private static byte[] HiddenHeaderPdf(string extra)
    {
        var b = new List<byte>(Encoding.ASCII.GetBytes("%PDF-1.5\nx"));
        int catalog = b.Count;
        b.AddRange(Encoding.ASCII.GetBytes("1 0 obj<</Type/Catalog/Pages 2 0 R/AcroForm<</Fields[]>>>>endobj\n" + extra + "x"));
        int xref = b.Count;
        byte[] rows = [0, 0, 0, 255, 1, (byte)(catalog >> 8), (byte)catalog, 0, 1, 0, 5, 0, 1, (byte)(xref >> 8), (byte)xref, 0];
        b.AddRange(Encoding.ASCII.GetBytes($"3 0 obj<</Type/XRef/Size 4/W[1 2 1]/Root 1 0 R/Length {rows.Length}>>stream\n"));
        b.AddRange(rows);
        b.AddRange(Encoding.ASCII.GetBytes($"\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n"));
        return b.ToArray();
    }

    // Content with images skipped the generated-content budget: 2,000 url()s in one ::before rule on 2,000 elements made
    // four million image boxes, 7 GB and 37 s, past cancellation. It is charged to the budget like text now.
    [Fact]
    public void Images_in_content_repeated_on_many_elements_stay_bounded()
    {
        const string Gif = "url(data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7)";
        var html = "<style>i::before{content:" + string.Join(" ", Enumerable.Repeat(Gif, 2000)) + "}</style><p>" + Repeat("<i></i>", 2000) + "</p>";
        var before = GC.GetTotalAllocatedBytes();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        Assert.True(GC.GetTotalAllocatedBytes() - before < 4L << 30, "allocated more than 4 GB");
    }

    // A string in one rule is copied onto every element the rule matches: 240 KB of HTML made 200 million characters of
    // ::before text, which took 10 GB and minutes and ignored cancellation. Generated content now has a budget per
    // document, and the strings drawn once per element or line (markers, quotes, ellipses, hyphens) are cut short.
    [Theory]
    [InlineData("i::before{content:\"$\"}", "<p>", "<i></i>", "</p>")]
    [InlineData("p{quotes:\"$\" \"y\"}", "<p>", "<q>a</q>", "</p>")]
    [InlineData("li{list-style-type:\"$\"}", "<ul>", "<li>", "</ul>")]
    [InlineData("@counter-style z{system:cyclic;symbols:\"$\"}li{list-style:z}", "<ul>", "<li>", "</ul>")]
    [InlineData("@counter-style z{system:cyclic;symbols:a;prefix:\"$\"}li{list-style:z}", "<ul>", "<li>", "</ul>")]
    [InlineData("p{text-overflow:\"$\";overflow:hidden;white-space:nowrap;width:10px}", "", "<p>abcdefghijk</p>", "")]
    public void Long_strings_repeated_on_many_elements_stay_bounded(string css, string open, string item, string close)
    {
        var html = "<style>" + css.Replace("$", Repeat("ab ", 33_000)) + "</style>" + open + Repeat(item, 20_000) + close;
        var before = GC.GetTotalAllocatedBytes();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(html, new PdfOptions { MaxPages = 1000 }));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
        Assert.True(GC.GetTotalAllocatedBytes() - before < 4L << 30, "allocated more than 4 GB");
    }

    // Each counter a box resets was looked up in a list of the counters already scoped to its parent, so one rule
    // resetting 20,000 counters on 300 nested boxes took 52 s, most of it after cancellation.
    [Fact]
    public void Many_counters_reset_on_nested_boxes_stay_linear()
    {
        var names = string.Join(" ", Enumerable.Range(0, 20_000).Select(i => "c" + i));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded("<style>div{counter-reset:" + names + "}</style>" + Repeat("<div>", 300) + "x" + Repeat("</div>", 300)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public void Generated_content_keeps_its_text_within_the_budget()
    {
        var text = PdfText.Extract(HtmlToPdf.Convert("<style>p::before{content:\"Note: \" attr(data-n) \". \"}</style>"
            + "<p data-n=1>one</p><p data-n=2>two</p>"));
        Assert.Contains("Note: 1. one", text);
        Assert.Contains("Note: 2. two", text);

        // A mark is cut to 64 characters, never inside a surrogate pair.
        Assert.Equal(new string('x', 64), Css.GeneratedContent.UnquoteMark("\"" + new string('x', 100) + "\""));
        Assert.Equal(new string('x', 63), Css.GeneratedContent.Cut(new string('x', 63) + "\U0001F600", 64));
    }

    [Theory]
    [InlineData("columns: 2; column-height: 1px")]
    [InlineData("columns: 100; column-height: 1.5px; row-gap: 0")]
    [InlineData("columns: 3; column-height: 1e30px")]
    [InlineData("columns: 3; column-height: 0")]
    [InlineData("columns: 3; column-wrap: wrap; height: 2px")]
    public void Tiny_and_huge_column_heights_stay_bounded(string style)
    {
        // Every row of columns is laid out again while the rows grow, so rows of a pixel over a long text must stop at
        // the fragment limit rather than lay the content out thousands of times.
        string text = Repeat("<p>Lorem ipsum dolor sit amet, consectetur adipiscing elit.</p>", 2000);
        var pdf = Bounded($"<div style='{style}'><div style='columns: 2; column-height: 3px'>{text}</div>{text}</div>");
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
    }

    [Fact]
    public void Many_anchors_with_one_name_and_many_anchored_boxes_stay_bounded()
    {
        // Each anchored box looks up the last anchor of its name; with thousands of each that must not scan every
        // anchor for every box.
        var html = "<style>.a{anchor-name:--a;height:2px}.t{position:absolute;position-anchor:--a;position-area:bottom;width:4px;height:4px;"
            + "position-try-fallbacks:flip-block,flip-inline,top,left}</style>" + Repeat("<div class=a></div>", 4000) + Repeat("<div class=t></div>", 4000);
        Assert.NotEmpty(Bounded(html));
    }

    [Fact]
    public void Nested_anchored_boxes_with_fallbacks_that_never_fit_stay_bounded()
    {
        // Every option lays the box out again with all the anchored boxes inside it; nested, the options would
        // multiply level by level.
        var options = string.Join(",", Enumerable.Repeat("flip-block,flip-inline,flip-block flip-inline,top,bottom", 20));
        var html = "<style>.a{anchor-name:--a;width:10px;height:10px}.t{position:absolute;position-anchor:--a;top:anchor(bottom);"
            + "width:5000px;height:5000px;position-try-fallbacks:" + options + "}</style><div class=a></div>"
            + Repeat("<div class=t>", 40) + "x" + Repeat("</div>", 40);
        Assert.NotEmpty(Bounded(html));
    }

    [Theory]
    [InlineData("top:anchor(--a bottom, anchor(--a bottom, anchor(--a bottom, anchor(--a bottom, anchor(--a bottom, anchor(--a bottom, 1px))))))")]
    [InlineData("left:anchor(--a 1e30%);top:anchor(--a -1e30%)")]
    [InlineData("width:anchor-size(--a width);height:calc(anchor-size(--a height) * 1e30)")]
    [InlineData("top:anchor(--a bottom")]
    [InlineData("top:anchor(;left:anchor-size()")]
    public void Extreme_anchor_functions_end_in_a_document_or_a_limit(string css)
    {
        var html = $"<style>.a{{anchor-name:--a;width:1e30px;height:20px}}.t{{position:absolute;position-anchor:--a;{css}}}</style>"
            + "<div class=a>a</div><div class=t>tip</div>" + Repeat("<div class=t style='top:" + Repeat("anchor(--a top, ", 200) + "1px" + Repeat(")", 200) + "'>x</div>", 3);
        try { Assert.NotEmpty(Bounded(html)); }
        catch (PdfLimitException) { }
    }
}

/// <summary>Hostile CFF and CFF2 fonts whose subroutines fan out exponentially.</summary>
[Collection(HostileInputCollection.Name)]
public class CffSubroutineTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", name));

    private static byte[] Bounded(string html)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        return HtmlToPdf.Convert(html, null, cts.Token);
    }

    private static string FontFace(byte[] font)
        => $"<style>@font-face{{font-family:f;src:url(data:font/otf;base64,{Convert.ToBase64String(font)})}}</style>";

    [Fact]
    public void Cff_subroutines_that_fan_out_do_not_hang_subsetting()
    {
        // Every glyph of Inter becomes a call into global subroutines that each call the next a thousand times.
        var font = ReplaceTable(Fixture("Inter-Subr.otf"), "CFF ", n => FanOutCff(cff2: false, n));
        AssertStructurallyValid(Bounded(FontFace(font) + "<p style='font-family:f'>xyz</p>"));
    }

    [Fact]
    public void Cff2_subroutines_that_fan_out_do_not_hang_instancing()
    {
        // A bold run makes the converter instance the CFF2 variable font, which runs every glyph's charstring.
        var font = ReplaceTable(Fixture("VarTestCFF-Subset.otf"), "CFF2", n => FanOutCff(cff2: true, n));
        AssertStructurallyValid(Bounded(FontFace(font) + "<p style='font-family:f'>Hen <b>Hen</b></p>"));
    }

    private static byte[] ReplaceTable(byte[] font, string tag, Func<int, byte[]> table)
    {
        var p = Assert.Single(FontProgram.Load(font));
        var replacement = table(p.NumGlyphs);
        var tables = p.Tables.Select(t => (t.Tag, t.Tag == FontProgram.Tag(tag) ? replacement : p.Data.AsSpan(t.Offset, t.Length).ToArray())).ToList();
        return SfntBuilder.Build(0x4F54544F, tables); // 'OTTO'
    }

    /// <summary>
    /// A CFF (or CFF2) table whose glyphs all call global subroutine 0, and whose subroutine i calls subroutine i + 1
    /// a thousand times: 1000^8 calls if walked naively. With fewer than 1240 subroutines the bias is 107, so
    /// subroutine i is the one-byte number i - 107.
    /// </summary>
    private static byte[] FanOutCff(bool cff2, int glyphs)
    {
        const int levels = 9, fanOut = 1000; // nine levels stay within the nesting limit of ten, with the glyph itself
        var subrs = new byte[levels][];
        for (int i = 0; i < levels; i++)
        {
            var s = new List<byte>();
            if (i + 1 < levels)
                for (int k = 0; k < fanOut; k++) { s.Add((byte)(i + 1 - 107 + 139)); s.Add(29); } // n callgsubr
            if (!cff2) s.Add(11); // return
            subrs[i] = s.ToArray();
        }
        var glyph = cff2 ? new byte[] { 32, 29 } : new byte[] { 32, 29, 14 }; // -107 callgsubr (endchar)
        var charStrings = Index(cff2, Enumerable.Repeat(glyph, glyphs).ToArray());
        var gsubrs = Index(cff2, subrs);

        var o = new List<byte>();
        if (cff2)
        {
            o.AddRange(new byte[] { 2, 0, 5, 0, 6 }); // version 2, header size 5, Top DICT length 6
            o.AddRange(TopDict(5 + 6 + gsubrs.Length));
        }
        else
        {
            o.AddRange(new byte[] { 1, 0, 4, 4 });
            o.AddRange(Index(false, new[] { "F"u8.ToArray() }));
            int topSize = Index(false, new[] { TopDict(0) }).Length;
            o.AddRange(Index(false, new[] { TopDict(o.Count + topSize + 2 + gsubrs.Length) }));
            o.AddRange(new byte[] { 0, 0 }); // empty String INDEX
        }
        o.AddRange(gsubrs);
        o.AddRange(charStrings);
        return o.ToArray();

        // The Top DICT holds only the CharStrings offset, as a five-byte integer so that its size is known up front.
        static byte[] TopDict(int charStrings)
        {
            var b = new byte[6];
            b[0] = 29;
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(1), charStrings);
            b[5] = 17;
            return b;
        }

        static byte[] Index(bool cff2, byte[][] items)
        {
            var o = new List<byte>();
            var count = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(count, items.Length);
            o.AddRange(cff2 ? count : count[2..]);
            o.Add(4);
            var off = new byte[4];
            int at = 1;
            BinaryPrimitives.WriteInt32BigEndian(off, at);
            o.AddRange(off);
            foreach (var item in items)
            {
                at += item.Length;
                BinaryPrimitives.WriteInt32BigEndian(off, at);
                o.AddRange(off);
            }
            foreach (var item in items) o.AddRange(item);
            return o.ToArray();
        }
    }
}

/// <summary>
/// Accented glyphs (seac) whose base or accent is the glyph itself, or a glyph whose seac points back: building one
/// used to recurse until the stack overflowed, which no handler can catch and which ends the whole process.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class SeacRecursionTests
{
    // Standard encoding codes, and the glyph ids the ISOAdobe charset gives those names (SID = gid).
    private const int CodeA = 65, CodeC = 67, CodeD = 68, CodeE = 69;
    private const int GidA = 34, GidC = 36, GidD = 37, GidE = 38, GidF = 39;

    // A small triangle: one move, two lines and the close that endchar adds.
    private const string Triangle = "10 10 rmoveto 50 0 rlineto 0 50 rlineto";

    [Fact]
    public void Cff_seac_that_refers_to_itself_or_a_cycle_does_not_overflow_the_stack()
    {
        var charStrings = new byte[GidF + 1][];
        for (int gid = 0; gid < charStrings.Length; gid++) charStrings[gid] = Type2("endchar");
        charStrings[GidA] = Type2($"{Triangle} 0 0 {CodeA} {CodeE} endchar"); // A = A + E
        charStrings[GidC] = Type2($"{Triangle} 0 0 {CodeD} {CodeE} endchar"); // C = D + E, and D = C + E
        charStrings[GidD] = Type2($"{Triangle} 0 0 {CodeC} {CodeE} endchar");
        charStrings[GidE] = Type2(Triangle + " endchar");
        charStrings[GidF] = Type2($"{Triangle} 0 0 {CodeE} {CodeE} endchar"); // a valid seac: F = E + E

        var font = CffFont.Parse(Cff(charStrings));
        Assert.NotNull(font);
        AssertBounded(() =>
        {
            Assert.Equal(2, Contours(font!.GetGlyph(GidA))); // its own outline and the accent; the self-reference is dropped
            Assert.Equal(3, Contours(font.GetGlyph(GidC))); // its own outline, D's own outline and the accent
            Assert.Equal(3, Contours(font.GetGlyph(GidD)));
            Assert.Equal(3, Contours(font.GetGlyph(GidF))); // a valid seac keeps both components
        });
    }

    [Fact]
    public void Type1_seac_that_refers_to_itself_or_a_cycle_does_not_overflow_the_stack()
    {
        const string triangle = "0 600 hsbw " + Triangle;
        var program = RendererFontTests.Type1Program("/Encoding StandardEncoding def", new[]
        {
            ("A", $"{triangle} 0 0 0 {CodeA} {CodeE} seac"),
            ("C", $"{triangle} 0 0 0 {CodeD} {CodeE} seac"),
            ("D", $"{triangle} 0 0 0 {CodeC} {CodeE} seac"),
            ("E", triangle + " endchar"),
            ("F", $"{triangle} 0 0 0 {CodeE} {CodeE} seac"),
        });
        var font = Type1Font.Parse(program, Encoding.Latin1.GetString(program).IndexOf("eexec\n", StringComparison.Ordinal) + 6);
        Assert.NotNull(font);
        AssertBounded(() =>
        {
            Assert.Equal(2, Contours(font!.GetGlyph(font.GlyphByName("A"))));
            Assert.Equal(3, Contours(font.GetGlyph(font.GlyphByName("C"))));
            Assert.Equal(3, Contours(font.GetGlyph(font.GlyphByName("D"))));
            Assert.Equal(3, Contours(font.GetGlyph(font.GlyphByName("F"))));
        });
    }

    private static void AssertBounded(Action action)
    {
        var task = Task.Run(action);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "building the glyphs did not finish in time");
    }

    private static int Contours(PathData? path)
    {
        Assert.NotNull(path);
        return path!.Verbs.Count(v => v == PathData.MoveTo);
    }

    /// <summary>Assembles a Type 2 charstring from small numbers and the operators these tests use.</summary>
    private static byte[] Type2(string program)
    {
        var o = new List<byte>();
        foreach (var token in program.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(token, out int n)) { o.Add((byte)(n + 139)); continue; }
            o.Add(token switch { "rlineto" => 5, "endchar" => 14, "rmoveto" => 21, _ => throw new ArgumentException(token) });
        }
        return o.ToArray();
    }

    /// <summary>
    /// A bare CFF font: no strings, no subroutines, no Private DICT, the ISOAdobe charset and the standard encoding,
    /// so that glyph id i is named by standard string i.
    /// </summary>
    private static byte[] Cff(byte[][] charStrings)
    {
        var o = new List<byte> { 1, 0, 4, 4 };
        o.AddRange(Index(new[] { "F"u8.ToArray() }));
        int topSize = Index(new[] { TopDict(0) }).Length;
        o.AddRange(Index(new[] { TopDict(o.Count + topSize + 2 + 2) }));
        o.AddRange(new byte[] { 0, 0 }); // empty String INDEX
        o.AddRange(new byte[] { 0, 0 }); // empty Global Subr INDEX
        o.AddRange(Index(charStrings));
        return o.ToArray();

        // The Top DICT holds only the CharStrings offset, as a five-byte integer so that its size is known up front.
        static byte[] TopDict(int charStrings)
        {
            var b = new byte[6];
            b[0] = 29;
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(1), charStrings);
            b[5] = 17;
            return b;
        }

        static byte[] Index(byte[][] items)
        {
            var o = new List<byte> { (byte)(items.Length >> 8), (byte)items.Length, 4 };
            var off = new byte[4];
            int at = 1;
            BinaryPrimitives.WriteInt32BigEndian(off, at);
            o.AddRange(off);
            foreach (var item in items)
            {
                at += item.Length;
                BinaryPrimitives.WriteInt32BigEndian(off, at);
                o.AddRange(off);
            }
            foreach (var item in items) o.AddRange(item);
            return o.ToArray();
        }
    }
}

/// <summary>
/// Image XObjects whose /Mask or /SMask leads back to an image already being decoded, directly or through another
/// image: decoding an explicit mask used to apply that mask's own masks too, which recursed until the stack
/// overflowed, which no handler can catch and which ends the whole process.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class ImageMaskRecursionTests
{
    private const string Rgb = "/Type /XObject /Subtype /Image /Width 2 /Height 1 /BitsPerComponent 8 /ColorSpace /DeviceRGB";
    private const string Gray = "/Type /XObject /Subtype /Image /Width 2 /Height 1 /BitsPerComponent 8 /ColorSpace /DeviceGray";
    private static readonly byte[] Red = { 255, 0, 0, 255, 0, 0 };
    private static readonly byte[] HalfGray = { 128, 128 };

    [Fact]
    public void Explicit_mask_that_is_the_image_itself_is_ignored()
    {
        // An explicit mask must be an image mask; one that is not is ignored, so the image stays opaque.
        var pdf = new FixturePdf();
        int a = pdf.NextNumber;
        pdf.AddStream($"{Rgb} /Mask {a} 0 R", Red);
        AssertImageColor(pdf, a, 255, 0, 0);
    }

    [Fact]
    public void Explicit_masks_that_form_a_cycle_are_ignored()
    {
        var pdf = new FixturePdf();
        int a = pdf.NextNumber, b = a + 1;
        pdf.AddStream($"{Rgb} /Mask {b} 0 R", Red);
        pdf.AddStream($"{Rgb} /Mask {a} 0 R", Red);
        AssertImageColor(pdf, a, 255, 0, 0);
    }

    [Fact]
    public void Explicit_mask_whose_soft_mask_is_the_image_is_ignored()
    {
        var pdf = new FixturePdf();
        int a = pdf.NextNumber, b = a + 1;
        pdf.AddStream($"{Rgb} /Mask {b} 0 R", Red);
        pdf.AddStream($"{Gray} /SMask {a} 0 R", HalfGray);
        AssertImageColor(pdf, a, 255, 0, 0);
    }

    [Fact]
    public void Soft_mask_that_leads_back_to_the_image_still_applies()
    {
        // A soft mask's own masks are not followed, so the half-grey soft mask applies and its /Mask is not looked at.
        var pdf = new FixturePdf();
        int a = pdf.NextNumber, b = a + 1, c = a + 2;
        pdf.AddStream($"{Rgb} /SMask {b} 0 R", Red);
        pdf.AddStream($"{Gray} /Mask {a} 0 R", HalfGray);
        AssertImageColor(pdf, a, 255, 127, 127);

        // An image that is its own soft mask takes its red channel, which is full, as its alpha.
        pdf.AddStream($"{Rgb} /SMask {c} 0 R", Red);
        AssertImageColor(pdf, c, 255, 0, 0);
    }

    private static void AssertImageColor(FixturePdf pdf, int image, int r, int g, int b)
    {
        var bytes = pdf.Build(8, 4, "q 8 0 0 4 0 0 cm /Im Do Q", $"/XObject << /Im {image} 0 R >>");
        var task = Task.Run(() => FixturePdf.Render(bytes));
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "rendering the image did not finish in time");
        FixturePdf.AssertAt(task.Result, 2, 2, r, g, b);
        FixturePdf.AssertAt(task.Result, 6, 2, r, g, b);
    }
}

/// <summary>
/// Hostile GSUB and GPOS tables whose contextual lookups fan out within the nesting limit: a rule that applies its own
/// lookup again from each of several records, or a lookup whose many subtables all share one set of many rules.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class LayoutLookupFanOutTests
{
    // Arabic words, which the complex shaper shapes with the font's GSUB and GPOS.
    private static readonly string Text = string.Concat(Enumerable.Repeat("كمثرى بطيخ تفاح موز برتقال عنب ", 20));

    // A rule applies its lookup again from this many records, nested eight deep: 8^8 applications per glyph.
    private const int SelfApplications = 8;

    // A lookup has this many subtables, all pointing to one subtable whose rule set has this many rules: as many
    // squared rules tried per glyph. Both arrays of 16-bit offsets must stay within 64 KB of what they are offsets from.
    private const int SharedCount = 30000;

    private static T Bounded<T>(Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Did not finish in time");
        return task.Result;
    }

    [Theory]
    [InlineData("GSUB", false)]
    [InlineData("GPOS", false)]
    [InlineData("GSUB", true)]
    [InlineData("GPOS", true)]
    public void Contextual_lookups_that_fan_out_do_not_hang_shaping(string tag, bool sharedRules)
    {
        bool gpos = tag == "GPOS";
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf"));
        var font = WithTable(original, tag, LayoutTable(gpos, sharedRules));
        var program = Assert.Single(FontProgram.Load(font));
        foreach (bool rtl in new[] { true, false })
        {
            var glyphs = Bounded(() => Shape(program, rtl));
            // The lookups substitute nothing: without GSUB every character keeps its glyph, and the font's own GSUB
            // substitutes as it does without the hostile GPOS.
            if (gpos) Assert.Equal(Shape(Assert.Single(FontProgram.Load(original)), rtl), glyphs);
            else Assert.Equal(Text.Length, glyphs.Count);
        }

        var html = $"<style>@font-face{{font-family:f;src:url(data:font/ttf;base64,{Convert.ToBase64String(font)})}}</style>"
            + $"<p style='font-family:f'>{Text}</p>";
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
    }

    // A language system that names one feature thousands of times, whose lookup indexes are those same thousands of
    // words, or thousands of features whose lookup arrays overlap: either asked for tens of millions of lookup indexes
    // (8,192 squared, half a gigabyte, and at 65,535 more than a list can hold) where the font has one distinct lookup.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Feature_lookups_that_fan_out_stay_bounded(bool overlappingFeatures)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf"));
        var (gsub, lookup) = overlappingFeatures ? OverlappingFeatures(4096, 8192) : SharedFeatureIndexes(8192);
        var font = WithTable(original, "GSUB", gsub);
        var program = Assert.Single(FontProgram.Load(font));
        var lookups = Bounded(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var result = program.Layout!.FeatureLookups(false, FontProgram.Tag("arab"), FontProgram.Tag("ccmp"));
            return (result, Allocated: GC.GetAllocatedBytesForCurrentThread() - before);
        });
        Assert.InRange(lookups.Allocated, 0, 1 << 20);
        Assert.Equal([lookup], lookups.result);

        Bounded(() => Shape(program, true));
        var html = $"<style>@font-face{{font-family:f;src:url(data:font/ttf;base64,{Convert.ToBase64String(font)})}}</style>"
            + $"<p style='font-family:f'>{Text}</p>";
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
    }

    // Regression: kerning and ligatures read their features' lookup indexes without the shaper's limits. A GPOS kern or
    // GSUB liga that the language system names 65,535 times, each time with 65,535 lookup indexes, took billions of
    // steps and could not be cancelled.
    [Theory]
    [InlineData("GPOS", "kern")]
    [InlineData("GSUB", "liga")]
    public void Kerning_and_ligature_features_named_many_times_stay_bounded(string table, string feature)
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "Inter-Features.ttf"));
        var font = WithTable(original, table, SharedFeatureIndexes(65535, feature).Table);
        var html = $"<style>@font-face{{font-family:f;src:url(data:font/ttf;base64,{Convert.ToBase64String(font)})}}</style>"
            + "<p style='font-family:f'>AVATAR To Wa office waffle</p>";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
        // Before the fix each table took about 12 s; now it takes a fraction of a second.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    // Regression: the glyph digest of a lookup walked every subtable and coverage entry for free, counting only the
    // glyphs it added, and was built again for each lookup index. One lookup of 32,000 subtables that share a coverage
    // of 65,535 inverted ranges took seconds per index, and a thousand indices pointing at it about an hour and a half.
    [Fact]
    public void Lookup_digests_of_many_subtables_and_inverted_ranges_stay_bounded()
    {
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf"));
        var font = WithTable(original, "GSUB", SharedLookupIndexes(1000, 32000, 65535));
        var program = Assert.Single(FontProgram.Load(font));
        const string word = "بطيخ";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var glyphs = Bounded(() =>
        {
            var output = new List<ShapedGlyph>();
            ComplexShaper.Shape(program, word, 0, word.Length, true, output);
            return output;
        });
        Assert.Equal(word.Length, glyphs.Count);
        var html = $"<style>@font-face{{font-family:f;src:url(data:font/ttf;base64,{Convert.ToBase64String(font)})}}</style>"
            + $"<p style='font-family:f'>{word} {word}</p>";
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    // A GSUB table whose DFLT ccmp names lookups 0 to n - 1, which all point at one single substitution lookup of
    // subtables subtables, all one subtable whose coverage of format 2 has ranges ranges that end before they start.
    private static byte[] SharedLookupIndexes(int n, int subtables, int ranges)
    {
        var t = new List<byte>();
        void U16(int v) { t.Add((byte)(v >> 8)); t.Add((byte)v); }
        void Tag(string s) => t.AddRange(Encoding.ASCII.GetBytes(s));
        U16(1); U16(0); U16(10); U16(30); U16(42 + n * 2); // script list at 10, feature list at 30, lookup list after ccmp
        U16(1); Tag("DFLT"); U16(8); // the DFLT script at 18
        U16(4); U16(0); // its default language system at 22
        U16(0); U16(0xFFFF); U16(1); U16(0); // no required feature and feature 0
        U16(1); Tag("ccmp"); U16(8); // ccmp at 38
        U16(0); U16(n);
        for (int i = 0; i < n; i++) U16(i);
        U16(n); // the lookup list: n offsets of the one lookup right after it
        for (int i = 0; i < n; i++) U16(2 + n * 2);
        U16(1); U16(0); U16(subtables); // single substitution, no flags
        for (int s = 0; s < subtables; s++) U16(6 + subtables * 2);
        U16(1); U16(6); U16(0); // format 1 with its coverage right after it and a delta of 0
        U16(2); U16(ranges);
        for (int r = 0; r < ranges; r++) { U16(5); U16(4); U16(0); }
        return t.ToArray();
    }

    // A GSUB or GPOS table whose DFLT language system names feature 0 (ccmp, or another tag) n times, and whose feature
    // names lookup 0 n times, in the same n zero words: the feature table starts at the language system's feature index
    // count.
    private static (byte[] Table, int Lookup) SharedFeatureIndexes(int n, string feature = "ccmp")
    {
        var t = new List<byte>();
        void U16(int v) { t.Add((byte)(v >> 8)); t.Add((byte)v); }
        void Tag(string s) => t.AddRange(Encoding.ASCII.GetBytes(s));
        U16(1); U16(0); U16(10); U16(22); U16(30); // script list at 10, feature list at 22, lookup list at 30
        U16(1); Tag("DFLT"); U16(8); // the DFLT script at 18
        U16(22); U16(0); // its default language system at 40
        U16(1); Tag(feature); U16(20); // the feature at 42, which reads the language system's 0xFFFF and n
        U16(1); U16(4); // one lookup at 34
        U16(1); U16(0); U16(0); // single substitution with no subtables
        U16(0); U16(0xFFFF); U16(n); // the language system: no required feature and n feature indexes
        for (int i = 0; i < n; i++) U16(0);
        return (t.ToArray(), 0);
    }

    // A GSUB table whose DFLT language system names features 0 to n - 1, all ccmp, each starting one word further
    // into one run of words that all hold v: every feature names lookup v, v times.
    private static (byte[] Table, int Lookup) OverlappingFeatures(int n, int v)
    {
        var t = new List<byte>();
        void U16(int x) { t.Add((byte)(x >> 8)); t.Add((byte)x); }
        void Tag(string s) => t.AddRange(Encoding.ASCII.GetBytes(s));
        int features = 28 + n * 2, run = 2 + n * 6;
        U16(1); U16(0); U16(10); U16(features); U16(16); // script list at 10, lookup list at 16
        U16(1); Tag("DFLT"); U16(8); // the DFLT script at 18; the lookup list at 16 reads 8 lookups, none of them v
        U16(4); U16(0); // its default language system at 22
        U16(0); U16(0xFFFF); U16(n); // the language system: no required feature and n feature indexes
        for (int i = 0; i < n; i++) U16(i);
        U16(n);
        for (int i = 0; i < n; i++) { Tag("ccmp"); U16(run + i * 2); }
        for (int i = 0; i < n + v + 1; i++) U16(v);
        return (t.ToArray(), v);
    }

    private static List<int> Shape(FontProgram font, bool rtl)
    {
        var output = new List<ShapedGlyph>();
        ComplexShaper.Shape(font, Text, 0, Text.Length, rtl, output);
        return output.Select(g => g.Gid).ToList();
    }

    private static byte[] WithTable(byte[] font, string tag, byte[] table)
    {
        var p = Assert.Single(FontProgram.Load(font));
        var tables = p.Tables.Select(t => (t.Tag, t.Tag == FontProgram.Tag(tag) ? table : p.Data.AsSpan(t.Offset, t.Length).ToArray())).ToList();
        return SfntBuilder.Build(0x00010000, tables);
    }

    /// <summary>
    /// A GSUB or GPOS table whose DFLT script (which Arabic falls back to) has one feature the shaper applies to Arabic
    /// with one contextual lookup: GSUB lookup type 5 or GPOS lookup type 7.
    /// </summary>
    private static byte[] LayoutTable(bool gpos, bool sharedRules)
    {
        var t = new List<byte>();
        void U16(int v) { t.Add((byte)(v >> 8)); t.Add((byte)v); }
        void Tag(string s) => t.AddRange(Encoding.ASCII.GetBytes(s));

        // Header: version 1.0 and the script, feature and lookup lists at 10, 30 and 44.
        U16(1); U16(0); U16(10); U16(30); U16(44);
        // Script list: DFLT, its script table (a default language system right after it) and that language system,
        // whose only feature is feature 0.
        U16(1); Tag("DFLT"); U16(8);
        U16(4); U16(0);
        U16(0); U16(0xFFFF); U16(1); U16(0);
        // Feature list: feature 0 has lookup 0.
        U16(1); Tag(gpos ? "mark" : "ccmp"); U16(8);
        U16(0); U16(1); U16(0);
        // Lookup list: lookup 0 right after it, with no lookup flags.
        U16(1); U16(4);
        U16(gpos ? 7 : 5); U16(0);
        if (!sharedRules)
        {
            // One subtable of format 3: one input glyph, covered whatever it is, and records that apply lookup 0 at it.
            U16(1); U16(8); // one subtable, right after the lookup
            U16(3); U16(1); U16(SelfApplications); U16(8 + SelfApplications * 4);
            for (int r = 0; r < SelfApplications; r++) { U16(0); U16(0); }
            CoverAll();
        }
        else
        {
            // Many subtables of format 2 that are all the same one: every glyph is of class 0, whose rule set holds
            // many offsets of one rule that wants a glyph of class 1 next, which no glyph is.
            U16(SharedCount);
            int subtable = 6 + SharedCount * 2;
            for (int s = 0; s < SharedCount; s++) U16(subtable);
            int sub = t.Count;
            U16(2); U16(10); U16(20); U16(1); U16(24); // format, coverage, class definitions, one rule set
            CoverAll();
            U16(2); U16(0); // class definitions of format 2 with no ranges
            int set = t.Count - sub;
            U16(SharedCount);
            for (int r = 0; r < SharedCount; r++) U16(2 + SharedCount * 2);
            U16(2); U16(0); U16(1); // two input glyphs, no records, the second of class 1
            if (set != 24) throw new InvalidOperationException("The rule set is not where the subtable says.");
        }
        return t.ToArray();

        // A coverage table of format 2 with one range of every glyph id.
        void CoverAll() { U16(2); U16(1); U16(0); U16(0xFFFF); U16(0); }
    }
}

/// <summary>
/// Hostile GSUB tables whose multiple substitutions grow the glyph run: lookups that each expand every glyph into a
/// long sequence, so that the second multiplies what the first made, and a long expanded run that a deletion then
/// shrinks one glyph at a time.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class GlyphRunGrowthTests
{
    private static T Bounded<T>(Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Did not finish in time");
        return task.Result;
    }

    [Theory]
    // Two lookups that turn every glyph into 30,000: some billions of glyphs for a few words.
    [InlineData(1, 30000, 30000, -1)]
    // The same with 1,000, which the run has room for a few times.
    [InlineData(1, 1000, 1000, -1)]
    // One lookup that turns every glyph of a long text into 64, and one that deletes every glyph again.
    [InlineData(100, 64, 0, 0)]
    public void Multiple_substitutions_do_not_grow_the_run_without_bound(int repeat, int first, int second, int expected)
    {
        var text = string.Concat(Enumerable.Repeat("كمثرى بطيخ تفاح موز برتقال عنب ", repeat));
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", "NotoSansArabic-Subset.ttf"));
        var program = Assert.Single(FontProgram.Load(original));
        int glyph = program.GlyphId('ب');
        var font = WithGsub(original, program.NumGlyphs, Enumerable.Repeat(glyph, first).ToArray(), Enumerable.Repeat(glyph, second).ToArray());
        var hostile = Assert.Single(FontProgram.Load(font));
        foreach (bool rtl in new[] { true, false })
        {
            var glyphs = Bounded(() =>
            {
                var output = new List<ShapedGlyph>();
                ComplexShaper.Shape(hostile, text, 0, text.Length, rtl, output);
                return output;
            });
            if (expected >= 0) Assert.Equal(expected, glyphs.Count);
            else Assert.InRange(glyphs.Count, text.Length, OpenTypeLayout.MaxRunLength(text.Length));
        }

        var html = $"<style>@font-face{{font-family:f;src:url(data:font/ttf;base64,{Convert.ToBase64String(font)})}}</style>"
            + $"<p style='font-family:f'>{text}</p>";
        AssertStructurallyValid(Bounded(() => HtmlToPdf.Convert(html)));
    }

    // The font with a GSUB table whose DFLT script (which Arabic falls back to) has a ccmp feature with one multiple
    // substitution per sequence, each replacing every glyph of the font with that sequence; an empty one deletes it.
    private static byte[] WithGsub(byte[] font, int glyphs, params int[][] sequences)
    {
        var t = new List<byte>();
        void U16(int v) { t.Add((byte)(v >> 8)); t.Add((byte)v); }
        void Tag(string s) => t.AddRange(Encoding.ASCII.GetBytes(s));

        int lookups = sequences.Length, lookupList = 42 + lookups * 2;
        // Header: version 1.0 and the script, feature and lookup lists.
        U16(1); U16(0); U16(10); U16(30); U16(lookupList);
        // Script list: DFLT, its script table (a default language system right after it) and that language system,
        // whose only feature is feature 0.
        U16(1); Tag("DFLT"); U16(8);
        U16(4); U16(0);
        U16(0); U16(0xFFFF); U16(1); U16(0);
        // Feature list: feature 0 has every lookup, in order.
        U16(1); Tag("ccmp"); U16(8);
        U16(0); U16(lookups);
        for (int l = 0; l < lookups; l++) U16(l);
        // Lookup list: the offsets of the lookups, then each lookup with its one subtable right after it.
        U16(lookups);
        int offsets = t.Count;
        for (int l = 0; l < lookups; l++) U16(0);
        foreach (var sequence in sequences)
        {
            int lookup = t.Count - lookupList;
            if (lookup > 0xFFFF) throw new InvalidOperationException("The lookup is past the reach of its 16-bit offset.");
            t[offsets] = (byte)(lookup >> 8);
            t[offsets + 1] = (byte)lookup;
            offsets += 2;
            U16(2); U16(0); U16(1); U16(8);
            // Format 1, the coverage after the sequence offsets, and one offset per glyph, all of the one sequence.
            int coverage = 6 + glyphs * 2;
            U16(1); U16(coverage); U16(glyphs);
            for (int g = 0; g < glyphs; g++) U16(coverage + 10);
            // A coverage table of format 2 with one range of every glyph, so that a glyph's coverage index is its id.
            U16(2); U16(1); U16(0); U16(glyphs - 1); U16(0);
            U16(sequence.Length);
            foreach (int g in sequence) U16(g);
        }

        var p = Assert.Single(FontProgram.Load(font));
        var tables = p.Tables.Select(x => (x.Tag, x.Tag == FontProgram.Tag("GSUB") ? t.ToArray() : p.Data.AsSpan(x.Offset, x.Length).ToArray())).ToList();
        return SfntBuilder.Build(0x00010000, tables);
    }
}

/// <summary>
/// Mesh shadings (types 4 to 7) with bit widths the PDF specification does not allow, or with far more vertices and
/// patches than a page can show: zero widths read nothing, so the walk never advanced, a width sum that overflowed
/// read billions of bits past the data, and a huge VerticesPerRow allocated rows of that size.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class MeshShadingLimitTests
{
    private const string Rgb = "/ColorSpace /DeviceRGB /Decode [0 40 0 40 0 1 0 1 0 1]";

    // The page paints the shading the given number of times, so that a walk that takes seconds each time adds up to
    // more than the time bound.
    private static RenderedImage RenderShading(string entries, byte[] data, int size = 40, int repeat = 1)
    {
        var pdf = new FixturePdf();
        int sh = pdf.AddStream(entries, data);
        var bytes = pdf.Build(size, size, string.Join(" ", Enumerable.Repeat("/Sh sh", repeat)), $"/Shading << /Sh {sh} 0 R >>");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var task = Task.Run(() => PdfRenderer.Open(bytes).RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token));
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "rendering the mesh did not finish in time");
        return task.Result;
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Zero_bit_widths_paint_nothing(int type)
    {
        var img = RenderShading($"/ShadingType {type} /VerticesPerRow 2 /BitsPerCoordinate 0 /BitsPerComponent 0 /BitsPerFlag 0 {Rgb}", new byte[] { 1, 2, 3 });
        FixturePdf.AssertAt(img, 20, 20, 255, 255, 255);
    }

    [Theory]
    [InlineData("/BitsPerCoordinate 64 /BitsPerComponent 16 /BitsPerFlag 2147483647")]
    [InlineData("/BitsPerCoordinate 1073741824 /BitsPerComponent 8 /BitsPerFlag 8")]
    [InlineData("/BitsPerCoordinate 8 /BitsPerComponent -8 /BitsPerFlag 8")]
    [InlineData("/BitsPerCoordinate 8 /BitsPerComponent 8 /BitsPerFlag 3")]
    public void Bit_widths_outside_the_specification_paint_nothing(string widths)
    {
        var data = new byte[164];
        new Random(1158).NextBytes(data);
        foreach (int type in new[] { 4, 6, 7 })
        {
            var img = RenderShading($"/ShadingType {type} {widths} {Rgb}", data, repeat: 20);
            FixturePdf.AssertAt(img, 20, 20, 255, 255, 255);
        }
    }

    [Fact]
    public void Huge_vertices_per_row_paints_nothing()
    {
        byte[] data = { 4, 4, 255, 0, 0, 36, 4, 255, 0, 0, 4, 36, 255, 0, 0, 36, 36, 255, 0, 0 };
        var img = RenderShading($"/ShadingType 5 /VerticesPerRow 2000000000 /BitsPerCoordinate 8 /BitsPerComponent 8 {Rgb}", data);
        FixturePdf.AssertAt(img, 20, 20, 255, 255, 255);
    }

    [Fact]
    public void Many_page_sized_patches_stop_at_the_work_budget()
    {
        // Twenty thousand Coons patches that each cover the whole page are split into thousands of triangles each; the
        // budget stops the walk long before the end, after the first patches have painted the page.
        const int size = 400, patches = 20000;
        int[] boundary = { 0, 0, 0, 85, 0, 170, 0, 255, 85, 255, 170, 255, 255, 255, 255, 170, 255, 85, 255, 0, 170, 0, 85, 0 };
        var patch = new List<byte> { 0 };
        foreach (int v in boundary) patch.Add((byte)v);
        for (int i = 0; i < 4; i++) patch.AddRange(new byte[] { 255, 0, 0 });
        var data = new byte[patch.Count * patches];
        for (int i = 0; i < patches; i++) patch.CopyTo(data, i * patch.Count);
        var img = RenderShading($"/ShadingType 6 /BitsPerCoordinate 8 /BitsPerComponent 8 /BitsPerFlag 8 /ColorSpace /DeviceRGB /Decode [0 {size} 0 {size} 0 1 0 1 0 1]",
            data, size);
        FixturePdf.AssertAt(img, size / 2, size / 2, 255, 0, 0);
    }
}

/// <summary>
/// Indic, Khmer, Myanmar, Sinhala, Tibetan, Thai and Lao text built to be as hard to shape as possible: endless syllables, floods of signs with nothing to
/// sit on (each of which gets a dotted circle), joiners and split vowels. Shaping stays linear in the text.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class ComplexScriptShapingHostileTests
{
    private const int Repeats = 50_000;

    public static TheoryData<string, string> Floods() => new()
    {
        { "NotoSansDevanagari-Subset", "क्" },          // one consonant cluster that never ends
        { "NotoSansDevanagari-Subset", "्" },            // viramas with no consonant: a dotted circle each
        { "NotoSansDevanagari-Subset", "र्\u200Dक्\u200C" }, // reph, joiners and half forms
        { "NotoSansDevanagari-Subset", "ि" },            // pre-base vowel signs, each moved before a dotted circle
        { "NotoSansBengali-Subset", "ক্ষোৗ" },          // split vowels around a conjunct
        { "NotoSansMalayalam-Subset", "ര്" },            // a reph that reorders to the end of each syllable
        { "NotoSansTamil-Subset", "ொ" },
        { "NotoSansThai-Subset", "ำ" },                  // SARA AM decomposed with nothing before it
        { "NotoSansThai-Subset", "ป\u0E34\u0E48\u0E39" }, // marks that move to avoid a tall consonant
        { "NotoSansLao-Subset", "\u0EB3\u200D" },
        { "NotoSansKhmer-Subset", "\u17D2\u179A" },      // Coeng Ro, each moved before a dotted circle
        { "NotoSansKhmer-Subset", "\u1780\u17C4" },      // split vowels, each with its left part moved to the start
        { "NotoSansMyanmar-Subset", "\u1004\u103A\u1039" }, // kinzi with nothing after it
        { "NotoSansMyanmar-Subset", "\u1031" },          // pre-base vowels with no consonant
        { "NotoSansSinhala-Subset", "\u0DCA\u200D" },    // al-lakuna and joiners with nothing to sit on
        { "NotoSansSinhala-Subset", "\u0D9A\u0DD9" },    // pre-base vowel signs, each moved before its consonant
        { "NotoSerifTibetan-Subset", "\u0F90" },         // one stack of subjoined letters that never ends
        { "NotoSerifTibetan-Subset", "\u0F71\u034F" },  // marks and grapheme joiners
    };

    [Theory]
    [MemberData(nameof(Floods))]
    public async Task Floods_of_hard_syllables_shape_in_time(string font, string unit)
    {
        var program = Assert.Single(FontProgram.Load(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "fonts", font + ".woff2"))));
        string text = string.Concat(Enumerable.Repeat(System.Text.RegularExpressions.Regex.Unescape(unit), Repeats));
        int count = await Task.Run(() =>
        {
            var glyphs = new List<ShapedGlyph>();
            ComplexShaper.Shape(program, text, 0, text.Length, rtl: false, glyphs);
            return glyphs.Count;
        }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.InRange(count, 1, OpenTypeLayout.MaxRunLength(text.Length));
    }
}

[Collection(HostileInputCollection.Name)]
public class Jbig2SymbolDictionaryTests
{
    // jbig2, found while rewriting the decoder (fuzzer framing: width, height, globals length, then the stream): a
    // Huffman-coded symbol dictionary with refinement and aggregation whose aggregated symbol has a refined instance. The
    // instance's refinement data was looked for without the segment data, which threw NullReferenceException.
    private const string RefinedAggregateInstance =
        "DAAAAEUAAAAAAAAAAAAAADAAAQAAABMAAAAMAAAARQAAAAAAAAAAAAAAAAAAAQAAAQAAACsAAAP//f8C/v7+AAAAAwAAAAM/ufCwlT++P9GDL6HHQuAFta053fvzn/+sAAAAAgAgAQEAAABTDAMA///+AAAAAgAAAAJL3SEep7kOo9ORLSZnpZEG+MJAfXdQ1M9H+txZHUbZ1MvZkE3+jv7/sg+W1gsNkQooo1AhYfO++wlR1qzdtYWMt1hajhQAAAADBCABAQAAACUAAAAVAAAAHf////0AAAAQA0dXe4D/AQABAAAAB7OzAvXkmuZc";

    private static T Bounded<T>(Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Did not finish in time");
        return task.Result;
    }

    // Fuzz run 145, jbig2 timeout-d0d017cf: an arithmetic-coded symbol dictionary (segment 256, 73 bytes, in the globals)
    // for 7 new symbols whose data runs out before its symbols do.
    private const string HeightClassesPastTheEnd =
        "oAAAAGQAAABUAAAAAAABAAAAAAAAAEn/AAP/AAAABwAAAAc/ujOXOp1/yECVwTSzWpzd/aLfvX5cln5BQxIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAlsAcGR5xzro2VgipXNRNp9J7nPm0M1KnKDp/St3/pnEvbrGRQa2VyCKqYcET/rAAAAAIwAAEAAAATAAAAoAAAAGQAAAAAAAAAAAAAAAAAAAMGIAEBAAAAPwAAAKAAAABkAAAAAAAAAAAAABL/////AAAACZ5ZN/qArlrs2KUmQ2gUo9Y8bcbJZZHMbyIIDbUYBKbSox//rAAAAAQxAAEAAAAA";

    [Fact]
    public void Height_classes_past_the_end_of_the_data_stop()
    {
        // Fuzz run 145, jbig2 timeout-d0d017cf: an arithmetic-coded symbol dictionary whose data ran out before its
        // symbols did. Past the end, each height class ended before its first symbol, so the classes went on forever
        // without adding a symbol, and the end of the data was checked only once a symbol was decoded.
        var input = Convert.FromBase64String(HeightClassesPastTheEnd);
        int width = BitConverter.ToInt32(input, 0), height = BitConverter.ToInt32(input, 4), globals = BitConverter.ToInt32(input, 8);
        var ex = Record.Exception(() => Bounded(() => Jbig2Decoder.Decode(input[(12 + globals)..], input[12..(12 + globals)], width, height)));
        Assert.True(ex is null or InvalidDataException, ex?.ToString());
    }

    [Fact]
    public void Empty_height_classes_inside_the_data_stop()
    {
        // The dictionary above with 200 KB of bytes added to its data that read as all one bits, as the fill past the
        // end does, without counting as fill. The settled contexts decode tens of thousands of decisions per byte, so the
        // data held millions of empty height classes: over a minute, and cancellation was not checked.
        var input = Convert.FromBase64String(HeightClassesPastTheEnd);
        int width = BitConverter.ToInt32(input, 0), height = BitConverter.ToInt32(input, 4), globals = BitConverter.ToInt32(input, 8);
        Assert.Equal(84, globals); // one segment: an 11-byte header and 73 bytes of data
        const int Pairs = 100_000;
        var padded = new byte[globals + 2 * Pairs];
        input.AsSpan(12, globals).CopyTo(padded);
        BinaryPrimitives.WriteInt32BigEndian(padded.AsSpan(7), 73 + 2 * Pairs);
        for (int i = globals; i < padded.Length; i += 2) (padded[i], padded[i + 1]) = (0xFF, 0x7F);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ex = Record.Exception(() => Bounded(() => Jbig2Decoder.Decode(input[(12 + globals)..], padded, width, height)));
        Assert.True(ex is null or InvalidDataException, ex?.ToString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Refined_instance_of_a_huffman_aggregate_with_damaged_data_fails_cleanly()
    {
        var input = Convert.FromBase64String(RefinedAggregateInstance);
        int width = BitConverter.ToInt32(input, 0), height = BitConverter.ToInt32(input, 4);
        Assert.Equal(0, BitConverter.ToInt32(input, 8));
        var ex = Record.Exception(() => Bounded(() => Jbig2Decoder.Decode(input[12..], null, width, height)));
        Assert.Null(ex);
    }

    [Fact]
    public void Refined_instance_of_a_huffman_aggregate_renders_through_pdf_to_image()
    {
        var input = Convert.FromBase64String(RefinedAggregateInstance);
        int width = BitConverter.ToInt32(input, 0), height = BitConverter.ToInt32(input, 4);
        var damaged = JpxJbig2Tests.BuildPdf(width, height, $"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} " +
            "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode", input[12..], null);
        Assert.NotEmpty(Bounded(() => PdfToImage.ConvertPage(damaged, 0, new ImageOptions { Dpi = 72 })));

        // The same kind of dictionary written as the standard says decodes to the symbol it describes.
        var valid = JpxJbig2Tests.BuildPdf(16, 8, "<< /Type /XObject /Subtype /Image /Width 16 /Height 8 " +
            "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode", JpxJbig2Tests.HuffmanAggregateWithRefinedInstance(), null);
        Assert.NotEmpty(PdfToImage.ConvertPage(valid, 0, new ImageOptions { Dpi = 72 }));
        var img = PdfRenderer.Open(valid).RenderPage(0, new ImageOptions { Dpi = 72 });
        Assert.Equal((16, 8), (img.Width, img.Height));
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 16; x++)
            Assert.True(JpxJbig2Tests.HuffmanAggregatePixel(x, y) == img.Rgba[(y * 16 + x) * 4] < 128, $"Pixel {x},{y}");
    }

    [Fact]
    public void Refined_symbols_do_not_copy_the_symbol_list()
    {
        // A dictionary of 65,536 empty symbols, then one with refinement and aggregation whose 16,384 new symbols each
        // refine one of them. Every new symbol used to copy the list of all symbols before it, 26 GB in all, which the
        // work budget did not count.
        const int inputCount = 1 << 16, newCount = 1 << 14, codeLength = 17;
        var input = new Jbig2TestStreams.Bits().Huffman(Jbig2TestStreams.B4, 1);
        for (int i = 0; i < inputCount; i++) input.Huffman(Jbig2TestStreams.B2, 0);
        input.Oob(Jbig2TestStreams.B2).Huffman(Jbig2TestStreams.B1, 0).Align()
            .Huffman(Jbig2TestStreams.B1, 0).Huffman(Jbig2TestStreams.B1, inputCount);
        var refined = new Jbig2TestStreams.Bits().Huffman(Jbig2TestStreams.B4, 1);
        for (int i = 0; i < newCount; i++)
        {
            refined.Huffman(Jbig2TestStreams.B2, 0).Huffman(Jbig2TestStreams.B1, 1).Write(i, codeLength)
                .Huffman(Jbig2TestStreams.B15, 0).Huffman(Jbig2TestStreams.B15, 0).Huffman(Jbig2TestStreams.B1, 0).Align();
        }
        refined.Oob(Jbig2TestStreams.B2).Huffman(Jbig2TestStreams.B1, inputCount + newCount);
        var stream = Jbig2TestStreams.Segment(1, Jbig2TestStreams.SymbolDictionary, Array.Empty<int>(),
                Jbig2TestStreams.U16(0x0001).Concat(Jbig2TestStreams.U32(inputCount)).Concat(Jbig2TestStreams.U32(inputCount))
                    .Concat(input.ToArray()).ToArray())
            .Concat(Jbig2TestStreams.Segment(2, Jbig2TestStreams.SymbolDictionary, new[] { 1 },
                Jbig2TestStreams.U16(0x1003).Concat(Jbig2TestStreams.U32(0)).Concat(Jbig2TestStreams.U32(newCount))
                    .Concat(refined.ToArray()).ToArray()))
            .ToArray();

        long allocated = Bounded(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Jbig2Decoder.Decode(stream, null, 16, 16);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
        Assert.True(allocated < 32 << 20, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Repeated_references_to_a_symbol_dictionary_are_bounded()
    {
        // A text region that refers 65,535 times to a dictionary of 16,384 symbols, 76 KB in all. The referred
        // dictionaries are concatenated, so this asks for a billion input symbols: the list of them took 17 GB and let
        // OutOfMemoryException escape after 39 s.
        var stream = RepeatedReferences(1 << 14, ushort.MaxValue, regions: 1);
        Assert.InRange(stream.Length, 70_000, 80_000);
        var (rows, allocated) = Bounded(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var decoded = Jbig2Decoder.Decode(stream, null, 16, 16);
            return (decoded, GC.GetAllocatedBytesForCurrentThread() - before);
        });
        Assert.True(allocated < 32 << 20, $"Allocated {allocated:N0} bytes");
        Assert.Equal(Enumerable.Repeat((byte)0xFF, 2 * 16).ToArray(), rows); // the page as far as it was decoded: white

        var pdf = JpxJbig2Tests.BuildPdf(16, 16, "<< /Type /XObject /Subtype /Image /Width 16 /Height 16 " +
            "/ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /JBIG2Decode", stream, null);
        Assert.NotEmpty(Bounded(() => PdfToImage.ConvertPage(pdf, 0, new ImageOptions { Dpi = 72 })));
    }

    [Fact]
    public void Referred_symbols_are_charged_to_the_work_budget()
    {
        // Two thousand text regions that each refer 64 times to a dictionary of 65,536 symbols: each one's input symbols,
        // four million, stay within the bound, but gathering them all used to copy 64 GB of references.
        var stream = RepeatedReferences(1 << 16, 64, regions: 2000);
        long allocated = Bounded(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.NotNull(Jbig2Decoder.Decode(stream, null, 16, 16));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        });
        Assert.True(allocated < 1L << 30, $"Allocated {allocated:N0} bytes");
    }

    [Fact]
    public void Repeated_references_to_a_symbol_dictionary_each_add_its_symbols()
    {
        // The referred dictionaries are concatenated in order (7.4.3.2), so a text region that refers twice to a dictionary
        // of two symbols has four, and symbol ID 3 is the second symbol of the second copy.
        var dict = Jbig2TestStreams.U16(0x0001).Concat(Jbig2TestStreams.U32(2)).Concat(Jbig2TestStreams.U32(2))
            .Concat(new Jbig2TestStreams.Bits()
                .Huffman(Jbig2TestStreams.B4, 1) // height 1
                .Huffman(Jbig2TestStreams.B2, 1).Huffman(Jbig2TestStreams.B2, 1).Oob(Jbig2TestStreams.B2) // widths 1 and 2
                .Huffman(Jbig2TestStreams.B1, 0).Align().Bytes(new byte[] { 0b01100000 }) // the first white, the second black
                .Huffman(Jbig2TestStreams.B1, 0).Huffman(Jbig2TestStreams.B1, 2)
                .ToArray())
            .ToArray();
        // A Huffman-coded text region of one instance of symbol 3, with a code table that gives each of the four symbols
        // a two-bit code.
        var placement = new Jbig2TestStreams.Bits();
        for (int i = 0; i < 35; i++) placement.Write(i == 2 ? 1 : 0, 4);
        placement.Write(0, 1).Write(0, 1).Write(0, 1).Write(0, 1).Align()
            .Huffman(Jbig2TestStreams.B11, 1).Huffman(Jbig2TestStreams.B11, 1).Huffman(Jbig2TestStreams.B6, 0)
            .Write(3, 2).Oob(Jbig2TestStreams.B8);
        var region = Jbig2TestStreams.U32(4).Concat(Jbig2TestStreams.U32(1)).Concat(Jbig2TestStreams.U32(0)).Concat(Jbig2TestStreams.U32(0))
            .Append((byte)0).Concat(Jbig2TestStreams.U16(0x0011)).Concat(Jbig2TestStreams.U16(0)).Concat(Jbig2TestStreams.U32(1))
            .Concat(placement.ToArray()).ToArray();
        var stream = Jbig2TestStreams.Segment(0, Jbig2TestStreams.PageInformation, Array.Empty<int>(), Jbig2TestStreams.PageInfo(8, 1))
            .Concat(Jbig2TestStreams.Segment(1, Jbig2TestStreams.SymbolDictionary, Array.Empty<int>(), dict))
            .Concat(Jbig2TestStreams.Segment(2, Jbig2TestStreams.ImmediateTextRegion, new[] { 1, 1 }, region))
            .ToArray();
        Assert.Equal(new byte[] { 0b00111111 }, Jbig2Decoder.Decode(stream, null, 8, 1));
    }

    // jbig2, nightly fuzz run 70 (fuzzer framing): a text region whose refined symbol instance makes a symbol 15 pixels
    // wide by -15 pixels and 1.7 billion pixels high. The refined bitmap of no width held no pixels and was charged
    // nothing, but the refinement still looped over each of its rows, which took seconds for each such region.
    private const string RefinedInstanceOfNoWidth =
        "oAAAAGQAAABUAAAAAAAAAQAAAAAAAEkEAAP/AAAABwAAAAc/ujOXOp1/yECVwTSzWpzd/aLfvX5cln5BQxJHnOmfHn+8wB2bxSk4UrRnB9FOoHKCQ5u1QMklsJhwRP+sAAAAAjAAAQAAABMAAACgAAAAZAAAAAAAAAAAAAAAAAAAAwYgAQEAAAA/AAAAoAAAAGQAAAAAAAAAAAAAEv////8AAAAJnlk3+oCuWuzYpSZDaAAAAA==";

    [Fact]
    public void Rows_of_a_refined_instance_of_no_width_are_charged_to_the_work_budget()
    {
        var input = Convert.FromBase64String(RefinedInstanceOfNoWidth);
        int width = BitConverter.ToInt32(input, 0), height = BitConverter.ToInt32(input, 4), globals = BitConverter.ToInt32(input, 8);
        var dictionary = input[12..(12 + globals)];
        Assert.Null(Record.Exception(() => Bounded(() => Jbig2Decoder.Decode(input[(12 + globals)..], dictionary, width, height))));

        // The stream is the page information segment (30 bytes) and the text region segment, whose data runs to the end of
        // the input. Repeated with its true length, the region takes far longer than the time bound when its rows are free.
        int page = 12 + globals + 30;
        var region = input[page..];
        BinaryPrimitives.WriteUInt32BigEndian(region.AsSpan(8), (uint)(region.Length - 12));
        var stream = input[(12 + globals)..page].Concat(Enumerable.Repeat(region, 16).SelectMany(r => r)).ToArray();
        Assert.Null(Record.Exception(() => Bounded(() => Jbig2Decoder.Decode(stream, dictionary, width, height))));
    }

    /// <summary>
    /// A page, a Huffman-coded dictionary of <paramref name="symbols"/> empty symbols, then <paramref name="regions"/>
    /// text regions of no width that each refer to it <paramref name="references"/> times. A region of no width is skipped
    /// once its input symbols are gathered.
    /// </summary>
    private static byte[] RepeatedReferences(int symbols, int references, int regions)
    {
        var input = new Jbig2TestStreams.Bits().Huffman(Jbig2TestStreams.B4, 1);
        for (int i = 0; i < symbols; i++) input.Huffman(Jbig2TestStreams.B2, 0);
        input.Oob(Jbig2TestStreams.B2).Huffman(Jbig2TestStreams.B1, 0).Align()
            .Huffman(Jbig2TestStreams.B1, 0).Huffman(Jbig2TestStreams.B1, symbols);
        var stream = new List<byte>();
        stream.AddRange(Jbig2TestStreams.Segment(0, Jbig2TestStreams.PageInformation, Array.Empty<int>(), Jbig2TestStreams.PageInfo(16, 16)));
        stream.AddRange(Jbig2TestStreams.Segment(1, Jbig2TestStreams.SymbolDictionary, Array.Empty<int>(),
            Jbig2TestStreams.U16(0x0001).Concat(Jbig2TestStreams.U32(symbols)).Concat(Jbig2TestStreams.U32(symbols))
                .Concat(input.ToArray()).ToArray()));
        var region = new byte[17 + 2 + 4]; // a region of no size, arithmetic-coded, with no instances
        var refs = Enumerable.Repeat(1, references).ToArray();
        for (int i = 0; i < regions; i++) stream.AddRange(Jbig2TestStreams.Segment(2 + i, Jbig2TestStreams.ImmediateTextRegion, refs, region));
        return stream.ToArray();
    }
}

/// <summary>
/// JPEG 2000 files whose box and segment lengths overflow when added to a position, or whose palette depths overflow a
/// shift: a wrapped box length sent the box reader back into the header box, which recursed until the stack overflowed
/// and ended the process, and the others threw exceptions that the decoder's callers do not expect.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class JpxLengthTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "codecs", name));

    // The signature box, then a header box running to the end that holds a free box whose 64-bit length is
    // 0x7FFFFFFFFFFFFFF8: added to its position, it wraps around to the header box.
    private const string WrappedHeaderBox = "0000000c6a5020200d0a870a000000006a70326800000001667265657ffffffffffffff800000000000000000000000000000000";

    private static readonly byte[] Signature = Convert.FromHexString("0000000c6a5020200d0a870a");

    [Fact]
    public void Wrapped_box_length_does_not_recurse()
    {
        Assert.Null(Decode(Convert.FromHexString(WrappedHeaderBox)));
    }

    [Fact]
    public void Deeply_nested_header_boxes_do_not_overflow_the_stack()
    {
        // 200,000 header boxes, each running to the end of the one around it.
        var data = Cat(Signature, Repeat(Cat(Be32(0), Ascii("jp2h")), 200_000));
        Assert.Null(Decode(data));
    }

    [Theory]
    [InlineData(WrappedHeaderBox)]
    [InlineData(null)]
    public async Task Pdf_with_a_recursive_jpx_image_renders(string? hex)
    {
        var jpx = hex != null ? Convert.FromHexString(hex) : Cat(Signature, Repeat(Cat(Be32(0), Ascii("jp2h")), 200_000));
        var pdf = new FixturePdf();
        int image = pdf.AddStream("/Type /XObject /Subtype /Image /Width 1 /Height 1 /Filter /JPXDecode", jpx);
        var bytes = pdf.Build(4, 4, "q 4 0 0 4 0 0 cm /Im Do Q", $"/XObject << /Im {image} 0 R >>");
        var png = await Task.Run(() => PdfToImage.ConvertPage(bytes)).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotEmpty(png);
    }

    [Fact]
    public void Wrapped_component_mapping_box_length_fails_cleanly()
    {
        // A cmap box at offset 12 whose 64-bit length makes its end, once wrapped, fall before its start.
        const int pos = 12;
        ulong length = 0x8000000000000000UL - pos + 4;
        var data = Cat(Signature, Be32(1), Ascii("cmap"), Be64(length), new byte[8], Box("jp2c", Codestream()));
        Assert.Null(Decode(data));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(96)]
    [InlineData(128)]
    public void Palette_deeper_than_38_bits_is_ignored(int bits)
    {
        // Such a column used to make the scale (1 << bits) - 1 wrap to 0 and divide by zero. Without the palette the
        // component itself is the image.
        var img = Decode(PalettedJp2(bits, 2, i => i));
        Assert.NotNull(img);
        Assert.Equal(1, img!.Components);
        Assert.Equal((61, 47), (img.Width, img.Height));
    }

    [Theory]
    [InlineData(12)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(38)]
    public void Deep_palette_columns_scale_to_8_bits(int bits)
    {
        // Entry i holds the smallest value of its depth that scales to i, so the image is the first component, whose
        // samples are the palette indexes. A 32-bit column used to divide by zero, and from 24 bits on the scaling
        // overflowed.
        long max = (1L << bits) - 1;
        var img = Decode(PalettedJp2(bits, 256, i => (i * max + 254) / 255));
        Assert.NotNull(img);
        Assert.Equal((61, 47, 1), (img!.Width, img.Height, img.Components));
        var reference = Decode(Fixture("jpx-lossless.jp2"))!;
        for (int i = 0; i < img.Data.Length; i++) Assert.Equal(reference.Data[i * 3], img.Data[i]);
    }

    [Fact]
    public void Palette_index_of_a_deep_component_does_not_overflow()
    {
        // The palette index of a 28-bit component used to be recovered in int arithmetic, which overflowed to a
        // negative index. Such an index is past the palette's 256 entries, so it maps to 0 like any other.
        var jp2 = PalettedJp2(8, 256, i => i);
        int ssiz = IndexOf(jp2, 0xFF, 0x51) + 40;
        jp2[ssiz] = 27;
        Assert.NotNull(Decode(jp2));
    }

    [Theory]
    [InlineData(0x7FFFFFFCu)]
    [InlineData(0x7FFFFFFFu)]
    public void Packed_header_length_near_the_maximum_fails_cleanly(uint nppm)
    {
        // A PPM segment whose first tile-part length, added to its position, overflows: the part takes what is left.
        var cs = Codestream();
        int sot = IndexOf(cs, 0xFF, 0x90);
        var ppm = Segment(0xFF60, Cat(new byte[] { 0 }, Be32(nppm), new byte[] { 0x80, 0, 0, 0 }));
        Assert.NotNull(Decode(Cat(cs[..sot], ppm, cs[sot..])));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Empty_component_quantization_at_the_end_of_the_data_fails_cleanly(int index)
    {
        // An empty QCC segment takes its component index from the byte after it, which here does not exist: after the
        // tile-parts in place of the end marker, or right after the main header. Without tile-parts there is no image.
        var cs = Codestream();
        int end = index == 0 ? cs.Length - 2 : IndexOf(cs, 0xFF, 0x90);
        var image = Decode(Cat(cs[..end], Segment(0xFF5D, Array.Empty<byte>())));
        Assert.Equal(index == 0, image != null);
    }

    [Fact]
    public async Task Image_that_outgrows_its_decode_budget_fails_cleanly()
    {
        // One tile 61 samples wide and 1,638,447 tall: within the pixel limit, but its three components need 300 MB of
        // planes, 1.2 GB of coefficients and millions of code-blocks. The code-blocks were charged to the budget only
        // once they were built, and without a render's budget nothing stopped them: the decoder allocated 3.4 GB over
        // 30 s. The image's own budget, charged before each allocation, now stops it at the coefficients.
        var cs = Codestream();
        int siz = IndexOf(cs, 0xFF, 0x51);
        BinaryPrimitives.WriteInt32BigEndian(cs.AsSpan(siz + 10), 1_638_447); // Ysiz
        BinaryPrimitives.WriteInt32BigEndian(cs.AsSpan(siz + 22), 64); // XTsiz
        BinaryPrimitives.WriteInt32BigEndian(cs.AsSpan(siz + 26), 1_638_447); // YTsiz
        var (error, allocated) = await Task.Run(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var error = Record.Exception(() => PdfPecker.Rendering.Images.JpxDecoder.Decode(cs));
            return (error, Allocated: GC.GetAllocatedBytesForCurrentThread() - before);
        }).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.IsType<InvalidDataException>(error);
        Assert.True(allocated < 400L << 20, $"Allocated {allocated:N0} bytes");
    }

    [Theory]
    [InlineData(47)]
    [InlineData(1_572_911)]
    public void Codestream_without_tile_parts_decodes_to_nothing(int height)
    {
        // Fuzz run 111: a main header for an image 61 samples wide and 1,572,911 tall, within the pixel limit, and no
        // tile-part. It decoded to a blank image of that size, which took seconds to compose and to extract as a PNG.
        var cs = Codestream();
        int siz = IndexOf(cs, 0xFF, 0x51);
        BinaryPrimitives.WriteInt32BigEndian(cs.AsSpan(siz + 10), height); // Ysiz
        int sot = IndexOf(cs, 0xFF, 0x90);
        Assert.Null(Decode(Cat(cs[..sot], new byte[] { 0xFF, 0xD9 })));
        Assert.Null(Decode(cs[..sot]));
    }

    [Theory]
    [InlineData(47, true)]
    [InlineData(32 * 200, true)]
    [InlineData(32 * 200 + 1, false)]
    [InlineData(1_572_911, false)]
    public void Codestream_with_tile_parts_for_almost_none_of_its_tiles_decodes_to_nothing(int height, bool decodes)
    {
        // Fuzz run 139: a main header for an image 61 samples wide and 1,572,911 tall in 33,466 tiles, and a tile-part
        // for one of them. The rest of the image was blank, and composing and extracting it as a PNG took seconds. The
        // fixture's four tiles of 32 x 32 still decode while they are at least one in a hundred of the image's tiles.
        var cs = Codestream();
        int siz = IndexOf(cs, 0xFF, 0x51);
        BinaryPrimitives.WriteInt32BigEndian(cs.AsSpan(siz + 10), height); // Ysiz
        var image = Decode(cs);
        Assert.Equal(decodes, image != null);
    }

    private static PdfPecker.Rendering.Images.JpxImage? Decode(byte[] data)
    {
        var task = Task.Run(() => PdfPecker.Rendering.Images.JpxDecoder.Decode(data));
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "decoding did not finish in time");
        return task.Result;
    }

    /// <summary>The codestream of the lossless fixture: a 61x47 RGB image in one tile-part.</summary>
    private static byte[] Codestream()
    {
        var jp2 = Fixture("jpx-lossless.jp2");
        int at = IndexOf(jp2, (byte)'j', (byte)'p', (byte)'2', (byte)'c');
        int length = BinaryPrimitives.ReadInt32BigEndian(jp2.AsSpan(at - 4));
        return length == 0 ? jp2[(at + 4)..] : jp2[(at + 4)..(at - 4 + length)];
    }

    /// <summary>A JP2 file whose grey image is the first component mapped through a one-column palette.</summary>
    private static byte[] PalettedJp2(int bits, int entries, Func<long, long> value)
    {
        int bytes = (bits + 7) / 8;
        var values = new byte[entries * bytes];
        for (int i = 0; i < entries; i++)
        {
            long v = value(i);
            for (int k = 0; k < bytes; k++) values[i * bytes + k] = (byte)(v >> (8 * (bytes - 1 - k)));
        }
        var pclr = Box("pclr", Cat(Be16(entries), new byte[] { 1, (byte)(bits - 1) }, values));
        var cmap = Box("cmap", Cat(Be16(0), new byte[] { 1, 0 }));
        var colr = Box("colr", Cat(new byte[] { 1, 0, 0 }, Be32(17)));
        return Cat(Signature, Box("jp2h", Cat(Box("ihdr", new byte[14]), colr, pclr, cmap)), Box("jp2c", Codestream()));
    }

    private static int IndexOf(byte[] data, params byte[] what)
    {
        int at = data.AsSpan().IndexOf(what);
        Assert.True(at > 0);
        return at;
    }

    private static byte[] Box(string type, byte[] body) => Cat(Be32((uint)body.Length + 8), Ascii(type), body);
    private static byte[] Segment(int marker, byte[] body) => Cat(Be16(marker), Be16(body.Length + 2), body);
    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    private static byte[] Repeat(byte[] part, int count) => Enumerable.Repeat(part, count).SelectMany(p => p).ToArray();
    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Be16(int v) => new[] { (byte)(v >> 8), (byte)v };

    private static byte[] Be32(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        return b;
    }

    private static byte[] Be64(ulong v)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        return b;
    }
}

/// <summary>
/// A page that fills shapes with hundreds of distinct tiling patterns, each a page-sized cell: the renderer cached the
/// rendered cell of every pattern for the whole page, so the heap grew by a page of pixels per pattern. The fuzzer
/// found it through an SVG filter whose content filled 300 rectangles with a pattern in object bounding box units.
/// </summary>
[Collection(HostileInputCollection.Name)]
public class PatternTileCacheTests
{
    [Fact]
    public void Distinct_page_sized_patterns_do_not_accumulate()
    {
        const int Size = 1000, Patterns = 150;
        var pdf = new FixturePdf();
        var names = new StringBuilder();
        var content = new StringBuilder();
        for (int i = 0; i < Patterns; i++)
        {
            int p = pdf.AddStream($"/PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 {Size} {Size}] /XStep {Size} /YStep {Size} /Resources << >>",
                $"0 0.5 0 rg 0 0 {Size} {Size} re f");
            names.Append(CultureInfo.InvariantCulture, $"/P{i} {p} 0 R ");
            content.Append(CultureInfo.InvariantCulture, $"/Pattern cs /P{i} scn {i} {i} 10 10 re f\n");
        }
        var bytes = pdf.Build(Size, Size, content.ToString(), $"/Pattern << {names} >>");

        // A cell is 1000 × 1000 pixels, 4 MB, so keeping all 150 of them retains 600 MB.
        long baseline = GC.GetTotalMemory(true), peak = 0;
        using var done = new ManualResetEventSlim();
        var sampler = new Thread(() =>
        {
            while (!done.Wait(20)) peak = Math.Max(peak, GC.GetTotalMemory(true) - baseline);
        });
        sampler.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        RenderedImage img;
        try
        {
            img = PdfRenderer.Open(bytes).RenderPage(0, new ImageOptions { Dpi = 72 }, cts.Token);
        }
        finally
        {
            done.Set();
            sampler.Join();
        }
        FixturePdf.AssertAt(img, Patterns - 5, Patterns - 5, 0, 128, 0);
        Assert.True(peak < 256L << 20, $"the renderer retained {peak >> 20} MB");
    }

    [Theory]
    [InlineData("min=-1e308 max=1e308 step=1e-300")]
    [InlineData("min=1e308 max=-1e308 value=Infinity step=NaN")]
    [InlineData("min=0 max=1 step=1e-320 value=0.3")]
    [InlineData("min=-1.7976931348623157e308 max=1.7976931348623157e308 value=-1e308 step=1e308")]
    public void Slider_attributes_at_the_ends_of_the_double_range_draw_a_slider(string attributes)
    {
        // A slider's fraction and step come from the page's attributes; huge, tiny or non-finite ones must neither
        // throw nor write a number the CSS parser cannot read.
        var pdf = HtmlToPdf.Convert($"<input type=range {attributes}><input type=color value='#12345g'>");
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HostileInputCollection
{
    public const string Name = "Hostile input";
}
