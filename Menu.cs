using System;
using System.Collections.Generic;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// The skin menu, laid out like a game launcher's skin page: "Current" on the left (a big, slowly turning picture of
/// Marie in the outfit she wears; drag to turn) and "Library" on the right (a card per outfit with its name and
/// picture; click one to wear it), six cards a page with arrows to turn the pages (mouse, or the arrow keys). One key
/// opens and closes it; Esc closes it too.
///
/// This game build was stripped of most of Unity's IMGUI (layout, buttons, DrawTexture, click handling), so - like the
/// cheat menu and the Mod Configurator - the GUI only PAINTS (labels on coloured or picture backgrounds, during
/// Repaint), and clicks and dragging are read from the raw mouse in Update, hit-testing what was painted last frame.
/// </summary>
internal static class Menu
{
    private const float W = 1180f, H = 720f, TitleH = 44f, LeftW = 400f;
    private const float BigW = 300f, BigH = 500f, ArrowW = 36f;
    private const int Cols = 3, Rows = 2, PerPage = Cols * Rows;

    private static Vector2 _pos, _mouse, _dragFrom;
    private static bool _placed, _dragging;
    private static Rect _bigRect;
    private static readonly List<(Rect r, int index)> Cards = new();
    private static readonly List<(Rect r, Action act)> Clicks = new();
    private static playerSkins _ps;
    private static int _worn, _page;

    // ------------------------------------------------------------------ open / close / input (Update)

    public static void Tick()
    {
        bool pressed;
        Blocker.Bypass = true;
        try { pressed = Plugin.OpenKey.Value != KeyCode.None && Input.GetKeyDown(Plugin.OpenKey.Value); }
        finally { Blocker.Bypass = false; }

        if (!Blocker.Open)
        {
            if (pressed && !SleeveEditor.Open) Open();
            return;
        }
        if (!Util.Alive(_ps) || _ps.Pointer != Outfits.Current()?.Pointer)
        {
            Close(); // the level changed under the menu
            return;
        }
        if (pressed)
        {
            Close();
            return;
        }
        HandleInput();
        if (!Blocker.Open) return;
        _worn = Skins.WornIndex(_ps, _looks);
        Studio.Tick(_worn, _page * PerPage, PerPage);
    }

    private static void Open()
    {
        var ps = Outfits.Current();
        if (ps is null || Outfits.Count(ps) == 0 || Blocker.Player() is null) return;
        _ps = ps;
        try { Skins.Rescan(ps); } catch (Exception e) { Util.Warn("skins", e); }
        _looks = Skins.Looks(ps);
        _worn = Skins.WornIndex(ps, _looks);
        _page = Mathf.Max(0, _worn) / PerPage;
        _placed = false;
        _dragging = false;
        Blocker.SetOpen(true);
        Studio.Open(ps, _looks, _worn);
    }

    private static List<Look> _looks = new();

    private static void Close()
    {
        Studio.Close();
        _dragging = false;
        Blocker.SetOpen(false);
    }

    private static int Pages => Mathf.Max(1, (_looks.Count + PerPage - 1) / PerPage);

    private static string LookName(int i) => i >= 0 && i < _looks.Count ? _looks[i].Name : "";

    private static void Flip(int d)
    {
        int pages = Pages;
        if (pages > 1) _page = ((_page + d) % pages + pages) % pages;
    }

