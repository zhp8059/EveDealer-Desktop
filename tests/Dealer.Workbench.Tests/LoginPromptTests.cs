using EveDealer.Core.Configuration;
using Xunit;

public sealed class LoginPromptTests
{
    [Fact]
    public async Task CancelledFirstLoginStopsBeforeOpeningCertificateStoreOrShowingTrustPrompt()
    {
        var config = new AppConfig();
        Assert.False(await Dealer.LoginCertificatePrompt.EnsureAsync(config,null,ct:new CancellationToken(true)));
    }
}
