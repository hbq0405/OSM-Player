using System.Drawing.Drawing2D;

namespace OsmDesktop;

/// <summary>
/// Hills-style dark floating Blu-ray Disc Navigation Menu:
/// 1) Titles / Playlists (Main Feature, Alternate Editions / Branches, Bonus Features)
/// 2) Chapters (MPLS PlayListMark timeline jump)
/// 3) Disc Audio & PGS Subtitle Tracks (enriched with MPLS STN_table language & codec info)
/// </summary>
internal sealed class BlurayMenuForm : Form
{
    private enum MenuTab { Titles, Chapters, Tracks }

    private sealed class ListItemData
    {
        public string Badge { get; init; } = "";
        public Color BadgeColor { get; init; } = Color.FromArgb(65, 76, 86);
        public string Title { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public string RightText { get; init; } = "";
        public bool Active { get; init; }
        public bool IsSectionHeader { get; init; }
        public Action? OnClick { get; init; }
    }

    private readonly Panel _headerPanel;
    private readonly Label _badgeLabel;
    private readonly Label _titleLabel;
    private readonly Label _metaLabel;
    private readonly Button _closeButton;
    private readonly Panel _tabBar;
    private readonly Button _tabTitles;
    private readonly Button _tabChapters;
    private readonly Button _tabTracks;
    private readonly ListBox _listBox;
    private readonly Label _footerHint;

    private MenuTab _activeTab = MenuTab.Titles;
    private BlurayDisc? _disc;
    private BlurayPlaylist? _activePlaylist;
    private MpvPlayer? _mpv;
    private double _currentPosition;
    private int _hoverIndex = -1;

    public event Action<BlurayPlaylist>? PlaylistSelected;
    public event Action<BlurayChapter>? ChapterSelected;
    public event Action<string>? AudioTrackSelected;
    public event Action<string>? SubtitleTrackSelected;
    public event Action? MenuClosed;

    public BlurayMenuForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(18, 22, 26);
        ForeColor = Color.White;
        Opacity = 0.96;
        Size = new Size(430, 440);
        KeyPreview = true;
        DoubleBuffered = true;

        _headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 64,
            Padding = new Padding(16, 12, 12, 8),
            BackColor = Color.FromArgb(22, 27, 32)
        };

        _badgeLabel = new Label
        {
            Text = "BD",
            AutoSize = false,
            Size = new Size(34, 22),
            Location = new Point(16, 14),
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            ForeColor = Color.White,
            BackColor = PlayerTheme.Accent
        };

        _titleLabel = new Label
        {
            Text = "蓝光原盘菜单",
            Location = new Point(58, 12),
            Size = new Size(320, 24),
            Font = new Font("Segoe UI", 11.5f, FontStyle.Bold),
            ForeColor = Color.White,
            AutoEllipsis = true
        };

        _metaLabel = new Label
        {
            Text = "",
            Location = new Point(16, 40),
            Size = new Size(364, 18),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            ForeColor = Color.FromArgb(164, 178, 186),
            AutoEllipsis = true
        };

        _closeButton = new Button
        {
            Text = "×",
            FlatStyle = FlatStyle.Flat,
            Size = new Size(30, 30),
            Location = new Point(388, 10),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Font = new Font("Segoe UI", 14f, FontStyle.Regular),
            ForeColor = Color.FromArgb(200, 210, 216),
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
            TabStop = false
        };
        _closeButton.FlatAppearance.BorderSize = 0;
        _closeButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(42, 255, 255, 255);
        _closeButton.Click += (_, _) => HideMenu();

        _headerPanel.Controls.AddRange([_badgeLabel, _titleLabel, _metaLabel, _closeButton]);

