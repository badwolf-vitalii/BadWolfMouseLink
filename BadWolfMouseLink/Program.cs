using System.Windows.Forms;
namespace BadWolfMouseLink;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\BadWolfMouseLink", out bool first);
        if (!first)
        {
            MessageBox.Show("BadWolfMouseLink is already running in this Windows session.");
            return;
        }
        System.Windows.Forms.Application.Run(new MainForm());
    }
}
