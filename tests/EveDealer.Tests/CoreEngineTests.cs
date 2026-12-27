using System.IO.Compression;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using EveDealer.Core.Auth;
using EveDealer.Core.Configuration;
using EveDealer.Core.Models;
using EveDealer.Core.Networking;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using MaoshaPort.Auth;
using Xunit;

namespace EveDealer.Tests;

public sealed class CoreEngineTests
{
    [Fact]
    public void SmeltingUsesTopFivePercentByVolumeAndRequiresBothSidesForSplit()
    {
        OrderLevel[] orders=[new(0,300,1),new(10,1,1),new(12,50,1),new(20,49,1)];
        Assert.Equal(10m,AppraisalService.QuotePrice(orders,false));
        Assert.Equal(11.6m,AppraisalService.QuotePrice(orders,true));
        Assert.Equal(10m,AppraisalService.QuotePrice([new(10,1,1)],true));
        Assert.Null(AppraisalService.QuotePrice([],true));
        Assert.Equal(9m,AppraisalService.QuoteUnit(9,null,"Buy"));
        Assert.Equal(11m,AppraisalService.QuoteUnit(null,11,"Sell"));
        Assert.Equal(10m,AppraisalService.QuoteUnit(9,11,"Split"));
        Assert.Null(AppraisalService.QuoteUnit(9,null,"Split"));
        Assert.Equal(0,AppraisalService.ParseInput("Tritanium\t1,00").Single().Quantity);
        Assert.Equal(0,AppraisalService.ParseInput("Tritanium\t0").Single().Quantity);
    }

    [Theory]
    [InlineData(99,0,99,0)]
    [InlineData(100,1,0,362)]
    [InlineData(250,2,50,725)]
    public void Preview96RefiningOnlyConsumesWholeBatches(long qty, long batches, long left, long produced)
    {
        var recipe = new IndustryStore.RefiningRecipe(true,100,[(34,400)]);
        var rates = RefiningRates.Calculate(RefiningRates.Facility(5.5m,2,1.12m),5,5,5,5,1.04m);
        var result = recipe.Process(qty,rates);
        Assert.Equal((batches,left,90.628105568m),(result.Batches,result.Leftover,result.Rate));
        Assert.Equal(qty, result.Batches * recipe.Portion + result.Leftover);
        Assert.Equal(produced,result.Products.Sum(x => x.Quantity));
        Assert.Equal(220,Assert.Single((recipe with {IsOre=false}).Process(100,rates).Products).Quantity);
        Assert.Equal(380,Assert.Single((recipe with {Gas=true}).Process(100,rates).Products).Quantity);
        Assert.Throws<InvalidDataException>(() => (recipe with {Portion=0}).Process(100,rates));
        Assert.Throws<ArgumentOutOfRangeException>(() => recipe.Process(-1,rates));
    }

    [Fact]
    public void RefineryModifiersAndWholePortionsMatchSde()
    {
        RefiningRates Tatara(decimal security) =>
            RefiningRates.Calculate(RefiningRates.Facility(5.5m, 2, security), 5, 5, 5, 5, 1.04m);
        Assert.Equal(80.9179514m, Tatara(1m).Ore);
        Assert.Equal(85.773028484m, Tatara(1.06m).Ore);
        var perfect = Tatara(1.12m);
        Assert.Equal(62.6248m, RefiningRates.Facility(5.5m, 2, 1.12m));
        Assert.Equal(90.628105568m, perfect.Ore);
        Assert.Equal(55m, perfect.Scrap);
        Assert.Equal(51m, RefiningRates.Facility(2m, 0, 1.12m));
        Assert.Equal(54.06m, RefiningRates.Facility(0m, 1, 1.06m));
        Assert.Equal(47.5m, RefiningRates.Calculate(50m, 0, 0, 0, 0, 1m, 0m).Ore);
        Assert.Equal(69.575m, RefiningRates.Calculate(50m, 5, 5, 5, 0, 1m).Ore);
        Assert.Equal(725, RefiningRates.Output(400, 250 / 100, perfect.Ore));
        Assert.Equal(0, RefiningRates.Output(400, 99 / 100, perfect.Ore));
        Assert.Throws<ArgumentException>(() => RefiningRates.Calculate(50m, 6, 0, 0, 0, 1m));
    }

    [Fact]
    public void TradeMatch_MultiTierWithSlippageTaxAndFreight_CalculatesExactProfit()
    {
        var asks = new List<OrderLevel>
        {
            new(100.0, 10, 1),
            new(110.0, 10, 1)
        };
        var bids = new List<OrderLevel>
        {
            new(150.0, 15, 1)
        };
        var p = new TradeParams
        {
            Cash = 10_000,
            Cargo = 100,
            SalesTaxPercent = 2.0,
            SlippagePercent = 1.0,
            FreightPerM3 = 2.0
        };

        var res = TradeEngine.Match(asks, bids, unitVolume: 1.0, p);
        Assert.NotNull(res);
        Assert.Equal(15, res!.Quantity);

        // Tier 1: 10 units @ cost = 100*1.01 + 2 = 103.0
        // Tier 2: 5 units  @ cost = 110*1.01 + 2 = 113.1
        // Bid net = 150 * 0.99 * 0.98 = 145.53
        var expectedCost = 10 * 103.0 + 5 * 113.1;
        var expectedNet = 10 * (145.53 - 103.0) + 5 * (145.53 - 113.1);
        Assert.InRange(Math.Abs(res.TotalCost - expectedCost), 0, 1e-6);
        Assert.InRange(Math.Abs(res.NetProfit - expectedNet), 0, 1e-6);
        Assert.Equal(15.0, res.TotalVolume, 6);
    }

