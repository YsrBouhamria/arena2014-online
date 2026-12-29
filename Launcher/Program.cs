using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        // one window per profile: a second one would stop the first one's server. It brings the first one forward instead.
        string profile = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(MainForm.home).TrimEnd('\\').ToLowerInvariant())))[..16];
        using var one = new Mutex(true, "Arena2014-" + profile, out bool first);
        if (!first) { MainForm.ShowOther(); return; }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

/// <summary>Colours, fonts and the scale. Everything is laid out and drawn for a 1120 x 780 window; <see cref="K"/> makes it
/// larger on a display with scaling, as far as the screen has room.</summary>
internal static class Theme
{
    public const int Width = 1120, Height = 780;
    public static readonly float K = Scale();

    private static float Scale()
    {
        using Graphics g = Graphics.FromHwnd(IntPtr.Zero);
        Rectangle room = Screen.PrimaryScreen!.WorkingArea;
        float wanted = float.TryParse(Environment.GetEnvironmentVariable("ARENA2014_SCALE"), out float asked) ? asked : g.DpiX / 96f; // (the variable: to look at a layout)
        return Math.Clamp(Math.Min(wanted, Math.Min(room.Width / (Width + 20f), room.Height / (Height + 45f))), 0.6f, 4f);
    }

    // The keyboard's place, clear on the dark and on the gold buttons (the system's dotted line was lost on both).
    public static void Focus(Graphics g, float w, float h)
    {
        using (var dark = new Pen(Color.Black, 3f)) g.DrawRectangle(dark, 5, 5, w - 11, h - 11);
        using var light = new Pen(Color.White, 1f);
        g.DrawRectangle(light, 5, 5, w - 11, h - 11);
    }

    public static readonly Color Back = Color.FromArgb(17, 14, 13), Back2 = Color.FromArgb(58, 38, 24), Panel = Color.FromArgb(34, 27, 23),
        Field = Color.FromArgb(54, 44, 37), Gold = Color.FromArgb(244, 202, 104), GoldDark = Color.FromArgb(184, 132, 46),
        Ink = Color.FromArgb(244, 237, 224), Dim = Color.FromArgb(182, 169, 150), Line = Color.FromArgb(92, 74, 56), Mana = Color.FromArgb(46, 110, 214),
        Loss = Color.FromArgb(206, 74, 58);

    private static FontFamily Family(bool serif) => new(serif ? "Palatino Linotype" : "Segoe UI");
    /// <summary>For drawing (after <see cref="Begin"/>, which scales); size in points at 100%.</summary>
    public static Font Font(float size, bool bold = false, bool serif = false) => new(Family(serif), size * 96 / 72, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
    /// <summary>For a control, which draws its own text.</summary>
    public static Font Scaled(float size, bool bold = false, bool serif = false) => new(Family(serif), size * 96 / 72 * K, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);

    public static readonly StringFormat Centre = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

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


    /// <summary>Smooth drawing in the 100% layout's units.</summary>
    public static void Begin(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.ScaleTransform(K, K);
    }
}

/// <summary>The menus in the launcher's colours.</summary>
internal sealed class DarkMenu : ToolStripProfessionalRenderer
{
    private sealed class Colours : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Panel;
        public override Color ImageMarginGradientBegin => Theme.Panel;
        public override Color ImageMarginGradientMiddle => Theme.Panel;
        public override Color ImageMarginGradientEnd => Theme.Panel;
        public override Color MenuBorder => Theme.Line;
        public override Color MenuItemBorder => Theme.Gold;
        public override Color MenuItemSelected => Theme.Field;
        public override Color SeparatorDark => Theme.Line;
    }

    public DarkMenu() : base(new Colours()) => RoundedEdges = false;

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Ink : Theme.Dim;
        base.OnRenderItemText(e);
    }

    /// <summary>Opens a menu under a button.</summary>
    public static void Show(Control under, IEnumerable<(string Text, Action Do)> items)
    {
        var menu = new ContextMenuStrip { Renderer = new DarkMenu(), Font = Theme.Scaled(10.5f), ShowImageMargin = false, BackColor = Theme.Panel };
        foreach (var (text, act) in items)
        {
            var item = new ToolStripMenuItem(text) { Padding = new Padding(4, (int)(5 * Theme.K), 4, (int)(5 * Theme.K)) };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => under.BeginInvoke(menu.Dispose);
        menu.Show(under, new Point(0, under.Height + 2));
    }
}

/// <summary>A rounded button: gold (primary), outlined, a selectable tile (Selected), or only its text (Quiet).</summary>
internal sealed class RoundButton : Button // (a real button: keyboard and screen readers can use it)
{
    public bool Primary, Selected, Quiet;
    [System.ComponentModel.DefaultValue("")] public string Caption { get => Text; set => Text = value; }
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
        Theme.Begin(g);
        float w = Width / Theme.K, h = Height / Theme.K;
        var r = new RectangleF(1.5f, 1.5f, w - 3, h - 3);
        using GraphicsPath path = Theme.Round(r, Math.Min(12, h / 2f - 2));
        bool gold = Primary || Selected;
        Color top = !Enabled ? Theme.Field : gold ? (hover ? Color.FromArgb(255, 214, 120) : Theme.Gold) : hover ? Color.FromArgb(74, 61, 49) : Theme.Field;
        Color bottom = !Enabled ? Theme.Field : gold ? Theme.GoldDark : Theme.Panel;
        if (down) (top, bottom) = (bottom, top);
        if (!Quiet) using (var fill = new LinearGradientBrush(r, top, bottom, 90f)) g.FillPath(fill, path);
        if (!Quiet) using (var pen = new Pen(Enabled ? (gold ? Theme.Gold : hover ? Theme.Gold : Theme.Line) : Theme.Line, gold ? 2f : 1.4f)) g.DrawPath(pen, path);
        Color ink = !Enabled ? Theme.Dim : gold ? Theme.Back : Quiet && hover ? Theme.Gold : Theme.Ink;
        using var brush = new SolidBrush(ink);
        using var font = Theme.Font(Size, true, serif: Primary);
        g.DrawString(Caption, font, brush, r, Theme.Centre);
        if (Focused && ShowFocusCues) Theme.Focus(g, w, h);
    }
}

/// <summary>A panel with a rounded, slightly lighter background.</summary>
internal class Card : Panel
{
    public Card()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme.Begin(e.Graphics);
        using GraphicsPath path = Theme.Round(new RectangleF(0.5f, 0.5f, Width / Theme.K - 1.5f, Height / Theme.K - 1.5f), 16);
        using var fill = new SolidBrush(Color.FromArgb(222, Theme.Panel));
        using var pen = new Pen(Theme.Line);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>A text box in a rounded field, with its label above it: gold edge while it is typed in.</summary>
internal sealed class Entry : Panel
{
    public readonly TextBox Box = new() { BorderStyle = BorderStyle.None, BackColor = Theme.Field, ForeColor = Theme.Ink };
    private readonly string label;
    private readonly int top;

