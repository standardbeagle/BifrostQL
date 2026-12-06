using System.Data;
using Microsoft.Data.SqlClient;

namespace Hartwell.Inventory;

// The stock screen: one warehouse's tblStock rows in a grid. Double-click a
// row (or Edit > Stock Item) to open the edit dialog.
internal sealed class MainForm : Form
{
    private readonly string _conn;
    private readonly ComboBox _whse = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = Ui.S(170) };
    private readonly TextBox _find = new() { Width = Ui.S(110) };
    private readonly DataGridView _grid = new();
    private readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _rows = new();

    public MainForm(string conn)
    {
        _conn = conn;
        Text = "Hartwell Inventory 3.2 - Stock On Hand";
        Font = Ui.Font;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = Ui.Size(940, 500);
        MinimumSize = Ui.Size(640, 400);

        var menu = new MenuStrip { RenderMode = ToolStripRenderMode.System };
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add("E&xit", null, (_, _) => Close());
        var edit = new ToolStripMenuItem("&Edit");
        edit.DropDownItems.Add("&Stock Item...", null, (_, _) => EditSelected());
        menu.Items.AddRange([file, edit, new ToolStripMenuItem("&Reports"), new ToolStripMenuItem("&Tools"), new ToolStripMenuItem("&Help")]);

        var bar = new Panel { Dock = DockStyle.Top, Height = Ui.S(30), BorderStyle = BorderStyle.Fixed3D };
        var whseLabel = new Label { Text = "Warehouse:", AutoSize = true, Location = Ui.Point(6, 6) };
        _whse.Location = Ui.Point(72, 2);
        var findLabel = new Label { Text = "Item No:", AutoSize = true, Location = Ui.Point(256, 6) };
        _find.Location = Ui.Point(308, 2);
        var go = new Button { Text = "Find", Location = Ui.Point(424, 1), Size = Ui.Size(54, 22) };
        var refresh = new Button { Text = "Refresh", Location = Ui.Point(482, 1), Size = Ui.Size(64, 22) };
        bar.Controls.AddRange([whseLabel, _whse, findLabel, _find, go, refresh]);

        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.BackgroundColor = SystemColors.AppWorkspace;
        _grid.BorderStyle = BorderStyle.Fixed3D;
        _grid.EnableHeadersVisualStyles = false;
        _grid.ColumnHeadersDefaultCellStyle.BackColor = SystemColors.Control;
        _grid.RowHeadersWidth = Ui.S(22);
        _grid.RowTemplate.Height = Ui.S(18);
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = Ui.S(20);
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) EditSelected(); };
        _grid.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; EditSelected(); } };

        var strip = new StatusStrip { RenderMode = ToolStripRenderMode.System, SizingGrip = true };
        strip.Items.AddRange([_status, _rows]);

        Controls.Add(_grid);
        Controls.Add(bar);
        Controls.Add(menu);
        Controls.Add(strip);
        MainMenuStrip = menu;

        go.Click += (_, _) => LoadStock();
        refresh.Click += (_, _) => LoadStock();
        _find.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; LoadStock(); } };
        _whse.SelectedIndexChanged += (_, _) => LoadStock();
        Load += (_, _) => LoadWarehouses();
    }

    private void LoadWarehouses()
    {
        using var cn = new SqlConnection(_conn);
        cn.Open();
        _status.Text = $"Database: {cn.Database}    Ready";
        using var cmd = new SqlCommand("SELECT WhseCode, WhseCode + ' - ' + WhseName FROM dbo.tblWarehouse ORDER BY WhseCode", cn);
        using var rd = cmd.ExecuteReader();
        var items = new List<KeyValuePair<string, string>>();
        while (rd.Read()) items.Add(new(rd.GetString(0), rd.GetString(1)));
        _whse.DisplayMember = "Value";
        _whse.ValueMember = "Key";
        _whse.DataSource = items;
    }

    private void LoadStock()
    {
        if (_whse.SelectedValue is not string whse) return;
        using var cn = new SqlConnection(_conn);
        using var da = new SqlDataAdapter(
            "SELECT s.WhseCode AS Whse, s.ItemNo AS [Item No], i.ItemDesc AS Description, s.BinLoc AS Bin, " +
            "s.QtyOnHand AS [On Hand], s.ReorderPt AS [Reorder Pt], s.LastCountDt AS [Last Count] " +
            "FROM dbo.tblStock s JOIN dbo.tblItem i ON i.ItemNo = s.ItemNo " +
            "WHERE s.WhseCode = @w AND s.DeletedDt IS NULL AND s.ItemNo LIKE @f + '%' ORDER BY s.ItemNo", cn);
        da.SelectCommand.Parameters.AddWithValue("@w", whse);
        da.SelectCommand.Parameters.AddWithValue("@f", _find.Text.Trim());
        var t = new DataTable();
        da.Fill(t);
        _grid.DataSource = t;
        _grid.Columns["Whse"]!.Width = Ui.S(44);
        _grid.Columns["Item No"]!.Width = Ui.S(86);
        _grid.Columns["Description"]!.Width = Ui.S(330);
        _grid.Columns["Bin"]!.Width = Ui.S(64);
        _grid.Columns["On Hand"]!.Width = Ui.S(64);
        _grid.Columns["Reorder Pt"]!.Width = Ui.S(72);
        _grid.Columns["Last Count"]!.Width = Ui.S(130);
        _grid.Columns["Last Count"]!.DefaultCellStyle.Format = "MM/dd/yyyy h:mm tt";
        _rows.Text = $"{t.Rows.Count} item(s)";
    }

    private void EditSelected()
    {
        if (_grid.CurrentRow?.DataBoundItem is not DataRowView row) return;
        using var dlg = new StockEditForm(_conn, (string)row["Whse"], (string)row["Item No"]);
        if (dlg.ShowDialog(this) == DialogResult.OK) LoadStock();
    }
}
