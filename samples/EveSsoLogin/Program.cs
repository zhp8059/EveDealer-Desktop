using MaoshaPort.Auth;

try
{
    var options = EveSsoOptions.FromEnvironment();
    using var sso = new EveSsoClient(options);
    Console.WriteLine($"Application: EVE工具集 ({EveSsoDefaults.ClientId})");
    Console.WriteLine($"Callback:    {sso.RedirectUri}");
    Console.WriteLine($"Scopes:      {sso.RequestedScopes.Count}");
    Console.WriteLine("Opening the system browser. The temporary localhost certificate is self-signed; accept it for this local login if prompted.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(6));
    var session = await sso.AuthenticateInteractiveAsync(cancellationToken: timeout.Token);
    Console.WriteLine($"Logged in: {session.CharacterName} ({session.CharacterId})");
    Console.WriteLine($"Access token expires: {session.ExpiresAt:O}");
    Console.WriteLine($"Granted scopes: {session.Scopes.Count}");
    Console.WriteLine("Session is memory-only in this sample; press Enter to revoke and exit.");
    Console.ReadLine();
    await sso.LogoutAsync();
    Console.WriteLine("Logged out.");
    return 0;
}
catch (EveSsoException ex)
{
    Console.Error.WriteLine($"EVE SSO failed: {ex.Error}: {ex.ErrorDescription}");
    return 1;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("EVE login timed out or was cancelled.");
    return 3;
}
