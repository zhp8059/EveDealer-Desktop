using Dealer.TQ;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Net;
using System.Net.Http;

internal static partial class Program
{
    static int checks;
    static void Assert(bool test, string label)
    {
        if (!test)
            throw new Exception(label);
        Console.WriteLine($"PASS {++checks} {label}");
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            using var api = new Esi();
            var db = Catalog.Load();
            var ctx = new Context(db, api);
            if (args.Contains("live"))
            {
                Live(ctx).GetAwaiter().GetResult();
                LiveUi(ctx, args.Skip(1).FirstOrDefault());
                return 0;
            }

            Assert(db.Find("三钛合金")?.Id == 34 && db.Find("Tritanium")?.Id == 34 && db.Find("PLEX")?.Id == 44992, "SDE bilingual + current PLEX");
            Assert(db.Route(30000142, 30002187).Length > 1 && db.Route(31002367, 30002187).Length == 0, "gates");
            var m = Manifest.Parse(db, "三钛合金\t1,000\tunit\nTritanium x23\n34 4\n34 -1\nunknownxyz 8");
            Assert(m.Items[34] == 1027 && m.Issues.Count == 2 && m.Issues[0].行 == 4, "paste / duplicate / invalid amount");
            var rf = Economy.Refine(db, 1230, 251, .75m);
            Assert(rf.Products[34] == 600 && rf.Remainder == 51, "reprocess only whole lots");
            Assert(Refining.Yield(.5m, 0, 1, 0, 0, 0, 0, 0, .05m) == .475m, "station tax");
            Order[] orders = [new(1, 34, 1, false, 3, 3, 1), new(2, 34, 1, false, 5, 10, 4), new(3, 34, 1, true, 2, 12, 1)];
            var b = Quote.From(orders, 1);
            var f = Quote.Match(b.Asks, 7);
            Assert(f.Complete == 29 && f.Budget == 35 && Quote.Match(b.Asks, 6).Complete == null && Quote.Match(b.Bids, 14).Complete == null, "depth and minimum size");
            Assert(Appraisal.Evaluate(db, new() { { 34, 7 } }, new() { { 34, b } }, 4, .5m)[0].估值 == 14.5m, "appraisal");
            var gap = Contracts.Shortage([new(1, 34, 7, true, false, null, null, null), new(2, 34, 3, false, false, null, null, null)], new() { { 34, 10 } });
            Assert(gap[34] == 3, "contract requested items excluded");
            var h = db.Holes.Single(x => x.Code == "B274");
            Assert(Wormholes.CheckHole(h, h.MaxJump + 1, 0, 1).通行判断 == "超过单次上限" && db.Systems[31002367].Class == 6, "hole data and limit");
            var scans = Wormholes.ReadScan("J104859", "ABC-121\t虫洞", [], DateTimeOffset.UtcNow);
            Assert(Wormholes.ReadScan("J104859", "DEF-122", scans, DateTimeOffset.UtcNow).Any(x => x.状态.Contains("待复核")), "missing signature");
            var plan = Planetary.Calculate(db, 9838, 121, 24, 1, .1m);
            Assert(plan.Output == 125 && plan.Inputs[2389] == 1000 && plan.Steps.Single().工厂 == 2, "PI rounding and processors");
            Assert(db.PI.Keys.All(id => Planetary.Calculate(db, id, 120, 24, 0, .1m).Inputs.Keys.All(x => !db.PI.ContainsKey(x))), "PI all chains expand");
            var layout = new Planetary.Layout([new(1, 2470, 0, 0, 65, null, null, [new(2389, 80)], null, null)], [], []);
            var states = Planetary.Forecast(db, layout, DateTimeOffset.UtcNow);
            Assert(states.Any(x => x.断料小时 == 2) && states.Any(x => x.状态 == "缺料"), "PI shortage");
            FakeReads().GetAwaiter().GetResult();
            Extra(ctx);
            Revision(ctx, args.FirstOrDefault());
            Integrated(db,args.FirstOrDefault());
            var all = Module.Discover();
            Assert(all.Length == all.Select(x => x.Id).Distinct().Count(), "unique IDs");
            string? path = args.FirstOrDefault();
            if (path != null)
                Directory.CreateDirectory(path);
            foreach (var mod in all)
            {
                var view = mod.Create(ctx);
                var size = new Size(1350, 834);
                view.Measure(size);
                view.Arrange(new Rect(size));
                view.UpdateLayout();
                if (path != null)
                {
                    view.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(view.UpdateLayout));
                    var r = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                    r.Render(view);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(r));
                    using var f1 = File.Create(Path.Combine(path, mod.Id + ".png"));
                    enc.Save(f1);
                }