    public Entry(string label)
    {
        this.label = label;
        top = label.Length > 0 ? 24 : 0;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
        Box.AccessibleName = label;
        Box.Font = Theme.Scaled(12.5f);
        Controls.Add(Box);
        Box.GotFocus += (_, _) => Invalidate();
        Box.LostFocus += (_, _) => Invalidate();
        Click += (_, _) => Box.Focus();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        int y = (int)(top * Theme.K), side = (int)(14 * Theme.K);
        Box.SetBounds(side, y + (Height - y - Box.PreferredHeight) / 2, Math.Max(10, Width - 2 * side), Box.PreferredHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme.Begin(e.Graphics);
        float w = Width / Theme.K, h = Height / Theme.K;
        using var dim = new SolidBrush(Theme.Dim);
        using var small = Theme.Font(10f);
        e.Graphics.DrawString(label, small, dim, 0, 0);
        using GraphicsPath path = Theme.Round(new RectangleF(1, top + 1, w - 2.5f, h - top - 2.5f), 10);
        using var fill = new SolidBrush(Theme.Field);
        using var pen = new Pen(Box.Focused ? Theme.Gold : Theme.Line, Box.Focused ? 2f : 1.2f);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>Where the run stands: wins of twelve in the ring, one mark per loss of three.</summary>
internal sealed class RunBoard : Label // (a label: its Text is what a screen reader gets; it is drawn here)
{
    private int wins, losses;

    public RunBoard()
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
    }

    public void Set(int won, int lost)
    {
        (wins, losses) = (won, lost);
        Text = $"{won} {(won == 1 ? "win" : "wins")}, {lost} {(lost == 1 ? "loss" : "losses")}";
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Begin(g);
        float w = Width / Theme.K;
        var ring = new RectangleF(w / 2 - 82, 34, 164, 164);
        using (var glow = new GraphicsPath())
        {
            glow.AddEllipse(RectangleF.Inflate(ring, 34, 34));
            using var light = new PathGradientBrush(glow) { CenterColor = Color.FromArgb(70, Theme.Gold), SurroundColors = new[] { Color.Transparent } };
            g.FillPath(light, glow);
        }
        using (var inside = new SolidBrush(Theme.Back)) g.FillEllipse(inside, ring);
        using (var rest = new Pen(Theme.Line, 10)) g.DrawEllipse(rest, ring);
        using (var done = new Pen(Theme.Gold, 10) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            if (wins > 0) g.DrawArc(done, ring, -90, Math.Min(12, wins) * 30);
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        using var big = Theme.Font(54f, true, serif: true);
        using var small = Theme.Font(11f);
        g.DrawString(wins.ToString(), big, ink, new RectangleF(ring.X, ring.Y + 6, ring.Width, ring.Height - 36), Theme.Centre);
        g.DrawString(wins == 1 ? "win" : "wins", small, dim, new RectangleF(ring.X, ring.Bottom - 58, ring.Width, 24), Theme.Centre);
        for (int i = 0; i < 3; i++)
        {
            var mark = new RectangleF(w / 2 - 69 + i * 50, 220, 38, 38);
            using var fill = new SolidBrush(i < losses ? Theme.Loss : Theme.Field);
            using var edge = new Pen(i < losses ? Color.FromArgb(240, 140, 120) : Theme.Line, 1.5f);
            g.FillEllipse(fill, mark);
            g.DrawEllipse(edge, mark);
            if (i >= losses) continue;
            using var cross = new Pen(Color.White, 3.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(cross, mark.X + 12, mark.Y + 12, mark.Right - 12, mark.Bottom - 12);
            g.DrawLine(cross, mark.Right - 12, mark.Y + 12, mark.X + 12, mark.Bottom - 12);
        }
        g.DrawString("Three losses end the run", small, dim, new RectangleF(0, 264, w, 24), Theme.Centre);
    }
}

/// <summary>The drafted deck: one row per card (cost, name, count) and the mana curve underneath.</summary>
internal sealed class DeckList : Label // (as RunBoard)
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
        Text = cards.Count == 0 ? "Your deck is empty" : "Your deck: " + string.Join(", ", cards.Select(c => $"{c.Count} {c.Name} cost {c.Cost}"));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Begin(g);
        float w0 = this.Width / Theme.K, h0 = this.Height / Theme.K;
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        using var mana = new SolidBrush(Theme.Mana);
        using var gold = new SolidBrush(Theme.Gold);
        using var font = Theme.Font(9f);
        using var bold = Theme.Font(9f, true);
        var left = new StringFormat { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        const int curveHeight = 92;
        float listHeight = h0 - curveHeight - 8;
        float row = cards.Count == 0 ? 22 : Math.Min(22f, listHeight / (float)cards.Count);
        if (cards.Count == 0) g.DrawString("Your picks appear here.", font, dim, new RectangleF(0, 0, w0, 40), Theme.Centre);
        for (int i = 0; i < cards.Count; i++)
        {
            float y = i * row;
            g.FillEllipse(mana, 0, y + 1, row - 2, row - 2);
            g.DrawString(cards[i].Cost.ToString(), bold, Brushes.White, new RectangleF(0, y + 1, row - 2, row - 2), Theme.Centre);
            g.DrawString(cards[i].Name, font, ink, new RectangleF(row + 4, y, w0 - row - 30, row), left);
            if (cards[i].Count > 1) g.DrawString("x" + cards[i].Count, bold, gold, new RectangleF(w0 - 26, y, 26, row), Theme.Centre);
        }
        // mana curve: 0 .. 7+
        int[] curve = new int[8];
        foreach (var c in cards) curve[Math.Min(7, c.Cost)] += c.Count;
        float top = h0 - curveHeight;
        int max = Math.Max(1, curve.Max());
        float w = w0 / 8f;
        using var bar = new LinearGradientBrush(new RectangleF(0, top, w0, curveHeight), Theme.Gold, Theme.GoldDark, 90f);
        for (int i = 0; i < 8; i++)
        {
            float h = (curveHeight - 34) * curve[i] / (float)max;
            if (curve[i] > 0)
            {
                g.FillRectangle(bar, i * w + 4, top + 16 + (curveHeight - 34 - h), w - 8, h);
                g.DrawString(curve[i].ToString(), font, dim, new RectangleF(i * w, top + (curveHeight - 34 - h), w, 16), Theme.Centre);
            }
            g.DrawString(i == 7 ? "7+" : i.ToString(), font, dim, new RectangleF(i * w, h0 - 18, w, 18), Theme.Centre);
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
        AccessibleName = string.Join(", ", new[] { name, cost.Length > 0 ? "cost " + cost : "", meta, stats, rules }.Where(s => s.Length > 0)); // (what the picture shows)
        Invalidate();
    }

    private async Task LoadPictureAsync(string id)
    {
        Image loaded = await PictureAsync(id);
        if (loaded != null && shown == id && !IsDisposed) { picture = loaded; Invalidate(); }
    }

    /// <summary>A card's picture (kept on disk after the first time), or null: then the text card stays.</summary>
    public static async Task<Image> PictureAsync(string id)
    {
        try
        {
            if (!Regex.IsMatch(id, "^[A-Za-z0-9_]+$")) return null;
            string file = Path.Combine(Cache, id + ".png");
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Cache);
                byte[] bytes = await Http.GetByteArrayAsync($"https://art.hearthstonejson.com/v1/render/latest/enUS/256x/{id}.png");
                await File.WriteAllBytesAsync(file, bytes);
            }
            using var stream = new MemoryStream(await File.ReadAllBytesAsync(file));
            return new Bitmap(Image.FromStream(stream));
        }
        catch (Exception) { return null; }
    }

    public static string Title(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..].ToLower().Replace('_', ' ');

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Begin(g);
        float w0 = this.Width / Theme.K, h0 = this.Height / Theme.K;
        if (picture != null)
        {
            float scale = Math.Min(w0 / picture.Width, h0 / picture.Height) * (hover ? 1f : 0.93f);
            float w = picture.Width * scale, h = picture.Height * scale;
            if (hover)
            {
                using var glow = new SolidBrush(Color.FromArgb(46, Theme.Gold));
                using GraphicsPath halo = Theme.Round(new RectangleF(2, 2, w0 - 4, h0 - 4), 18);
                g.FillPath(glow, halo);
            }
            g.DrawImage(picture, (w0 - w) / 2, (h0 - h) / 2, w, h);
            if (Focused && ShowFocusCues) Theme.Focus(g, w0, h0);
            return;
        }
        var area = new RectangleF(8, 8, w0 - 16, h0 - 16);
        using GraphicsPath path = Theme.Round(area, 14);
        using (var fill = new SolidBrush(hover ? Color.FromArgb(78, 66, 54) : Theme.Field)) g.FillPath(fill, path);
        using (var pen = new Pen(rarity, hover ? 4 : 2)) g.DrawPath(pen, path);
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        using var titleFont = Theme.Font(12f, true);
        using var small = Theme.Font(9f);
        using var body = Theme.Font(10f);
        using var big = Theme.Font(15f, true);
        int left = 22;
        if (cost.Length > 0)
        {
            using var gem = new SolidBrush(Theme.Mana);
            g.FillEllipse(gem, 18, 18, 38, 38);
            g.DrawString(cost, big, Brushes.White, new RectangleF(18, 18, 38, 38), Theme.Centre);
            left = 64;
        }
        g.DrawString(name, titleFont, ink, new RectangleF(left, 16, w0 - left - 20, 46), new StringFormat { LineAlignment = StringAlignment.Center });
        g.DrawString(meta, small, dim, new RectangleF(22, 68, w0 - 44, 20));
        using (var line = new Pen(Theme.Line)) g.DrawLine(line, 22, 92, w0 - 22, 92);
        g.DrawString(rules, body, ink, new RectangleF(22, 100, w0 - 44, h0 - 160));
        if (stats.Length > 0) g.DrawString(stats, big, ink, new RectangleF(0, h0 - 58, w0, 36), Theme.Centre);
    }
}

internal sealed class MainForm : Form
{
    private const int DraftPort = 1123;

    // (ARENA2014_HOME: a second launcher on one PC, to try hosting and joining together)
    private static readonly string OtherHome = Environment.GetEnvironmentVariable("ARENA2014_HOME");
    internal static readonly string home = OtherHome is { Length: > 0 } ? OtherHome
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arena2014");
    private string serverDir; // ...\Server: next to this program (a development folder) or installed from server.zip; null until then
    private string gameDir;
    private readonly bool canHost;
    private static readonly string AppVersion = typeof(MainForm).Assembly.GetName().Version!.ToString(3); // (Server\Version.props)
    private string draftHost;
    private Process server, game;
    private Tunnel tunnel; // joined: the encrypted way to the host
    private Invite joined;
    private bool hosting, online; // neither: joining a friend

    /// <summary>The public server that "Play online" joins, as an invite: Launcher/online.txt when this program was built
    /// (ARENA2014_ONLINE instead, to try one). Null: there is none, and no such button.</summary>
    private static readonly string OnlineText = Environment.GetEnvironmentVariable("ARENA2014_ONLINE") ?? BuiltIn("online.txt") ?? "";
    private static readonly Invite Online = Invite.Parse(OnlineText) is { } i ? i with { Lobby = "" } : null;
    private static readonly Invite OnlineSpare = Invite.Parse(OnlineText.Trim().Split('\n')[^1]); // (a second line: the same server by its number)
    private bool OnPublic => !hosting && joined != null && joined.Key == Online?.Key; // (also by a friend's invite to it)
    private static string BuiltIn(string name)
    {
        using Stream s = typeof(MainForm).Assembly.GetManifestResourceStream(name);
        return s == null ? null : new StreamReader(s).ReadToEnd();
    }

    // connect page
    private readonly Panel connectPage = new() { BackColor = Color.Transparent };
    private readonly Entry invite = new("Your friend's invite"), nameBox = new("Your name"), passBox = new("Password");
    private readonly RoundButton onlineTile = new() { Caption = "Play online", Size = 12f }, joinTile = new() { Caption = "Join a friend", Size = 12f }, hostTile = new() { Caption = "Host a game", Size = 12f },
        how = new() { Size = 11f }, connect = new() { Primary = true, Size = 16f };
    private readonly RoundButton forgot = new() { Caption = "Forgot password", Quiet = true, Size = 10f, Visible = false };
    private readonly Label howLabel = new(), about = new(), hint = new(), passHint = new(), status = new();
    private readonly ProgressBar progress = new() { Visible = false, Style = ProgressBarStyle.Continuous };
    private readonly Image[] fan = new Image[3];

    // draft page
    private readonly Panel draftPage = new() { BackColor = Color.Transparent, Visible = false };
    private readonly Label heading = new(), subheading = new(), who = new(), deckTitle = new(), message = new(), friendTitle = new(), friendText = new();
    private readonly CardView[] picks = { new(), new(), new() };
    private readonly RunBoard board = new();
    private readonly DeckList deck = new();
    private readonly RoundButton newRun = new() { Caption = "Start drafting", Primary = true, Size = 14f }, auto = new() { Caption = "Pick the rest for me", Quiet = true, Size = 10f },
        retire = new() { Caption = "Retire this run", Quiet = true, Size = 10f }, more = new() { Caption = "Menu  ▾", Size = 10f },
        play = new() { Caption = "PLAY", Primary = true, Size = 24f }, inviteFriend = new() { Caption = "Invite a friend", Size = 11f },
        letIn = new() { Caption = "Let friends in", Primary = true, Size = 10.5f, Visible = false },
        haveCode = new() { Caption = "I have a code", Quiet = true, Size = 10f }, leave = new() { Caption = "Leave lobby", Quiet = true, Size = 10f };
    private readonly System.Windows.Forms.Timer lobbyTimer = new() { Interval = 4000 };
    private float draftProgress;
    private Bitmap backdrop;

