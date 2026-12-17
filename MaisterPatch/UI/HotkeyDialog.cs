using System;
using System.Drawing;
using System.Windows.Forms;

namespace MaisterPatch.UI;

/// <summary>Janela para capturar a combinação de teclas do atalho global.</summary>
internal sealed class HotkeyDialog : Form
{
    public uint Mods { get; private set; }
    public uint Vk { get; private set; }

    private readonly Label lblInfo = new Label { AutoSize = false, ForeColor = Theme.TextDim, BackColor = Theme.Bg, Font = Theme.FBody };
    private readonly Label lblTecla = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Theme.Accent, BackColor = Theme.Bg, Font = Theme.FPageTitle };
    private readonly Label lblAviso = new Label { AutoSize = false, ForeColor = Theme.Warn, BackColor = Theme.Bg, Font = Theme.FSmall };
    private readonly FluentButton btnOk = new FluentButton { Text = "Salvar", Style = BtnStyle.Primary };
    private readonly FluentButton btnCancel = new FluentButton { Text = "Cancelar", Style = BtnStyle.Subtle };

    public static string Formatar(uint mods, uint vk)
    {
        var partes = new System.Collections.Generic.List<string>();
        if ((mods & 2) != 0) partes.Add("Ctrl");
        if ((mods & 1) != 0) partes.Add("Alt");
        if ((mods & 4) != 0) partes.Add("Shift");
        partes.Add(((Keys)vk).ToString());
        return string.Join(" + ", partes);
    }

    public HotkeyDialog(uint mods, uint vk)
    {
        Mods = mods;
        Vk = vk;

        Text = "Definir tecla de atalho";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Theme.Bg;
        ForeColor = Theme.TextHi;
        Font = Theme.FBody;
        ClientSize = new Size(this.Px(460), this.Px(230));

        int pad = this.Px(24);
        int w = ClientSize.Width - pad * 2;
        lblInfo.SetBounds(pad, this.Px(20), w, this.Px(44));
        lblInfo.Text = "Pressione a combinação de teclas desejada para ligar e desligar o monitor de FPS. Esc cancela.";
        lblTecla.SetBounds(pad, this.Px(72), w, this.Px(48));
        lblTecla.Text = Formatar(Mods, Vk);
        lblAviso.SetBounds(pad, this.Px(124), w, this.Px(36));
        btnCancel.SetBounds(ClientSize.Width - pad - this.Px(120), ClientSize.Height - this.Px(62), this.Px(120), this.Px(38));
        btnOk.SetBounds(btnCancel.Left - this.Px(10) - this.Px(120), btnCancel.Top, this.Px(120), this.Px(38));

        btnOk.Click += (s, e) => { DialogResult = DialogResult.OK; };
        btnCancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; };

        Controls.Add(lblInfo);
        Controls.Add(lblTecla);
        Controls.Add(lblAviso);
        Controls.Add(btnOk);
        Controls.Add(btnCancel);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.StyleWindow(Handle);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        Keys tecla = keyData & Keys.KeyCode;
        Keys mod = keyData & Keys.Modifiers;

        if (tecla == Keys.Escape && mod == Keys.None)
        {
            DialogResult = DialogResult.Cancel;
            return true;
        }
        // Só modificadores pressionados: aguarda a tecla principal
        if (tecla == Keys.ControlKey || tecla == Keys.ShiftKey || tecla == Keys.Menu ||
            tecla == Keys.LWin || tecla == Keys.RWin || tecla == Keys.None)
            return true;

        uint m = 0;
        if ((mod & Keys.Control) != 0) m |= 2;
        if ((mod & Keys.Alt) != 0) m |= 1;
        if ((mod & Keys.Shift) != 0) m |= 4;

        bool teclaF = tecla >= Keys.F1 && tecla <= Keys.F24;
        if (m == 0 && !teclaF)
        {
            lblAviso.Text = "Letras e números precisam de Ctrl, Alt ou Shift. Teclas F1 a F24 podem ser usadas sozinhas.";
            return true;
        }

        lblAviso.Text = "";
        Mods = m;
        Vk = (uint)tecla;
        lblTecla.Text = Formatar(Mods, Vk);
        return true;
    }
}