                Assert(view.Children.Count > 1, "WPF " + mod.Id);
            }

            Console.WriteLine($"OK: {checks} checks, {all.Length} modules.");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static partial void Extra(Context c);
    sealed class Handler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.RequestUri?.Host != "esi.evetech.net" || request.Method != HttpMethod.Get)
                throw new Exception("URL");
            bool auth = request.RequestUri.AbsolutePath.StartsWith("/characters/");
            if (auth != (request.Headers.Authorization != null))
                throw new Exception("auth isolation");
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.Query.Contains("page=2") ? "[2]" : "[1]")
            };
            response.Headers.Add("X-Pages", "2");
            response.Content.Headers.Expires = DateTimeOffset.UtcNow.AddMinutes(5);
            return Task.FromResult(response);
        }
    }

    static async Task FakeReads()
    {
        var handler = new Handler();
        using var api = new Esi(handler);
        Assert((await api.All<int>("contracts/public/10000002", default)).SequenceEqual([1, 2]), "pagination");
        await api.All<int>("contracts/public/10000002", default);
        Assert(handler.Requests == 2, "public cache");
        var pilot = new Pilot(7, 9, (_, _) => Task.FromResult("synthetic"));
        foreach (var _ in new[]
        {
            1,
            2
        }

        )
            await api.Read<int[]>("characters/7/planets", default, pilot, "esi-planets.manage_planets.v1");
        Assert(handler.Requests == 4, "private results isolated");
        try
        {
            await api.Read<int[]>("https://invalid.test", default);
            throw new Exception("external endpoint");
        }
        catch (ArgumentException)
        {
            Assert(true, "reject external URL");
        }
    }

    static async Task Live(Context c)
    {
        var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2)).Token;
        var b = await c.Book(34, Hub.All[0], ct);
        Assert(b.Buy > 0 && b.Sell > 0, "Jita book");
        Assert((await c.History(34, 10000002, ct)).Length > 0, "market history");
        var list = await c.Api.Read<Contracts.Contract[]>("contracts/public/10000002?page=1", ct);
        Assert(list.Data.Length > 0 && list.Pages >= 1, "contract page");
        Contracts.Content[] contents = [];
        foreach (var first in list.Data.Where(x => x.Type == "item_exchange" && x.DateExpired > DateTimeOffset.UtcNow).OrderByDescending(x => x.DateIssued).Take(6))
        {
            try
            {
                contents = await c.Api.All<Contracts.Content>($"contracts/public/items/{first.ContractId}", ct);
                if (contents.Length > 0)
                    break;
            }
            catch (HttpRequestException ex)when ((int? )ex.StatusCode is 204 or 404)
            {
            }
        }

        Assert(contents.Length > 0 && contents.All(x => x.TypeId > 0), "public items");
        Assert((await c.Api.Read<Wormholes.Activity[]>("universe/system_kills", ct)).Data.Length > 0, "system activity");
        Assert((await c.Prices(ct)).Count > 0, "reference prices");
        Assert((await IndustryIndex.Read(c, ct)).Any(x => x.Rate("manufacturing") > 0), "industry indices");
        var plex=await c.Book(44992,Hub.All[0],ct);
        Assert(plex.Buy>0 && plex.Sell>0 && (await c.History(44992,10000002,ct)).Length>0,"global PLEX orders and history via 19000001");
    }
}
