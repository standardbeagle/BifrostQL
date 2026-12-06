// Hartwell Inventory: a sample desktop app in the style of a 2010-era
// line-of-business screen over the Hartwell SQL Server schema. Written for
// the build-from-legacy-db film, which records it running on Windows.
//
//   HartwellInventory.exe "<ADO.NET connection string>"
//   (or set HARTWELL_CONN)
namespace Hartwell.Inventory;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var conn = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("HARTWELL_CONN");
        if (string.IsNullOrWhiteSpace(conn))
        {
            MessageBox.Show("No connection string. Pass one, or set HARTWELL_CONN.", "Hartwell Inventory",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // The app keeps the classic (unthemed) controls on purpose: no
        // Application.EnableVisualStyles(), as many apps of its era shipped.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(conn));
    }
}