    public MainForm()
    {
        serverDir = FindServerDir();
        gameDir = FindGameDir();
        canHost = serverDir != null || typeof(MainForm).Assembly.GetManifestResourceInfo("server.zip") != null;

        Text = "Arena 2014  " + AppVersion;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        DarkTitle(this);
        AutoScaleMode = AutoScaleMode.None; // (Theme.K does it)
        ClientSize = new Size(Theme.Width, Theme.Height);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        BackColor = Theme.Back;
        ForeColor = Theme.Ink;
        Font = Theme.Scaled(10f);

        BuildConnectPage();
        BuildDraftPage();
        AcceptButton = connect;
        Controls.Add(connectPage);
        Controls.Add(draftPage);
        Scale(new SizeF(Theme.K, Theme.K));
        ClientSize = new Size((int)(Theme.Width * Theme.K), (int)(Theme.Height * Theme.K));

        bool known = LoadSettings();
        if (addressChoice.Length == 0) addressChoice = LocalAddresses().FirstOrDefault().Address ?? ThisPc;
        hostTile.Enabled = canHost;
        SetMode(canHost && hosting, online || !known);
        Activated += (_, _) => LookForInvite(switchToJoin: !known);
        FormClosing += OnClosing;
        if (File.Exists(PortsFile)) portCleanup = Task.Run(ClosePort); // the last time it ended without closing the router's port
        _ = LoadFanAsync();

        // ARENA2014_DEMO=pick|hero|ready|blocked: the draft page with sample data and no server (to look at the layout)
        if (Environment.GetEnvironmentVariable("ARENA2014_DEMO") is { Length: > 0 } demo)
        {
            ShowPage(draft: true);
            who.Text = "Ann   ·   rating 1016";
            string list = demo is "ready" or "blocked"
                ? "  2x [1] Mana Wyrm\n  1x [1] Zombie Chow\n  2x [2] Frostbolt\n  2x [2] Haunted Creeper\n  1x [2] Mad Scientist\n  2x [2] Sorcerer's Apprentice\n  2x [3] Arcane Intellect\n  2x [3] Harvest Golem\n  1x [3] Spider Tank\n  2x [4] Chillwind Yeti\n  2x [4] Fireball\n  2x [4] Piloted Shredder\n  2x [4] Water Elemental\n  1x [5] Azure Drake\n  1x [5] Sludge Belcher\n  2x [6] Boulderfist Ogre\n  1x [7] Dr. Boom\n  2x [7] Flamestrike"
                : "  2x [1] Mana Wyrm\n  1x [2] Frostbolt\n  2x [2] Sorcerer's Apprentice\n  1x [3] Arcane Intellect\n  2x [4] Chillwind Yeti\n  1x [4] Fireball\n  1x [6] Boulderfist Ogre\n  1x [7] Flamestrike";
            ShowDraft(demo is "ready" or "blocked" ? "deck ready (MAGE, 30 cards), record 2-1. In the game press Play"
                : demo == "hero" ? "  1) MAGE @HERO_08\n  2) ROGUE @HERO_03\n  3) PRIEST @HERO_09"
                : "pick 12 of 30 (MAGE): `arena pick 1`\n  1) [2] Frostbolt  (FREE, MAGE, SPELL) :: Deal 3 damage to a character and Freeze it. @VAN_CS2_024\n  2) [4] Piloted Shredder  (COMMON, NEUTRAL, MINION) {4/3} :: Deathrattle: Summon a random 2-Cost minion. @GVG_096\n  3) [5] Loatheb  (LEGENDARY, NEUTRAL, MINION) {5/5} :: Battlecry: Enemy spells cost (5) more next turn. @FP1_030", list);
            lobbyTimer.Stop();
            walled = demo == "blocked";
            ShowLobby(walled ? "lobby ABCDE: waiting for a friend to join with this code" : demo == "ready" ? "lobby ABCDE: Ann and Bob. You are matched with each other when both have pressed PLAY." : "no lobby");
        }
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    private static void DarkTitle(Form f)
    {
        int on = 1;
        f.HandleCreated += (_, _) => DwmSetWindowAttribute(f.Handle, 20, ref on, 4); // (an older Windows ignores it)
    }

    private void OnClosing(object sender, FormClosingEventArgs e)
    {
        // the game's connection runs through this window (the server, or the encrypted way to it)
        if (e.CloseReason == CloseReason.UserClosing && copying &&
            MessageBox.Show(this, "The copy of Hearthstone is not finished. The next time it goes on where it stopped.",
                "Close Arena 2014?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) { e.Cancel = true; return; }
        if (e.CloseReason == CloseReason.UserClosing && GameRuns &&
            MessageBox.Show(this, "Hearthstone is still running and is connected through this window. Closing it ends your connection" + (hosting ? ", and your friend's." : "."),
                "Close Arena 2014?", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) { e.Cancel = true; return; }
        tunnel?.Dispose();
        try { if (server is { HasExited: false }) server.Kill(true); } catch { }
        if (File.Exists(PortsFile)) ClosePort();
    }

    // The background is the same for both pages, and every transparent control paints it again: drawn once.
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (backdrop == null)
        {
            // (made once, at the window's one size. Made again when ClientSize changed, it lost the title and the glow after a minimise)
            backdrop = new Bitmap((int)(Theme.Width * Theme.K), (int)(Theme.Height * Theme.K));
            using Graphics g = Graphics.FromImage(backdrop);
            g.Clear(Theme.Back);
            Theme.Begin(g);
            void Glow(float x, float y, float r, Color c)
            {
                using var p = new GraphicsPath();
                p.AddEllipse(x - r, y - r, 2 * r, 2 * r);
                using var b = new PathGradientBrush(p) { CenterColor = c, SurroundColors = new[] { Color.Transparent } };
                g.FillPath(b, p);
            }
            Glow(280, 400, 620, Color.FromArgb(210, Theme.Back2));
            Glow(1000, 60, 520, Color.FromArgb(120, Theme.Back2));
            Glow(290, 390, 330, Color.FromArgb(46, Theme.Gold));
            using var title = Theme.Font(27f, true, serif: true);
            using var gold = new LinearGradientBrush(new RectangleF(0, 20, 10, 48), Color.FromArgb(255, 226, 150), Theme.GoldDark, 90f);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit; // (ClearType has no gradients)
            g.DrawString("Arena 2014", title, gold, 30, 18);
            using var fade = new LinearGradientBrush(new RectangleF(31, 0, Theme.Width - 62, 10), Theme.GoldDark, Color.Transparent, 0f);
            g.FillRectangle(fade, 32, 78, Theme.Width - 64, 1.5f);
        }
        e.Graphics.DrawImageUnscaled(backdrop, 0, 0);
    }

    // ---------------------------------------------------------------- pages

    private static Label Styled(Label l, float size, Color colour, bool bold = false, bool serif = false)
    {
        l.BackColor = Color.Transparent;
        l.ForeColor = colour;
        l.Font = Theme.Scaled(size, bold, serif);
        l.UseMnemonic = false;
        return l;
    }

    private void ShowPage(bool draft)
    {
        connectPage.Visible = !draft;
        draftPage.Visible = draft;
        AcceptButton = draft ? null : connect;
    }

    private void BuildConnectPage()
    {
        connectPage.SetBounds(0, 0, Theme.Width, Theme.Height);
        connectPage.Paint += PaintFan;
        var box = new Card();
        box.SetBounds(600, 104, 488, 646);
        int tile = Online != null ? 136 : 210; // (three beside each other, or two)
        onlineTile.SetBounds(28, 28, tile, 50);
        joinTile.SetBounds(Online != null ? 176 : 28, 28, tile, 50);
        hostTile.SetBounds(460 - tile, 28, tile, 50);
        onlineTile.Visible = Online != null;
        onlineTile.Click += (_, _) => SetMode(false, true);
        Styled(about, 12f, Theme.Ink).SetBounds(26, 98, 436, 70);
        about.Text = "Play against everyone on the public server. PLAY finds someone with a record and rating close to yours.";
        joinTile.Click += (_, _) => SetMode(false);
        hostTile.Click += (_, _) => SetMode(true);
        invite.SetBounds(28, 98, 432, 70);
        invite.Box.MaxLength = 4000; // (a whole chat message may be pasted)
        invite.Box.PlaceholderText = "arena2014://...";
        invite.Box.TextChanged += (_, _) => ShowHints();
        Styled(howLabel, 10f, Theme.Dim).SetBounds(26, 96, 432, 24);
        howLabel.Text = "How your friend reaches you";
        how.SetBounds(28, 122, 432, 46);
        how.Click += (_, _) => DarkMenu.Show(how, Ways().Select(w => (w.Text, (Action)(() => { addressChoice = w.Value; SetMode(true); }))));
        Styled(hint, 9.5f, Theme.Dim).SetBounds(26, 174, 436, 44);
        nameBox.SetBounds(28, 226, 432, 70);
        nameBox.Box.MaxLength = 24;
        nameBox.Box.TextChanged += (_, _) => ShowHints();
        passBox.SetBounds(28, 310, 432, 70);
        passBox.Box.UseSystemPasswordChar = true;
        passBox.Box.MaxLength = 100;
        Styled(passHint, 9.5f, Theme.Dim).SetBounds(26, 386, 436, 44);
        connect.SetBounds(28, 442, 432, 66);
        connect.Click += async (_, _) => await ConnectAsync();
        Styled(status, 10.5f, Theme.Ink).SetBounds(26, 522, 436, 88);
        progress.SetBounds(28, 618, 432, 8);
        forgot.SetBounds(28, 580, 170, 30);
        forgot.Click += async (_, _) => await ForgotAsync();
        box.Controls.AddRange(new Control[] { onlineTile, joinTile, hostTile, about, invite, howLabel, how, hint, nameBox, passBox, passHint, connect, forgot, status, progress });
        connectPage.Controls.Add(box);
    }

    // Three cards of 2014 in a hand (pictures: see CardView; drawn backs until they are there).
    private async Task LoadFanAsync()
    {
        string[] cards = { "VAN_CS2_029", "VAN_EX1_298", "VAN_EX1_116" }; // Fireball, Ragnaros, Leeroy
        await Task.WhenAll(cards.Select(async (id, i) => { fan[i] = await CardView.PictureAsync(id); }));
        if (!IsDisposed) connectPage.Invalidate();
    }

    private void PaintFan(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Theme.Begin(g);
        for (int i = 0; i < 3; i++)
        {
            int n = i == 1 ? 2 : i == 2 ? 1 : 0; // (the middle one on top)
            GraphicsState before = g.Save();
            g.TranslateTransform(300, 960);
            g.RotateTransform((n - 1) * 13.5f);
            var r = new RectangleF(-128, -790 + (n == 1 ? -14 : 0), 256, 372);
            if (fan[n] is { } picture) g.DrawImage(picture, r.X, r.Y, r.Width, r.Width * picture.Height / picture.Width);
            else
            {
                using GraphicsPath path = Theme.Round(RectangleF.Inflate(r, -14, -14), 16);
                using var fill = new LinearGradientBrush(r, Theme.Field, Theme.Panel, 70f);
                using var edge = new Pen(Theme.GoldDark, 3);
                g.FillPath(fill, path);
                g.DrawPath(edge, path);
                g.DrawEllipse(edge, -46, r.Y + r.Height / 2 - 46, 92, 92);
            }
            g.Restore(before);
        }
        using var big = Theme.Font(19f, true, serif: true);
        using var small = Theme.Font(11f);
        using var ink = new SolidBrush(Theme.Ink);
        using var dim = new SolidBrush(Theme.Dim);
        g.DrawString("Thirty picks. One deck.", big, ink, new RectangleF(32, 648, 520, 38), Theme.Centre);
        g.DrawString("Draft from the cards of 2014 and play until twelve wins or three losses.", small, dim, new RectangleF(32, 688, 520, 28), Theme.Centre);
    }

    private void BuildDraftPage()
    {
        draftPage.SetBounds(0, 0, Theme.Width, Theme.Height);
        draftPage.Paint += (_, e) =>
        {
            if (draftProgress <= 0) return;
            Theme.Begin(e.Graphics);
            using var done = new SolidBrush(Theme.Gold);
            e.Graphics.FillRectangle(done, 32, 76.5f, (Theme.Width - 64) * draftProgress, 4);
        };
        Styled(who, 10.5f, Theme.Dim).SetBounds(520, 26, 440, 36);
        who.TextAlign = ContentAlignment.MiddleRight;
        more.SetBounds(976, 26, 112, 36);
        more.Click += (_, _) => DarkMenu.Show(more, MenuItems());

        Styled(heading, 20f, Theme.Ink, true, serif: true).SetBounds(28, 94, 780, 42);
        Styled(subheading, 11f, Theme.Dim).SetBounds(32, 136, 780, 26);
        for (int i = 0; i < 3; i++)
        {
            int n = i + 1;
            picks[i].SetBounds(32 + i * 262, 168, 254, 384);
            picks[i].Click += async (_, _) =>
            {
                // (a second click would pick from the next three, unseen: not while one is on its way, nor right after)
                if (picking || DateTime.UtcNow < picksFrom) return;
                picking = true;
                try { await DraftAsync("pick " + n); } finally { picking = false; picksFrom = DateTime.UtcNow.AddMilliseconds(400); }
            };
            draftPage.Controls.Add(picks[i]);
        }
        board.SetBounds(182, 160, 480, 296);
        Styled(message, 12f, Theme.Ink).SetBounds(82, 462, 680, 80);
        message.TextAlign = ContentAlignment.MiddleCenter;
        newRun.SetBounds(302, 330, 240, 60);
        newRun.Click += async (_, _) => await DraftAsync("start");

        var side = new Card();
        side.SetBounds(830, 94, 258, 562);
        Styled(deckTitle, 12f, Theme.Gold, true, serif: true).SetBounds(14, 12, 230, 28);
        deck.SetBounds(16, 48, 226, 498);
        side.Controls.AddRange(new Control[] { deckTitle, deck });

        auto.SetBounds(32, 558, 180, 32);
        retire.SetBounds(662, 558, 140, 32);
        auto.Click += async (_, _) => await DraftAsync("auto");
        retire.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "End this run and lose its deck?", "Retire this run", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                await DraftAsync("retire");
        };

        // a lobby: two players who share its code are only matched with each other
        var friend = new Card();
        friend.SetBounds(32, 598, 774, 150);
        Styled(friendTitle, 13f, Theme.Gold, true, serif: true).SetBounds(18, 14, 500, 30);
        Styled(friendText, 10.5f, Theme.Ink).SetBounds(20, 48, 500, 90);
        inviteFriend.SetBounds(544, 24, 206, 52);
        haveCode.SetBounds(544, 90, 206, 36);
        leave.SetBounds(544, 90, 206, 36);
        inviteFriend.Click += async (_, _) => await InviteAsync(mac: false);
        haveCode.Click += async (_, _) => { if (AskFor("Join a lobby", "Your friend's lobby code (five letters)") is { Length: > 0 } code) await LobbyAsync("join " + code); };
        leave.Click += async (_, _) => { lobbyCode = ""; SaveSettings(); await LobbyAsync("leave"); };
        letIn.SetBounds(20, 98, 180, 38);
        letIn.Click += async (_, _) => await LetFriendsInAsync();
        friend.Controls.AddRange(new Control[] { letIn, friendTitle, friendText, inviteFriend, haveCode, leave });
        lobbyTimer.Tick += async (_, _) =>
        {
            if (!draftPage.Visible) return;
            if (hosting && server is { HasExited: true }) await RestartServerAsync();
            else if (leave.Visible) await LobbyAsync(""); // see the friend arrive
            await LookAtFirewallAsync();
        };
        lobbyTimer.Start();
        Activated += async (_, _) => { if (draftPage.Visible && play.Enabled) await DraftAsync("status"); }; // back from a game: its record and rating

        play.SetBounds(830, 668, 258, 80);
        play.Click += async (_, _) => await PlayAsync();
        draftPage.Controls.AddRange(new Control[] { who, more, heading, subheading, board, message, newRun, side, auto, retire, friend, play });
    }

    private IEnumerable<(string, Action)> MenuItems()
    {
        yield return ("Copy setup line for a friend on a Mac", async () => await InviteAsync(mac: true));
        yield return ("Ladder", async () => await LadderAsync());
        yield return ("Change password", async () => await ChangePasswordAsync());
        if (hosting) yield return ("New password for a friend", async () => await FriendPasswordAsync());
        yield return ("Update the game copy", async () =>
        {
            if (GameRuns) { Note("Close Hearthstone first."); return; }
            ShowPage(draft: false);
            await ConnectAsync(refresh: true);
        });
        yield return ("Host or join another game", () =>
        {
            if (GameRuns) { Note("Close Hearthstone first: it is connected to this game."); return; }
            ShowPage(draft: false);
            SetMode(hosting, online);
            Say("");
        });
        yield return ("Licence and source code", ShowLicence);
    }

    // AGPL: whoever has this program can have its source. It is inside (package.sh: Server/source.zip in server.zip).
    private void ShowLicence()
    {
        const string title = "Licence and source code", text = "Arena 2014 is free software under the GNU Affero General Public License, version 3, " +
            "without any warranty. It is a fork of OpenHS-Server (github.com/Renovice/OpenHS-Server).\n\nIts source code is inside this program. ";
        using Stream packed = typeof(MainForm).Assembly.GetManifestResourceStream("server.zip");
        using ZipArchive zip = packed == null ? null : new ZipArchive(packed);
        if (zip?.GetEntry("Server/source.zip") is not { } source)
        {
            MessageBox.Show(this, text + "This copy was built without it: ask whoever gave it to you.", title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string file = Path.Combine(home, "arena2014-source.zip");
        if (MessageBox.Show(this, text + "OK puts it here:\n" + file, title, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
        try
        {
            Directory.CreateDirectory(home);
            source.ExtractToFile(file, overwrite: true);
            Process.Start("explorer.exe", $"/select,\"{file}\"");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("Not unpacked: " + e.Message + "."); }
    }

    private void SetMode(bool host, bool publicServer = false)
    {
        hosting = host && canHost;
        online = publicServer && !hosting && Online != null;
        forgot.Visible = false;
        hostTile.Selected = hosting;
        joinTile.Selected = !hosting && !online;
        onlineTile.Selected = online;
        hostTile.AccessibleName = hostTile.Caption + (hosting ? ", selected" : ""); // (a screen reader does not see the gold)
        joinTile.AccessibleName = joinTile.Caption + (joinTile.Selected ? ", selected" : "");
        onlineTile.AccessibleName = onlineTile.Caption + (online ? ", selected" : "");
        about.Visible = online;
        howLabel.Visible = how.Visible = hosting;
        invite.Visible = !hosting && !online;
        how.Caption = (Ways().FirstOrDefault(w => w.Value == addressChoice).Text ?? addressChoice) + "   ▾";
        connect.Caption = hosting ? "Host" : online ? "Go online" : "Join";
        hostTile.Invalidate();
        joinTile.Invalidate();
        onlineTile.Invalidate();
        ShowHints();
    }

    private void ShowHints()
    {
        Invite to = online ? Online : Invite.Parse(invite.Box.Text);
        hint.Text = online ? "To play one particular person there, go online and press \"Invite a friend\"."
            : hosting ? addressChoice switch
            {
                Internet => "Opens one encrypted port on your router while you host, and closes it afterwards.",
                ThisPc => "Nobody else can join. To look around on your own.",
                _ => "For a friend in your home, or on the same private network (Tailscale, Hamachi).",
            }
            : to != null ? $"Encrypted connection to {to.Host}" + (Invite.Private(to.Host) ? ". Works on your friend's own network only: at their home, or a private one such as Tailscale."
                : to.Lobby.Length > 0 ? ". You land in your friend's lobby." : ".")
            : invite.Box.Text.Trim().Length > 0 ? "That is not an invite. It starts with arena2014:// and your friend gets it from \"Invite a friend\"."
            : "Your friend hosts and presses \"Invite a friend\". Copy what they send: it is filled in here by itself.";
        passHint.Text = Credential(hosting ? "here" : to?.Key).Length > 0 ? "You are signed in on this PC. Leave it empty."
            : "New here? Choose one now: 8 or more characters, used nowhere else. That makes your account.";
    }

    // An invite in the clipboard goes into its field by itself (nothing else in there is looked at or kept).
    private string seenInvite = "";
    private void LookForInvite(bool switchToJoin)
    {
        if (!connectPage.Visible || !connect.Enabled) return; // (not in the middle of connecting)
        string text = "";
        try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); } catch (ExternalException) { } // (another program has it open)
        if (Invite.Parse(text)?.ToString() is not { } found || found == seenInvite) return;
        seenInvite = found;
        if (switchToJoin && (hosting || online)) SetMode(false);
        bool other = Invite.Parse(invite.Box.Text) is { } had && had.ToString() != found;
        invite.Box.Text = found;
        if (online) Say("A friend's invite is in the clipboard. To use it, press \"Join a friend\"."); // (it may be an old one: whoever plays online stays there)
        else if (!hosting) Say(other ? "Another invite was in the clipboard and has replaced the one here. Check that it is your friend's."
            : "Your friend's invite is filled in from the clipboard.");
    }

    private void Say(string text) => status.Text = text;

    // ---------------------------------------------------------------- paths, settings

    private string SettingsFile => Path.Combine(home, "settings.txt");
    private string PortsFile => Path.Combine(home, "router-port-open"); // exists while the router forwards a port to this PC
    private string PlayerName => nameBox.Box.Text.Trim();
    private string addressChoice = "", lobbyCode = "";
    private readonly Dictionary<string, string> credentials = new(); // per server ("here" or its key): what it gave at sign-in; the password is not kept

    private string Credential(string at) => at != null && credentials.TryGetValue(at, out string c) && c.StartsWith(PlayerName + ".", StringComparison.OrdinalIgnoreCase) ? c : "";
    private string ServerKey => hosting ? "here" : joined?.Key;

    /// <summary>name, host/join/online, invite, how, lobby, then "SERVER credential" lines, the credential locked to this Windows user.</summary>
    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(home);
            File.WriteAllLines(SettingsFile, new[] { PlayerName, hosting ? "host" : online ? "online" : "join", Invite.Parse(invite.Box.Text)?.ToString() ?? "", addressChoice, lobbyCode }
                .Concat(credentials.Select(c => c.Key + " " + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(c.Value), null, DataProtectionScope.CurrentUser)))));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // not saved (the disk is full, the file is open elsewhere): asked again the next time
    }

    /// <summary>False: the first start on this PC.</summary>
    private bool LoadSettings()
    {
        string[] saved = File.Exists(SettingsFile) ? File.ReadAllLines(SettingsFile) : Array.Empty<string>();
        nameBox.Box.Text = saved.Length > 0 ? saved[0] : Regex.Replace(Environment.UserName, "[^A-Za-z0-9_-]", "");
        if (saved.Length == 0) return false;
        hosting = saved.Length > 1 && saved[1] == "host";
        online = saved.Length > 1 && saved[1] == "online";
        invite.Box.Text = seenInvite = saved.Length > 2 ? Invite.Parse(saved[2])?.ToString() ?? "" : "";
        addressChoice = saved.Length > 3 ? saved[3] : "";
        if (addressChoice is not (Internet or ThisPc) && !LocalAddresses().Any(a => a.Address == addressChoice)) addressChoice = "";
        if (saved.Length > 4 && Regex.IsMatch(saved[4], "^[A-Z0-9]{5}$")) lobbyCode = saved[4];
        if (saved.Length == 5 && lobbyCode.Length == 0 && saved[4].Contains('.')) // an older launcher's file: the credential in plain text
        {
            if (hosting) credentials["here"] = saved[4];
            if (addressChoice == Internet) File.WriteAllText(PortsFile, ""); // it may have left its ports open
            SaveSettings();
        }
        foreach (string[] line in saved.Skip(5).Select(l => l.Split(' ')).Where(l => l.Length == 2))
            try { credentials[line[0]] = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(line[1]), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { } // another PC's or user's file: sign in again
        return true;
    }

    // ---------------------------------------------------------------- how a friend reaches a host
    private const string Internet = "internet", ThisPc = "127.0.0.1";
    private const int DoorPort = 1125; // the server's one port for other PCs (Server: Net/SecureDoor.cs)
    private static readonly int[] OlderPorts = { 1119, 3724, 1122, 1123, 1124 }; // what launchers before the encrypted port opened
    private static readonly HttpClient Web = new() { Timeout = TimeSpan.FromSeconds(10) };
    private string publicAddress, serverHost, internetNote = "";
    private Task portCleanup = Task.CompletedTask;
    private string HostAddress => addressChoice == Internet ? publicAddress : addressChoice;

    private static IEnumerable<(string Text, string Value)> Ways() =>
        new[] { ("Over the internet", Internet) }.Concat(LocalAddresses().Select(a => ($"{a.Name}  ({a.Address})", a.Address))).Append(("Only this PC", ThisPc));

    // This PC's address on the network that leads to the internet (no packet is sent).
    private static string LanAddress()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 53);
            return ((System.Net.IPEndPoint)probe.LocalEndPoint).Address.ToString();
        }
        catch (SocketException) { return null; } // no network
    }