    [Fact]
    public void TradeMatch_RespectsBidMinVolume_RollsBackPartialFill()
    {
        var asks = new List<OrderLevel> { new(100.0, 5, 1) };
        var bids = new List<OrderLevel> { new(200.0, 20, 10) }; // requires at least 10
        var p = new TradeParams { Cash = 100_000, Cargo = 1000, SlippagePercent = 0, SalesTaxPercent = 0 };

        var res = TradeEngine.Match(asks, bids, 1.0, p);
        Assert.Null(res);
    }

    [Fact]
    public void OrderDepth_MergesSamePriceAndComputesCumulativeWeightedAverage()
    {
        // 与旧版验收规程一致的经典用例：7 件 @ 2 ISK + 10 件 @ 3 ISK => 累计 17 件、44 ISK、均价 2.5882
        var levels = new List<OrderLevel>
        {
            new(2.0, 3, 1),
            new(2.0, 4, 1),
            new(3.0, 10, 1)
        };

        var depth = TradeEngine.BuildOrderDepth(levels);
        Assert.Equal(2, depth.Count);
        Assert.Equal(7, depth[0].Quantity);
        Assert.Equal(2, depth[0].OrderCount);
        Assert.Equal(1, depth[0].MinVolume);
        Assert.Equal(14.0, depth[0].CumulativeValue, 6);
        Assert.Equal(17, depth[1].CumulativeQty);
        Assert.Equal(1, depth[1].OrderCount);
        Assert.Equal(44.0, depth[1].CumulativeValue, 6);
        Assert.InRange(Math.Abs(depth[1].WeightedAveragePrice - (44.0 / 17.0)), 0, 1e-6);
    }

    [Fact]
    public void BuildManifest_RespectsSharedBudgetAndCargoLimits()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var asks = new List<OrderLevel> { new(100.0, 100, 1) };
        var bids = new List<OrderLevel> { new(150.0, 100, 1) };
        var opp1 = new TradeOpportunity(1, "ItemA", "G", 10, 10, 100, 150, 1000, 500, 50, 50, 100, 100, 0.1, 5, now, "", false, asks, bids);
        var opp2 = new TradeOpportunity(2, "ItemB", "G", 10, 10, 100, 150, 1000, 400, 40, 40, 100, 100, 0.1, 5, now, "", false, asks, bids);

        var p = new TradeParams { Cash = 1500, Cargo = 150, SalesTaxPercent = 0, SlippagePercent = 0 };
        var manifest = TradeEngine.BuildManifest([opp1, opp2], p, ManifestStrategy.ProfitFirst);

