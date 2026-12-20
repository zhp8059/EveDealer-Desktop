using System.IO;
using EveDealer.Core.Models;
using EveDealer.Core.Services;
using EveDealer.Core.Storage;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class ResourceControlTests
{
    [Fact]
    public void Dashboard_trade_scan_observes_cancellation_before_opening_work()
    {
        string folder = Directory.CreateTempSubdirectory("dealer-refresh-cancel-").FullName;
        try
        {
            using var db = new DealerDb(Path.Combine(folder, "dealer.db"));
            var engine = new TradeEngine(db);
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => engine.Scan(10000002, 10000043, new TradeParams(), "", cancel.Token));
            var empty = engine.Scan(10000002, 10000043, new TradeParams());
            Assert.Empty(empty.Opportunities);
        }
        finally { Directory.Delete(folder, true); }
    }
}
