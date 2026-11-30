using System.Net;
using GameHub.Core.Data;
using GameHub.Core.Images;
using GameHub.Core.Metadata;
using GameHub.Core.Models;
using GameHub.Core.Platforms;

namespace GameHub.Core.Tests;

public class ImportFixTests
{
    [Fact]
    public async Task Steam_local_scanner_reads_playtime_from_localconfig()
    {
        using var dir = new TempDir();
        var steam = dir.File("Steam");
        var apps = Path.Combine(steam, "steamapps");
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(apps, "appmanifest_252950.acf"), "\"AppState\" { \"appid\" \"252950\" \"name\" \"Rocket League\" \"StateFlags\" \"4\" \"installdir\" \"rocketleague\" }");
        File.WriteAllText(Path.Combine(apps, "appmanifest_431960.acf"), "\"AppState\" { \"appid\" \"431960\" \"name\" \"Wallpaper Engine\" \"StateFlags\" \"4\" }");
        foreach (var (user, minutes, last) in new[] { ("111", "1500", "1700000000"), ("222", "90", "1710000000") })
        {
            var cfg = Path.Combine(steam, "userdata", user, "config");
            Directory.CreateDirectory(cfg);
            File.WriteAllText(Path.Combine(cfg, "localconfig.vdf"), $$"""
                "UserLocalConfigStore"
                {
                    "Software" { "Valve" { "Steam" { "apps" {
                        "252950" { "LastPlayed" "{{last}}" "Playtime" "{{minutes}}" "Playtime2wks" "10" }
                        "999" { "Playtime" "5" }
                    } } } }
                }
                """);
        }
        var r = await new SteamLocalScanner(new NullRegistry(), steam).ScanAsync(default);
        var g = Assert.Single(r.Games); // Wallpaper Engine não é jogo
        Assert.Equal(1500, g.PlaytimeMinutes); // maior valor entre as contas
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1710000000), g.LastPlayedAt);

        using var env = new TestEnv();
        var svc = new LibraryImportService(env.Games, new GameSourceRepository(env.Db), Array.Empty<IPlatformScanner>());
        svc.Apply(new[] { r });
        var game = env.Games.All().Single();
        Assert.Equal(1500, game.PlatformPlaytimeMinutes);
        Assert.Equal(1500, game.TotalPlaytimeMinutes);
    }

    [Theory]
    [InlineData("Rockstar Games SDK", true)]
    [InlineData("Rockstar Games Social Club", true)]
    [InlineData("Microsoft Visual C++ 2015 Redistributable", true)]
    [InlineData("EA Anti-Cheat", true)]
    [InlineData("Wallpaper Engine", true)]
    [InlineData("Grand Theft Auto V", false)]
    [InlineData("Need for Speed Unbound", false)]
    [InlineData("SDKnight", false)]
    public void Non_game_filter(string name, bool nonGame) => Assert.Equal(nonGame, PlatformFilters.IsNonGame(name));

    [Fact]
    public void Same_install_folder_becomes_one_game_and_old_entries_are_cleaned()
    {
        using var env = new TestEnv();
        var sources = new GameSourceRepository(env.Db);
        var svc = new LibraryImportService(env.Games, sources, Array.Empty<IPlatformScanner>());
        var steamDir = @"C:\Program Files (x86)\Steam\steamapps\common\EA SPORTS FC 26";

        // Como ficou com a versão anterior: duas entradas e um SDK.
        svc.Apply(new[] { new PlatformScanResult("EA app", new[] { new DetectedGame(GameSources.Ea, "{fc26}", "FC 26", steamDir + "\\") }) });
        var sdkId = env.Games.Add(new Game { Title = "Rockstar Games SDK", Source = GameSources.Rockstar });
        sources.Upsert(new GameSourceLink { GameId = sdkId, Source = GameSources.Rockstar, SourceId = "sdk", IsInstalled = true });
        var rated = env.Games.Add(new Game { Title = "Rockstar Games Launcher Thing SDK", Source = GameSources.Rockstar, PersonalRating = 8 });

        var report = svc.Apply(new[]
        {
            new PlatformScanResult(GameSources.Steam, new[] { new DetectedGame(GameSources.Steam, "3405690", "EA SPORTS FC™ 26", steamDir, null, "steam://rungameid/3405690", PlaytimeMinutes: 300) }),
            new PlatformScanResult("EA app", new[] { new DetectedGame(GameSources.Ea, "{fc26}", "FC 26", steamDir + "\\") }),
        });

        var titles = env.Games.All().Select(g => g.Title).OrderBy(t => t).ToList();
        Assert.Equal(new[] { "FC 26", "Rockstar Games Launcher Thing SDK" }, titles); // com nota: não é apagado
        Assert.Equal(1, report.RemovedNonGames);
        var fc = env.Games.All().Single(g => g.Title == "FC 26");
        Assert.Equal(2, sources.ForGame(fc.Id).Count);
        Assert.Equal(300, fc.PlatformPlaytimeMinutes);
        Assert.True(sources.IsIgnored(GameSources.Rockstar, "sdk"));
        _ = rated;

        // Banco antigo com as duas entradas já separadas: a limpeza junta.
        using var env2 = new TestEnv();
        var s2 = new GameSourceRepository(env2.Db);
        var a = env2.Games.Add(new Game { Title = "FC 26", Source = GameSources.Ea });
        var b = env2.Games.Add(new Game { Title = "EA SPORTS FC 26", Source = GameSources.Steam, SourceId = "3405690" });
        s2.Upsert(new GameSourceLink { GameId = a, Source = GameSources.Ea, SourceId = "{fc26}", InstallDir = steamDir, IsInstalled = true });
        s2.Upsert(new GameSourceLink { GameId = b, Source = GameSources.Steam, SourceId = "3405690", InstallDir = steamDir + "\\", IsInstalled = true });
        var r2 = new LibraryImportService(env2.Games, s2, Array.Empty<IPlatformScanner>()).Apply(Array.Empty<PlatformScanResult>());
        Assert.Equal(1, r2.Merged);
        var only = Assert.Single(env2.Games.All());
        Assert.Equal(b, only.Id); // fica a entrada da Steam
        Assert.Equal(2, s2.ForGame(b).Count);
    }

    [Theory]
    [InlineData("FC 26", "EA SPORTS FC 26", true)]
    [InlineData("FC 26", "EA SPORTS FC 25", false)]
    [InlineData("Rainbow Six Siege", "Tom Clancy's Rainbow Six® Siege", true)]
    [InlineData("Rainbow Six Siege", "Tom Clancy's Rainbow Six® Siege X", false)] // "X" pode ser sequência: na dúvida, não arrisca
    [InlineData("Fortnite", "Fortnite", true)]
    [InlineData("Dead by Daylight", "Dead Island 2", false)]
    [InlineData("Hades", "Hades II", false)]
    public void Same_game_matching(string a, string b, bool same) => Assert.Equal(same, LibraryEnricher.SameGame(a, b));

    [Fact]
    public async Task Enricher_uses_steam_id_downloads_art_and_keeps_name()
    {
        using var env = new TestEnv();
        var sources = new GameSourceRepository(env.Db);
        var fake = new FakeHttp(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/appdetails") return FakeHttp.Json(MetadataTests.SteamDetails);
            if (path == "/api/storesearch/") return FakeHttp.Json("""{"total":0,"items":[]}""");
            if (path.Contains("_2x")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            return FakeHttp.Bytes(Png.OnePixel);
        });
        var http = fake.Client();
        var metadata = new MetadataService(new IMetadataProvider[] { new SteamStoreProvider(http) });
        var images = new ImageCache(http, env.Paths.ImagesDir);
        var enricher = new LibraryEnricher(env.Games, sources, metadata, images) { DelayBetweenGames = TimeSpan.Zero };

        var id = env.Games.Add(new Game { Title = "Cyberpunk", Source = GameSources.Steam, SourceId = "1091500", PersonalRating = 9 });
        var other = env.Games.Add(new Game { Title = "Jogo Que Não Existe", Source = GameSources.Epic });
        var report = await enricher.EnrichAsync(enricher.Pending());

        Assert.Equal(1, report.Completed);
        Assert.Equal(1, report.NotFound);
        var g = env.Games.Get(id)!;
        Assert.Equal("Cyberpunk", g.Title);         // nome mantido
        Assert.Equal(9, g.PersonalRating);          // nada pessoal muda
        Assert.Equal("Steam", g.MetadataProvider);
        Assert.NotNull(g.CoverPath);
        Assert.True(File.Exists(g.CoverPath));
        Assert.NotNull(g.BackgroundPath);
        Assert.NotEmpty(g.Genres);
        Assert.Null(env.Games.Get(other)!.CoverPath);
        Assert.DoesNotContain(fake.Requests, r => r.RequestUri!.AbsolutePath.Contains("_2x")); // capa normal deu certo antes
        Assert.Single(enricher.Pending()); // só o que não foi achado
    }
}
