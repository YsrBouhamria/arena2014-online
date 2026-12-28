using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Arena2014;

// Arena 2014 launcher: installs itself (server files, private game copy, mod loader), hosts or joins, runs the Arena draft,
// starts the game. One file: the server and the mod loader are inside it (server.zip, payload.zip).
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

internal static class Theme
{
    // The keyboard's place, clear on the dark and on the gold buttons (the system's dotted line was lost on both).
    public static void Focus(Graphics g, Rectangle r)
    {
        r.Inflate(-5, -5);
        using (var dark = new Pen(Color.Black, 3f)) g.DrawRectangle(dark, r);
        using var light = new Pen(Color.White, 1f);
        g.DrawRectangle(light, r);
    }

    public static readonly Color Back = Color.FromArgb(22, 18, 15), Back2 = Color.FromArgb(46, 34, 24), Panel = Color.FromArgb(38, 31, 25),
        Field = Color.FromArgb(58, 48, 39), Gold = Color.FromArgb(240, 196, 92), GoldDark = Color.FromArgb(176, 132, 44),
        Ink = Color.FromArgb(240, 232, 218), Dim = Color.FromArgb(168, 156, 140), Line = Color.FromArgb(84, 70, 56), Mana = Color.FromArgb(46, 110, 214);

    public static Font Font(float size, bool bold = false) => new("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
    }
}

/// <summary>A rounded button: gold (primary), outlined, or a selectable tile (Selected).</summary>
internal sealed class RoundButton : Button // (a real button: keyboard and screen readers can use it)
{
    public bool Primary, Selected;
    [System.ComponentModel.DefaultValue("")] public string Caption { get => Text; set => Text = value; }
    [System.ComponentModel.DefaultValue("")] public string Detail { get => AccessibleDescription ?? ""; set => AccessibleDescription = value; }
    public new float Size = 11f;
    private bool hover, down;

    public RoundButton()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        SetStyle(ControlStyles.Opaque, false);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        MouseEnter += (_, _) => { hover = true; Invalidate(); };
        MouseLeave += (_, _) => { hover = down = false; Invalidate(); };
        MouseDown += (_, _) => { down = true; Invalidate(); };
        MouseUp += (_, _) => { down = false; Invalidate(); };
        EnabledChanged += (_, _) => Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Smooth(g);
        var r = new RectangleF(1.5f, 1.5f, Width - 3, Height - 3);
        using GraphicsPath path = Theme.Round(r, Math.Min(12, Height / 2f - 2));
        bool gold = Primary || Selected;
        Color top = !Enabled ? Theme.Field : gold ? (hover ? Color.FromArgb(255, 214, 120) : Theme.Gold) : hover ? Color.FromArgb(74, 61, 49) : Theme.Field;
        Color bottom = !Enabled ? Theme.Field : gold ? Theme.GoldDark : Theme.Panel;
        if (down) (top, bottom) = (bottom, top);
        using (var fill = new LinearGradientBrush(r, top, bottom, 90f)) g.FillPath(fill, path);
        using (var pen = new Pen(Enabled ? (gold ? Theme.Gold : hover ? Theme.Gold : Theme.Line) : Theme.Line, gold ? 2f : 1.4f)) g.DrawPath(pen, path);
        Color ink = !Enabled ? Theme.Line : gold ? Theme.Back : Theme.Ink;
        using var brush = new SolidBrush(ink);
        using var font = Theme.Font(Size, true);
        var centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        if (Detail.Length == 0) g.DrawString(Caption, font, brush, r, centre);
        else
        {
            using var small = Theme.Font(9f);
            using var dim = new SolidBrush(!Enabled ? Theme.Line : gold ? Color.FromArgb(70, 50, 20) : Theme.Dim);
            g.DrawString(Caption, font, brush, new RectangleF(r.X, r.Y + 8, r.Width, r.Height / 2), centre);
            g.DrawString(Detail, small, dim, new RectangleF(r.X + 8, r.Y + r.Height / 2, r.Width - 16, r.Height / 2 - 6), centre);
        }
        if (Focused && ShowFocusCues) Theme.Focus(g, ClientRectangle);
    }
}

/// <summary>A panel with a rounded, slightly lighter background.</summary>
internal sealed class Card : Panel
{
    public Card()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme.Smooth(e.Graphics);
        using GraphicsPath path = Theme.Round(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), 14);
        using var fill = new SolidBrush(Color.FromArgb(215, Theme.Panel));
        using var pen = new Pen(Theme.Line);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>The drafted deck: one row per card (cost, name, count) and the mana curve underneath.</summary>
internal sealed class DeckList : Control
{
    private List<(int Count, int Cost, string Name)> cards = new();

    public DeckList()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
    }

    public int Total => cards.Sum(c => c.Count);

    // the server's `arena deck` text: lines "  2x [3] Name"
    public void Set(string text)
    {
        cards = Regex.Matches(text ?? "", @"^\s*(\d+)x \[(\d+)\] (.+?)\s*$", RegexOptions.Multiline)
            .Select(m => (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), m.Groups[3].Value)).ToList();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Smooth(g);
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        using var mana = new SolidBrush(Theme.Mana);
        using var gold = new SolidBrush(Theme.Gold);
        using var font = Theme.Font(9f);
        using var bold = Theme.Font(9f, true);
        var centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var left = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        const int curveHeight = 92;
        int listHeight = Height - curveHeight - 8;
        float row = cards.Count == 0 ? 20 : Math.Min(20f, listHeight / (float)cards.Count);
        if (cards.Count == 0) g.DrawString("Your picks appear here.", font, dim, new RectangleF(0, 0, Width, 40), centre);
        for (int i = 0; i < cards.Count; i++)
        {
            float y = i * row;
            g.FillEllipse(mana, 0, y + 1, row - 2, row - 2);
            g.DrawString(cards[i].Cost.ToString(), bold, Brushes.White, new RectangleF(0, y + 1, row - 2, row - 2), centre);
            g.DrawString(cards[i].Name, font, ink, new RectangleF(row + 4, y, Width - row - 30, row), left);
            if (cards[i].Count > 1) g.DrawString("x" + cards[i].Count, bold, gold, new RectangleF(Width - 26, y, 26, row), centre);
        }
        // mana curve: 0 .. 7+
        int[] curve = new int[8];
        foreach (var c in cards) curve[Math.Min(7, c.Cost)] += c.Count;
        int top = Height - curveHeight, max = Math.Max(1, curve.Max());
        float w = Width / 8f;
        using var bar = new LinearGradientBrush(new Rectangle(0, top, Width, curveHeight), Theme.Gold, Theme.GoldDark, 90f);
        for (int i = 0; i < 8; i++)
        {
            float h = (curveHeight - 34) * curve[i] / (float)max;
            if (curve[i] > 0)
            {
                g.FillRectangle(bar, i * w + 4, top + 16 + (curveHeight - 34 - h), w - 8, h);
                g.DrawString(curve[i].ToString(), font, dim, new RectangleF(i * w, top + (curveHeight - 34 - h), w, 16), centre);
            }
            g.DrawString(i == 7 ? "7+" : i.ToString(), font, dim, new RectangleF(i * w, Height - 18, w, 18), centre);
        }
    }
}

