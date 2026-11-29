namespace AutoMation.MdiFormMock;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var showDemoTransaction = args.Contains("--demo-transaction", StringComparer.OrdinalIgnoreCase);
        Application.Run(new MainMdiForm(showDemoTransaction));
    }
}