    private static void HandleInput()
    {
        Blocker.Bypass = true;
        try
        {
            var m = MouseGui(Scale());
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Close();
                return;
            }
            if (Input.GetKeyDown(KeyCode.LeftArrow)) Flip(-1);
            if (Input.GetKeyDown(KeyCode.RightArrow)) Flip(1);
            if (Input.GetMouseButtonDown(0))
            {
                if (_bigRect.Contains(m))
                {
                    _dragging = true;
                    _dragFrom = m;
                }
                else
                {
                    bool done = false;
                    foreach (var (r, act) in Clicks)
                        if (r.Contains(m))
                        {
                            act();
                            done = true;
                            break;
                        }
                    if (!done)
                        foreach (var (r, i) in Cards)
                            if (r.Contains(m))
                            {
                                Pick(i);
                                break;
                            }
                }
            }
            if (_dragging)
            {
                if (!Input.GetMouseButton(0)) _dragging = false;
                else
                {
                    Studio.Turn(m.x - _dragFrom.x);
                    _dragFrom = m;
                }
            }
            Studio.Dragging = _dragging;
        }
        catch (Exception e) { Util.Warn("menu-input", e); }
        finally { Blocker.Bypass = false; }
    }

    private static void Pick(int i)
    {
        if (!Util.Alive(_ps) || i < 0 || i >= _looks.Count) return;
        Skins.Wear(_ps, _looks[i]);
        _worn = i;
    }

    private static float Scale() =>
        Mathf.Clamp(Screen.height / 1080f, 0.75f, 3f) * Mathf.Clamp(Plugin.UiScale.Value, 0.5f, 2.5f);

    private static Vector2 MouseGui(float s)
    {
        var m = Input.mousePosition;
        return new Vector2(m.x / s, (Screen.height - m.y) / s);
    }

    // ------------------------------------------------------------------ painting (OnGUI, Repaint only)

    public static void Paint()
    {
        if (!Blocker.Open) return;
        var ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint) return;
        try
        {
            Studio.Paint(); // this frame's picture into its texture, before it's drawn
            Styles.Ensure();
            float s = Scale();
            if (!_placed)
            {
                _placed = true;
                _pos = new Vector2(Mathf.Max(0f, (Screen.width / s - W) / 2f), Mathf.Max(0f, (Screen.height / s - H) / 2f));
            }
            _mouse = MouseGui(s);
            var prev = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));
            Cards.Clear();
            Clicks.Clear();
            GUI.Label(new Rect(0f, 0f, Screen.width / s, Screen.height / s), "", Styles.Overlay);
            Draw();
            GUI.matrix = prev;
        }
        catch (Exception e) { Util.Warn("menu-paint", e); }
    }

    private static Rect R(float x, float y, float w, float h) => new(_pos.x + x, _pos.y + y, w, h);

    private static void Draw()
    {
        int n = _looks.Count;

        GUI.Label(R(0f, 0f, W, H), "", Styles.Window);
        GUI.Label(R(0f, 0f, W, TitleH), "", Styles.TitleBar);
        GUI.Label(R(18f, 0f, 600f, TitleH), "CHARACTER SKINS", Styles.Title);
        GUI.Label(R(W - 460f, 0f, 444f, TitleH), $"{Plugin.OpenKey.Value} or Esc = close", Styles.Hint);

        // Current
        GUI.Label(R(0f, 56f, LeftW, 36f), "Current", Styles.Heading);
        _bigRect = R((LeftW - BigW) / 2f, 100f, BigW, BigH);
        Picture(_bigRect, Studio.BigReady ? Studio.Big : null);
        GUI.Label(R(0f, 608f, LeftW, 32f), LookName(_worn), Styles.Name);
        GUI.Label(R(0f, 640f, LeftW, 24f), Studio.Problem ?? "Drag to turn", Styles.Dim);

        GUI.Label(R(LeftW + 8f, 64f, 2f, H - 92f), "", Styles.Divider);

        // Library: six cards a page between the arrows.
        float gx = LeftW + 24f, gw = W - gx - 14f, gy = 100f, gh = H - gy - 52f;
        GUI.Label(R(gx, 56f, gw, 36f), "Library", Styles.Heading);
        int pages = Pages;
        _page = Mathf.Clamp(_page, 0, pages - 1);
        bool many = pages > 1;
        float arrowH = 90f, arrowY = gy + (gh - arrowH) / 2f;
        Arrow(R(gx, arrowY, ArrowW, arrowH), "<", many, () => Flip(-1));
        Arrow(R(gx + gw - ArrowW, arrowY, ArrowW, arrowH), ">", many, () => Flip(1));
        GUI.Label(R(gx, H - 46f, gw, 26f), $"Page {_page + 1} of {pages}", Styles.Dim);
        if (n == 0)
        {
            GUI.Label(R(gx, gy, gw, 40f), "Marie has no outfits here.", Styles.Dim);
            return;
        }

        float cx = gx + ArrowW + 8f, cw = gw - 2f * (ArrowW + 8f);
        float cardW = cw / Cols, cardH = Mathf.Min(300f, gh / Rows);
        const float nameH = 34f;
        float thumbH = Mathf.Max(40f, cardH - nameH - 18f);
        float thumbW = thumbH * Studio.TexW / Studio.TexH;
        for (int slot = 0; slot < PerPage; slot++)
        {
            int i = _page * PerPage + slot;
            if (i >= n) break;
            int c = slot % Cols, r = slot / Cols;
            var card = R(cx + c * cardW + 5f, gy + r * cardH, cardW - 10f, cardH - 8f);
            bool worn = i == _worn, hover = card.Contains(_mouse);
            if (worn) GUI.Label(card, "", Styles.CardWorn);
            else if (hover) GUI.Label(card, "", Styles.CardHover);
            GUI.Label(new Rect(card.x, card.y + 4f, card.width, nameH - 6f), LookName(i), worn ? Styles.CardNameWorn : Styles.CardName);
            if (worn) GUI.Label(new Rect(card.x + card.width * 0.32f, card.y + nameH, card.width * 0.36f, 3f), "", Styles.Accent);
            var pic = new Rect(card.x + (card.width - thumbW) / 2f, card.y + nameH + 8f, thumbW, thumbH);
            Picture(pic, Studio.ThumbReady(i) ? Studio.Thumbs[i] : null);
            Cards.Add((card, i));
        }
    }

    /// <summary>A page arrow: bright and clickable when there's another page, dim otherwise.</summary>
    private static void Arrow(Rect r, string text, bool on, Action act)
    {
        if (!on)
        {
            GUI.Label(r, text, Styles.ArrowOff);
            return;
        }
        GUI.Label(r, text, r.Contains(_mouse) ? Styles.ArrowHover : Styles.Arrow);
        Clicks.Add((r, act));
    }

    /// <summary>A picture of Marie, or the empty stage while it's being made.</summary>
    private static void Picture(Rect r, Texture2D tex)
    {
        GUI.Label(r, "", Styles.Stage(Studio.BackgroundSample));
        if (tex is null) return;
        Styles.Picture.normal.background = tex;
        GUI.Label(r, "", Styles.Picture);
    }
}

