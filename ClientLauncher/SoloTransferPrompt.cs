using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

// 口令只在本机对话框处理。返回的 UTF-8 字节由调用方在 finally 中清零。
internal static class SoloTransferPrompt
{
    internal static byte[]? Ask(IWin32Window owner, bool exporting)
    {
        using var font = new Font("Microsoft YaHei UI", 10F);
        using var dialog = new Form
        {
            Text = exporting ? "100CN · 导出换机档" : "100CN · 导入换机档",
            Font = font, BackColor = Color.FromArgb(17, 26, 43), ForeColor = Color.AntiqueWhite,
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            AutoScaleDimensions = new SizeF(96F, 96F), AutoScaleMode = AutoScaleMode.Dpi,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, ShowIcon = false
        };
        var table = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(20, 16, 20, 16)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        dialog.Controls.Add(table);

        Label Line(string text, int row, Color color)
        {
            var label = new Label
            {
                Text = text, ForeColor = color, AutoSize = true, UseMnemonic = false,
                MaximumSize = new Size(440, 0), Margin = new Padding(0, 0, 0, 8)
            };
            table.Controls.Add(label, 0, row);
            table.SetColumnSpan(label, 2);
            return label;
        }
        TextBox Field(string label, int row, int index)
        {
            table.Controls.Add(new Label
            {
                Text = label, AutoSize = true, Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 16, 8)
            }, 0, row);
            var field = new TextBox
            {
                UseSystemPasswordChar = true, AccessibleName = label, TabIndex = index,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, MinimumSize = new Size(300, 0),
                BackColor = Color.FromArgb(35, 45, 63), ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 0, 8),
                // 预留一个超过 128 个双单元字符的位置，避免过长粘贴被截成合法口令。
                MaxLength = 257
            };
            table.Controls.Add(field, 1, row);
            return field;
        }
        Color gold = Color.FromArgb(242, 217, 176);
        Line("请在旧机用原 Windows 账户从当前存档或配套 ZIP 导出。\r\n新机只可导入 .cn100save 文件，无法直接导入普通 ZIP。", 0, dialog.ForeColor);
        Line("请妥善保管口令。口令丢失后，无法从换机档恢复存档。", 1, gold);
        var first = Field(exporting ? "设置口令" : "换机口令", 2, 0);
        var repeat = exporting ? Field("再次输入", 3, 1) : null;
        int next = exporting ? 4 : 3;
        const string rule = "请输入 12 至 128 个字符，不能全是空白。";
        var hint = Line(rule, next, Color.FromArgb(198, 204, 220));
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 0, 0), TabIndex = 2
        };
        table.Controls.Add(actions, 0, next + 1);
        table.SetColumnSpan(actions, 2);
        Button ActionButton(string text, bool primary)
        {
            var button = new Button
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlatStyle = FlatStyle.Flat, Padding = new Padding(14, 4, 14, 4),
                Margin = new Padding(8, 0, 0, 0), TabIndex = primary ? 0 : 1,
                BackColor = primary ? gold : Color.FromArgb(35, 45, 63),
                ForeColor = primary ? Color.FromArgb(41, 29, 17) : Color.AntiqueWhite
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(141, 126, 98);
            actions.Controls.Add(button);
            return button;
        }
        var confirm = ActionButton(exporting ? "确认口令" : "继续", true);
        var cancel = ActionButton("取消", false);
        cancel.DialogResult = DialogResult.Cancel;
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        dialog.Shown += (_, _) => first.Focus();

        void Reject(TextBox field, string message)
        {
            hint.ForeColor = Color.FromArgb(255, 164, 149);
            hint.Text = message;
            field.Focus();
            field.SelectAll();
        }
        byte[]? result = null;
        confirm.Click += (_, _) =>
        {
            string value = first.Text;
            int count = 0;
            foreach (var character in value.EnumerateRunes()) count++;
            if (count is < 12 or > 128 || string.IsNullOrWhiteSpace(value))
            {
                Reject(first, rule);
                return;
            }
            if (repeat != null && !string.Equals(value, repeat.Text, StringComparison.Ordinal))
            {
                Reject(repeat, "两次口令不一致，请重新输入。");
                return;
            }
            try { result = new UTF8Encoding(false, true).GetBytes(value); }
            catch (EncoderFallbackException)
            {
                Reject(first, "输入包含不完整的字符，请重新输入。");
                return;
            }
            dialog.DialogResult = DialogResult.OK;
        };
        try
        {
            if (dialog.ShowDialog(owner) != DialogResult.OK) return null;
            var accepted = result;
            result = null;
            return accepted;
        }
        finally
        {
            if (result != null) CryptographicOperations.ZeroMemory(result);
            first.Clear();
            first.ClearUndo();
            repeat?.Clear();
            repeat?.ClearUndo();
        }
    }
}
