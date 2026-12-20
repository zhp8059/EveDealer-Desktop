namespace EveDealer.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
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