        _tabBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 42,
            Padding = new Padding(14, 6, 14, 6),
            BackColor = Color.FromArgb(20, 25, 30)
        };

        _tabTitles = CreateTabButton("片源标题", MenuTab.Titles, 14);
        _tabChapters = CreateTabButton("原盘章节", MenuTab.Chapters, 148);
        _tabTracks = CreateTabButton("音轨与字幕", MenuTab.Tracks, 282);
        _tabBar.Controls.AddRange([_tabTitles, _tabChapters, _tabTracks]);

        _footerHint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 28,
            Padding = new Padding(16, 0, 16, 4),
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 8f, FontStyle.Regular),
            ForeColor = Color.FromArgb(132, 148, 156),
            BackColor = Color.FromArgb(18, 22, 26),
            Text = "蓝光直通 Range 读取 · 按 B / Esc 关闭菜单"
        };

        _listBox = new ListBox
        {
            Dock = DockStyle.Fill,
            DrawMode = DrawMode.OwnerDrawVariable,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(18, 22, 26),
            ForeColor = Color.White,
            IntegralHeight = false
        };
        _listBox.MeasureItem += OnMeasureItem;
        _listBox.DrawItem += OnDrawItem;
        _listBox.MouseMove += (_, e) =>
        {
            var idx = _listBox.IndexFromPoint(e.Location);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                _listBox.Cursor = idx >= 0 && _listBox.Items[idx] is ListItemData d && !d.IsSectionHeader
                    ? Cursors.Hand
                    : Cursors.Default;
                _listBox.Invalidate();
            }
        };
        _listBox.MouseLeave += (_, _) =>
        {
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                _listBox.Invalidate();
            }
        };
        _listBox.MouseClick += (_, e) =>
        {
            var idx = _listBox.IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _listBox.Items.Count && _listBox.Items[idx] is ListItemData item && !item.IsSectionHeader)
            {
                item.OnClick?.Invoke();
            }
        };

        Controls.Add(_listBox);
        Controls.Add(_footerHint);
        Controls.Add(_tabBar);
        Controls.Add(_headerPanel);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32WindowEffects.SetRoundedCorners(Handle, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Escape or Keys.B)
        {
            e.Handled = true;
            HideMenu();
        }
    }

    public void ShowForDisc(Form owner, Rectangle hostBounds, BlurayDisc disc, BlurayPlaylist activePlaylist, MpvPlayer? mpv, double currentPosition, string fallbackTitle)
    {
        _disc = disc;
        _activePlaylist = activePlaylist;
        _mpv = mpv;
        _currentPosition = currentPosition;

        _badgeLabel.BackColor = PlayerTheme.Accent;
        var title = !string.IsNullOrWhiteSpace(disc.DiscTitle) ? disc.DiscTitle : fallbackTitle;
        _titleLabel.Text = string.IsNullOrWhiteSpace(title) ? "蓝光原盘菜单" : title;
        _metaLabel.Text = $"{activePlaylist.FileName} · {activePlaylist.CategoryLabel} · {PlayerTheme.FormatTime(activePlaylist.DurationSeconds)} · 共 {disc.MenuPlaylists.Count} 个可播标题";

        // Auto-select Chapters if there is only 1 playlist and multiple chapters; otherwise keep current tab.
        if (disc.MenuPlaylists.Count <= 1 && activePlaylist.Chapters.Count > 1 && _activeTab == MenuTab.Titles)
            _activeTab = MenuTab.Chapters;

        UpdateTabStyles();
        RebuildList();

        var menuW = Math.Clamp(hostBounds.Width - 40, 340, 440);
        var menuH = Math.Clamp(hostBounds.Height - 130, 260, 460);
        Size = new Size(menuW, menuH);

        var work = Screen.FromRectangle(hostBounds).WorkingArea;
        var x = Math.Clamp(hostBounds.Right - menuW - 22, work.Left + 8, Math.Max(work.Left + 8, work.Right - menuW - 8));
        var y = Math.Clamp(hostBounds.Bottom - menuH - 96, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - menuH - 8));
        Location = new Point(x, y);

        var wantTopMost = owner.TopMost;
        if (!Visible)
        {
            if (TopMost != wantTopMost) TopMost = wantTopMost;
            Show(owner);
        }
        else
        {
            BringToFront();
        }
        Win32WindowEffects.ApplyTopMost(this, wantTopMost);
    }

    public void RefreshLiveState(BlurayPlaylist? activePlaylist, double currentPosition)
    {
        if (!Visible || _disc == null) return;
        if (activePlaylist != null) _activePlaylist = activePlaylist;
        _currentPosition = currentPosition;
        if (_activePlaylist != null)
            _metaLabel.Text = $"{_activePlaylist.FileName} · {_activePlaylist.CategoryLabel} · {PlayerTheme.FormatTime(_activePlaylist.DurationSeconds)} · 共 {_disc.MenuPlaylists.Count} 个可播标题";
        RebuildList();
    }

    public void HideMenu()
    {
        if (!Visible) return;
        Hide();
        MenuClosed?.Invoke();
    }

    private Button CreateTabButton(string text, MenuTab tab, int left)
    {
        var btn = new Button
        {
            Text = text,
            FlatStyle = FlatStyle.Flat,
            Size = new Size(126, 28),
            Location = new Point(left, 6),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(196, 208, 214),
            BackColor = Color.FromArgb(30, 36, 42),
            Cursor = Cursors.Hand,
            TabStop = false
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.Click += (_, _) =>
        {
            _activeTab = tab;
            UpdateTabStyles();
            RebuildList();
        };
        return btn;
    }

    private void UpdateTabStyles()
    {
        var tabW = Math.Max(92, (Width - 28 - 12) / 3);
        void Style(Button b, MenuTab tab, int idx)
        {
            b.Location = new Point(14 + idx * (tabW + 6), 6);
            b.Size = new Size(tabW, 28);
            var active = _activeTab == tab;
            b.BackColor = active ? PlayerTheme.Accent : Color.FromArgb(30, 36, 42);
            b.ForeColor = active ? Color.White : Color.FromArgb(182, 196, 204);
        }
        Style(_tabTitles, MenuTab.Titles, 0);
        Style(_tabChapters, MenuTab.Chapters, 1);
        Style(_tabTracks, MenuTab.Tracks, 2);

        if (_disc != null && _activePlaylist != null)
        {
            _tabTitles.Text = $"片源标题 ({_disc.MenuPlaylists.Count})";
            _tabChapters.Text = $"原盘章节 ({_activePlaylist.Chapters.Count})";
        }
    }

    private void RebuildList()
    {
        _listBox.BeginUpdate();
        _listBox.Items.Clear();

        if (_disc == null || _activePlaylist == null)
        {
            _listBox.EndUpdate();
            return;
        }

        if (_activeTab == MenuTab.Titles)
        {
            foreach (var pl in _disc.MenuPlaylists)
            {
                var captured = pl;
                var badgeColor = pl.IsMainFeature
                    ? PlayerTheme.Accent
                    : pl.CategoryLabel.Contains("分支")
                        ? Color.FromArgb(202, 142, 46)
                        : Color.FromArgb(62, 74, 86);
                _listBox.Items.Add(new ListItemData
                {
                    Badge = pl.IsMainFeature ? "正片" : pl.CategoryLabel.Contains("分支") ? "分支" : "花絮",
                    BadgeColor = badgeColor,
                    Title = pl.FileName,
                    Subtitle = pl.SummaryLine(),
                    RightText = PlayerTheme.FormatTime(pl.DurationSeconds),
                    Active = pl.Id == _activePlaylist.Id,
                    OnClick = () =>
                    {
                        PlaylistSelected?.Invoke(captured);
                        HideMenu();
                    }
                });
            }
        }
        else if (_activeTab == MenuTab.Chapters)
        {
            if (_activePlaylist.Chapters.Count == 0)
            {
                _listBox.Items.Add(new ListItemData
                {
                    IsSectionHeader = true,
                    Title = "当前标题未包含蓝光章节标记（PlayListMark）"
                });
            }
            else
            {
                foreach (var ch in _activePlaylist.Chapters)
                {
                    var captured = ch;
                    var isCurrent = _currentPosition >= ch.StartSeconds - 0.5 &&
                                    (_currentPosition < ch.EndSeconds || ch.Number == _activePlaylist.Chapters.Count);
                    _listBox.Items.Add(new ListItemData
                    {
                        Badge = $"{ch.Number:D2}",
                        BadgeColor = isCurrent ? PlayerTheme.Accent : Color.FromArgb(46, 56, 66),
                        Title = ch.Title,
                        Subtitle = $"{PlayerTheme.FormatTime(ch.StartSeconds)} — {PlayerTheme.FormatTime(ch.EndSeconds)}",
                        RightText = PlayerTheme.FormatTime(Math.Max(0, ch.EndSeconds - ch.StartSeconds)),
                        Active = isCurrent,
                        OnClick = () =>
                        {
                            ChapterSelected?.Invoke(captured);
                            HideMenu();
                        }
                    });
                }
            }
        }
        else
        {
            _mpv?.RefreshTracks();
            var mpvAudio = _mpv?.Tracks.Where(t => t.Type == "audio").ToList() ?? new List<MpvTrackInfo>();
            var mpvSubs = _mpv?.Tracks.Where(t => t.Type == "sub").ToList() ?? new List<MpvTrackInfo>();

            _listBox.Items.Add(new ListItemData { IsSectionHeader = true, Title = $"原盘音轨 ({mpvAudio.Count})" });
            for (var i = 0; i < mpvAudio.Count; i++)
            {
                var tr = mpvAudio[i];
                var bdMeta = i < _activePlaylist.AudioStreams.Count ? _activePlaylist.AudioStreams[i] : null;
                var label = bdMeta != null ? bdMeta.FormatLabel(i) : tr.DisplayLabel();
                var detail = !string.IsNullOrWhiteSpace(tr.Codec) ? $"{tr.Codec.ToUpperInvariant()} · {(tr.Channels is > 0 ? $"{tr.Channels}ch" : "")}".Trim(' ', '·') : "";
                var aid = tr.Id.ToString();
                _listBox.Items.Add(new ListItemData
                {
                    Badge = $"A{i + 1}",
                    BadgeColor = tr.Selected ? PlayerTheme.Accent : Color.FromArgb(46, 56, 66),
                    Title = label,
                    Subtitle = detail,
                    RightText = tr.Selected ? "当前" : "",
                    Active = tr.Selected,
                    OnClick = () =>
                    {
                        AudioTrackSelected?.Invoke(aid);
                        RebuildList();
                    }
                });
            }

            _listBox.Items.Add(new ListItemData { IsSectionHeader = true, Title = $"原盘字幕 ({mpvSubs.Count})" });
            var subOff = string.Equals(_mpv?.ActiveSid, "no", StringComparison.OrdinalIgnoreCase) || mpvSubs.All(s => !s.Selected);
            _listBox.Items.Add(new ListItemData
            {
                Badge = "关",
                BadgeColor = subOff ? PlayerTheme.Accent : Color.FromArgb(46, 56, 66),
                Title = "关闭字幕",
                Subtitle = "不显示软字幕 / PGS 图形字幕",
                RightText = subOff ? "当前" : "",
                Active = subOff,
                OnClick = () =>
                {
                    SubtitleTrackSelected?.Invoke("no");
                    RebuildList();
                }
            });

            var embeddedIdx = 0;
            foreach (var tr in mpvSubs)
            {
                var bdMeta = !tr.External && embeddedIdx < _activePlaylist.SubtitleStreams.Count
                    ? _activePlaylist.SubtitleStreams[embeddedIdx]
                    : null;
                if (!tr.External) embeddedIdx++;
                var label = bdMeta != null ? bdMeta.FormatLabel(embeddedIdx - 1) : tr.DisplayLabel();
                var sid = tr.Id.ToString();
                _listBox.Items.Add(new ListItemData
                {
                    Badge = tr.External ? "外" : "PG",
                    BadgeColor = tr.Selected ? PlayerTheme.Accent : Color.FromArgb(46, 56, 66),
                    Title = label,
                    Subtitle = tr.External ? "OSM 外挂字幕" : "蓝光原盘 PGS 字幕",
                    RightText = tr.Selected ? "当前" : "",
                    Active = tr.Selected,
                    OnClick = () =>
                    {
                        SubtitleTrackSelected?.Invoke(sid);
                        RebuildList();
                    }
                });
            }
        }

        _listBox.EndUpdate();
    }

    private void OnMeasureItem(object? sender, MeasureItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _listBox.Items.Count) return;
        e.ItemHeight = _listBox.Items[e.Index] is ListItemData d && d.IsSectionHeader ? 30 : 54;
    }

    private void OnDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _listBox.Items.Count) return;
        if (_listBox.Items[e.Index] is not ListItemData item) return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using var bgClear = new SolidBrush(Color.FromArgb(18, 22, 26));
        g.FillRectangle(bgClear, e.Bounds);

        if (item.IsSectionHeader)
        {
            using var hFont = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            using var hBrush = new SolidBrush(Color.FromArgb(145, 162, 172));
            g.DrawString(item.Title, hFont, hBrush, e.Bounds.Left + 16, e.Bounds.Top + 8);
            return;
        }

        var hovered = e.Index == _hoverIndex;
        var card = new Rectangle(e.Bounds.Left + 12, e.Bounds.Top + 3, e.Bounds.Width - 24, e.Bounds.Height - 6);
        var cardBg = item.Active
            ? Color.FromArgb(34, 46, 54)
            : hovered
                ? Color.FromArgb(30, 37, 44)
                : Color.FromArgb(24, 30, 36);

        using (var path = CreateRounded(card, 8))
        using (var brush = new SolidBrush(cardBg))
        {
            g.FillPath(brush, path);
            if (item.Active)
            {
                using var border = new Pen(Color.FromArgb(185, PlayerTheme.Accent), 1.2f);
                g.DrawPath(border, path);
            }
        }

        // Badge pill
        var badgeRect = new Rectangle(card.Left + 10, card.Top + (card.Height - 22) / 2, 38, 22);
        using (var bp = CreateRounded(badgeRect, 5))
        using (var bb = new SolidBrush(item.BadgeColor))
        using (var bf = new Font("Segoe UI", 8f, FontStyle.Bold))
        {
            g.FillPath(bb, bp);
            TextRenderer.DrawText(g, item.Badge, bf, badgeRect, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // Right text (duration / current)
        var rightW = 0;
        if (!string.IsNullOrEmpty(item.RightText))
        {
            using var rf = new Font("Segoe UI", 8.5f, item.Active ? FontStyle.Bold : FontStyle.Regular);
            var sz = TextRenderer.MeasureText(item.RightText, rf);
            rightW = sz.Width + 10;
            var rRect = new Rectangle(card.Right - rightW - 8, card.Top, rightW, card.Height);
            TextRenderer.DrawText(
                g,
                item.RightText,
                rf,
                rRect,
                item.Active ? PlayerTheme.Accent : Color.FromArgb(180, 194, 202),
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        var textLeft = badgeRect.Right + 10;
        var textWidth = Math.Max(60, card.Right - rightW - 12 - textLeft);
        using var tf = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        using var sf = new Font("Segoe UI", 8f, FontStyle.Regular);

        var hasSub = !string.IsNullOrWhiteSpace(item.Subtitle);
        var titleRect = new Rectangle(textLeft, hasSub ? card.Top + 7 : card.Top + 14, textWidth, 20);
        TextRenderer.DrawText(g, item.Title, tf, titleRect, Color.White, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        if (hasSub)
        {
            var subRect = new Rectangle(textLeft, card.Top + 28, textWidth, 16);
            TextRenderer.DrawText(g, item.Subtitle, sf, subRect, Color.FromArgb(156, 172, 180), TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    private static GraphicsPath CreateRounded(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
