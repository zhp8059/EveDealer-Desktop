using MaoshaPort.Tests;

var runner = new TestRunner();
DscanTests.Register(runner);
IncursionTests.Register(runner);
FactionWarfareTests.Register(runner);
StarmapTests.Register(runner);
HttpTests.Register(runner);
EveSsoTests.Register(runner);
if (args.Contains("--eve-live", StringComparer.Ordinal))
{
    EveSsoLiveTests.Register(runner);
}
if (args.Contains("--live", StringComparer.Ordinal))
{
    LiveTests.Register(runner);
}

return await runner.RunAsync();