/// <summary>One draft choice: the card's picture (HearthstoneJSON's public image service), or a drawn text card until it loads.</summary>
internal sealed class CardView : Button
{
    private string name = "", meta = "", rules = "", stats = "", cost = "";
    private Color rarity = Color.Gray;
    private bool hover;
    private Image picture;
    private string shown;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly string Cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arena2014", "cards");

    public CardView()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        SetStyle(ControlStyles.Opaque, false);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        MouseEnter += (_, _) => { hover = true; Invalidate(); };
        MouseLeave += (_, _) => { hover = false; Invalidate(); };
    }

    // "[3] Name  (RARE, MAGE, MINION) {2/3} :: rules text @CARD_ID", or "MAGE @HERO_08" for the hero pick
    public void Show(string line)
    {
        Match idMatch = Regex.Match(line, @"\s@(\S+)$");
        string id = idMatch.Success ? idMatch.Groups[1].Value : null;
        if (idMatch.Success) line = line[..idMatch.Index];
        picture = null;
        shown = id;
        if (id != null) _ = LoadPictureAsync(id);
        Match m = Regex.Match(line, @"^\[(\d+)\]\s*(.+?)\s{2}\((\w+), (\w+), (\w+)\)(?:\s*\{(-?\d+)/(-?\d+)\})?(?:\s*::\s*(.*))?$");
        if (!m.Success) (cost, name, meta, rules, stats, rarity) = ("", Title(line), "Hero", "Draft a deck for this class.", "", Theme.Gold);
        else
        {
            cost = m.Groups[1].Value;
            name = m.Groups[2].Value;
            meta = (m.Groups[4].Value == "NEUTRAL" ? "Neutral" : Title(m.Groups[4].Value)) + " " + Title(m.Groups[5].Value);
            stats = m.Groups[6].Success ? $"{m.Groups[6].Value} / {m.Groups[7].Value}" : "";
            rules = m.Groups[8].Value;
            rarity = m.Groups[3].Value switch
            {
                "RARE" => Color.FromArgb(70, 140, 255), "EPIC" => Color.FromArgb(180, 90, 240),
                "LEGENDARY" => Color.FromArgb(255, 150, 40), _ => Color.FromArgb(200, 200, 200),
            };
        }
        AccessibleName = $"{name} {meta} {rules}".Trim();
        Invalidate();
    }

    private async Task LoadPictureAsync(string id)
    {
        try
        {
            if (!Regex.IsMatch(id, "^[A-Za-z0-9_]+$")) return;
            string file = Path.Combine(Cache, id + ".png");
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Cache);
                byte[] bytes = await Http.GetByteArrayAsync($"https://art.hearthstonejson.com/v1/render/latest/enUS/256x/{id}.png");
                await File.WriteAllBytesAsync(file, bytes);
            }
            Image loaded;
            using (var stream = new MemoryStream(await File.ReadAllBytesAsync(file))) loaded = new Bitmap(Image.FromStream(stream));
            if (shown == id && !IsDisposed) { picture = loaded; Invalidate(); }
        }
        catch (Exception) { /* no picture: the text card stays */ }
    }

    public static string Title(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..].ToLower().Replace('_', ' ');

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Smooth(g);
        if (picture != null)
        {
            float scale = Math.Min((float)Width / picture.Width, (float)Height / picture.Height) * (hover ? 1f : 0.93f);
            float w = picture.Width * scale, h = picture.Height * scale;
            if (hover)
            {
                using var glow = new SolidBrush(Color.FromArgb(46, Theme.Gold));
                using GraphicsPath halo = Theme.Round(new RectangleF(2, 2, Width - 4, Height - 4), 18);
                g.FillPath(glow, halo);
            }
            g.DrawImage(picture, (Width - w) / 2, (Height - h) / 2, w, h);
            if (Focused && ShowFocusCues) Theme.Focus(g, ClientRectangle);
            return;
        }
        var area = new RectangleF(8, 8, Width - 16, Height - 16);
        using GraphicsPath path = Theme.Round(area, 14);
        using (var fill = new SolidBrush(hover ? Color.FromArgb(78, 66, 54) : Theme.Field)) g.FillPath(fill, path);
        using (var pen = new Pen(rarity, hover ? 4 : 2)) g.DrawPath(pen, path);
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        using var titleFont = Theme.Font(12f, true);
        using var small = Theme.Font(9f);
        using var body = Theme.Font(10f);
        using var big = Theme.Font(15f, true);
        var centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        int left = 22;
        if (cost.Length > 0)
        {
            using var gem = new SolidBrush(Theme.Mana);
            g.FillEllipse(gem, 18, 18, 38, 38);
            g.DrawString(cost, big, Brushes.White, new RectangleF(18, 18, 38, 38), centre);
            left = 64;
        }
        g.DrawString(name, titleFont, ink, new RectangleF(left, 16, Width - left - 20, 46), new StringFormat { LineAlignment = StringAlignment.Center });
        g.DrawString(meta, small, dim, new RectangleF(22, 68, Width - 44, 20));
        using (var line = new Pen(Theme.Line)) g.DrawLine(line, 22, 92, Width - 22, 92);
        g.DrawString(rules, body, ink, new RectangleF(22, 100, Width - 44, Height - 160));
        if (stats.Length > 0) g.DrawString(stats, big, ink, new RectangleF(0, Height - 58, Width, 36), centre);
    }
}