/// <summary>
/// Dark grey with a green accent, like a launcher's skin page: every part is a label with a coloured or picture
/// background, since the game build's IMGUI can't be relied on for more.
/// </summary>
internal static class Styles
{
    public static GUIStyle Overlay, Window, TitleBar, Title, Hint, Heading, Name, Dim, Divider, CardHover, CardWorn, CardName,
        CardNameWorn, Accent, Picture, Arrow, ArrowHover, ArrowOff;

    private static GUIStyle _stage;
    private static Color _stageColor = new(-1f, 0f, 0f, 0f);
    private static bool _done;

    public static void Ensure()
    {
        if (_done && Window?.normal?.background != null) return;
        _done = true;
        try
        {
            Overlay = Plain(Tex(new Color(0f, 0f, 0f, 0.5f)));
            Window = Plain(Tex(new Color(0.165f, 0.165f, 0.172f, 0.98f)));
            TitleBar = Plain(Tex(new Color(0.11f, 0.11f, 0.115f, 1f)));
            Title = Text(Color.white, 18, TextAnchor.MiddleLeft, FontStyle.Bold, null);
            Hint = Text(new Color(0.62f, 0.62f, 0.64f), 13, TextAnchor.MiddleRight, FontStyle.Normal, null);
            Heading = Text(Color.white, 20, TextAnchor.MiddleCenter, FontStyle.Bold, null);
            Name = Text(Color.white, 18, TextAnchor.MiddleCenter, FontStyle.Bold, null);
            Dim = Text(new Color(0.6f, 0.6f, 0.62f), 13, TextAnchor.MiddleCenter, FontStyle.Normal, null);
            Divider = Plain(Tex(new Color(0.3f, 0.3f, 0.31f, 1f)));
            CardHover = Plain(Tex(new Color(0.215f, 0.215f, 0.225f, 1f)));
            CardWorn = Plain(Tex(new Color(0.19f, 0.225f, 0.2f, 1f)));
            CardName = Text(new Color(0.88f, 0.88f, 0.9f), 16, TextAnchor.MiddleCenter, FontStyle.Bold, null);
            CardNameWorn = Text(new Color(0.45f, 0.86f, 0.52f), 16, TextAnchor.MiddleCenter, FontStyle.Bold, null);
            Accent = Plain(Tex(new Color(0.24f, 0.7f, 0.36f, 1f)));
            Picture = Plain(null);
            Arrow = Text(Color.white, 26, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.22f, 0.22f, 0.23f, 1f)));
            ArrowHover = Text(new Color(0.45f, 0.86f, 0.52f), 26, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.28f, 0.3f, 0.29f, 1f)));
            ArrowOff = Text(new Color(0.34f, 0.34f, 0.35f), 26, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.19f, 0.19f, 0.2f, 1f)));
        }
        catch (Exception e)
        {
            Util.Warn("styles", e);
            Overlay = Window = TitleBar = Divider = CardHover = CardWorn = Accent = Picture = GUI.skin.box;
            Title = Hint = Heading = Name = Dim = CardName = CardNameWorn = Arrow = ArrowHover = ArrowOff = GUI.skin.label;
        }
    }

    /// <summary>The empty stage behind a picture: the picture's own background colour, so they blend.</summary>
    public static GUIStyle Stage(Color c)
    {
        if (_stage is null || _stageColor != c || _stage.normal.background == null)
        {
            _stageColor = c;
            _stage = Plain(Tex(new Color(c.r, c.g, c.b, 1f)));
        }
        return _stage;
    }

    private static GUIStyle Text(Color color, int size, TextAnchor align, FontStyle font, Texture2D background)
    {
        var s = new GUIStyle(GUI.skin.label);
        s.normal.textColor = color;
        s.fontSize = size;
        s.alignment = align;
        s.fontStyle = font;
        s.padding = Pad(4, 4, 0, 0);
        s.margin = Pad(0, 0, 0, 0);
        s.clipping = TextClipping.Clip;
        if (background != null) s.normal.background = background;
        return s;
    }

    /// <summary>A flat block of colour or a picture (stands in for GUI.DrawTexture, which is broken in this build).</summary>
    private static GUIStyle Plain(Texture2D tex)
    {
        var s = new GUIStyle(GUI.skin.label);
        s.normal.background = tex;
        s.padding = Pad(0, 0, 0, 0);
        s.margin = Pad(0, 0, 0, 0);
        s.border = Pad(0, 0, 0, 0);
        return s;
    }

    // RectOffset's (left, right, top, bottom) constructor was stripped from the game build.
    private static RectOffset Pad(int left, int right, int top, int bottom)
    {
        var r = new RectOffset();
        r.left = left;
        r.right = right;
        r.top = top;
        r.bottom = bottom;
        return r;
    }

    private static Texture2D Tex(Color c)
    {
        var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        t.SetPixel(0, 0, c);
        t.Apply();
        t.hideFlags = HideFlags.HideAndDontSave;
        return t;
    }
}
