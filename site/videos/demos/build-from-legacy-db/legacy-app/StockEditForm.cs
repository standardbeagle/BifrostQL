using Microsoft.Data.SqlClient;

namespace Hartwell.Inventory;

// The edit dialog for one tblStock row. The business rule lives here, in the
// OK button's handler, the way it does in many apps of this era: the database
// itself would take any value.
internal sealed class StockEditForm : Form
{
    private readonly string _conn;
    private readonly string _whseCode;
    private readonly string _itemNo;
    private readonly TextBox txtBin = new() { Width = Ui.S(80) };
    private readonly TextBox txtQtyOnHand = new() { Width = Ui.S(60) };
    private readonly TextBox txtReorderPt = new() { Width = Ui.S(60) };
    private short _origReorderPt;

    public StockEditForm(string conn, string whseCode, string itemNo)
    {
        _conn = conn;
        _whseCode = whseCode;
        _itemNo = itemNo;
        Text = "Edit Stock Item";
        Font = Ui.Font;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = Ui.Size(300, 176);

        var y = 10;
        void Row(string label, Control c)
        {
            Controls.Add(new Label { Text = label, AutoSize = true, Location = Ui.Point(10, y + 3) });
            c.Location = Ui.Point(110, y);
            c.AccessibleName = label.TrimEnd(':');
            Controls.Add(c);
            y += 26;
        }
        Row("Warehouse:", new TextBox { Text = whseCode, ReadOnly = true, Width = Ui.S(40) });
        Row("Item No:", new TextBox { Text = itemNo, ReadOnly = true, Width = Ui.S(100) });
        Row("Bin Location:", txtBin);
        Row("Qty On Hand:", txtQtyOnHand);
        Row("Reorder Pt:", txtReorderPt);

        var btnOK = new Button { Text = "OK", Location = Ui.Point(132, 142), Size = Ui.Size(75, 23) };
        var btnCancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = Ui.Point(213, 142), Size = Ui.Size(75, 23) };
        btnOK.Click += btnOK_Click;
        Controls.AddRange([btnOK, btnCancel]);
        AcceptButton = btnOK;
        CancelButton = btnCancel;
        Load += (_, _) => LoadRow();
    }

    private void LoadRow()
    {
        using var cn = new SqlConnection(_conn);
        cn.Open();
        using var cmd = new SqlCommand("SELECT BinLoc, QtyOnHand, ReorderPt FROM dbo.tblStock WHERE WhseCode = @w AND ItemNo = @i", cn);
        cmd.Parameters.AddWithValue("@w", _whseCode);
        cmd.Parameters.AddWithValue("@i", _itemNo);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return;
        txtBin.Text = rd.IsDBNull(0) ? "" : rd.GetString(0);
        txtQtyOnHand.Text = rd.GetInt32(1).ToString();
        _origReorderPt = rd.GetInt16(2);
        txtReorderPt.Text = _origReorderPt.ToString();
    }

    private void btnOK_Click(object? sender, EventArgs e)
    {
        // Purchasing owns reorder points. Hard-coded: changing this rule
        // means editing this handler, rebuilding, and reinstalling every desk.
        if (txtReorderPt.Text != _origReorderPt.ToString())
        {
            Ui.Stop(this, "Reorder Pt can only be changed by Purchasing.\n\nContact IT to request a change.");
            txtReorderPt.Text = _origReorderPt.ToString();
            return;
        }

        using var cn = new SqlConnection(_conn);
        cn.Open();
        using var cmd = new SqlCommand(
            "UPDATE dbo.tblStock SET BinLoc = @b, QtyOnHand = @q WHERE WhseCode = @w AND ItemNo = @i", cn);
        cmd.Parameters.AddWithValue("@b", txtBin.Text);
        cmd.Parameters.AddWithValue("@q", int.Parse(txtQtyOnHand.Text));
        cmd.Parameters.AddWithValue("@w", _whseCode);
        cmd.Parameters.AddWithValue("@i", _itemNo);
        cmd.ExecuteNonQuery();
        DialogResult = DialogResult.OK;
    }
}