        Assert.Single(manifest); // ItemA takes 15 units (all 1500 ISK & 150 m3), leaving 0 for ItemB
        Assert.Equal(15, manifest[0].Quantity);
        Assert.Equal("ItemA 15", TradeEngine.FormatMultibuy(manifest));
    }

    [Fact]
    public void AppraisalParser_HandlesTabsMultiplyAndPlainNumbers()
    {
        var raw = """
            Tritanium	1,500	Mineral
            Pyerite x 200
            34 50
            """;
        var parsed = AppraisalService.ParseInput(raw);
        Assert.Equal(3, parsed.Count);
        Assert.Equal(("Tritanium", 1500L), parsed[0]);
        Assert.Equal(("Pyerite", 200L), parsed[1]);
        Assert.Equal(("34", 50L), parsed[2]);
        Assert.Equal(("25000mm钢附甲板 II",1L),Assert.Single(AppraisalService.ParseInput("25000mm钢附甲板 II  1  装甲附甲板*  装备* 低能量槽")));
    }

    [Fact]
    public void AppraisalUsesOriginalPriceForBothRatesAndAddsFreightOnce()
    {
        var freight = (decimal)AppraisalService.VolumeFreight(30, 10);
        var sell = AppraisalService.QuoteTotals(18000m, .8m, freight, 5m);
        var buy = AppraisalService.QuoteTotals(12000m, .8m, freight, 5m);
        var middle = AppraisalService.QuoteTotals(15000m, .8m, freight, 5m);
        Assert.Equal((18000m, 14400m, 900m, 15600m), sell);
        Assert.Equal((12000m, 9600m, 600m, 10500m), buy);
        Assert.Equal((15000m, 12000m, 750m, 13050m), middle);
        Assert.Equal((sell.Final + buy.Final) / 2m, middle.Final);
        Assert.Equal(60m, AppraisalService.QuoteTotals(1000m, 0m, 10m, 5m).Final);
        Assert.Equal(12.345m, AppraisalService.QuoteTotals(12.345m, 1m, 0m, 0m).Final);
        Assert.Throws<ArgumentOutOfRangeException>(() => AppraisalService.QuoteTotals(1000m, 1m, 0m, 101m));
        Assert.Throws<ArgumentOutOfRangeException>(() => AppraisalService.QuoteTotals(1000m, 1m, -1m, 0m));
    }

    [Fact]
    public async Task SdeWriteFailureKeepsPreviousBuildAndCatalog()
    {
        var dir=Directory.CreateTempSubdirectory();
        try
        {
            var path=Path.Combine(dir.FullName,"dealer.db");
            using var db=new DealerDb(path);
            using var esi=new EsiClient("test-agent/1.0");
            var service=new SdeImportService(db,esi,new IndustryStore(db));
            db.ReplaceSdeData("previous",[],[],[],[]);
            var zipPath=Path.Combine(dir.FullName,"new.zip");
            using(var zip=ZipFile.Open(zipPath,ZipArchiveMode.Create))
            {
                WriteEntry(zip,"_sde.jsonl","""{"buildNumber":123}""");
                WriteEntry(zip,"groups.jsonl","""{"_key":18,"categoryID":4,"name":{"en":"Mineral"}}""");
                WriteEntry(zip,"types.jsonl","""{"_key":34,"groupID":18,"name":{"en":"Tritanium"},"published":true}""");
                WriteEntry(zip,"typeMaterials.jsonl","""{"_key":1230,"materials":[{"materialTypeID":34,"quantity":400}]}""");
            }
            using var cn=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            cn.Open();
            using var cmd=cn.CreateCommand();
            cmd.CommandText="CREATE TRIGGER fail_write BEFORE INSERT ON sde_type_materials BEGIN SELECT RAISE(ABORT,'fixture'); END;";
            cmd.ExecuteNonQuery();
            await Assert.ThrowsAsync<InvalidDataException>(()=>service.ImportFromZipAsync(zipPath,"456"));
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(()=>service.ImportFromZipAsync(zipPath));
            Assert.Equal("previous",db.GetSdeMeta("build_number"));
            Assert.Empty(db.SearchItems("34"));
            cmd.CommandText="DROP TRIGGER fail_write";
            cmd.ExecuteNonQuery();
            await service.ImportFromZipAsync(zipPath);
            Assert.Equal("123",db.GetSdeMeta("build_number"));
            Assert.Single(db.SearchItems("34"));
            Assert.Equal("ok",db.QuickCheck());
        }
        finally{dir.Delete(true);}
    }

    [Fact]
    public async Task SdeImportAndEndToEndScan_WorksOnCleanDatabase()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eve-core-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");
        var zipPath = Path.Combine(dir, "sde-sample.zip");

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "_sde.jsonl", """{"buildNumber":999999}""");
                WriteEntry(zip, "categories.jsonl", """{"_key":4,"name":{"zh":"矿物原料","en":"Material"}}""");
                WriteEntry(zip, "marketGroups.jsonl", """
                    {"_key":18,"parentGroupID":533,"name":{"zh":"矿物","en":"Minerals"}}
                    {"_key":533,"name":{"zh":"材料","en":"Materials"}}
                    """);
                WriteEntry(zip, "groups.jsonl", """{"_key":18,"categoryID":4,"name":{"zh":"矿物","en":"Mineral"}}""");
                WriteEntry(zip, "types.jsonl", """{"_key":34,"groupID":18,"marketGroupID":18,"name":{"zh":"三钛合金","en":"Tritanium"},"volume":0.01,"packagedVolume":0.01,"published":true}""" + "\n" +
                    """{"_key":29668,"groupID":18,"name":{"zh":"伊甸币","en":"PLEX"},"published":true}""" + "\n" +
                    """{"_key":44992,"groupID":18,"name":{"zh":"伊甸币","en":"PLEX"},"published":true}""");
                WriteEntry(zip, "mapSolarSystems.jsonl", """{"_key":30000142,"regionID":10000002,"name":{"zh":"吉他","en":"Jita"},"securityStatus":0.95}""");
                WriteEntry(zip, "mapStargates.jsonl", """{"solarSystemID":30000142,"destination":{"solarSystemID":30000144}}""");
            }

            using var db = new DealerDb(dbPath);
            using var esi = new EsiClient("test-agent/1.0");
            var sde = new SdeImportService(db, esi);

            var imported = await sde.ImportFromZipAsync(zipPath);
            Assert.Equal("999999", imported.BuildNumber);
            Assert.Equal(3, imported.TypesCount);
            var catalog=System.Text.Json.JsonSerializer.Deserialize<SdeMarketGroup[]>(db.GetSdeMeta("market_groups"));
            Assert.Contains(new SdeMarketGroup(18,533,"矿物","Minerals",0),catalog!);
            foreach (var badGroup in new[] {
                """{"_key":18,"parentGroupID":18,"name":"循环"}""",
                """{"_key":18,"parentGroupID":"bad","name":"无效父级"}""",
                """{"_key":18,"name":" "}"""
            })
            {
                using (var invalid=ZipFile.Open(zipPath,ZipArchiveMode.Update))
                {
                    invalid.GetEntry("marketGroups.jsonl")!.Delete();
                    WriteEntry(invalid,"marketGroups.jsonl",badGroup);
                }
                await Assert.ThrowsAsync<InvalidDataException>(()=>sde.ImportFromZipAsync(zipPath));
                Assert.Equal(catalog,System.Text.Json.JsonSerializer.Deserialize<SdeMarketGroup[]>(db.GetSdeMeta("market_groups")));
            }
            Assert.Equal(44992,Assert.Single(db.SearchItems("伊甸币")).TypeId);
            Assert.Empty(db.SearchItems("29668"));
            Assert.Equal("ok", db.QuickCheck());

            var found = db.SearchItems("三钛");
            Assert.Single(found);
            Assert.Equal(34, found[0].TypeId);

            // Seed Jita ask (4.0) & Amarr bid (6.0), run TradeEngine.Scan
            db.ReplaceHubOrders(10000002, 1, [new HubOrderRow(10000002, 1, 34, false, 4.0, 10000, 1)]);
            db.ReplaceHubOrders(10000043, 1, [new HubOrderRow(10000043, 2, 34, true, 6.0, 10000, 1)]);

            var trade = new TradeEngine(db);
            var scan = trade.Scan(10000002, 10000043, new TradeParams { Cash = 1_000_000, Cargo = 1000 });
            Assert.Single(scan.Opportunities);
            Assert.Equal(34, scan.Opportunities[0].TypeId);
            Assert.True(scan.Opportunities[0].NetProfit > 0);

            // Appraisal check
            var appraisal = new AppraisalService(db).Evaluate("三钛合金 1000", 10000002);
            Assert.Equal(1, appraisal.MatchedItems);
            Assert.Equal(4000.0, appraisal.TotalSell, 6);

            // ProductAnalysis check (Price + Haul + Compact formatting)
            db.ReplaceGlobalPrices([new GlobalPriceRow(34, 3.9, 4.1)]);
            var pa = new ProductAnalysisService(db);
            var priceRes = pa.Analyze(new ProductAnalysisQuery { Mode = AnalysisMode.Price, SourceRegionId = 10000002 });
            Assert.Single(priceRes.Rows);
            Assert.Equal(4.0, priceRes.Rows[0].Sell, 6);
            Assert.Equal("5.31 亿", ProductAnalysisService.FormatCompact(531_000_000));
            Assert.Equal("12.50 万", ProductAnalysisService.FormatCompact(125_000));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void LoginErrorsSeparateTimeoutFromRejectedCodeWithoutExposingResponses()
    {
        var timeout = SsoAuthService.LoginError(MaoshaPort.Auth.EveLoginStage.Waiting, new MaoshaPort.Auth.EveSsoException("callback_timeout"));
        Assert.Contains("未收到有效回调", timeout);
        foreach(var code in new[]{"invalid_grant","invalid_token","invalid_token_response","secret"})
        {
            var message = SsoAuthService.LoginError(MaoshaPort.Auth.EveLoginStage.Exchange,
                new MaoshaPort.Auth.EveSsoException(code,"secret",System.Net.HttpStatusCode.BadRequest,"secret"));
            Assert.Contains("已收到回调",message);
            Assert.DoesNotContain("secret",message);
        }
        Assert.Contains("换取令牌超时",SsoAuthService.LoginError(MaoshaPort.Auth.EveLoginStage.Exchange,new TimeoutException()));
    }

    [Theory]
    [InlineData(EveTokenTimeError.IssuedInFuture, "签发时间比本机快 181 秒")]
    [InlineData(EveTokenTimeError.NotYetValid, "尚未生效")]
    [InlineData(EveTokenTimeError.Expired, "已过期")]
    [InlineData(EveTokenTimeError.InvalidClaim, "时间字段")]
    public void LoginReportsOnlyTheFailedTimeCheck(EveTokenTimeError kind, string expected)
    {
        var error = new EveSsoException("invalid_token", "secret") { TimeError = kind, ClockLeadSeconds = 181 };
        var text = SsoAuthService.LoginError(EveLoginStage.Validation, error);
        Assert.Contains("已收到回调", text);
        Assert.Contains(expected, text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task AuthPrimitives_DpapiPkceScopeAuditAndHttpsLoopback_Pass()
    {
        Assert.Empty(AppConfig.AuditScopes(AppConfig.CharacterScopes));
        Assert.Single(AppConfig.AuditScopes(["esi-ui.write_waypoint.v1"]));

        var config = new AppConfig();
        var options = SsoAuthService.Options(config.ResolveClientId(), config.ResolveCallbackUrl(), AppConfig.CharacterScopes);
        using var client = new MaoshaPort.Auth.EveSsoClient(options);
        Assert.True(options.UsePkce);
        Assert.Equal(MaoshaPort.Auth.EveSsoDefaults.RedirectUri, client.RedirectUri.AbsoluteUri);
        Assert.DoesNotContain("esi-wallet.read_character_wallet.v1", client.RequestedScopes);
        Assert.Throws<InvalidDataException>(() => SsoAuthService.Options(options.ClientId, "https://example.com/", options.Scopes));
        Assert.Throws<InvalidDataException>(() => SsoAuthService.Options(options.ClientId, config.ResolveCallbackUrl(), ["esi-ui.write_waypoint.v1"]));
        var cipher = TokenProtector.Protect("secret-rt-token");
        Assert.Equal("secret-rt-token", TokenProtector.Unprotect(cipher));

        using var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();

        var uri = new Uri($"https://localhost:{port}/sso/callback/");
        await using var listener = new MaoshaPort.Auth.EveSsoCallbackListener(uri);
        listener.Start();
        var task = listener.WaitForCallbackAsync("xyz", TimeSpan.FromSeconds(10));

        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync("127.0.0.1", port);
            using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");
            var req = Encoding.ASCII.GetBytes($"GET /sso/callback/?code=abc&state=xyz HTTP/1.1\r\nHost: localhost:{port}\r\nConnection: close\r\n\r\n");
            await ssl.WriteAsync(req);
            await ssl.FlushAsync();
            _ = await ssl.ReadAsync(new byte[256]);
        }

        var dict = await task;
        Assert.Equal("abc", dict.Code);
        Assert.Equal("xyz", dict.State);
    }

    [Fact]
    public async Task SharedLogin_UsesProtectedSessionForSelectedCharacterOnly()
    {
        var dir = Directory.CreateTempSubdirectory("eve-login-test-");
        try
        {
            using var db = new DealerDb(Path.Combine(dir.FullName, "dealer.db"));
            var service = new SsoAuthService(new AppConfig(),db);
            var expiry = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
            foreach (var id in new[] { 1L, 2L })
                db.SaveToken(new AuthTokenRecord(id, $"pilot-{id}", "publicData",
                    TokenProtector.Protect($"sample-refresh-{id}"), TokenProtector.Protect($"sample-access-{id}"), expiry, false));
            Assert.Equal("sample-access-1", await service.GetValidAccessTokenAsync(1));
            Assert.Equal("sample-access-2", await service.GetValidAccessTokenAsync(2));
            var old=db.GetToken(1)!;
            var refreshed=old with {ProtectedRefreshToken=TokenProtector.Protect("rotated")};
            db.SaveToken(refreshed,old);
            Assert.Throws<InvalidDataException>(()=>db.SaveToken(old,old));
            db.MarkNeedsRelogin(1);
            Assert.Throws<InvalidDataException>(()=>db.SaveToken(old,refreshed));
            await Assert.ThrowsAsync<InvalidDataException>(() => service.GetValidAccessTokenAsync(1));
            db.DeleteToken(1);
            Assert.Throws<InvalidDataException>(()=>db.SaveToken(old,refreshed));
            Assert.Null(db.GetToken(1));
            await Assert.ThrowsAsync<InvalidDataException>(() => service.GetValidAccessTokenAsync(1));
            Assert.Equal("sample-access-2", await service.GetValidAccessTokenAsync(2));
            Assert.StartsWith("dpapi:", db.GetToken(2)!.AccessToken);
            Assert.StartsWith("dpapi:", db.GetToken(2)!.ProtectedRefreshToken);
        }
        finally { dir.Delete(recursive:true); }
    }

    [Fact]
    public void CharacterStore_IsolatesCharactersAndPersistsAssetsBlueprintsJobsOrdersAndWealth()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eve-char-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");

        try
        {
            using var db = new DealerDb(dbPath);
            var cs = new CharacterStore(db);

            cs.UpsertCharacter(new CharacterProfileRecord(101, "PilotA", 9001, "CorpAlpha", 0, 5_000_000, "[]", 30000142, 60003760, 1700000000));
            cs.UpsertCharacter(new CharacterProfileRecord(102, "PilotB", 9002, "CorpBeta", 0, 8_000_000, "[]", 30002187, 60008494, 1700000000));
            Assert.Equal(2, cs.ListCharacters().Count);

            // Two characters with same item_id must remain isolated
            cs.ReplaceAssets(101, "character", [new AssetRow(101, "character", 50001, 34, 60003760, "station", "Hangar", 1000, false, false)]);
            cs.ReplaceAssets(102, "character", [new AssetRow(102, "character", 50001, 35, 60008494, "station", "Hangar", 2000, false, false)]);
            Assert.Single(cs.GetAssets(101, "character"));
            Assert.Equal(34, cs.GetAssets(101, "character")[0].TypeId);
            Assert.Equal(35, cs.GetAssets(102, "character")[0].TypeId);

            cs.ReplaceBlueprints(101, "character", [new BlueprintInstanceRow(101, "character", 60001, 587, 60003760, "Hangar", -1, 20, 10, -1)]);
            cs.ReplaceIndustryJobs(101, "character", [new IndustryJobRow(101, "character", 70001, 101, 60003760, 60003760, 1, 60001, 587, 587, 5, 1000, "active", 3600, "2026-12-18T00:00:00Z", "2026-12-18T01:00:00Z")]);
            cs.ReplaceCharacterOrders(101, true, [new CharacterOrderRow(101, 80001, 34, 10000002, 60003760, false, false, 4.5, 1000, 500, 1, "2026-12-18T00:00:00Z", 90, "active")]);
            cs.ReplaceSkills(101, [new CharacterSkillRow(101, 3380, 5, 5, 256000)]);
            Assert.True(cs.SnapshotTimes()[(101,"jobs")] > 0);
            Assert.False(cs.SnapshotTimes().ContainsKey((102,"jobs")));
            cs.UpsertWealthSnapshot(new WealthSnapshotRow(101, DateTime.UtcNow.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture), 5_000_000, 1_000_000, 0, 2250, 6_002_250));
            cs.UpsertUniverseNames([(60003760, "Jita IV - Moon 4 - Caldari Navy Assembly Plant", "station")]);

            Assert.Single(cs.GetBlueprints(101, "character"));
            Assert.Single(cs.GetIndustryJobs(101, "character"));
            Assert.Single(cs.GetCharacterOrders(101, true));
            Assert.Single(cs.GetSkills(101));
            Assert.Single(cs.GetWealthSnapshots(101, 30));
            Assert.Equal("Jita IV - Moon 4 - Caldari Navy Assembly Plant", cs.GetUniverseNames([60003760])[60003760]);
            Assert.Equal("ok", db.QuickCheck());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task IndustryEngine_BlueprintsResearchInventionAndProfitRank_WorkEndToEnd()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eve-ind-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");
        var zipPath = Path.Combine(dir, "sde-ind.zip");

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "_sde.jsonl", """{"buildNumber":888888}""");
                WriteEntry(zip, "categories.jsonl", """{"_key":4,"name":{"zh":"矿物","en":"Material"}}""");
                WriteEntry(zip, "groups.jsonl", """{"_key":18,"categoryID":4,"name":{"zh":"矿物","en":"Mineral"}}""");
                WriteEntry(zip, "types.jsonl", string.Join("\n", [
                    """{"_key":34,"groupID":18,"marketGroupID":18,"name":{"zh":"三钛合金","en":"Tritanium"},"volume":0.01,"packagedVolume":0.01,"published":true}""",
                    """{"_key":587,"groupID":18,"marketGroupID":18,"name":{"zh":"裂谷级","en":"Rifter"},"volume":27000,"packagedVolume":2500,"published":true}""",
                    """{"_key":683,"groupID":18,"name":{"zh":"裂谷级蓝图","en":"Rifter Blueprint"},"volume":0.01,"packagedVolume":0.01,"published":true}"""
                ]));
                WriteEntry(zip, "blueprints.jsonl", """{"_key":683,"maxProductionLimit":30,"activities":{"manufacturing":{"time":3600,"materials":[{"typeID":34,"quantity":1000}],"products":[{"typeID":587,"quantity":1}],"skills":[{"typeID":3380,"level":1}]},"research_material":{"time":210},"research_time":{"time":210}}}""");
                WriteEntry(zip, "typeMaterials.jsonl", """{"_key":587,"materials":[{"materialTypeID":34,"quantity":800}]}""");
            }

            using var db = new DealerDb(dbPath);
            var indStore = new IndustryStore(db);
            using var esi = new EsiClient("test-agent/1.0");
            var sde = new SdeImportService(db, esi, indStore);
            await sde.ImportFromZipAsync(zipPath);

            Assert.Equal(1, indStore.CountBlueprints());
            Assert.Equal(900, IndustryEngine.CalcRequiredMaterial(1000, 1, 10, 0, false));
            Assert.Equal(1000, IndustryEngine.CalcRequiredMaterial(1000, 1, 10, 0, true)); // reaction ignores ME

            db.ReplaceGlobalPrices([
                new GlobalPriceRow(34, 4.0, 4.0),
                new GlobalPriceRow(587, 10000.0, 10000.0)
            ]);

            var engine = new IndustryEngine(db, indStore, esi);
            Assert.Empty(engine.ComputeProfitRanking());
            Assert.False(engine.CalculateBlueprint(683)!.CanEstimateProfit);
            indStore.ReplaceCostIndices([new(30000142,"manufacturing",.05)]);
            var calc = engine.CalculateBlueprint(683, "manufacturing", runs: 2, me: 10, te: 20);
            Assert.NotNull(calc);
            Assert.Equal(1800, calc!.Materials[0].RequiredQty);
            Assert.True(calc.CanEstimateProfit && calc.Profit > 0);
            Assert.False((calc with {UnitProductPrice=0}).CanEstimateProfit);
            Assert.False((calc with {Materials=[calc.Materials[0] with {UnitPrice=0}]}).CanEstimateProfit);
            Assert.False(engine.CalculateBlueprint(683,materials:IndustryEngine.Pricing.Midpoint)!.CanEstimateProfit);
            db.ReplaceHubOrders(10000002, 1, [new(10000002,1,34,true,2,300,1),new(10000002,2,34,false,6,20,1),
                new(10000002,3,587,true,8000,5,1),new(10000002,4,587,false,12000,5,1)]);
            var chosen=engine.CalculateBlueprint(683,materials:IndustryEngine.Pricing.Midpoint,product:IndustryEngine.Pricing.Buy,
                materialPercent:90,productPercent:110)!;
            Assert.Equal(3.6,chosen.Materials.Single().UnitPrice,6);
            Assert.Equal(8800,chosen.UnitProductPrice,6);
            Assert.Equal(4000,chosen.Eiv,6);
            OrderLevel[] asks=[new(4,3,1),new(5,2,1)];
            Assert.Equal(22.0,AppraisalService.WalkDepth(asks,5));
            Assert.Null(AppraisalService.WalkDepth(asks,6));

            var resSim = engine.SimulateResearch(683, isTimeEfficiency: false, startLevel: 0, targetLevel: 5, timeMultiplier: 1.0, eiv: 10000);
            Assert.NotNull(resSim);
            Assert.Equal(5, resSim!.Steps.Count);
            Assert.Equal(6720, resSim.TotalSeconds);
            var te8 = engine.SimulateResearch(683, true, 7, 8, .75)!;
            Assert.Equal(52510, te8.Steps.Single().BaseSeconds);
            Assert.Equal(39382.5, te8.TotalSeconds);
            Assert.Equal(512000, engine.SimulateResearch(683, false, 0, 10)!.TotalSeconds);

            var inv = IndustryEngine.SimulateInvention(0.34, 10, 500_000, 1.0, 10);
            Assert.Equal(9, inv.Count);
            Assert.All(inv, o => Assert.True(o.AttemptsFor95Confidence > 0));

            Assert.Throws<OperationCanceledException>(()=>engine.ComputeProfitRanking(ct:new CancellationToken(true)));
            Assert.Empty(engine.ComputeProfitRanking()); // 首档 20 件不足一流程
            db.ReplaceHubOrders(10000002,1,[new(10000002,1,34,false,6,20,1),new(10000002,2,34,false,7,980,1),
                new(10000002,3,587,false,12000,1,1)]);
            var rank = engine.ComputeProfitRanking();
            Assert.Equal(7000,Assert.Single(rank).MaterialCost);
            Assert.Single(rank);
            Assert.Equal(587, rank[0].ProductTypeId);

            // MyBlueprints & ProductionPlans CRUD
            indStore.UpsertMyBlueprint(new MyBlueprintRecord(683, "裂谷级蓝图", 10, 20, false, -1, "test", 1700000000));
            Assert.Single(indStore.ListMyBlueprints());
            var pid = indStore.AddProductionPlan(new ProductionPlanItem(0, 683, "裂谷级蓝图", 5, 10, 20, 0, 0, "manufacturing", ""));
            Assert.Single(indStore.ListProductionPlans());
            var second=indStore.AddProductionPlan(new ProductionPlanItem(0,683,"B",2,0,0,0,0,"manufacturing","keep"));
            indStore.UpdatePlanDisplay(second,int.MinValue,2);
            Assert.Equal(second,indStore.ListProductionPlans()[0].Id);
            indStore.UpdatePlanDisplay(pid,-1,3);
            Assert.Equal(2,indStore.ListProductionPlans()[1].Stage);
            Assert.Equal("keep",indStore.ListProductionPlans()[1].Note);
            Assert.Equal(3,indStore.ListProductionPlans()[0].Stage);
            indStore.DeleteProductionPlan(second);
            indStore.DeleteProductionPlan(pid);
            Assert.Empty(indStore.ListProductionPlans());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Phase4_ExtendedSdeExtendedStoreAndProductAnalysisMfgReprocess_WorkEndToEnd()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eve-p4-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "dealer.db");
        var zipPath = Path.Combine(dir, "sde-p4.zip");

        try
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "_sde.jsonl", """{"buildNumber":999001}""");
                WriteEntry(zip, "categories.jsonl", """{"_key":4,"name":{"zh":"材料","en":"Material"}}""");
                WriteEntry(zip, "groups.jsonl", """
                    {"_key":18,"categoryID":4,"name":{"zh":"矿物","en":"Mineral"}}
                    {"_key":462,"categoryID":25,"name":{"zh":"凡晶石","en":"Veldspar"}}
                    """);
                WriteEntry(zip, "types.jsonl", string.Join("\n", [
                    """{"_key":34,"groupID":18,"marketGroupID":18,"name":{"zh":"三钛合金","en":"Tritanium"},"volume":0.01,"packagedVolume":0.01,"portionSize":1,"published":true}""",
                    """{"_key":1230,"groupID":462,"marketGroupID":18,"name":{"zh":"凡晶石","en":"Veldspar"},"volume":0.1,"packagedVolume":0.1,"portionSize":100,"published":true}""",
                    """{"_key":587,"groupID":18,"marketGroupID":18,"name":{"zh":"裂谷级","en":"Rifter"},"volume":27000,"packagedVolume":2500,"portionSize":1,"published":true}""",
                    """{"_key":683,"groupID":18,"name":{"zh":"裂谷级蓝图","en":"Rifter Blueprint"},"volume":0.01,"packagedVolume":0.01,"portionSize":1,"published":true}"""
                ]));
                WriteEntry(zip, "blueprints.jsonl", """{"_key":683,"maxProductionLimit":30,"activities":{"manufacturing":{"time":3600,"materials":[{"typeID":34,"quantity":1000}],"products":[{"typeID":587,"quantity":1}]}}}""");
                WriteEntry(zip, "typeMaterials.jsonl", """{"_key":1230,"materials":[{"materialTypeID":34,"quantity":400}]}""");
                WriteEntry(zip, "planetSchematics.jsonl", """{"_key":121,"name":{"zh":"水","en":"Water"},"cycleTime":1800,"types":[{"_key":2268,"quantity":3000,"isInput":true},{"_key":3645,"quantity":20,"isInput":false}],"pins":[2469]}""");
                WriteEntry(zip, "npcCharacters.jsonl", """{"_key":3019999,"name":{"zh":"代理人甲","en":"Agent"}}""");
                WriteEntry(zip, "factions.jsonl", """{"_key":500001,"name":{"zh":"加达里合众国","en":"Caldari State"},"corporationID":1000035,"militiaCorporationID":1000180}""");
                WriteEntry(zip, "npcCorporations.jsonl", """{"_key":1000035,"name":{"zh":"加达里海军","en":"Caldari Navy"},"factionID":500001,"tickerName":"CN","lpOfferTables":[1],"deleted":false}""");
            }

            using var db = new DealerDb(dbPath);
            var indStore = new IndustryStore(db);
            var extStore = new ExtendedStore(db);
            using var esi = new EsiClient("test-agent/1.0");
            var sde = new SdeImportService(db, esi, indStore, extStore);
            await sde.ImportFromZipAsync(zipPath);

            var npcNames=new CharacterStore(db).GetUniverseNames([500001,1000035,3019999]);
            Assert.Equal("加达里合众国",npcNames[500001]);
            Assert.Equal("加达里海军",npcNames[1000035]);
            Assert.Equal("代理人甲",npcNames[3019999]);

            // SDE extended tables
            Assert.Single(extStore.ListPlanetSchematics());
            Assert.Single(extStore.ListNpcFactions());
            Assert.Single(extStore.ListLpCorporations(500001, "CN"));

            // Custom prices CRUD & priority in ProductAnalysisService
            extStore.UpsertCustomPrice(587, "裂谷级", 12345.0, "test");
            Assert.Equal(12345.0, extStore.GetCustomPriceMap()[587]);
            extStore.DeleteCustomPrice(587);
            Assert.Empty(extStore.GetCustomPriceMap());

            // Public contracts / LP offers / Corp director stores CRUD
            extStore.ReplacePublicContracts(10000002, [
                new PublicContractRow(9001, 10000002, "item_exchange", "Test BPC", 1, 60003760, 1_000_000, 0, 0, 10, "2026-12-18T00:00:00Z", "2026-12-25T00:00:00Z", "[]")
            ]);
            Assert.Single(extStore.ListPublicContracts(10000002));
            extStore.UpdateContractItems(9001, """[{"type_id":683,"quantity":1}]""");
            Assert.Contains("683", extStore.ListPublicContracts(10000002)[0].ItemsJson);

            extStore.ReplaceLpOffers(1000035, [new LpOfferRow(1000035, 1, 587, 1, 1000, 500_000, 0, "[]")]);
            Assert.Single(extStore.ListLpOffers(1000035));

            extStore.ReplaceCorpStructures(99000001, [new CorpStructureRow(1000000000001, 99000001, 35825, 30000142, "HQ Raitaru", "shield_vulnerable", "2026-12-25T00:00:00Z", "[]")]);
            Assert.Single(extStore.ListCorpStructures(99000001));
            extStore.ReplaceCorpWalletBalances(99000001, [new CorpWalletBalanceRow(99000001, 1, 50_000_000)]);
            Assert.Single(extStore.ListCorpWalletBalances(99000001));
            extStore.ReplaceCorpMiningExtractions(99000001, [new CorpMiningExtractionRow(99000001, 1000000000001, 40000001, "2026-12-18T00:00:00Z", "2026-12-20T00:00:00Z", "2026-12-22T00:00:00Z")]);
            Assert.Single(extStore.ListCorpMiningExtractions(99000001));

            // ProductAnalysis Manufacture & Reprocess modes (custom prices respected)
            db.ReplaceGlobalPrices([
                new GlobalPriceRow(34, 4.0, 4.0),
                new GlobalPriceRow(1230, 10.0, 10.0),
                new GlobalPriceRow(587, 10000.0, 10000.0)
            ]);
            db.ReplaceHubOrders(10000002, 1, [
                new HubOrderRow(10000002, 1, 34, false, 4.0, 100000, 1),
                new HubOrderRow(10000002, 2, 1230, false, 6.0, 100000, 1),
                new HubOrderRow(10000002, 3, 1230, true, 5.0, 100000, 1),
                new HubOrderRow(10000002, 4, 587, false, 10000.0, 100, 1)
            ]);

            var pa = new ProductAnalysisService(db);
            var mfg = pa.Analyze(new ProductAnalysisQuery { Mode = AnalysisMode.Manufacture, IndexReliable=true, IndexSource="手工", SourceRegionId = 10000002, Me = 10, Te = 20 });
            Assert.Single(mfg.Rows);
            Assert.Equal(587, mfg.Rows[0].TypeId);
            Assert.Equal(3970.0, mfg.Rows[0].UnitCost, 4); // 900 * 4 + 1000 * 4 * 9.25%

            var check=new ProductAnalysisQuery{Mode=AnalysisMode.Manufacture,IndexReliable=true,IndexSource="手工",Me=10,Te=20};
            db.ReplaceHubOrders(10000002,1,[new(10000002,10,34,false,4,899,1)],34);
            Assert.Empty(pa.Analyze(check).Rows);
            db.ReplaceHubOrders(10000002,1,[new(10000002,10,34,false,4,899,1),new(10000002,11,34,false,12,1,1)],34);
            Assert.Equal(11170,Assert.Single(pa.Analyze(check).Rows).UnitCost);
            Assert.Empty(pa.Analyze(check with { MaterialPriceMode="buy" }).Rows);
            db.ReplaceHubOrders(10000002,1,[new(10000002,10,34,false,4,100000,1)],34);
            db.ReplaceHubOrders(10000002,1,[],587);
            Assert.Empty(pa.Analyze(check).Rows);
            db.ReplaceHubOrders(10000002,1,[new(10000002,4,587,false,10000,100,1)],587);

            var rep = pa.Analyze(new ProductAnalysisQuery { Mode = AnalysisMode.Reprocess, SourceRegionId = 10000002, ReprocessYieldPercent = 50.0 });
            Assert.Single(rep.Rows);
            Assert.Equal(1230, rep.Rows[0].TypeId);
            var ore = Assert.Single(indStore.RefinableOres());
            Assert.Equal(100, ore.Portion);
            var recipes = indStore.RefiningRecipes([1230, 34]);
            Assert.True(recipes[1230].IsOre);
            Assert.Equal((34, 400), Assert.Single(recipes[1230].Materials));
            Assert.False(recipes.ContainsKey(34));
            var profile = pa.Analyze(new ProductAnalysisQuery
            {
                Mode = AnalysisMode.Reprocess,
                Refining = RefiningRates.Calculate(62.6248m, 5, 5, 5, 5, 1.04m)
            });
            Assert.Equal(14.48, Assert.Single(profile.Rows).ReprocessValue, 4);
            Assert.Equal(8.0, rep.Rows[0].ReprocessValue, 4); // floor(400 * 0.5) * 4 / 100 = 8.0

            Assert.Equal("ok", db.QuickCheck());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var e = zip.CreateEntry(name);
        using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
        sw.Write(content);
    }
}
