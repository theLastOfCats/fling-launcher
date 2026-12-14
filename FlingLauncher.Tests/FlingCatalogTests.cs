using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class FlingCatalogTests
{
    const string IndexHtml = """
        <!DOCTYPE html>
        <html><body>
        <div class="site">
          <div class="az-listing">
            <div class="letter-section" id="letter-s">
              <h2>S</h2>
              <ul class="az-columns">
                <li><a href="https://flingtrainer.com/trainer/sid-meiers-civilization-vi-trainer/">Sid Meier's Civilization VI</a></li>
                <li><a href="https://flingtrainer.com/trainer/civilization-vi-test-build/">Civilization VI Test Build</a></li>
                <li><a href="https://flingtrainer.com/trainer/portal-2-trainer/">Portal 2 Trainer</a></li>
                <li><a href="https://flingtrainer.com/trainer/12345/">Legacy numeric slug</a></li>
              </ul>
            </div>
            <div class="letter-section" id="letter-t">
              <ul class="az-columns">
                <li><a href="https://flingtrainer.com/trainer/portal-2-trainer/">Portal 2 duplicated</a></li>
              </ul>
            </div>
          </div>
        </div>
        </body></html>
        """;

    static List<CatalogEntry> Index() => FlingCatalog.ParseIndex(IndexHtml);

    [Fact]
    public void Parses_the_az_listing_structure_and_dedups_urls()
    {
        var entries = Index();

        Assert.Equal(4, entries.Count);
        Assert.Contains(entries, e => e.Title == "Sid Meier's Civilization VI"
            && e.Slug == "sid-meiers-civilization-vi-trainer"
            && e.PageUrl.ToString() == "https://flingtrainer.com/trainer/sid-meiers-civilization-vi-trainer/");
        Assert.Contains(entries, e => e.Slug == "12345");
        Assert.Equal(1, entries.Count(e => e.Slug == "portal-2-trainer"));
    }

    [Fact]
    public void Exact_normalized_title_ranks_first()
    {
        var entries = Index();

        var byCase = FlingCatalog.Search(entries, "SID MEIER'S CIVILIZATION VI");
        var hit = Assert.Single(byCase);
        Assert.Equal("Sid Meier's Civilization VI", hit.Title);

        var byPunctuation = FlingCatalog.Search(entries, "Sid Meier’s: Civilization VI!");
        Assert.Equal("Sid Meier's Civilization VI", Assert.Single(byPunctuation).Title);
    }

    [Fact]
    public void Near_match_titles_fall_back_to_token_matching_in_key_order()
    {
        var entries = Index();

        var results = FlingCatalog.Search(entries, "civilization vi");

        Assert.Equal(2, results.Count);
        Assert.Equal("Civilization VI Test Build", results[0].Title);
        Assert.Equal("Sid Meier's Civilization VI", results[1].Title);
        Assert.DoesNotContain(results, r => r.Slug == "portal-2-trainer");
    }

    [Fact]
    public void Trailing_trainer_is_stripped_from_title_keys()
    {
        Assert.Equal("portal 2", FlingCatalog.SearchKey("Portal 2 Trainer"));
        Assert.Equal("portal 2 trainer edition", FlingCatalog.SearchKey("Portal 2 Trainer Edition"));
        Assert.Equal("trainer portal", FlingCatalog.SearchKey("Trainer Portal"));

        var results = FlingCatalog.Search(Index(), "portal 2 trainer");
        Assert.Equal("Portal 2 Trainer", results.Single().Title);
    }

    [Fact]
    public void Empty_query_returns_no_results()
    {
        Assert.Empty(FlingCatalog.Search(Index(), ""));
        Assert.Empty(FlingCatalog.Search(Index(), "   "));
    }

    [Fact]
    public void No_match_is_an_ordinary_empty_result_not_a_format_error()
    {
        Assert.Empty(FlingCatalog.Search(Index(), "no such game anywhere"));
    }

    [Fact]
    public void Missing_listing_container_is_a_format_error()
    {
        Assert.Throws<FlingCatalog.CatalogFormatException>(() =>
            FlingCatalog.ParseIndex("<html><body><p>maintenance</p></body></html>"));
    }

    [Fact]
    public void Listing_without_trainer_links_is_a_format_error()
    {
        Assert.Throws<FlingCatalog.CatalogFormatException>(() => FlingCatalog.ParseIndex(
            "<div class=\"az-listing\"><div class=\"letter-section\"></div></div>"));

        Assert.Throws<FlingCatalog.CatalogFormatException>(() => FlingCatalog.ParseIndex(
            """
            <div class="az-listing">
              <a href="https://example.com/trainer/not-fling/">External</a>
              <a href="https://flingtrainer.com/trainer/x/?page=2">Query link</a>
            </div>
            """));
    }

    [Theory]
    [InlineData("https://flingtrainer.com/trainer/some-game/", true)]
    [InlineData("https://flingtrainer.com/trainer/12345/", true)]
    [InlineData("https://flingtrainer.com/trainer/under_score/", true)]
    [InlineData("https://FLINGTRAINER.com/trainer/some-game/", true)]
    [InlineData("https://flingtrainer.com/trainer/some-game", true)]
    [InlineData("http://flingtrainer.com/trainer/some-game/", false)]
    [InlineData("https://flingtrainer.com:8443/trainer/some-game/", false)]
    [InlineData("https://user@flingtrainer.com/trainer/some-game/", false)]
    [InlineData("https://flingtrainer.com/trainer/some-game/?q=1", false)]
    [InlineData("https://flingtrainer.com/trainer/some-game/extra/", false)]
    [InlineData("https://flingtrainer.com/trainer/", false)]
    [InlineData("https://flingtrainer.com/trainers/some-game/", false)]
    [InlineData("https://cdn.flingtrainer.com/trainer/some-game/", false)]
    [InlineData("https://flingtrainer.com/trainer/has%20space/", false)]
    [InlineData("/trainer/some-game/", false)]
    public void Trainer_url_gate_accepts_only_exact_origin_trainer_pages(string href, bool accepted)
    {
        Assert.Equal(accepted, FlingCatalog.TryAcceptTrainerUrl(href, out var pageUrl, out var slug));
        if (!accepted)
        {
            Assert.Null(pageUrl);
            Assert.Null(slug);
            return;
        }
        Assert.NotNull(slug);
        Assert.Equal($"https://flingtrainer.com/trainer/{slug}/", pageUrl!.ToString());
    }

    [Fact]
    public void Results_are_capped_at_the_maximum()
    {
        var entries = Enumerable.Range(0, 35)
            .Select(i => new CatalogEntry($"Test Game {i}",
                new Uri($"https://flingtrainer.com/trainer/test-game-{i}/"), $"test-game-{i}"))
            .ToList();

        var results = FlingCatalog.Search(entries, "test game");

        Assert.Equal(FlingCatalog.MaxMatches, results.Count);
        Assert.Equal(30, results.Count);
    }

    [Fact]
    public void Search_key_collapses_whitespace_and_punctuation()
    {
        Assert.Equal("sid meier s civilization vi", FlingCatalog.SearchKey("  Sid   Meier's\tCivilization\u00a0VI  "));
        Assert.Equal("", FlingCatalog.SearchKey("   "));
    }

    [Fact]
    public void Search_key_strips_trademark_symbols_and_preserves_non_latin_letters()
    {
        Assert.Equal("doom eternal", FlingCatalog.SearchKey("DOOM® Eternal™"));
        Assert.Equal("stray", FlingCatalog.SearchKey("Stray™"));
        Assert.Equal("黒神話 悟空", FlingCatalog.SearchKey("黒神話：悟空"));
    }
}
