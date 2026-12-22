namespace EveDealer.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--apply-update") return Installer.Install(args);
        if (args is ["--updated", var ticket] && Guid.TryParseExact(ticket,"N",out var id))
            _ = Installer.CleanStage(id);
        if (args.FirstOrDefault() == "--self-test")
        {
            _ = new System.Windows.Application();
            return Dealer.Shell.Verify(args);
        }
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}