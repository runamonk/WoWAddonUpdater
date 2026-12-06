namespace WoWAddonUpdater.Tests;

public sealed class PickTests
{
    private static readonly DateTime Day = new(2026, 1, 1);

    private static readonly CurseFile[] Files =
    [
        new(5, "v13.0.0-alpha", "x", Day.AddDays(5), 3, ["1.60.1"]),
        new(4, "v12.19.0-beta", "x", Day.AddDays(4), 2, ["1.60.1"]),
        new(3, "v12.18.1 retail", "x", Day.AddDays(3), 1, ["11.2.7"]),
        new(2, "v12.18.0", "Questie-v12.18.0.zip", Day.AddDays(2), 1, ["1.60.1", "1.15.8"]),
        new(1, "v12.17.0", "x", Day.AddDays(1), 1, ["1.15.8"])
    ];

    [Theory]
    [InlineData("1.60.1.71309", 2)] // Newest release made for this game.
    [InlineData("11.2.7", 3)]
    [InlineData(null, 3)]           // Game unknown: newest release.
    [InlineData("4.4.2", 3)]        // Nothing made for it: newest release.
    public void PicksTheNewestReleaseForTheGame(string? game, long expected) =>
        Assert.Equal(expected, CurseForge.Pick(Files, game)?.Id);

    [Fact]
    public void BetasOnlyWhenThereAreNoReleases() =>
        Assert.Equal(4, CurseForge.Pick(Files.Where(f => f.ReleaseType != 1), "1.60.1")?.Id);

    [Fact]
    public void NeverAlphas() =>
        Assert.Null(CurseForge.Pick(Files.Where(f => f.ReleaseType == 3), "1.60.1"));

    [Theory]
    [InlineData("1.60.1.71309", 16001)]
    [InlineData("1.15.9.71313", 11509)]
    [InlineData("11.2.7.63000", 110207)]
    [InlineData(null, null)]
    public void GameVersionGivesTheTocInterface(string? version, int? expected) =>
        Assert.Equal(expected, new WowFlavor("_x_", version).Interface);

    [Theory]
    [InlineData("https://www.curseforge.com/wow/addons/daylightui", "daylightui")]
    [InlineData("https://www.curseforge.com/wow/addons/DaylightUI/files/all?page=1&pageSize=20", "daylightui")]
    [InlineData("https://www.curseforge.com/wow/addons/weakauras-2/files/10069294", "weakauras-2")]
    [InlineData("krowi-world-map-buttons", "krowi-world-map-buttons")]
    [InlineData("https://www.curseforge.com/projects/1712997", null)]
    [InlineData("https://www.curseforge.com/", null)]
    public void SlugComesFromThePageLink(string input, string? expected) =>
        Assert.Equal(expected, CurseForge.SlugFrom(input));
}