    private static List<(string Name, string Address)> LocalAddresses()
    {
        string main = LanAddress();
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => (n.Name, a.Address)))
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => (a.Name, Address: a.Address.ToString())).OrderByDescending(a => a.Address == main).ToList();
    }

    // Asks the router (UPnP, through Windows' own NATUPnP) to forward the encrypted port to this PC, or with null no longer.
    // Only mappings named "Arena 2014" are removed. Returns the router's external address ("" after removing), null when it does not do UPnP or refused.
    private static string RouterPort(string lan)
    {
        try
        {
            dynamic nat = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.NATUPnP"));
            dynamic maps = nat.StaticPortMappingCollection;
            if (maps == null) return null;
            bool Ours(int port) { try { return (string)maps[port, "TCP"].Description == "Arena 2014"; } catch { return false; } } // (none there)
            foreach (int port in OlderPorts.Append(DoorPort)) if (Ours(port)) maps.Remove(port, "TCP");
            if (lan == null) return Ours(DoorPort) ? null : "";
            return maps.Add(DoorPort, "TCP", DoorPort, lan, true, "Arena 2014").ExternalIPAddress;
        }
        catch { return null; }
    }

    private void ClosePort()
    {
        if (RouterPort(null) != null) try { File.Delete(PortsFile); } catch (IOException) { } // (no router now: tried again at the next start)
    }

    private async Task GoOnlineAsync()
    {
        const string offline = "your public address could not be found. Is this PC online? For a friend at your home, choose your home network instead of \"Over the internet\"";
        string lan = LanAddress() ?? throw new InvalidOperationException(offline);
        Say("Finding your public address...");
        string found = await Invite.PublicAddressAsync(Web, "https://api.ipify.org", "https://checkip.amazonaws.com");
        Say("Opening a port on your router...");
        await portCleanup; // (first: it removes the mark that the next line makes, and the port would stay open after the exit)
        File.WriteAllText(PortsFile, "");
        string external = await Task.Run(() => RouterPort(lan));
        if (external == null) File.Delete(PortsFile);
        // ponytail: when no service answers, the router's word is taken: a provider's shared address then goes unnoticed
        publicAddress = found ?? (System.Net.IPAddress.TryParse(external, out _) && !Invite.Private(external) ? external : null);
        if (publicAddress == null)
        {
            if (external != null) await Task.Run(ClosePort);
            throw new InvalidOperationException(offline);
        }
        internetNote = external == null ? $"Your router did not open the port itself: forward TCP {DoorPort} to {lan} in its settings."
            : external != publicAddress ? "Your provider shares your public address with others, so friends cannot reach you this way. Use a private network such as Tailscale instead." : "";
    }

    private static string FindServerDir()
    {
        if (Environment.GetEnvironmentVariable("ARENA2014_PACKED") == "1") return null; // (to try the server inside this program from the repository)
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Path.Combine(dir.FullName, "Server") is var candidate && File.Exists(Path.Combine(candidate, "run", "HsServer.exe"))) return candidate;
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
            // a server an older copy of this program left running holds these files
            if (File.Exists(Path.Combine(target, "run", "HsServer.exe"))) await RunHiddenAsync(Path.Combine(target, "run", "HsServer.exe"), "local", "--stop");
            Say("Installing the server files...");
            using var zip = new ZipArchive(packed);
            await Task.Run(() => zip.ExtractToDirectory(home, overwriteFiles: true));
            File.WriteAllText(marker, stamp);
        }
        serverDir = target;
        gameDir = FindGameDir();
    }

    // ---------------------------------------------------------------- connect

    // refresh: the game copy is brought up to the installed game again (and, hosting, the card data read from it again)
    private async Task ConnectAsync(bool refresh = false)
    {
        if (!Regex.IsMatch(PlayerName, "^[A-Za-z0-9_-]{1,24}$")) { Say("Your name: letters, digits, - and _ only, up to 24."); return; }
        Invite to = online ? Online : Invite.Parse(invite.Box.Text);
        if (!hosting && to == null) { Say("Paste your friend's invite first."); return; }
        // (before the long part, not after it)
        if (hosting && Credential("here").Length == 0 && passBox.Box.Text.Length < 8) { Say("Choose a password first: 8 or more characters."); passBox.Box.Focus(); return; }
        forgot.Visible = false;
        versionNote = "";
        lobbyNow = ""; // (the lobby of the last server or name is not opened again on this one)
        string step = "Could not connect";
        Busy(true);
        try
        {
            Say("Getting ready...");
            SaveSettings();
            tunnel?.Dispose();
            tunnel = null;
            joined = null;
            if (hosting) { step = "Could not install the server files"; await EnsureServerAsync(); }
            else
            {
                Say("Connecting...");
                tunnel = await Tunnel.OpenAsync(to, OnlineSpare, Tunnel.Usual); // (before the long part: a dead invite shows at once)
                joined = to;
                draftHost = tunnel.Address;
                await StopHostingAsync();
                if (!await SignInAsync()) return;
            }
            if (hosting && refresh && await PortOpenAsync()) await StopServerAsync(); // (the card data is read with the server down)
            step = "Could not set up the game copy";
            await SetupGameAsync(refresh);
            if (hosting)
            {
                step = "Could not start the server";
                await ExportCardsAsync(refresh);
                await StartServerAsync();
                draftHost = "127.0.0.1";
                if (!await SignInAsync()) return;
            }
            step = "Could not connect";
            Say("");
            ShowPage(draft: true);
            await DraftAsync("status");
            string code = hosting ? lobbyCode : to.Lobby;
            if (code.Length > 0) await LobbyAsync("open " + code);
            await CheckVersionsAsync();
        }
        catch (Exception e)
        {
            // (a failure of the network or the disk is named after the step it happened in; anything else says itself what it is)
            string what = e is SocketException or IOException or UnauthorizedAccessException or HttpRequestException || e.Message.StartsWith("nobody answers")
                ? step + ": " + e.Message : char.ToUpper(e.Message[0]) + e.Message[1..];
            if (online && e.Message.StartsWith("nobody answers")) what = "The online server does not answer. It may be down for a moment: try again later";
            else if (!hosting && to != null && Invite.Private(to.Host) && e.Message.StartsWith("nobody answers"))
                what = "Could not connect: nobody answers there. This invite only works on your friend's own network. If you are somewhere else, ask them to host \"Over the internet\" and send a new invite";
            Say(what + (what.EndsWith('?') || what.EndsWith('.') ? "" : "."));
        }
        finally { Busy(false); progress.Visible = false; }
    }

    // While connecting, nothing that it reads at every step can be changed under it: the name, the invite, the way in.
    private void Busy(bool on)
    {
        connect.Enabled = onlineTile.Enabled = joinTile.Enabled = how.Enabled = !on;
        hostTile.Enabled = !on && canHost;
        nameBox.Box.ReadOnly = invite.Box.ReadOnly = passBox.Box.ReadOnly = on;
    }

    // Joining now: the server this window started for hosting, and its port on the router, do not stay open behind it.
    private async Task StopHostingAsync()
    {
        if (server is { HasExited: false }) { server.Kill(true); await server.WaitForExitAsync(); } // (its own, by its handle: not another launcher's)
        if (File.Exists(PortsFile)) { await portCleanup; await Task.Run(ClosePort); }
    }

    // The server stopped by itself: up again, and running matches with it (they are saved move by move; the games reconnect).
    private async Task RestartServerAsync()
    {
        lobbyTimer.Stop();
        try
        {
            Note("The server stopped. Starting it again...");
            await StartServerAsync();
            await DraftAsync("status"); // (and the lobby)
            Note("The server is back. A match in progress goes on.");
        }
        catch (Exception e) { Note("The server stopped: " + e.Message + "."); await Task.Delay(15000); }
        finally { lobbyTimer.Start(); }
    }

    private async Task StartServerAsync()
    {
        // the server is rebuilt here when its source is newer than the built one (only where the .NET SDK is installed)
        bool rebuild = await ServerSourceIsNewerAsync();
        if (addressChoice == Internet) await GoOnlineAsync();
        else if (File.Exists(PortsFile)) { await portCleanup; await Task.Run(ClosePort); } // (the router's port from hosting over the internet before)
        // a server this launcher did not start may not be open to others: it is replaced
        if ((rebuild || server is not { HasExited: false } || serverHost != HostAddress) && await PortOpenAsync()) await StopServerAsync();
        if (rebuild)
        {
            Say("Updating the server (about a minute)...");
            var (code, output) = await RunHiddenAsync("dotnet", "build", Path.Combine(serverDir, "src", "HsServer", "HsServer.csproj"),
                "-c", "Release", "-o", Path.Combine(serverDir, "run"), "-nologo", "-v", "q");
            if (code != 0)
                throw new InvalidOperationException("the server update failed: " + (output.Split('\n').FirstOrDefault(l => l.Contains("error ")) ?? output).Trim());
        }
        if (await PortOpenAsync()) return;
        // (the packed server brings its own .NET)
        if (!File.Exists(Path.Combine(serverDir, "run", "coreclr.dll")) && !await HasRuntimeAsync())
            throw new InvalidOperationException("hosting needs the free .NET 9 Runtime from Microsoft (dotnet.microsoft.com/download/dotnet/9.0). Joining works without it");
        Say("Starting the server...");
        var info = new ProcessStartInfo(Path.Combine(serverDir, "run", "HsServer.exe"))
        {
            WorkingDirectory = serverDir, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
        };
        foreach (string a in new[] { "local", "--no-client", "--rules", "sabber", "--host", HostAddress, "--door" }) info.ArgumentList.Add(a);
        if (OtherHome is { Length: > 0 }) { info.ArgumentList.Add("--state"); info.ArgumentList.Add(Path.Combine(home, "state")); } // (its own accounts)
        server = Process.Start(info);
        Job.Add(ServerJob, server); // (ends with this program, also when it crashes or is killed: no hidden server with an open port)
        serverHost = HostAddress;
        for (int i = 0; i < 180 && !await PortOpenAsync(); i++)
        {
            if (server.HasExited) throw new InvalidOperationException("the server stopped while starting. Its log says why: " + Path.Combine(serverDir, "logs"));
            await Task.Delay(500);
        }
        if (!await PortOpenAsync()) throw new InvalidOperationException("the server did not start");
    }

    private static readonly IntPtr ServerJob = Job.Create();

    private async Task StopServerAsync()
    {
        Say("Stopping the running server...");
        if (server is { HasExited: false }) { server.Kill(true); await server.WaitForExitAsync(); }
        await RunHiddenAsync(Path.Combine(serverDir, "run", "HsServer.exe"), "local", "--stop");
        for (int i = 0; i < 15 && await PortOpenAsync(); i++) await Task.Delay(1000);
    }

    // The server's card database is not in this program: it is read from the host's own copy of the game, once (and again
    // after "Update the game copy"). `HsServer update` starts the game for it and closes it.
    private async Task ExportCardsAsync(bool again)
    {
        string data = Path.Combine(serverDir, "data");
        bool Have() => Directory.Exists(data) && Directory.EnumerateDirectories(data, "dbf-*").Any();
        if (Have() && !again) return;
        if (Process.GetProcessesByName("Hearthstone").Length > 0)
            throw new InvalidOperationException("close Hearthstone first, also the one from Battle.net: the card data is read from your copy of the game, which opens for it");
        Say("Reading the card data from your copy of the game. Hearthstone opens once and closes by itself (a few minutes)...");
        var (code, output) = await RunHiddenAsync(Path.Combine(serverDir, "run", "HsServer.exe"), "update", "--yes", "--no-client-sync", "--no-cross-check");
        if (code != 0 || !Have())
            throw new InvalidOperationException("the card data could not be read from the game: " + (output.Trim().Split('\n').LastOrDefault() ?? "").Trim().TrimEnd('.'));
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

    private static async Task<bool> PortOpenAsync()
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await client.ConnectAsync("127.0.0.1", DraftPort, cts.Token);
            return true;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { return false; }
    }

    // ---------------------------------------------------------------- the private game copy

    private bool copying;

    private async Task SetupGameAsync(bool refresh = false)
    {
        string plugin = Path.Combine(gameDir, "BepInEx", "plugins", "HsLocalServer.dll");
        // whole: marked so, or from before the mark (the plugin went in after the copy; Server\setup.bat does the same)
        bool whole = File.Exists(Path.Combine(gameDir, "Hearthstone.exe")) && (File.Exists(Path.Combine(gameDir, GameCopy.Done)) || File.Exists(plugin));
        string live = LiveInstall();
        if (!whole && live == null) live = AskForGame();
        if (live != null && Path.GetFullPath(live).TrimEnd('\\').Equals(Path.GetFullPath(gameDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) live = null; // (it is the copy)
        if (!whole && live == null) throw new InvalidOperationException("Hearthstone was not found on this PC. Install it with Battle.net, or press the button again and show its folder");
        if (live != null && (!whole || refresh)) await CopyGameAsync(live, whole);
        string loader = Path.Combine(gameDir, "winhttp.dll");
        if (!File.Exists(plugin) || !File.Exists(loader) || !File.Exists(Path.Combine(gameDir, "BepInEx", "core", "BepInEx.Preloader.dll")))
        {
            using Stream payload = typeof(MainForm).Assembly.GetManifestResourceStream("payload.zip")
                ?? throw new InvalidOperationException("this launcher was built without its mod files");
            Say("Installing the mod loader...");
            using var zip = new ZipArchive(payload);
            await Task.Run(() => zip.ExtractToDirectory(gameDir, overwriteFiles: true));
            await Task.Delay(1500); // (an antivirus takes a moment)
            if (!File.Exists(loader))
                throw new InvalidOperationException($"the mod loader (winhttp.dll) was removed right after it was installed, most likely by your antivirus. Allow the folder {gameDir} there and try again");
        }
        else UpdatePlugin(plugin);
    }

    private static string GameFolderFile => Path.Combine(home, "hearthstone-folder.txt"); // where the player said the game is installed

    // Hearthstone is not where Battle.net says or usually puts it: the player shows the folder, once.
    private string AskForGame()
    {
        using var pick = new FolderBrowserDialog
        {
            Description = "Hearthstone was not found. Choose the folder it is installed in (the one with Hearthstone.exe).", UseDescriptionForTitle = true, ShowNewFolderButton = false,
        };
        if (pick.ShowDialog(this) != DialogResult.OK) return null;
        if (!File.Exists(Path.Combine(pick.SelectedPath, "Hearthstone.exe"))) throw new InvalidOperationException("there is no Hearthstone.exe in " + pick.SelectedPath);
        Directory.CreateDirectory(home);
        File.WriteAllText(GameFolderFile, pick.SelectedPath);
        return pick.SelectedPath;
    }

    // (Launcher\GameCopy.cs)
    private async Task CopyGameAsync(string live, bool update)
    {
        Say(update ? "Looking for Hearthstone files that changed..." : "First start: making a private copy of Hearthstone (about 12 GB). This takes a few minutes.");
        string to = gameDir;
        var plan = await Task.Run(() => GameCopy.Plan(live, to));
        if (GameCopy.NoRoom(plan, to) is string missing) throw new InvalidOperationException(missing);
        if (update && plan.Count > 0) Say($"Updating your copy of Hearthstone ({plan.Sum(f => f.From.Length) / 1e9:0.0} GB)...");
        progress.Value = 0;
        progress.Visible = plan.Count > 0;
        var report = new Progress<int>(p => progress.Value = Math.Clamp(p, 0, 100));
        copying = true;
        try { await Task.Run(() => GameCopy.Copy(plan, to, report)); }
        finally { copying = false; progress.Visible = false; }
    }

    /// <summary>The Hearthstone version of a game folder ("37.2.0.231234"), from the file Battle.net keeps there; null if unknown.</summary>
    private static string GameVersion(string dir)
    {
        try
        {
            Match m = Regex.Match(Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(dir, ".product.db"))), @"\d+\.\d+\.\d+\.\d{5,7}");
            return m.Success ? m.Value : null;
        }
        catch (IOException) { return null; }
    }

    // Two launchers of different versions, or two games: said for as long as it is so (ShowLobby).
    private string versionNote = "";
    private async Task CheckVersionsAsync()
    {
        Match m = Regex.Match(await AskAsync("version"), @"^version (\S+) game (\S+)");
        string other = hosting ? "the server on this PC" : OnPublic ? "the online server" : "your friend";
        // (the online server is brought up to date by itself, maybe later than this program: only an older program is worth a word)
        bool same = m.Success && (m.Groups[1].Value == AppVersion || OnPublic && Version.TryParse(m.Groups[1].Value, out Version its) && its < Version.Parse(AppVersion));
        static string Short(string v) => string.Join('.', v.Split('.').Take(2));
        versionNote = !same && OnPublic ? $"There is a newer Arena 2014: the online server has version {(m.Success ? m.Groups[1].Value : "?")}, you have {AppVersion}. Get the new Arena2014.exe where you got this one."
            : !same ? $"You have Arena 2014 version {AppVersion}, {other} has {(m.Success ? m.Groups[1].Value : "an older one")}. Use the same Arena2014.exe on both PCs: the newer one."
            : GameVersion(gameDir) is string mine && m.Groups[2].Value != "unknown" && Short(mine) != Short(m.Groups[2].Value)
            ? $"Your Hearthstone is version {Short(mine)}, {other} has {Short(m.Groups[2].Value)}. " + (OnPublic ? "If yours is the older one" : "Whoever is behind") + ": update Hearthstone in Battle.net, then Menu, \"Update the game copy\"."
            : "";
        ShowLobby(lobbyNow);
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
        try { if (File.ReadAllText(GameFolderFile).Trim() is { } shown && File.Exists(Path.Combine(shown, "Hearthstone.exe"))) return shown; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { } // (never asked, or the folder is gone)
        foreach (string key in new[] { @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Hearthstone" })
        {
            using RegistryKey k = Registry.LocalMachine.OpenSubKey(key);
            if (k?.GetValue("InstallLocation") is string path && File.Exists(Path.Combine(path, "Hearthstone.exe"))) return path;
        }
        string usual = @"C:\Program Files (x86)\Hearthstone";
        return File.Exists(Path.Combine(usual, "Hearthstone.exe")) ? usual : null;
    }

    // ---------------------------------------------------------------- the draft

    // a draft command as the signed-in player
    private Task<string> AskAsync(string command) => SendAsync($"{Credential(ServerKey)}\t{command}");

    private async Task<string> SendAsync(string line)
    {
        using var client = new TcpClient();
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await client.ConnectAsync(draftHost, DraftPort, patience.Token);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), patience.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string answer = await reader.ReadToEndAsync(patience.Token);
            return answer.Length > 0 ? answer : throw new IOException("the connection to the host was lost");
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException { InnerException: SocketException }) { throw new IOException(hosting ? "the server does not answer" : OnPublic ? "the online server does not answer" : "the host does not answer"); }
    }

    // Without a typed password: the saved credential, if the server still takes it. With one: sign in, or make the account
    // when the name is new. False = the player has something to fix (said in the status line).
    private async Task<bool> SignInAsync()
    {
        string typed = passBox.Box.Text;
        // the name this PC had on this server before gives up its seat in a lobby: the new name could not get into it
        if (credentials.TryGetValue(ServerKey, out string before) && Credential(ServerKey).Length == 0)
            try { await SendAsync(before + "\tlobby leave"); } catch (IOException) { }
        if (typed.Length == 0)
        {
            if (Credential(ServerKey).Length > 0 && !(await AskAsync("lobby")).StartsWith("error:"))
            {
                // another 30 days from today (a server that does not know the word: the credential stays as it is)
                if (await AskAsync("renew") is string fresh && fresh.StartsWith("ok ")) { credentials[ServerKey] = fresh[3..].Trim(); SaveSettings(); }
                return true;
            }
            credentials.Remove(ServerKey);
            ShowHints();
            Say("Type your password.");
            passBox.Box.Focus();
            return false;
        }
        string answer = await SendAsync($"{PlayerName}\tlogin {typed}");
        if (answer == "error: no account has that name") answer = await SendAsync($"{PlayerName}\tregister {typed}");
        if (answer == "error: wrong name or password")
        {
            forgot.Visible = hosting;
            Say(hosting ? "Wrong password. Forgot it? Type a new one above and press \"Forgot password\"."
                : OnPublic ? "Wrong password, or this name is someone else's here. Forgot it? Whoever runs the online server can make you a new one. Or choose another name."
                : "Wrong password, or this name is someone else's on this server. Forgot it? Your friend can make you a new one: their Menu, \"New password for a friend\".");
            return false;
        }
        // (no account to log in to, yet taken: one from before passwords, which only the host can give its first one)
        if (!hosting && answer == "error: that name is taken")
        {
            Say("This name was used on this server before it had passwords. Your friend can give it one: their Menu, \"New password for a friend\". Or choose another name.");
            return false;
        }
        if (!answer.StartsWith("ok ")) { Say("Could not sign in: " + Problem(answer) + "."); return false; }
        credentials[ServerKey] = answer[3..].Trim();
        passBox.Box.Text = "";
        SaveSettings();
        ShowHints();
        return true;
    }

    private static string Problem(string answer) => Regex.Replace(answer, "^error: ", "").Trim();

    /// <summary>A small window that asks for one or more lines; null when cancelled.</summary>
    private string[] AskFor(string title, string button, bool secret, params string[] labels)
    {
        using var form = new Form
        {
            Text = title, ClientSize = new Size(380, 40 + labels.Length * 84 + 56), FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.Manual,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, BackColor = Theme.Back, ForeColor = Theme.Ink, Font = Font, AutoScaleMode = AutoScaleMode.None,
        };
        DarkTitle(form);
        var entries = labels.Select(l => new Entry(l)).ToArray();
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i].SetBounds(24, 22 + i * 84, 332, 70);
            entries[i].Box.UseSystemPasswordChar = secret;
            entries[i].Box.MaxLength = 100;
            form.Controls.Add(entries[i]);
        }
        var ok = new RoundButton { Caption = button, DialogResult = DialogResult.OK, Primary = true };
        var cancel = new RoundButton { Caption = "Cancel", DialogResult = DialogResult.Cancel };
        ok.SetBounds(136, 30 + labels.Length * 84, 106, 42);
        cancel.SetBounds(250, 30 + labels.Length * 84, 106, 42);
        form.Controls.Add(ok);
        form.Controls.Add(cancel);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        Size inside = form.ClientSize;
        form.Scale(new SizeF(Theme.K, Theme.K));
        form.ClientSize = new Size((int)(inside.Width * Theme.K), (int)(inside.Height * Theme.K));
        form.Location = new Point(Left + (Width - form.Width) / 2, Top + (Height - form.Height) / 2);
        return form.ShowDialog(this) == DialogResult.OK ? entries.Select(e => e.Box.Text).ToArray() : null;
    }

    private string AskFor(string title, string label) => AskFor(title, "Join", false, label)?[0].Trim();

    // Whoever runs the server can give an account a new password (its admin port, on this PC only).
    private static async Task<string> NewPasswordAsync(string name)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", 1121);
        await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new[] { "account", "password", name }) + "\n"));
        string answer = await new StreamReader(tcp.GetStream()).ReadToEndAsync();
        return Regex.Match(answer, @"^ok\n.*new password: (\S+)") is { Success: true } m ? m.Groups[1].Value : null;
    }

    // The host forgot their own: the password typed in the box becomes the new one.
    private async Task ForgotAsync()
    {
        string typed = passBox.Box.Text;
        if (typed.Length < 8) { Say("Type the new password first: 8 or more characters."); passBox.Box.Focus(); return; }
        try
        {
            string once = await NewPasswordAsync(PlayerName);
            string answer = once == null ? "error: this name has no password here" : await SendAsync($"{PlayerName}\tpassword {once}\t{typed}");
            if (!answer.StartsWith("ok ")) { Say("Not changed: " + Problem(answer) + "."); return; }
            credentials[ServerKey] = answer[3..].Trim();
            passBox.Box.Text = "";
            SaveSettings();
            await ConnectAsync();
        }
        catch (Exception e) when (e is SocketException or IOException) { Say("Not changed: the server does not answer."); }
    }

    private async Task FriendPasswordAsync()
    {
        if (AskFor("New password for a friend", "Make", false, "Your friend's name") is not { } typed || typed[0].Trim().Length == 0) return;
        try
        {
            string name = typed[0].Trim(), made = Regex.IsMatch(name, "^[A-Za-z0-9_-]{1,24}$") ? await NewPasswordAsync(name) : null;
            if (made == null) { Note($"No account named {name} signs in with a password here."); return; }
            MessageBox.Show(this, $"{name}'s new password:\n\n{made}\n\nTell them. They type it once in their launcher, and can change it there: Menu, \"Change password\".",
                "New password for a friend", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e) when (e is SocketException or IOException) { Note("Not made: the server does not answer."); }
    }

    private async Task ChangePasswordAsync()
    {
        if (AskFor("Change password", "Change", true, "Password now", "New password (8 or more characters)") is not { } typed) return;
        try
        {
            string answer = await SendAsync($"{PlayerName}\tpassword {typed[0]}\t{typed[1]}");
            if (answer.StartsWith("ok ")) { credentials[ServerKey] = answer[3..].Trim(); SaveSettings(); }
            Note(answer.StartsWith("ok ") ? "Password changed. Sign in again on your other devices. If Hearthstone is open, close it and press PLAY again." : "Not changed: " + Problem(answer) + ".");
        }
        catch (Exception e) when (e is SocketException or IOException) { Note("Not changed: " + e.Message + "."); }
    }

    // ---------------------------------------------------------------- playing with a friend

    private const string SignedOut = "You are signed out here. Menu, \"Host or join another game\", and type your password there.";
    private string note = "", lobbyNow = "";
    private DateTime noteUntil;

    /// <summary>Something to tell the player, for a while in place of the lobby's text.</summary>
    private void Note(string text)
    {
        note = text;
        noteUntil = DateTime.UtcNow.AddSeconds(12);
        ShowLobby(lobbyNow);
    }

    private async Task LobbyAsync(string command)
    {
        if (draftHost == null) return;
        try
        {
            string mine = await AskAsync("rating"); // "rating 1016: ..." (games against other players in the open queue)
            who.Text = PlayerName + (mine.StartsWith("rating ") ? "   ·   " + mine.Split(':')[0] : "");
            string answer = await AskAsync(("lobby " + command).Trim());
            if (answer == "error: sign in first") // (the password was changed or made new somewhere else)
            {
                Note(SignedOut);
                return;
            }
            else if (answer.StartsWith("error:"))
            {
                Note((command.StartsWith("open") ? "You could not enter your friend's lobby: " : "") + Problem(answer) + ".");
                answer = await AskAsync("lobby");
            }
            // the server was restarted and forgot the lobby: in again
            if (command.Length == 0 && !answer.StartsWith("lobby ") && Regex.Match(lobbyNow, @"^lobby (\w+)") is { Success: true } was)
                answer = await AskAsync("lobby open " + was.Groups[1].Value);
            ShowLobby(answer);
        }
        catch (Exception e) when (e is SocketException or IOException) { Note("No answer: " + e.Message + "."); }
    }

    private void ShowLobby(string text)
    {
        lobbyNow = text;
        Match m = Regex.Match(text, @"^lobby (\w+): (?:(\S+) and (\S+)\.)?");
        bool full = m.Groups[2].Success;
        string friend = !full ? "" : m.Groups[2].Value.Equals(PlayerName, StringComparison.OrdinalIgnoreCase) ? m.Groups[3].Value : m.Groups[2].Value;
        bool shutOut = walled && !full;
        string router = hosting && addressChoice == Internet && !full ? internetNote : ""; // (a friend who got in: it works)
        letIn.Visible = shutOut && DateTime.UtcNow >= noteUntil;
        friendTitle.Text = full ? $"You and {friend}" : shutOut ? "Windows is keeping your friend out" : router.Length > 0 ? "Your friend may not reach you" : m.Success ? "Waiting for your friend" : "Play with a friend";
        friendText.Text = DateTime.UtcNow < noteUntil ? note
            : shutOut ? "Windows Firewall blocks other PCs from joining your game.\nThe button opens it for this game only. Windows asks you to confirm."
            : router.Length > 0 ? router
            : text.Contains("waits for you") ? $"{friend} has pressed PLAY and is waiting for you."
            : versionNote.Length > 0 ? versionNote
            : full ? "You are in one lobby. When both of you have pressed PLAY, the match starts."
            : m.Success ? $"Send them the invite. Lobby code: {m.Groups[1].Value}.\nYou can press PLAY already: the game waits for your friend."
            : "Invite someone and you two are matched with each other. Without a friend, PLAY finds the closest match here, or a computer opponent after 30 seconds.";
        inviteFriend.Caption = m.Success ? "Copy invite" : "Invite a friend";
        inviteFriend.Visible = !full;
        haveCode.Visible = !m.Success;
        leave.Visible = m.Success;
    }

    // Hosting for others: is Windows Firewall in the way? (a prompt dismissed once blocks for good, without a word)
    private bool walled;
    private string ServerExe => Path.GetFullPath(Path.Combine(serverDir, "run", "HsServer.exe"));
    private string NetworkAddress => addressChoice == Internet ? LanAddress() : addressChoice;

    private async Task LookAtFirewallAsync()
    {
        bool now = false;
        if (hosting && serverDir != null && addressChoice != ThisPc)
        {
            string exe = ServerExe, address = NetworkAddress;
            now = await Task.Run(() => Firewall.Blocks(exe, DoorPort, address));
        }
        if (now == walled) return;
        walled = now;
        ShowLobby(lobbyNow);
    }

    private async Task LetFriendsInAsync()
    {
        string exe = ServerExe, address = NetworkAddress;
        letIn.Enabled = false;
        try
        {
            int network = await Task.Run(() => Firewall.NetworkOf(address));
            if (network == Firewall.Public && MessageBox.Show(this, "Windows has this network marked as public, like the Wi-Fi of a hotel or a cafe. Everyone on it could then reach your game's sign-in.\n\n"
                + "If this is your home network, choose No and set it to \"Private\" in Windows' network settings first.\n\nOpen it on public networks anyway?",
                "Let friends in", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await Firewall.LetInAsync(exe, DoorPort, network);
            await LookAtFirewallAsync();
            Note(walled ? "Windows Firewall still blocks other PCs. Look for \"Block all incoming connections\" or a rule for HsServer in Windows Security."
                : "Done. Windows lets your friend in now.");
        }
        catch (System.ComponentModel.Win32Exception) { Note("Nothing was changed: Windows did not get your permission."); }
        finally { letIn.Enabled = true; }
    }

    private async Task LadderAsync()
    {
        try
        {
            string top = await AskAsync("ladder");
            MessageBox.Show(this, top.StartsWith("error:") ? Problem(top) : top + "\n\nOnly games found with PLAY count, not those in a friend's lobby or against the computer.", "The best on this server", MessageBoxButtons.OK, MessageBoxIcon.None);
        }
        catch (Exception e) when (e is SocketException or IOException) { Note("No answer: " + e.Message + "."); }
    }

    // Copies an invite to this server and this player's lobby (made if there is none).
    private async Task InviteAsync(bool mac)
    {
        try
        {
            if (!lobbyNow.StartsWith("lobby ")) await LobbyAsync("create");
            Match m = Regex.Match(lobbyNow, @"^lobby (\w+)");
            string[] door = (await AskAsync("door")).Trim().Split(' ');
            if (!m.Success || door.Length != 3 || door[0] != "door") { Note("No invite: " + Problem(string.Join(' ', door)) + "."); return; }
            Invite to = hosting ? new Invite(HostAddress, int.Parse(door[1]), door[2], m.Groups[1].Value) : joined with { Lobby = m.Groups[1].Value };
            if (hosting) { lobbyCode = to.Lobby; SaveSettings(); }
            seenInvite = to.ToString(); // (not one for this launcher)
            Clipboard.SetText(mac ? $"bash <(curl -fsSk --pinnedpubkey \"sha256//{to.Pin}\" \"https://{to.Host}:{to.Port}/mac?{to.Lobby}\")" : to.ToString());
            string what = mac ? "Mac setup line copied" : "Invite copied";
            Note(hosting && addressChoice == ThisPc ? what + ", but it works on this PC only: you host for this PC only. For a friend elsewhere: Menu, \"Host or join another game\", and choose another way."
                : hosting && addressChoice == Internet && internetNote.Length > 0 ? what + ", but your friend may not reach you. " + internetNote
                : hosting && Invite.Private(to.Host) ? what + ". It works for a friend on your own network only: at home, or a private one such as Tailscale. For a friend elsewhere, host \"Over the internet\"."
                : mac ? what + ". Your friend pastes it into Terminal (Hearthstone must be installed there)."
                : what + ". Send it to your friend in any chat: they paste it into this launcher and are in your lobby.");
        }
        catch (Exception e) when (e is SocketException or IOException or ExternalException) { Note("No invite: " + e.Message + "."); }
    }

    private int draftAsked;
    private bool picking;
    private DateTime picksFrom;

    private async Task DraftAsync(string command)
    {
        if (draftHost == null) return;
        int asked = ++draftAsked; // (only the newest question's answer is shown)
        try
        {
            string text = await AskAsync(command);
            string list = await AskAsync("deck");
            if (asked == draftAsked) ShowDraft(text, list);
            await LobbyAsync("");
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            heading.Text = "No answer";
            subheading.Text = CardView.Title(e.Message[..1]) + e.Message[1..] + ".";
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
        Match record = ready.Success ? ready : over;
        int first = ready.Success ? 2 : 1;

        deck.Set(ready.Success || pick.Success ? list : "");
        deckTitle.Text = $"Your deck   {deck.Total}/30";
        for (int i = 0; i < 3; i++)
        {
            picks[i].Visible = picking;
            if (picking) picks[i].Show(choices[i]);
        }
        bool runOpen = picking || ready.Success;
        board.Visible = record.Success;
        if (record.Success) board.Set(int.Parse(record.Groups[first].Value), int.Parse(record.Groups[first + 1].Value));
        message.Visible = ready.Success;
        newRun.Visible = !runOpen;
        newRun.Top = (int)((record.Success ? 474 : 300) * Theme.K);
        auto.Visible = picking && pick.Success;
        retire.Visible = runOpen;
        play.Enabled = ready.Success;
        draftProgress = ready.Success ? 1f : pick.Success ? (int.Parse(pick.Groups[1].Value) - 1) / 30f : 0f;

        if (ready.Success)
        {
            heading.Text = $"Your {CardView.Title(ready.Groups[1].Value)} deck is ready";
            subheading.Text = "Play it until twelve wins or three losses.";
            message.Text = "Press PLAY. Hearthstone opens and goes straight to your starting hand.";
        }
        else if (picking && pick.Success)
        {
            heading.Text = $"Pick {pick.Groups[1].Value} of 30";
            subheading.Text = CardView.Title(pick.Groups[2].Value) + ". Take one of these three cards: click it, or press 1, 2 or 3.";
        }
        else if (picking)
        {
            heading.Text = "Choose your hero";
            subheading.Text = "Your cards come from this class and the neutral ones.";
        }
        else if (over.Success)
        {
            heading.Text = over.Groups[1].Value == "12" ? "Twelve wins!" : "This run is over";
            subheading.Text = "Its deck is gone. Draft a new one to play again.";
        }
        else
        {
            bool error = text.StartsWith("error", StringComparison.OrdinalIgnoreCase);
            heading.Text = error ? "Something went wrong" : "Draft your deck";
            subheading.Text = error ? Problem(text) : "Pick a hero, then thirty cards, one of three each time.";
        }
        draftPage.Invalidate(new Rectangle(0, (int)(70 * Theme.K), ClientSize.Width, (int)(14 * Theme.K)));
    }

    // ---------------------------------------------------------------- the game

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

    private static void BringForward(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, 9);
        SetForegroundWindow(window);
    }

    /// <summary>This program is open already: its window comes forward.</summary>
    // ponytail: the first other window of this program; with test profiles (ARENA2014_HOME) that may be another profile's
    internal static void ShowOther()
    {
        using Process me = Process.GetCurrentProcess();
        if (Process.GetProcessesByName(me.ProcessName).FirstOrDefault(p => p.Id != me.Id && p.MainWindowHandle != IntPtr.Zero) is { } other) BringForward(other.MainWindowHandle);
    }

    // 1, 2 and 3 take a draft choice (as a click does, with its guard against a second one)
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        int n = keyData is >= Keys.D1 and <= Keys.D3 ? keyData - Keys.D1 : keyData is >= Keys.NumPad1 and <= Keys.NumPad3 ? keyData - Keys.NumPad1 : -1;
        if (n < 0 || !draftPage.Visible || !picks[n].Visible) return base.ProcessCmdKey(ref msg, keyData);
        if (((long)msg.LParam & 1 << 30) == 0) picks[n].PerformClick(); // (not for a key held down: it would go on picking, unseen)
        return true;
    }

    // The running game: ours, or the one it opened in its place (its Reconnect button does), or one left from before.
    private bool GameRuns
    {
        get
        {
            if (game is { HasExited: false }) return true;
            foreach (Process p in Process.GetProcessesByName("Hearthstone"))
                try
                {
                    if (!Path.GetDirectoryName(p.MainModule!.FileName)!.Equals(gameDir, StringComparison.OrdinalIgnoreCase)) continue; // (the real one)
                    if (OtherHome is { Length: > 0 } && !(game != null && p.StartTime > game.ExitTime.AddSeconds(-10))) continue; // (the other test player's)
                    game = p;
                    return true;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // not ours to see, or gone
            return false;
        }
    }

    private async Task PlayAsync()
    {
        if (GameRuns) // (a second one with the same player would throw the first one out)
        {
            game.Refresh();
            BringForward(game.MainWindowHandle);
            Note("Hearthstone is already open: press Play there for the next match.");
            return;
        }
        play.Enabled = false;
        try
        {
            // (the game itself would only say "offline")
            if (await AskAsync("status") == "error: sign in first") { Note(SignedOut); return; }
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
            info.Environment["HS_LOCAL_SERVER_HOST"] = draftHost; // this PC: the server, or this end of the encrypted way to it
            info.Environment["HS_LOCAL_SERVER_ACCOUNT"] = Credential(ServerKey); // the plugin logs in with it
            info.Environment["HS_LOCAL_AUTOPLAY"] = "1"; // straight into the queue (AutoStart in the plugin)
            info.Environment["APPDATA"] = appData;
            info.Environment["LOCALAPPDATA"] = localAppData;
            game = Process.Start(info);
            Note("Hearthstone is starting. It looks for your match by itself.");
        }
        catch (Exception e) { Note("Could not start the game: " + e.Message + "."); }
        finally { await Task.Delay(4000); play.Enabled = true; }
    }
}
