namespace OsmDesktop;

internal sealed class UpdateToastForm : Form
{
    private readonly Label _titleLabel;
    private readonly Label _bodyLabel;
    private readonly Button _updateButton;
    private readonly Button _dismissButton;
    private readonly System.Windows.Forms.Timer _autoHideTimer;

    public event Action? UpdateClicked;
    public event Action? Dismissed;

    public UpdateToastForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = PlayerTheme.SurfaceElevated;
        ForeColor = PlayerTheme.TextPrimary;
        Opacity = 0.96;
        Width = 324;
        Height = 96;
        Padding = new Padding(14, 10, 12, 10);

        _autoHideTimer = new System.Windows.Forms.Timer { Interval = 15000 };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
        };

        _titleLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 22,
            ForeColor = PlayerTheme.TextPrimary,
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            Text = "OSM 浮窗挂件有新版本"
        };

        _bodyLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 22,
            ForeColor = PlayerTheme.TextMuted,
            Font = new Font("Segoe UI", 8.5f),
            AutoEllipsis = true,
            Text = ""
        };

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.Transparent,
            Padding = Padding.Empty
        };

        _updateButton = PlayerTheme.MakeButton("立即更新", "下载新版本并自动重启", 0, 26, 8.5f, true, "Segoe UI");
        _updateButton.BackColor = PlayerTheme.Accent;
        _updateButton.ForeColor = Color.White;
        _updateButton.Margin = new Padding(6, 2, 0, 0);
        _updateButton.Click += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
            UpdateClicked?.Invoke();
        };

        _dismissButton = PlayerTheme.MakeButton("稍后", "暂时关闭提示", 0, 26, 8.5f, false, "Segoe UI");
        _dismissButton.ForeColor = PlayerTheme.TextMuted;
        _dismissButton.Margin = new Padding(0, 2, 0, 0);
        _dismissButton.Click += (_, _) =>
        {
            _autoHideTimer.Stop();
            Hide();
            Dismissed?.Invoke();
        };

        actions.Controls.Add(_updateButton);
        actions.Controls.Add(_dismissButton);

        Controls.Add(actions);
        Controls.Add(_bodyLabel);
        Controls.Add(_titleLabel);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(PlayerTheme.Accent, 1.5f);
        e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, true);
    }

    public void ShowForRelease(string tagName, Version currentVersion)
    {
        _titleLabel.Text = $"OSM-Player 发现新版本 {tagName}";
        _bodyLabel.Text = $"当前 v{currentVersion.ToString(3)} → 最新 {tagName}，点击即可自动更新";
        _updateButton.BackColor = PlayerTheme.Accent;

        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        Location = new Point(Math.Max(area.Left, area.Right - Width - 18), Math.Max(area.Top, area.Bottom - Height - 18));

        _autoHideTimer.Stop();
        _autoHideTimer.Start();
        if (!Visible) Show();
        Win32WindowEffects.ApplyFloatingBounds(Handle, Bounds, topMost: true, activate: false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _autoHideTimer.Dispose();
        base.Dispose(disposing);
    }
}
