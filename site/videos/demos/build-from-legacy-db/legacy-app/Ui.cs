namespace Hartwell.Inventory;

// Layout in 96-dpi units, scaled to the screen's DPI and to a large-fonts
// factor (HARTWELL_UI_SCALE, default 1). Fonts are in points, so Windows
// scales them for DPI already; only the factor applies to them.
internal static class Ui
{
    private static readonly float Factor =
        float.TryParse(Environment.GetEnvironmentVariable("HARTWELL_UI_SCALE"), System.Globalization.CultureInfo.InvariantCulture, out var s) && s is >= 1 and <= 4 ? s : 1f;

    private static float ScreenDpi()
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return g.DpiX;
    }

    public static readonly float Scale = Factor * ScreenDpi() / 96f;

    public static Font Font { get; } = new("Microsoft Sans Serif", 8.25f * Factor);

    public static int S(int v) => (int)Math.Round(v * Scale);
    public static Size Size(int w, int h) => new(S(w), S(h));
    public static Point Point(int x, int y) => new(S(x), S(y));

    // A stop box in the app's own font (MessageBox keeps the system font,
    // which stays small under the scale above).
    public static void Stop(Form owner, string text)
    {
        using var f = new Form
        {
            Text = "Hartwell Inventory", Font = Font, AutoScaleMode = AutoScaleMode.None,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, ClientSize = Size(330, 104),
        };
        var icon = new PictureBox
        {
            Image = SystemIcons.GetStockIcon(StockIconId.Error, S(32)).ToBitmap(),
            SizeMode = PictureBoxSizeMode.AutoSize, Location = Point(14, 16),
        };
        var msg = new Label { Text = text, Location = Point(58, 14), Size = Size(262, 52) };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = Point(126, 72), Size = Size(75, 23) };
        f.Controls.AddRange([icon, msg, ok]);
        f.AcceptButton = ok;
        // Below the dialog that raised it, so the refused value stays in view.
        f.Location = new System.Drawing.Point(owner.Left + (owner.Width - f.Width) / 2, owner.Bottom - S(16));
        f.Load += (_, _) => System.Media.SystemSounds.Hand.Play();
        f.ShowDialog(owner);
    }
}