internal sealed class MainForm : Form
{
    private const int DraftPort = 1123;

    private readonly string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arena2014");
    private string serverDir; // ...\Server: next to this program (a development folder) or installed from server.zip; null until then
    private string gameDir;
    private readonly bool canHost;
    private string draftHost;
    private Process server;
    private bool hosting;

    // connect page
    private readonly Panel connectPage = new() { BackColor = Color.Transparent };
    private readonly TextBox nameBox = new(), joinBox = new(), passBox = new() { UseSystemPasswordChar = true, MaxLength = 100 };
    private string credential = ""; // what the server gave at sign-in (saved; the password is not)
    private readonly ComboBox hostAddress = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat };
    private readonly RoundButton hostTile = new() { Caption = "HOST", Detail = "Run the game on this PC. Your friend joins you.", Size = 15f };
    private readonly RoundButton joinTile = new() { Caption = "JOIN", Detail = "Connect to a friend who is hosting.", Size = 15f };
    private readonly RoundButton connect = new() { Caption = "CONNECT", Primary = true, Size = 13f };
    private readonly Label addressLabel = new(), status = new();
    private readonly ProgressBar progress = new() { Visible = false, Style = ProgressBarStyle.Continuous };

    // draft page
    private readonly Panel draftPage = new() { BackColor = Color.Transparent, Visible = false };
    private readonly Label heading = new(), subheading = new(), connection = new(), deckTitle = new(), message = new();
    private readonly CardView[] picks = { new(), new(), new() };
    private readonly DeckList deck = new();
    private readonly RoundButton newRun = new() { Caption = "New run" }, auto = new() { Caption = "Auto-draft" }, retire = new() { Caption = "Retire run" },
        back = new() { Caption = "Connection" }, password = new() { Caption = "Password" }, play = new() { Caption = "PLAY", Primary = true, Size = 18f }, copy = new() { Caption = "Copy my address" }, mac = new() { Caption = "Mac line" },
        lobbyCreate = new() { Caption = "Create lobby" }, lobbyJoin = new() { Caption = "Join" }, lobbyLeave = new() { Caption = "Leave lobby" };
    private readonly Label lobbyStatus = new();
    private readonly TextBox lobbyCode = new() { MaxLength = 5, CharacterCasing = CharacterCasing.Upper };
    private readonly System.Windows.Forms.Timer lobbyTimer = new() { Interval = 4000 };
    private float draftProgress;

    public MainForm()
    {
        serverDir = FindServerDir();
        gameDir = FindGameDir();
        canHost = serverDir != null || typeof(MainForm).Assembly.GetManifestResourceInfo("server.zip") != null;

        Text = "Arena 2014";
        ClientSize = new Size(1040, 740);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        ForeColor = Theme.Ink;
        Font = Theme.Font(10f);

        BuildConnectPage();
        BuildDraftPage();
        AcceptButton = connect;
        Controls.Add(connectPage);
        Controls.Add(draftPage);

        string[] saved = File.Exists(SettingsFile) ? File.ReadAllLines(SettingsFile) : Array.Empty<string>();
        nameBox.Text = saved.Length > 0 ? saved[0] : Regex.Replace(Environment.UserName, "[^A-Za-z0-9_-]", "");
        joinBox.Text = saved.Length > 2 ? saved[2] : "";
        credential = saved.Length > 4 ? saved[4] : "";
        foreach (string a in LocalAddresses()) hostAddress.Items.Add(a);
        hostAddress.Items.Add(Internet);
        hostAddress.Items.Add("127.0.0.1  (this PC only, for testing)");
        hostAddress.SelectedIndex = saved.Length > 3 && saved[3] == "internet" ? hostAddress.Items.IndexOf(Internet) : 0; // internet only once chosen
        hostTile.Enabled = canHost;
        SetMode(canHost && !(saved.Length > 1 && saved[1] == "join"));
        Say("Choose Host or Join, then Connect.");
        FormClosing += (_, _) => { try { if (server is { HasExited: false }) server.Kill(true); } catch { } if (portsOpened) RouterPorts(null); };

        // ARENA2014_DEMO=pick|ready: the draft page with sample data and no server (to look at the layout)
        if (Environment.GetEnvironmentVariable("ARENA2014_DEMO") is { Length: > 0 } demo)
        {
            connectPage.Visible = false;
            draftPage.Visible = true;
            connection.Text = "Hosting on 100.64.1.20\nYour friend chooses Join and enters that address.";
            string list = "  2x [1] Mana Wyrm\n  1x [2] Frostbolt\n  2x [2] Sorcerer's Apprentice\n  1x [3] Arcane Intellect\n  2x [4] Chillwind Yeti\n  1x [4] Fireball\n  1x [6] Boulderfist Ogre\n  1x [7] Flamestrike";
            ShowDraft(demo == "ready" ? "deck ready (MAGE, 30 cards), record 2-1. In the game press Play"
                : "pick 12 of 30 (MAGE): `arena pick 1`\n  1) [2] Frostbolt  (FREE, MAGE, SPELL) :: Deal 3 damage to a character and Freeze it. @VAN_CS2_024\n  2) [4] Piloted Shredder  (COMMON, NEUTRAL, MINION) {4/3} :: Deathrattle: Summon a random 2-Cost minion. @GVG_096\n  3) [5] Loatheb  (LEGENDARY, NEUTRAL, MINION) {5/5} :: Battlecry: Enemy spells cost (5) more next turn. @FP1_030", list);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        using var fill = new LinearGradientBrush(ClientRectangle, Theme.Back2, Theme.Back, 65f);
        e.Graphics.FillRectangle(fill, ClientRectangle);
        Theme.Smooth(e.Graphics);
        using var title = Theme.Font(26f, true);
        using var small = Theme.Font(10f);
        using var gold = new SolidBrush(Theme.Gold);
        using var dim = new SolidBrush(Theme.Dim);
        e.Graphics.DrawString("ARENA 2014", title, gold, 32, 18);
        e.Graphics.DrawString("Draft from the 2014 cards. Twelve wins or three losses.", small, dim, 38, 66);
        using var line = new Pen(Theme.Line);
        e.Graphics.DrawLine(line, 32, 96, ClientSize.Width - 32, 96);
        if (draftPage.Visible && draftProgress > 0)
        {
            var bar = new RectangleF(32, 93, (ClientSize.Width - 64) * draftProgress, 4);
            using var done = new SolidBrush(Theme.Gold);
            e.Graphics.FillRectangle(done, bar);
        }
    }

    // ---------------------------------------------------------------- pages

    private static Label Styled(Label l, float size, Color colour, bool bold = false)
    {
        l.BackColor = Color.Transparent;
        l.ForeColor = colour;
        l.Font = Theme.Font(size, bold);
        return l;
    }

    private static void Field(Control c)
    {
        c.BackColor = Theme.Field;
        c.ForeColor = Theme.Ink;
        c.Font = Theme.Font(12f);
        if (c is TextBox t) t.BorderStyle = BorderStyle.FixedSingle;
    }

    private void BuildConnectPage()
    {
        connectPage.SetBounds(0, 104, 1040, 636);
        var box = new Card();
        box.SetBounds(220, 36, 600, 470);
        var nameLabel = Styled(new Label { Text = "Your name", AutoSize = true }, 10f, Theme.Dim);
        nameLabel.Location = new Point(40, 30);
        Field(nameBox);
        nameBox.SetBounds(40, 54, 250, 30);
        var passLabel = Styled(new Label { Text = "Password (new name = new account)", AutoSize = true }, 10f, Theme.Dim);
        passLabel.Location = new Point(310, 30);
        Field(passBox);
        passBox.SetBounds(310, 54, 250, 30);
        hostTile.SetBounds(40, 108, 250, 96);
        joinTile.SetBounds(310, 108, 250, 96);
        hostTile.Click += (_, _) => SetMode(true);
        joinTile.Click += (_, _) => SetMode(false);
        Styled(addressLabel, 10f, Theme.Dim);
        addressLabel.SetBounds(40, 226, 520, 22);
        Field(hostAddress);
        hostAddress.SetBounds(40, 250, 520, 30);
        Field(joinBox);
        joinBox.SetBounds(40, 250, 520, 30);
        joinBox.PlaceholderText = "for example 100.64.1.20";
        connect.SetBounds(40, 310, 520, 58);
        connect.Click += async (_, _) => await ConnectAsync();
        Styled(status, 10f, Theme.Ink);
        status.SetBounds(40, 384, 520, 44);
        progress.SetBounds(40, 434, 520, 8);
        box.Controls.AddRange(new Control[] { nameLabel, nameBox, passLabel, passBox, hostTile, joinTile, addressLabel, hostAddress, joinBox, connect, status, progress });
        connectPage.Controls.Add(box);
    }

    private void BuildDraftPage()
    {
        draftPage.SetBounds(0, 104, 1040, 636);
        Styled(heading, 18f, Theme.Ink, true).SetBounds(32, 10, 700, 36);
        Styled(subheading, 10f, Theme.Dim).SetBounds(34, 46, 700, 22);
        for (int i = 0; i < 3; i++)
        {
            int n = i + 1;
            picks[i].SetBounds(32 + i * 240, 78, 232, 350);
            picks[i].Click += async (_, _) => await DraftAsync("pick " + n);
            draftPage.Controls.Add(picks[i]);
        }
        Styled(message, 12f, Theme.Ink);
        message.SetBounds(32, 110, 700, 300);

        var side = new Card();
        side.SetBounds(768, 10, 240, 520);
        Styled(deckTitle, 11f, Theme.Gold, true).SetBounds(16, 12, 208, 24);
        deck.SetBounds(16, 44, 208, 462);
        side.Controls.Add(deckTitle);
        side.Controls.Add(deck);

        newRun.SetBounds(32, 444, 150, 38);
        auto.SetBounds(194, 444, 150, 38);
        retire.SetBounds(356, 444, 150, 38);
        newRun.Click += async (_, _) => await DraftAsync("start");
        auto.Click += async (_, _) => await DraftAsync("auto");
        retire.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "End this run and lose its deck?", "Retire run", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await DraftAsync("retire");
        };

        // friendly lobby: two players who share a code are only matched with each other
        Styled(lobbyStatus, 10f, Theme.Dim).SetBounds(32, 494, 420, 40);
        lobbyCreate.SetBounds(460, 496, 130, 34);
        Field(lobbyCode);
        lobbyCode.SetBounds(600, 499, 70, 28);
        lobbyJoin.SetBounds(678, 496, 72, 34);
        lobbyLeave.SetBounds(460, 496, 130, 34);
        lobbyCreate.Click += async (_, _) => await LobbyAsync("create");
        lobbyJoin.Click += async (_, _) => { if (lobbyCode.Text.Trim().Length > 0) await LobbyAsync("join " + lobbyCode.Text.Trim()); };
        lobbyLeave.Click += async (_, _) => await LobbyAsync("leave");
        lobbyTimer.Tick += async (_, _) => { if (draftPage.Visible && lobbyLeave.Visible) await LobbyAsync(""); }; // see the friend arrive
        lobbyTimer.Start();
        Activated += async (_, _) => { if (draftPage.Visible && play.Enabled) await DraftAsync("status"); }; // back from a game: its record and rating
        draftPage.Controls.AddRange(new Control[] { lobbyStatus, lobbyCreate, lobbyCode, lobbyJoin, lobbyLeave });

        play.SetBounds(32, 548, 260, 68);
        play.Click += async (_, _) => await PlayAsync();
        Styled(connection, 10f, Theme.Dim).SetBounds(310, 552, 440, 60);
        copy.SetBounds(768, 548, 148, 30);
        mac.SetBounds(922, 548, 86, 30);
        back.SetBounds(768, 586, 148, 30);
        password.SetBounds(922, 586, 86, 30);
        password.Click += async (_, _) => await ChangePasswordAsync();
        copy.Click += (_, _) => { Clipboard.SetText(HostAddress); connection.Text = "Address copied: " + HostAddress + "\nSend it to your friend."; };
        // a friend on a Mac pastes this into Terminal: the server hands out the setup script and the draft page (port 1124)
        mac.Click += (_, _) => { Clipboard.SetText($"bash <(curl -fsS http://{HostAddress}:1124/mac)"); connection.Text = "Mac setup line copied.\nYour friend pastes it into Terminal (needs Hearthstone installed)."; };
        back.Click += (_, _) => { draftPage.Visible = false; connectPage.Visible = true; Invalidate(); };
        draftPage.Controls.AddRange(new Control[] { heading, subheading, message, side, newRun, auto, retire, play, connection, copy, mac, back, password });
    }

    private void SetMode(bool host)
    {
        hosting = host && canHost;
        hostTile.Selected = hosting;
        joinTile.Selected = !hosting;
        hostAddress.Visible = hosting;
        joinBox.Visible = !hosting;
        addressLabel.Text = hosting ? "How your friend reaches you: over the internet, or a home / private network address" : "Your friend's address";
        hostTile.Invalidate();
        joinTile.Invalidate();
    }

    private void Say(string text) => status.Text = text;

    // ---------------------------------------------------------------- paths, settings

    private string SettingsFile => Path.Combine(home, "settings.txt");
    private string PlayerName => nameBox.Text.Trim();
    private void SaveSettings() =>
        File.WriteAllLines(SettingsFile, new[] { PlayerName, hosting ? "host" : "join", joinBox.Text.Trim(), hostAddress.Text == Internet ? "internet" : "lan", credential });
    private string HostAddress => hostAddress.Text == Internet ? publicAddress : hostAddress.Text.Split(' ')[0];

    // ---------------------------------------------------------------- internet hosting
    private const string Internet = "Internet  (your public address; opens the ports on your router)";
    private static readonly int[] Ports = { 1119, 3724, 1122, 1123, 1124 }; // lobby, game, shop, draft, web draft (Mac)
    private static readonly HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(10) };
    private string publicAddress, serverHost, internetNote;
    private bool portsOpened;

    // This PC's address on the network that leads to the internet (no packet is sent).
    private static string LanAddress()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect("8.8.8.8", 53);
        return ((System.Net.IPEndPoint)probe.LocalEndPoint).Address.ToString();
    }

    // Asks the router (UPnP, through Windows' own NATUPnP) to forward the server ports to this PC; lan == null removes them again.
    // Returns the router's external address, or null when the router does not do UPnP.
    private static string RouterPorts(string lan)
    {
        try
        {
            dynamic nat = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.NATUPnP"));
            dynamic maps = nat.StaticPortMappingCollection;
            if (maps == null) return null;
            string external = null;
            foreach (int port in Ports)
            {
                try { maps.Remove(port, "TCP"); } catch { }
                if (lan != null) external = maps.Add(port, "TCP", port, lan, true, "Arena 2014").ExternalIPAddress;
            }
            return external;
        }
        catch { return null; }
    }

    private async Task GoOnlineAsync()
    {
        Say("Finding your public address...");
        publicAddress = (await Web.GetStringAsync("https://api.ipify.org")).Trim();
        if (!System.Net.IPAddress.TryParse(publicAddress, out _)) throw new InvalidOperationException("could not find your public address");
        Say("Opening the ports on your router...");
        string lan = LanAddress(), external = await Task.Run(() => RouterPorts(lan));
        portsOpened = external != null;
        internetNote = external == null ? $"Your router did not open the ports itself: forward TCP {string.Join(", ", Ports)} to {lan} in its settings."
            : external != publicAddress ? "Your provider shares your public address (CGNAT), so friends cannot reach you this way. Use a private network address instead."
            : "Router ports are open. Your friend chooses Join and enters that address.";
    }

    private static string FindServerDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            foreach (string candidate in new[] { Path.Combine(dir.FullName, "Server"), Path.Combine(dir.FullName, "OpenHS-Server", "Server") })
                if (File.Exists(Path.Combine(candidate, "run", "HsServer.exe"))) return candidate;
        return null;
    }

    // The private game copy, where the server looks for it too: root\Hearthstone main game, the folder above the root, or the root.
    private string FindGameDir()
    {
        string root = serverDir == null ? home : Path.GetFullPath(Path.Combine(serverDir, ".."));
        string sideBySide = Path.Combine(root, "Hearthstone main game");
        if (serverDir != null)
            foreach (string candidate in new[] { sideBySide, Path.GetFullPath(Path.Combine(root, "..")), root })
                if (File.Exists(Path.Combine(candidate, "Hearthstone.exe"))) return candidate;
        return sideBySide;
    }

    // The server inside this program (server.zip), installed to %LOCALAPPDATA%\Arena2014\Server; again when this program is newer.
    private async Task EnsureServerAsync()
    {
        if (serverDir != null) return;
        using Stream packed = typeof(MainForm).Assembly.GetManifestResourceStream("server.zip")
            ?? throw new InvalidOperationException("this copy can only join: it was built without the server files");
        string target = Path.Combine(home, "Server"), marker = Path.Combine(target, "package.txt"), stamp = packed.Length.ToString();
        if (!File.Exists(marker) || File.ReadAllText(marker) != stamp)
        {
            Say("Installing the server files...");
            using var zip = new ZipArchive(packed);
            await Task.Run(() => zip.ExtractToDirectory(home, overwriteFiles: true));
            File.WriteAllText(marker, stamp);
        }
        serverDir = target;
        gameDir = FindGameDir();
    }

    private static IEnumerable<string> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => (n.Name, a.Address)))
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => $"{a.Address}  ({a.Name})");

    // ---------------------------------------------------------------- connect

    private async Task ConnectAsync()
    {
        if (!Regex.IsMatch(PlayerName, "^[A-Za-z0-9_-]{1,24}$")) { Say("Your name: letters, digits, - and _ only, up to 24."); return; }
        if (!hosting && joinBox.Text.Trim().Length == 0) { Say("Enter your friend's address first."); return; }
        connect.Enabled = false;
        try
        {
            Directory.CreateDirectory(home);
            SaveSettings();
            if (hosting) await EnsureServerAsync();
            await SetupGameAsync();
            if (hosting)
            {
                // the server is rebuilt here when its source is newer than the built one (only where the .NET SDK is installed)
                bool rebuild = await ServerSourceIsNewerAsync();
                if (hostAddress.Text == Internet) await GoOnlineAsync();
                // a server this launcher did not start only listens on this PC: it is replaced, so a friend can connect
                if ((rebuild || server is not { HasExited: false } || serverHost != HostAddress) && await PortOpenAsync("127.0.0.1"))
                {
                    Say("Stopping the running server...");
                    if (server is { HasExited: false }) { server.Kill(true); await server.WaitForExitAsync(); }
                    await RunHiddenAsync(Path.Combine(serverDir, "run", "HsServer.exe"), "local", "--stop");
                    for (int i = 0; i < 15 && await PortOpenAsync("127.0.0.1"); i++) await Task.Delay(1000);
                }
                if (rebuild)
                {
                    Say("Updating the server (about a minute)...");
                    var (code, output) = await RunHiddenAsync("dotnet", "build", Path.Combine(serverDir, "src", "HsServer", "HsServer.csproj"),
                        "-c", "Release", "-o", Path.Combine(serverDir, "run"), "-nologo", "-v", "q");
                    if (code != 0)
                        throw new InvalidOperationException("the server update failed: " + (output.Split('\n').FirstOrDefault(l => l.Contains("error ")) ?? output).Trim());
                }
                if (!await PortOpenAsync("127.0.0.1"))
                {
                    if (!await HasRuntimeAsync())
                        throw new InvalidOperationException("hosting needs the free .NET 9 Runtime from Microsoft (dotnet.microsoft.com/download/dotnet/9.0). Joining works without it.");
                    Say("Starting the server...");
                    var info = new ProcessStartInfo(Path.Combine(serverDir, "run", "HsServer.exe"))
                    {
                        WorkingDirectory = serverDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    };
                    foreach (string a in new[] { "local", "--no-client", "--rules", "sabber", "--host", HostAddress }) info.ArgumentList.Add(a);
                    server = Process.Start(info);
                    serverHost = HostAddress;
                    for (int i = 0; i < 90 && !await PortOpenAsync("127.0.0.1"); i++)
                    {
                        if (server.HasExited) throw new InvalidOperationException("the server stopped while starting (see Server\\logs)");
                        await Task.Delay(1000);
                    }
                }
                draftHost = "127.0.0.1";
            }
            else draftHost = joinBox.Text.Trim();
            if (!await PortOpenAsync(draftHost))
                throw new InvalidOperationException(hosting ? "the server did not start" : $"no server answers at {draftHost}. Is your friend hosting, and is the address right?");
            if (!await SignInAsync()) return;
            connection.Text = hosting ? $"Hosting on {HostAddress}\n" + (hostAddress.Text == Internet ? internetNote : "Your friend chooses Join and enters that address.") : $"Connected to {draftHost}";
            copy.Visible = mac.Visible = hosting;
            password.Visible = credential.Length > 0; // (a server for this PC only has no passwords)
            connectPage.Visible = false;
            draftPage.Visible = true;
            await DraftAsync("status");
            Say("Connected.");
        }
        catch (Exception e) { Say("Could not connect: " + e.Message); }
        finally { connect.Enabled = true; progress.Visible = false; }
    }

    private async Task<bool> ServerSourceIsNewerAsync()
    {
        try
        {
            string src = Path.Combine(serverDir, "src"), built = Path.Combine(serverDir, "run", "HsServer.dll");
            if (!Directory.Exists(src) || !File.Exists(built)) return false;
            DateTime at = File.GetLastWriteTimeUtc(built);
            bool newer = Directory.EnumerateFiles(src, "*.cs*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"))
                .Any(f => File.GetLastWriteTimeUtc(f) > at.AddMinutes(1));
            if (!newer) return false;
            var (code, sdks) = await RunHiddenAsync("dotnet", "--list-sdks");
            return code == 0 && sdks.Trim().Length > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static async Task<bool> HasRuntimeAsync()
    {
        try
        {
            var (code, runtimes) = await RunHiddenAsync("dotnet", "--list-runtimes");
            return code == 0 && Regex.IsMatch(runtimes, @"Microsoft\.NETCore\.App 9\.");
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static async Task<(int Code, string Output)> RunHiddenAsync(string file, params string[] args)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) info.ArgumentList.Add(a);
        using Process p = Process.Start(info);
        Task<string> output = p.StandardOutput.ReadToEndAsync(), errors = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await output + await errors);
    }

    private static async Task<bool> PortOpenAsync(string host)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(host, DraftPort, cts.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }

    // ---------------------------------------------------------------- the private game copy

    private async Task SetupGameAsync()
    {
        string plugin = Path.Combine(gameDir, "BepInEx", "plugins", "HsLocalServer.dll");
        if (!File.Exists(Path.Combine(gameDir, "Hearthstone.exe")))
        {
            string live = LiveInstall() ?? throw new InvalidOperationException("Hearthstone is not installed on this PC. Install it with Battle.net first.");
            Say("First start: making a private copy of Hearthstone (about 12 GB). This takes a few minutes.");
            progress.Visible = true;
            var files = Directory.EnumerateFiles(live, "*", SearchOption.AllDirectories).ToList();
            long total = files.Sum(f => new FileInfo(f).Length), done = 0;
            var report = new Progress<int>(p => progress.Value = Math.Clamp(p, 0, 100));
            await Task.Run(() =>
            {
                foreach (string from in files)
                {
                    string to = Path.Combine(gameDir, Path.GetRelativePath(live, from));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: true);
                    done += new FileInfo(from).Length;
                    ((IProgress<int>)report).Report((int)(done * 100 / Math.Max(1, total)));
                }
            });
        }
        if (!File.Exists(plugin))
        {
            using Stream payload = typeof(MainForm).Assembly.GetManifestResourceStream("payload.zip")
                ?? throw new InvalidOperationException("this launcher was built without its mod files");
            Say("Installing the mod loader...");
            using var zip = new ZipArchive(payload);
            await Task.Run(() => zip.ExtractToDirectory(gameDir, overwriteFiles: true));
        }
        else UpdatePlugin(plugin);
    }

    // The plugin of an older launcher is replaced; one built here later than this launcher's is kept.
    private static void UpdatePlugin(string plugin)
    {
        using Stream payload = typeof(MainForm).Assembly.GetManifestResourceStream("payload.zip");
        if (payload == null) return;
        using var zip = new ZipArchive(payload);
        ZipArchiveEntry ours = zip.GetEntry("BepInEx/plugins/HsLocalServer.dll");
        if (ours == null || ours.LastWriteTime.DateTime <= File.GetLastWriteTime(plugin)) return;
        try { ours.ExtractToFile(plugin, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the game is running with it: the next start replaces it
    }

    private static string LiveInstall()
    {
        foreach (string key in new[] { @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone" })
        {
            using RegistryKey k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("InstallLocation") is string path && File.Exists(Path.Combine(path, "Hearthstone.exe"))) return path;
        }
        string usual = @"C:\Program Files (x86)\Hearthstone";
        return File.Exists(Path.Combine(usual, "Hearthstone.exe")) ? usual : null;
    }

    // ---------------------------------------------------------------- the draft

    // a draft command as the signed-in player (a server that only serves this PC takes the bare name)
    private Task<string> AskAsync(string command) => SendAsync($"{(credential.Length > 0 ? credential : PlayerName)}\t{command}");

    private async Task<string> SendAsync(string line)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(draftHost, DraftPort);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    // Without a typed password: the saved credential, if the server still takes it. With one: sign in, or make the account
    // when the name is new. False = the player has something to fix (said in the status line).
    private async Task<bool> SignInAsync()
    {
        if (!credential.StartsWith(PlayerName + ".", StringComparison.OrdinalIgnoreCase)) credential = "";
        if (passBox.Text.Length == 0)
        {
            string reply = await AskAsync("lobby");
            // a server that does not know this credential (another host, or one for this PC only): try the bare name
            if (reply.StartsWith("error:") && credential.Length > 0) { credential = ""; reply = await AskAsync("lobby"); }
            if (!reply.StartsWith("error:")) return true;
            Say("Type your password. New here? Choose one (8 or more characters, used nowhere else) to create your account.");
            return false;
        }
        string answer = await SendAsync($"{PlayerName}\tlogin {passBox.Text}");
        if (answer == "error: no account has that name") answer = await SendAsync($"{PlayerName}\tregister {passBox.Text}");
        if (!answer.StartsWith("ok ")) { Say("Could not sign in: " + Regex.Replace(answer, "^error: ", "")); return false; }
        credential = answer[3..].Trim();
        passBox.Text = "";
        SaveSettings();
        return true;
    }

    private async Task ChangePasswordAsync()
    {
        using var form = new Form
        {
            Text = "Change password", ClientSize = new Size(320, 206), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, BackColor = Theme.Back, ForeColor = Theme.Ink, Font = Font,
        };
        TextBox old = new() { UseSystemPasswordChar = true, MaxLength = 100, AccessibleName = "Password now" },
            fresh = new() { UseSystemPasswordChar = true, MaxLength = 100, AccessibleName = "New password, 8 or more characters" };
        Field(old);
        Field(fresh);
        old.SetBounds(20, 34, 280, 30);
        fresh.SetBounds(20, 98, 280, 30);
        // (labels, not placeholders: a focused box hides its placeholder)
        Label Over(string text, int y) => new() { Text = text, ForeColor = Theme.Dim, Location = new Point(18, y), AutoSize = true };
        var ok = new RoundButton { Caption = "Change", DialogResult = DialogResult.OK, Primary = true };
        var cancel = new RoundButton { Caption = "Cancel", DialogResult = DialogResult.Cancel };
        ok.SetBounds(110, 150, 90, 34);
        cancel.SetBounds(210, 150, 90, 34);
        form.Controls.AddRange(new Control[] { Over("Password now", 12), old, Over("New password (8 or more characters)", 76), fresh, ok, cancel });
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        if (form.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string answer = await SendAsync($"{PlayerName}\tpassword {old.Text}\t{fresh.Text}");
            if (answer.StartsWith("ok ")) { credential = answer[3..].Trim(); SaveSettings(); }
            connection.Text = answer.StartsWith("ok ") ? "Password changed. Sign in again on your other devices.\nA running game needs a restart from here." : "Not changed: " + Regex.Replace(answer, "^error: ", "");
        }
        catch (Exception e) { connection.Text = "Not changed: " + e.Message; }
    }

    private string rating = "";

    private async Task LobbyAsync(string command)
    {
        if (draftHost == null) return;
        try
        {
            string mine = await AskAsync("rating"); // "rating 1016: ..." (games against other players in the open queue)
            rating = mine.StartsWith("rating ") ? mine.Split(':')[0] + "  ·  " : "";
            ShowLobby(await AskAsync(("lobby " + command).Trim()));
        }
        catch (Exception e) when (e is SocketException or IOException) { }
    }

    private void ShowLobby(string text)
    {
        bool inLobby = text.StartsWith("lobby ");
        lobbyStatus.Text = rating + "Friendly lobby\n" + Regex.Replace(text, "^error: ", "");
        lobbyCreate.Visible = lobbyCode.Visible = lobbyJoin.Visible = !inLobby;
        lobbyLeave.Visible = inLobby;
    }

    private int draftAsked;

    private async Task DraftAsync(string command)
    {
        if (draftHost == null) return;
        int asked = ++draftAsked; // (only the newest question's answer is shown)
        try
        {
            await LobbyAsync("");
            string text = await AskAsync(command);
            string list = await AskAsync("deck");
            if (asked == draftAsked) ShowDraft(text, list);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            heading.Text = "The server did not answer";
            subheading.Text = e.Message;
        }
    }

    // The server's text: lines "  1) ..." are the three choices; the first line says where the run stands.
    private void ShowDraft(string text, string list)
    {
        text ??= "";
        var choices = new string[3];
        foreach (Match m in Regex.Matches(text, @"^\s*([123])\)\s*(.+?)\s*$", RegexOptions.Multiline))
            choices[int.Parse(m.Groups[1].Value) - 1] = m.Groups[2].Value;
        bool picking = choices.All(c => c != null);
        Match pick = Regex.Match(text, @"pick (\d+) of 30 \((\w+)\)"), ready = Regex.Match(text, @"deck ready \((\w+), 30 cards\), record (\d+)-(\d+)"),
            over = Regex.Match(text, @"run is over at (\d+)-(\d+)");

        deck.Set(ready.Success || pick.Success ? list : "");
        deckTitle.Text = $"Your deck  {deck.Total}/30";
        message.Visible = !picking;
        for (int i = 0; i < 3; i++)
        {
            picks[i].Visible = picking;
            if (picking) picks[i].Show(choices[i]);
        }
        bool runOpen = picking || ready.Success;
        newRun.Visible = !runOpen;
        auto.Visible = !ready.Success;
        retire.Visible = runOpen;
        play.Enabled = ready.Success;
        draftProgress = ready.Success ? 1f : pick.Success ? (int.Parse(pick.Groups[1].Value) - 1) / 30f : 0f;

        if (ready.Success)
        {
            heading.Text = $"Your {CardView.Title(ready.Groups[1].Value)} deck is ready";
            subheading.Text = $"Record {ready.Groups[2].Value} wins, {ready.Groups[3].Value} losses. Three losses end the run.";
            message.Text = "Press PLAY. Then, in the game:\n\n   1.  Open Hearthstone\n   2.  Click the badge at the top right and choose Casual\n   3.  Pick the deck \"Arena 2014\"\n   4.  Press Play\n\n" +
                           "You and your friend press Play within 30 seconds of each other.\nOn your own, you get a computer opponent.\n\nThe game always uses your drafted deck, whatever the deck screen shows.";
        }
        else if (picking && pick.Success)
        {
            heading.Text = $"Pick {pick.Groups[1].Value} of 30";
            subheading.Text = CardView.Title(pick.Groups[2].Value) + ". Click the card you want.";
        }
        else if (picking)
        {
            heading.Text = "Choose your hero";
            subheading.Text = "Your deck is drafted from this class and the neutral cards.";
        }
        else if (over.Success)
        {
            heading.Text = $"Run over: {over.Groups[1].Value} wins, {over.Groups[2].Value} losses";
            subheading.Text = "That deck is gone. Start a new run to play again.";
            message.Text = "";
        }
        else
        {
            bool error = text.StartsWith("error", StringComparison.OrdinalIgnoreCase);
            heading.Text = error ? "Something went wrong" : "No run yet";
            subheading.Text = error ? text.Trim() : "Start a new run: pick a hero, then 30 cards.";
            message.Text = "";
        }
        Invalidate(new Rectangle(0, 88, ClientSize.Width, 14));
    }

    // ---------------------------------------------------------------- the game

    private async Task PlayAsync()
    {
        try
        {
            play.Enabled = false;
            await SetupGameAsync();
            string profile = Path.Combine(home, "profile-" + PlayerName);
            string appData = Path.Combine(profile, "Roaming"), localAppData = Path.Combine(profile, "Local");
            string hsLocal = Path.Combine(localAppData, "Blizzard", "Hearthstone");
            Directory.CreateDirectory(appData);
            Directory.CreateDirectory(hsLocal);
            // the real install's graphics settings (without them the new-player intro plays again)
            foreach (string name in new[] { "options.txt", "log.config" })
            {
                string live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blizzard", "Hearthstone", name);
                if (File.Exists(live) && !File.Exists(Path.Combine(hsLocal, name))) File.Copy(live, Path.Combine(hsLocal, name));
            }
            var info = new ProcessStartInfo(Path.Combine(gameDir, "Hearthstone.exe")) { WorkingDirectory = gameDir, UseShellExecute = false };
            info.ArgumentList.Add("-launch");
            info.Environment["HS_LOCAL_SERVER"] = "1";
            info.Environment["HS_LOCAL_SERVER_HOST"] = hosting ? "127.0.0.1" : draftHost;
            info.Environment["HS_LOCAL_SERVER_ACCOUNT"] = credential.Length > 0 ? credential : PlayerName; // the plugin logs in with it
            info.Environment["APPDATA"] = appData;
            info.Environment["LOCALAPPDATA"] = localAppData;
            Process.Start(info);
            connection.Text = "The game is starting.\nHearthstone, Casual, \"Arena 2014\", Play.";
        }
        catch (Exception e) { connection.Text = "Could not start the game: " + e.Message; }
        finally { await Task.Delay(4000); play.Enabled = true; }
    }
}
