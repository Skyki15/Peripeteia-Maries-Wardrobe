using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx;
using UnityEngine;
using V3 = System.Numerics.Vector3;

namespace MariesWardrobe;

/// <summary>How the first person sleeves on one side sit on her forearm (see SleeveTwist).</summary>
internal sealed class SleeveSet
{
    public readonly float[] Place = new float[3];  // metres: X along her forearm (elbow to wrist), Y and Z across it
    public readonly float[] Turn = new float[3];   // degrees: X round her forearm, then Y and Z tilt it (about her elbow)
    public readonly float[] Size = { 1f, 1f, 1f }; // X its length from her elbow, Y and Z its width
    public float ArmTurn;                          // degrees her arm turns round inside it (her hand stays)

    public static SleeveSet Of(float px, float py, float pz, float tx, float ty, float tz, float sx, float sy, float sz, float arm)
    {
        var s = new SleeveSet { ArmTurn = arm };
        s.Place[0] = px; s.Place[1] = py; s.Place[2] = pz;
        s.Turn[0] = tx; s.Turn[1] = ty; s.Turn[2] = tz;
        s.Size[0] = sx; s.Size[1] = sy; s.Size[2] = sz;
        return s;
    }

    public SleeveSet Clone()
    {
        var c = new SleeveSet();
        c.CopyFrom(this);
        return c;
    }

    public void CopyFrom(SleeveSet o)
    {
        Array.Copy(o.Place, Place, 3);
        Array.Copy(o.Turn, Turn, 3);
        Array.Copy(o.Size, Size, 3);
        ArmTurn = o.ArmTurn;
    }

    public bool Same(SleeveSet o) => Place.SequenceEqual(o.Place) && Turn.SequenceEqual(o.Turn) && Size.SequenceEqual(o.Size) && ArmTurn == o.ArmTurn;
}

/// <summary>
/// The sleeve editor (off unless switched on in the settings; then a key in game, End by default): moves, turns and
/// sizes the first person sleeves of the outfit she wears on her forearms, live, with the mouse, like the Weapon HUD
/// Editor does with guns. The game keeps running behind
/// it (T stops time) and doesn't read the mouse or keys while it's open. Saved to BepInEx\config\MariesWardrobe-sleeves.txt
/// (per outfit, or model skin, and side); what's not in the file is the mod's own default.
///
/// The panel only PAINTS (labels on coloured backgrounds, during Repaint): this game build was stripped of most of
/// Unity's IMGUI, so clicks and drags are read from the raw mouse in Update, hit-testing what was painted last frame.
/// Dragging in the view (not on the panel) changes the picked line: the cursor is put back where the drag began every
/// frame (an endless drag), scaled to a 1080p screen; Shift x10, Alt x50, Ctrl x0.1; with one of X/Y/Z picked,
/// dragging up/down changes only that number; click a picked box again (or Enter) to type one.
/// </summary>
internal static class SleeveEditor
{
    // ------------------------------------------------------------------ the values

    /// <summary>The mod's own: how the sleeves sit when nothing else is set (outfit or model skin name -> left, right).</summary>
    private static readonly Dictionary<string, SleeveSet[]> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        // Balanced: the left sleeve turned round her forearm so its white stripe shows on top, as in third person (set in
        // game with the editor, re-set 2026-12-11).
        ["Balanced"] = new[] { SleeveSet.Of(0f, 0f, 0f, -161.75f, 3.25f, 7f, 1f, 1f, 1f, 0f), new SleeveSet() },
    };

    private static readonly Dictionary<string, SleeveSet[]> Sets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SleeveSet Plain = new();
    private static bool _dirty;

    private static string FilePath => Path.Combine(Paths.ConfigPath, "MariesWardrobe-sleeves.txt");
    private static string FileShown => @"BepInEx\config\MariesWardrobe-sleeves.txt";

    /// <summary>How the sleeves on this side sit for this outfit or model skin (as set, or the default).</summary>
    public static SleeveSet Get(string key, int side) => key is not null && Sets.TryGetValue(key, out var s) ? s[side] : Plain;

    private static SleeveSet Default(string key, int side) => key is not null && Defaults.TryGetValue(key, out var d) ? d[side] : Plain;

    private static SleeveSet[] Own(string key)
    {
        if (Sets.TryGetValue(key, out var s)) return s;
        s = new[] { Default(key, 0).Clone(), Default(key, 1).Clone() };
        Sets[key] = s;
        return s;
    }

    /// <summary>At start: the defaults, and what's saved in the file over them.</summary>
    public static void Load()
    {
        Sets.Clear();
        foreach (var kv in Defaults) Sets[kv.Key] = new[] { kv.Value[0].Clone(), kv.Value[1].Clone() };
        string file = FilePath;
        if (!File.Exists(file)) return;
        int read = 0, bad = 0;
        try
        {
            foreach (var raw in File.ReadAllLines(file))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                if (!ReadLine(line)) bad++;
                else read++;
            }
            Plugin.L.LogInfo($"First person sleeves: {read} value(s) read from {FileShown}" +
                             (bad > 0 ? $" ({bad} line(s) not understood)" : "") + ".");
        }
        catch (Exception e) { Plugin.L.LogWarning($"First person sleeves: couldn't read {FileShown}: {e.Message}"); }
    }

    private static bool ReadLine(string line)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0) return false;
        string name = line.Substring(0, eq).Trim(), value = line.Substring(eq + 1).Trim();
        int d2 = name.LastIndexOf('.');
        int d1 = d2 > 0 ? name.LastIndexOf('.', d2 - 1) : -1;
        if (d1 <= 0) return false;
        string key = name.Substring(0, d1).Trim();
        string sideName = name.Substring(d1 + 1, d2 - d1 - 1).Trim().ToLowerInvariant();
        string what = name.Substring(d2 + 1).Trim().ToLowerInvariant();
        int side = sideName == "left" ? 0 : sideName == "right" ? 1 : -1;
        if (key.Length == 0 || side < 0) return false;
        var nums = value.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var f = new float[nums.Length];
        for (int i = 0; i < nums.Length; i++)
            if (!float.TryParse(nums[i], NumberStyles.Float, CultureInfo.InvariantCulture, out f[i])) return false;
        var set = Own(key)[side];
        switch (what)
        {
            case "place" when f.Length == 3: Array.Copy(f, set.Place, 3); return true;
            case "turn" when f.Length == 3: Array.Copy(f, set.Turn, 3); return true;
            case "size" when f.Length == 3: Array.Copy(f, set.Size, 3); return true;
            case "arm_turn" when f.Length == 1: set.ArmTurn = f[0]; return true;
            default: return false;
        }
    }

    private static void Save()
    {
        CommitTyping();
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Marie's Wardrobe: how her first person sleeves sit, per outfit (or model skin) and side.");
            sb.AppendLine("# Made with the sleeve editor in game. place = metres (X along her forearm from the elbow, Y and Z across),");
            sb.AppendLine("# turn = degrees (X round her forearm, Y and Z tilts), size = 1 as made (X length, Y and Z width),");
            sb.AppendLine("# arm_turn = degrees her arm turns round inside the sleeve. Delete this file for the mod's own.");
            foreach (var kv in Sets.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kv.Value.All(s => s.Same(Plain)) && !Defaults.ContainsKey(kv.Key)) continue;
                for (int side = 0; side < 2; side++)
                {
                    var s = kv.Value[side];
                    string n = $"{kv.Key}.{(side == 0 ? "left" : "right")}";
                    sb.AppendLine($"{n}.place = {Nums(s.Place, "0.#####")}");
                    sb.AppendLine($"{n}.turn = {Nums(s.Turn, "0.##")}");
                    sb.AppendLine($"{n}.size = {Nums(s.Size, "0.####")}");
                    sb.AppendLine($"{n}.arm_turn = {Num(s.ArmTurn, "0.##")}");
                }
            }
            File.WriteAllText(FilePath, sb.ToString());
            _dirty = false;
            Flash($"Saved to {FileShown}");
            Plugin.L.LogInfo($"First person sleeves saved to {FileShown}: {Describe(_key)}.");
        }
        catch (Exception e) { Flash($"Couldn't save: {e.Message}"); }
    }

    private static string Describe(string key)
    {
        if (key is null) return "-";
        var parts = new List<string>();
        for (int side = 0; side < 2; side++)
        {
            var s = Get(key, side);
            parts.Add($"{(side == 0 ? "left" : "right")} place ({Nums(s.Place, "0.#####")}) turn ({Nums(s.Turn, "0.##")}) " +
                      $"size ({Nums(s.Size, "0.####")}) arm turn {Num(s.ArmTurn, "0.##")}");
        }
        return $"'{key}': {string.Join("; ", parts)}";
    }

    // ------------------------------------------------------------------ the editor

    private const int KPlace = 0, KTurn = 1, KSize = 2, KArm = 3;
    private static readonly string[] KindNames = { "sleeve place", "sleeve turn", "sleeve size", "arm turn" };

    private sealed class Row
    {
        public int Side, Kind;
        public string Label => $"{(Side == 0 ? "Left" : "Right")} {KindNames[Kind]}";
        public int Width => Kind == KArm ? 1 : 3;
    }

    public static bool Open { get; private set; }
    private static string _key;
    private static IntPtr _ps;
    private static readonly List<Row> Rows = new();
    private static int _sel, _comp = -1;
    private static bool _timeStopped;
    private static float _timeWas = 1f;

    // typing a number
    private static int _editRow = -1, _editComp = -1;
    private static string _editText = "";
    private static bool Typing => _editRow >= 0;

    // dragging
    private static int _dragButton = -1;
    private static bool _warp;
    private static Point _anchor;
    private static Vector2 _lastMouse;
    private static bool Dragging => _dragButton >= 0;

    private const float MoveStep = 0.0001f; // metres per pixel
    private const float TurnStep = 0.25f;   // degrees per pixel
    private const float SizeStep = 0.001f;  // per pixel

    // messages
    private static string _flash = "", _toast = "";
    private static float _flashUntil, _toastUntil;

    /// <summary>The menu window must paint: the editor is open, or a message of it is showing.</summary>
    public static bool NeedsPaint => Open || Time.unscaledTime < _toastUntil;

    private static void Flash(string text)
    {
        _flash = text;
        _flashUntil = Time.unscaledTime + 6f;
    }

    private static void Toast(string text)
    {
        _toast = text;
        _toastUntil = Time.unscaledTime + 4f;
        Plugin.RefreshWindow();
    }

    /// <summary>Every frame (Update): its key, and while it's open, the mouse and keys.</summary>
    public static void Tick()
    {
        if (!Plugin.SleeveEditorOn.Value)
        {
            if (Open) Close();
            Plugin.RefreshWindow();
            return;
        }
        bool pressed;
        Blocker.Bypass = true;
        try
        {
            var k = Plugin.SleeveEditorKey.Value;
            pressed = k != KeyCode.None && Input.GetKeyDown(k);
        }
        finally { Blocker.Bypass = false; }

        if (!Open)
        {
            if (pressed && !Blocker.Open) TryOpen();
            Plugin.RefreshWindow();
            return;
        }
        if (pressed)
        {
            Close();
            return;
        }
        var ps = Outfits.Current();
        if (ps is null || ps.Pointer != _ps)
        {
            Close();
            Toast("Sleeve editor closed: the level changed.");
            return;
        }
        Blocker.Bypass = true;
        try { ReadInput(); }
        catch (Exception e) { Util.Warn("sleeve-editor", e); }
        finally { Blocker.Bypass = false; }
    }

    private static void TryOpen()
    {
        var ps = Outfits.Current();
        if (ps is null || Outfits.OnMainMenu())
        {
            Toast("Sleeve editor: start or load a game first.");
            return;
        }
        if (Outfits.FirstPersonView() != true)
        {
            Toast("Sleeve editor: switch to first person (it edits her first person sleeves).");
            return;
        }
        var key = FirstPerson.SleeveKey;
        Rows.Clear();
        for (int side = 0; side < 2; side++)
            if (key is not null && FirstPerson.SleeveShown[side] && SleeveTwist.Ready(side))
                for (int kind = 0; kind < 4; kind++) Rows.Add(new Row { Side = side, Kind = kind });
        if (Rows.Count == 0)
        {
            Toast("Sleeve editor: no sleeves of the mod's showing. Hold a gun so her arms are in view.");
            return;
        }
        _key = key;
        _ps = ps.Pointer;
        _sel = Mathf.Clamp(_sel, 0, Rows.Count - 1);
        _comp = -1;
        _editRow = -1;
        _dragButton = -1;
        _timeStopped = false;
        Open = true;
        Blocker.SetEditorOpen(true);
        Plugin.RefreshWindow();
        Plugin.L.LogInfo($"Sleeve editor open: {Describe(key)}.");
    }

    public static void Close()
    {
        if (!Open) return;
        CommitTyping();
        _dragButton = -1;
        if (_timeStopped) Time.timeScale = _timeWas;
        _timeStopped = false;
        Open = false;
        Blocker.SetEditorOpen(false);
        if (_dirty)
        {
            Toast("Sleeves: the changes stay until you quit the game; Save (Ctrl+S) in the editor keeps them.");
            Plugin.L.LogInfo($"Sleeve editor closed, not saved: {Describe(_key)}.");
        }
        Plugin.RefreshWindow();
    }

    private static bool Ctrl => Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
    private static bool Shift => Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
    private static bool Alt => Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
    private static float Mult => (Shift ? 10f : 1f) * (Alt ? 50f : 1f) * (Ctrl ? 0.1f : 1f);

    private static void ReadInput()
    {
        if (Typing) TypeKeys();
        else if (Input.GetKeyDown(KeyCode.Escape))
        {
            Close();
            return;
        }
        else Keys();

        var m = MouseGui();
        bool overPanel = _panel.Contains(m);
        if (!Dragging)
        {
            if (Input.GetMouseButtonDown(0))
            {
                if (overPanel) Press(m);
                else BeginDrag(0);
            }
            else if (Input.GetMouseButtonDown(1) && !overPanel) BeginDrag(1);
        }
        if (Dragging)
        {
            if (!Input.GetMouseButton(_dragButton)) _dragButton = -1;
            else DragStep();
        }
    }

    private static void Keys()
    {
        if (Ctrl && Input.GetKeyDown(KeyCode.S))
        {
            Save();
            return;
        }
        if (Input.GetKeyDown(KeyCode.UpArrow)) Select(_sel - 1, -1);
        if (Input.GetKeyDown(KeyCode.DownArrow)) Select(_sel + 1, -1);
        if (Input.GetKeyDown(KeyCode.LeftArrow)) _comp = Math.Max(-1, _comp - 1);
        if (Input.GetKeyDown(KeyCode.RightArrow)) _comp = Math.Min(Rows[_sel].Width - 1, _comp + 1);
        if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) BeginTyping(_sel, _comp);
        if (!Ctrl && Input.GetKeyDown(KeyCode.T)) ToggleTime();
        if (!Ctrl && (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Delete))) ResetRow();
        int nudge = 0;
        if (Input.GetKeyDown(KeyCode.KeypadPlus) || Input.GetKeyDown(KeyCode.Equals) || Input.GetKeyDown(KeyCode.PageUp)) nudge = 1;
        if (Input.GetKeyDown(KeyCode.KeypadMinus) || Input.GetKeyDown(KeyCode.Minus) || Input.GetKeyDown(KeyCode.PageDown)) nudge = -1;
        if (nudge != 0) Nudge(nudge);
    }

    private static void Select(int row, int comp)
    {
        if (Rows.Count == 0) return;
        CommitTyping();
        _sel = (row % Rows.Count + Rows.Count) % Rows.Count;
        _comp = Math.Min(comp, Rows[_sel].Width - 1);
    }

    private static void ToggleTime()
    {
        if (_timeStopped)
        {
            Time.timeScale = _timeWas;
            _timeStopped = false;
        }
        else
        {
            _timeWas = Time.timeScale > 0f ? Time.timeScale : 1f;
            Time.timeScale = 0f;
            _timeStopped = true;
        }
    }

    // ------------------------------------------------------------------ dragging

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private static void BeginDrag(int button)
    {
        if (Rows.Count == 0) return;
        CommitTyping();
        _dragButton = button;
        _lastMouse = Input.mousePosition;
        try { _warp = GetCursorPos(out _anchor); }
        catch { _warp = false; }
    }

    /// <summary>The mouse's move since last frame (pixels; y down), the cursor put back at the drag's start.</summary>
    private static Vector2 CursorDelta()
    {
        if (_warp)
        {
            try
            {
                if (GetCursorPos(out var p))
                {
                    var d = new Vector2(p.X - _anchor.X, p.Y - _anchor.Y);
                    if (d.x != 0f || d.y != 0f) SetCursorPos(_anchor.X, _anchor.Y);
                    return d;
                }
            }
            catch { _warp = false; }
        }
        Vector2 mp = Input.mousePosition;
        var dd = new Vector2(mp.x - _lastMouse.x, -(mp.y - _lastMouse.y));
        _lastMouse = mp;
        return dd;
    }

    private static void DragStep()
    {
        var d = CursorDelta();
        if (d.x == 0f && d.y == 0f) return;
        float k = 1080f / Mathf.Max(480f, Screen.height); // the same feel on any screen
        Change(Rows[_sel], _dragButton, d.x * k, d.y * k, Mult);
    }

    private static Transform Cam()
    {
        try
        {
            var t = GameObjects.Instance?.mainCameraTransform;
            return Util.Alive(t) ? t : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// +1 or -1: which way a turn about her forearm moves the side of it facing the camera on the screen, so dragging
    /// right turns the sleeve's near side to the right.
    /// </summary>
    private static float TurnSign(int side)
    {
        var cam = Cam();
        var along = SleeveTwist.Along(side);
        if (cam is null || along == V3.Zero) return 1f;
        var toCam = SleeveTwist.ToV(cam.position) - SleeveTwist.Middle(side);
        var n = toCam - along * V3.Dot(toCam, along);
        if (n.LengthSquared() < 1e-8f) return 1f;
        return V3.Dot(V3.Cross(along, n), SleeveTwist.ToV(cam.right)) < 0f ? -1f : 1f;
    }

    private static void Change(Row row, int button, float dx, float dy, float mult)
    {
        var set = Own(_key)[row.Side];
        switch (row.Kind)
        {
            case KPlace:
                if (_comp >= 0) set.Place[_comp] += -dy * MoveStep * mult;
                else
                {
                    var cam = Cam();
                    if (cam is null) return;
                    var world = button == 0
                        ? SleeveTwist.ToV(cam.right) * dx + SleeveTwist.ToV(cam.up) * -dy
                        : SleeveTwist.ToV(cam.forward) * -dy;
                    var f = SleeveTwist.ToFrame(row.Side, world * (MoveStep * mult));
                    set.Place[0] += f.X;
                    set.Place[1] += f.Y;
                    set.Place[2] += f.Z;
                }
                break;
            case KTurn:
                if (_comp >= 0) set.Turn[_comp] = Wrap(set.Turn[_comp] - dy * TurnStep * mult);
                else if (button == 0)
                {
                    set.Turn[0] = Wrap(set.Turn[0] + TurnSign(row.Side) * dx * TurnStep * mult);
                    set.Turn[1] = Wrap(set.Turn[1] - dy * TurnStep * mult);
                }
                else set.Turn[2] = Wrap(set.Turn[2] + dx * TurnStep * mult);
                break;
            case KSize:
                if (_comp >= 0) set.Size[_comp] = Mathf.Clamp(set.Size[_comp] - dy * SizeStep * mult, 0.1f, 5f);
                else
                {
                    set.Size[0] = Mathf.Clamp(set.Size[0] + dx * SizeStep * mult, 0.1f, 5f);
                    set.Size[1] = Mathf.Clamp(set.Size[1] - dy * SizeStep * mult, 0.1f, 5f);
                    set.Size[2] = Mathf.Clamp(set.Size[2] - dy * SizeStep * mult, 0.1f, 5f);
                }
                break;
            default:
                float by = _comp >= 0 ? -dy : TurnSign(row.Side) * dx;
                set.ArmTurn = Mathf.Clamp(set.ArmTurn + by * TurnStep * mult, -180f, 180f);
                break;
        }
        _dirty = true;
    }

    private static void Nudge(int sign)
    {
        if (Rows.Count == 0) return;
        var row = Rows[_sel];
        if (row.Width == 1) _comp = 0;
        if (_comp < 0)
        {
            Flash("Pick X, Y or Z first (click it, or Left/Right).");
            return;
        }
        Change(row, 0, 0f, -10f * sign, Mult); // 10 pixels' worth per press
    }

    private static float Wrap(float a)
    {
        a %= 360f;
        if (a > 180f) a -= 360f;
        else if (a <= -180f) a += 360f;
        return a;
    }

    // ------------------------------------------------------------------ values of a line

    private static float Value(Row r, int c)
    {
        var s = Get(_key, r.Side);
        return r.Kind switch { KPlace => s.Place[c], KTurn => s.Turn[c], KSize => s.Size[c], _ => s.ArmTurn };
    }

    private static void SetValue(Row r, int c, float v)
    {
        var s = Own(_key)[r.Side];
        switch (r.Kind)
        {
            case KPlace: s.Place[c] = Mathf.Clamp(v, -1f, 1f); break;
            case KTurn: s.Turn[c] = Wrap(v); break;
            case KSize: s.Size[c] = Mathf.Clamp(v, 0.1f, 5f); break;
            default: s.ArmTurn = Mathf.Clamp(v, -180f, 180f); break;
        }
        _dirty = true;
    }

    private static string Format(Row r) => r.Kind switch { KPlace => "0.0000", KSize => "0.000", _ => "0.0" };

    private static void ResetRow()
    {
        if (Rows.Count == 0) return;
        var r = Rows[_sel];
        var d = Default(_key, r.Side);
        for (int c = 0; c < r.Width; c++)
            SetValue(r, c, r.Kind switch { KPlace => d.Place[c], KTurn => d.Turn[c], KSize => d.Size[c], _ => d.ArmTurn });
        Flash($"{r.Label}: back to the mod's own.");
    }

    private static void ResetAll()
    {
        var own = Own(_key);
        for (int side = 0; side < 2; side++) own[side].CopyFrom(Default(_key, side));
        _dirty = true;
        Flash($"'{_key}': both sleeves back to the mod's own (Save to keep it that way).");
    }

    // ------------------------------------------------------------------ typing

    private static void BeginTyping(int row, int comp)
    {
        if (row < 0 || row >= Rows.Count) return;
        var r = Rows[row];
        _editRow = row;
        _editComp = r.Width == 1 ? 0 : comp;
        if (_editComp >= 0) _editText = Num(Value(r, _editComp), "0.#####");
        else _editText = $"{Num(Value(r, 0), "0.#####")}, {Num(Value(r, 1), "0.#####")}, {Num(Value(r, 2), "0.#####")}";
    }

    private static void TypeKeys()
    {
        foreach (char c in Input.inputString ?? "")
        {
            if (c == '\b')
            {
                if (_editText.Length > 0) _editText = _editText.Substring(0, _editText.Length - 1);
            }
            else if (c == '\n' || c == '\r')
            {
                CommitTyping();
                return;
            }
            else if (!char.IsControl(c) && _editText.Length < 60) _editText += c;
        }
        if (Input.GetKeyDown(KeyCode.Escape)) _editRow = -1; // the typed value dropped
    }

    private static void CommitTyping()
    {
        int row = _editRow, comp = _editComp;
        _editRow = -1;
        if (row < 0 || row >= Rows.Count) return;
        var r = Rows[row];
        if (comp >= 0)
        {
            if (TryNum(_editText, out float f)) SetValue(r, comp, f);
            else Flash($"\"{_editText}\" isn't a number.");
            return;
        }
        var parts = _editText.Split(new[] { ';', ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
        var v = new float[3];
        if (parts.Length != 3 || !TryNum(parts[0], out v[0]) || !TryNum(parts[1], out v[1]) || !TryNum(parts[2], out v[2]))
        {
            Flash($"\"{_editText}\" isn't three numbers (x, y, z).");
            return;
        }
        for (int c = 0; c < 3; c++) SetValue(r, c, v[c]);
    }

    private static bool TryNum(string text, out float f) =>
        float.TryParse((text ?? "").Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out f);

    private static string Num(float v, string format) => v.ToString(format, CultureInfo.InvariantCulture);

    private static string Nums(float[] v, string format) => $"{Num(v[0], format)}, {Num(v[1], format)}, {Num(v[2], format)}";

    // ------------------------------------------------------------------ the panel (OnGUI, Repaint only)

    private const float W = 500f, X0 = 16f, Y0 = 56f, Pad = 10f, TitleH = 28f, LineH = 25f, LabelW = 150f, FieldW = 100f;
    private const float InfoH = 84f, HelpH = 80f;

    private static Rect _panel;
    private static Vector2 _mouse;

    private struct Click { public Rect R; public Action Do; }
    private struct Field { public Rect R; public int Row, Comp; }

    private static readonly List<Click> Clicks = new();
    private static readonly List<Field> Fields = new();

    private static float Scale() =>
        Mathf.Clamp(Screen.height / 1080f, 0.75f, 3f) * Mathf.Clamp(Plugin.UiScale.Value, 0.5f, 2.5f);

    private static Vector2 MouseGui()
    {
        float s = Scale();
        var m = Input.mousePosition;
        return new Vector2(m.x / s, (Screen.height - m.y) / s);
    }

    private static void Press(Vector2 m)
    {
        foreach (var f in Fields)
        {
            if (!f.R.Contains(m)) continue;
            if (f.Row == _sel && f.Comp == _comp && !Typing) BeginTyping(f.Row, f.Comp);
            else Select(f.Row, f.Comp);
            return;
        }
        CommitTyping();
        for (int i = Clicks.Count - 1; i >= 0; i--)
        {
            if (!Clicks[i].R.Contains(m)) continue;
            try { Clicks[i].Do(); }
            catch (Exception e) { Util.Warn("sleeve-editor-click", e); }
            return;
        }
    }

    public static void Paint()
    {
        if (!NeedsPaint) return;
        var ev = Event.current;
        if (ev == null || ev.type != EventType.Repaint) return;
        try
        {
            Ui.Ensure();
            float s = Scale();
            var prev = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(s, s, 1f));
            _mouse = MouseGui();
            Clicks.Clear();
            Fields.Clear();
            if (Open) Draw();
            else
            {
                _panel = Rect.zero;
                float w = 620f;
                GUI.Label(new Rect((Screen.width / s - w) / 2f, 40f, w, 34f), _toast, Ui.Toast);
            }
            GUI.matrix = prev;
        }
        catch (Exception e) { Util.Warn("sleeve-editor-paint", e); }
    }

    private static void Draw()
    {
        float h = TitleH + 46f + 32f + Rows.Count * LineH + 4f + InfoH + 4f + 32f + 22f + HelpH + Pad * 2f;
        _panel = new Rect(X0, Y0, W, h);
        GUI.Label(_panel, "", Ui.WindowBg);
        GUI.Label(new Rect(X0, Y0, W, TitleH), "SLEEVE EDITOR", Ui.Title);
        GUI.Label(new Rect(X0, Y0, W - 8f, TitleH), $"{Plugin.SleeveEditorKey.Value} / Esc = close", Ui.TitleHint);

        float y = Y0 + TitleH + 6f;
        GUI.Label(new Rect(X0 + Pad, y, W - 2f * Pad, 22f), _key ?? "", Ui.Name);
        y += 22f;
        bool showing = FirstPerson.SleeveKey == _key;
        string state = showing ? "first person" : "her sleeves aren't showing now (first person, arms in view)";
        GUI.Label(new Rect(X0 + Pad, y, W - 2f * Pad, 18f), _dirty ? $"{state}   ·   unsaved changes" : state, _dirty || !showing ? Ui.Warn : Ui.Dim);
        y += 24f;

        Button(new Rect(X0 + Pad, y, 200f, 24f), _timeStopped ? "Time: stopped (T)" : "Time: running (T)", ToggleTime, _timeStopped);
        y += 32f;

        for (int i = 0; i < Rows.Count; i++)
        {
            DrawRow(Rows[i], i, new Rect(X0 + Pad, y, W - 2f * Pad, LineH - 2f));
            y += LineH;
        }
        y += 4f;

        DrawInfo(new Rect(X0 + Pad, y, W - 2f * Pad, InfoH));
        y += InfoH + 4f;

        float b3 = (W - 2f * Pad - 8f) / 3f;
        Button(new Rect(X0 + Pad, y, b3, 26f), "Reset line (R)", ResetRow);
        Button(new Rect(X0 + Pad + (b3 + 4f), y, b3, 26f), "Reset outfit", ResetAll);
        Button(new Rect(X0 + Pad + 2f * (b3 + 4f), y, b3, 26f), "Save (Ctrl+S)", Save, _dirty);
        y += 32f;

        if (Time.unscaledTime < _flashUntil) GUI.Label(new Rect(X0 + Pad, y, W - 2f * Pad, 20f), _flash, Ui.Flash);
        y += 22f;

        GUI.Label(new Rect(X0 + Pad, y, W - 2f * Pad, HelpH),
            "Drag in the view: left button = move on the screen / turn round her forearm (left-right) and tilt (up-down) / " +
            "length (left-right) and width (up-down); right button = toward-away / the other tilt. Shift x10, Alt x50, " +
            "Ctrl x0.1. Click X/Y/Z to change one number (drag up/down or +/-); click it again or Enter to type. " +
            "Up/Down = line, R = reset line.", Ui.Help);
    }

    private static void DrawRow(Row r, int idx, Rect rect)
    {
        bool sel = idx == _sel;
        var d = Default(_key, r.Side);
        bool changed = false;
        for (int c = 0; c < r.Width; c++)
            changed |= Value(r, c) != (r.Kind switch { KPlace => d.Place[c], KTurn => d.Turn[c], KSize => d.Size[c], _ => d.ArmTurn });
        if (sel) GUI.Label(rect, "", Ui.RowSel);
        else if (rect.Contains(_mouse)) GUI.Label(rect, "", Ui.RowHover);
        var labelR = new Rect(rect.x, rect.y, LabelW, rect.height);
        GUI.Label(labelR, r.Label, changed ? Ui.RowNameChanged : sel ? Ui.RowNameSel : Ui.RowName);
        int i0 = idx;
        Clicks.Add(new Click { R = labelR, Do = () => Select(i0, -1) });

        float x = rect.x + LabelW + 4f;
        string fmt = Format(r);
        if (r.Width == 1)
        {
            DrawField(new Rect(x, rect.y + 1f, FieldW * 1.5f, rect.height - 2f), idx, 0, Num(Value(r, 0), fmt), Ui.Box1);
            return;
        }
        var looks = new[] { Ui.BoxX, Ui.BoxY, Ui.BoxZ };
        for (int c = 0; c < 3; c++)
            DrawField(new Rect(x + c * (FieldW + 4f), rect.y + 1f, FieldW, rect.height - 2f), idx, c, Num(Value(r, c), fmt), looks[c]);
    }

    private static void DrawField(Rect r, int row, int comp, string text, GUIStyle look)
    {
        bool typing = Typing && _editRow == row && (_editComp == comp || _editComp < 0);
        bool picked = row == _sel && _comp == comp;
        if (typing)
        {
            bool caret = (int)(Time.unscaledTime * 2f) % 2 == 0;
            string shown = _editComp < 0 && comp > 0 ? "" : _editText + (caret ? "|" : "");
            GUI.Label(r, shown, Ui.BoxFocus);
        }
        else GUI.Label(r, text, picked ? Ui.BoxPicked : look);
        Fields.Add(new Field { R = r, Row = row, Comp = comp });
    }

    private static void DrawInfo(Rect r)
    {
        GUI.Label(r, "", Ui.Panel);
        if (Rows.Count == 0) return;
        var row = Rows[_sel];
        var set = Get(_key, row.Side);
        var room = FirstPerson.SleeveRooms[row.Side];
        string title, now, help;
        switch (row.Kind)
        {
            case KPlace:
                title = $"{row.Label} (metres)";
                now = "X along her forearm (elbow to wrist), Y and Z across it";
                help = "Moves the part of the sleeve on her forearm. Left drag moves it on the screen, right drag toward or away from you.";
                break;
            case KTurn:
                title = $"{row.Label} (degrees)";
                now = "X round her forearm, Y and Z tilt it at the elbow";
                if (room.Known)
                    now = $"X round her forearm, Y/Z tilt at the elbow  ·  her arm stays inside for X {Num(set.ArmTurn - room.Hi, "0")} to {Num(set.ArmTurn - room.Lo, "0")}";
                help = "Turns the sleeve on her forearm: X brings what's on its top (Balanced's stripe) round to you. Left drag " +
                       "left-right turns it round (up-down and right drag tilt it). If her arm shows through, try her arm turn.";
                break;
            case KSize:
                title = $"{row.Label} (1 = as made)";
                now = "X its length from the elbow, Y and Z its width";
                help = "Stretches the part of the sleeve on her forearm: longer or shorter (the cuff moves along her arm), wider or narrower.";
                break;
            default:
                title = $"{row.Label} (degrees)";
                now = room.Known && room.Wrist ? "the cuff covers her wrist" : "the cuff doesn't cover her wrist: a turn shows there";
                help = "Turns her arm round inside the sleeve (her hand stays as the game holds it), so a turned sleeve still has her " +
                       "arm inside it: the same number as the sleeve's X turn keeps it as it was. Her wrist twists.";
                break;
        }
        GUI.Label(new Rect(r.x + 6f, r.y + 2f, r.width - 12f, 18f), title, Ui.InfoTitle);
        GUI.Label(new Rect(r.x + 6f, r.y + 20f, r.width - 12f, 16f), now, Ui.Info);
        GUI.Label(new Rect(r.x + 6f, r.y + 38f, r.width - 12f, r.height - 40f), help, Ui.Help);
    }

    private static void Button(Rect r, string text, Action onClick, bool on = false)
    {
        GUI.Label(r, text, r.Contains(_mouse) ? Ui.ButtonHover : on ? Ui.ButtonOn : Ui.Button);
        Clicks.Add(new Click { R = r, Do = onClick });
    }

    /// <summary>
    /// Dark green, like the Weapon HUD Editor: every part is a label with a coloured background (the game build's IMGUI
    /// can't be relied on for more).
    /// </summary>
    private static class Ui
    {
        public static GUIStyle WindowBg, Title, TitleHint, Name, Dim, Warn, Panel, RowSel, RowHover, RowName, RowNameSel, RowNameChanged,
            BoxX, BoxY, BoxZ, Box1, BoxPicked, BoxFocus, Button, ButtonOn, ButtonHover, Info, InfoTitle, Help, Flash, Toast;

        private static Texture2D _keepAlive;

        public static void Ensure()
        {
            if (WindowBg != null && Util.Alive(_keepAlive)) return;
            try
            {
                var green = new Color(0.45f, 1f, 0.55f);
                var text = new Color(0.86f, 0.92f, 0.87f);
                var dim = new Color(0.58f, 0.68f, 0.6f);
                var amber = new Color(1f, 0.83f, 0.4f);

                var bg = Tex(new Color(0.02f, 0.045f, 0.035f, 0.9f));
                _keepAlive = bg;
                WindowBg = Plain(bg);
                Title = Text(green, 14, TextAnchor.MiddleLeft, FontStyle.Bold, Tex(new Color(0.04f, 0.09f, 0.06f, 1f)));
                Title.padding = Pad(10, 6, 0, 0);
                TitleHint = Text(dim, 11, TextAnchor.MiddleRight, FontStyle.Normal, null);
                Name = Text(Color.white, 14, TextAnchor.MiddleLeft, FontStyle.Bold, null);
                Dim = Text(dim, 11, TextAnchor.MiddleLeft, FontStyle.Normal, null);
                Warn = Text(amber, 11, TextAnchor.MiddleLeft, FontStyle.Bold, null);
                Panel = Plain(Tex(new Color(0.045f, 0.085f, 0.06f, 1f)));
                RowSel = Plain(Tex(new Color(0.1f, 0.3f, 0.15f, 0.9f)));
                RowHover = Plain(Tex(new Color(0.45f, 1f, 0.55f, 0.07f)));
                RowName = Text(text, 12, TextAnchor.MiddleLeft, FontStyle.Normal, null);
                RowNameSel = Text(Color.white, 12, TextAnchor.MiddleLeft, FontStyle.Bold, null);
                RowNameChanged = Text(amber, 12, TextAnchor.MiddleLeft, FontStyle.Bold, null);

                BoxX = Text(new Color(1f, 0.72f, 0.7f), 12, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.2f, 0.05f, 0.05f, 1f)));
                BoxY = Text(new Color(0.72f, 1f, 0.72f), 12, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.05f, 0.17f, 0.06f, 1f)));
                BoxZ = Text(new Color(0.72f, 0.82f, 1f), 12, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.05f, 0.08f, 0.22f, 1f)));
                Box1 = Text(text, 12, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.03f, 0.07f, 0.05f, 1f)));
                BoxPicked = Text(Color.white, 12, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.16f, 0.45f, 0.24f, 1f)));
                BoxFocus = Text(Color.white, 12, TextAnchor.MiddleLeft, FontStyle.Normal, Tex(new Color(0.09f, 0.26f, 0.14f, 1f)));
                BoxFocus.padding = Pad(6, 4, 0, 0);

                Button = Text(text, 11, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.08f, 0.2f, 0.12f, 1f)));
                ButtonOn = Text(Color.white, 11, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.12f, 0.42f, 0.2f, 1f)));
                ButtonHover = Text(Color.white, 11, TextAnchor.MiddleCenter, FontStyle.Normal, Tex(new Color(0.16f, 0.4f, 0.22f, 1f)));

                InfoTitle = Text(green, 12, TextAnchor.MiddleLeft, FontStyle.Bold, null);
                Info = Text(text, 11, TextAnchor.MiddleLeft, FontStyle.Normal, null);
                Help = Text(dim, 11, TextAnchor.UpperLeft, FontStyle.Normal, null);
                Help.wordWrap = true;
                Flash = Text(amber, 12, TextAnchor.MiddleLeft, FontStyle.Bold, null);
                Toast = Text(amber, 13, TextAnchor.MiddleCenter, FontStyle.Bold, Tex(new Color(0.02f, 0.045f, 0.035f, 0.9f)));
            }
            catch (Exception e)
            {
                Util.Warn("sleeve-editor-styles", e);
                WindowBg = Title = Panel = RowSel = RowHover = BoxX = BoxY = BoxZ = Box1 = BoxPicked = BoxFocus = Button = ButtonOn =
                    ButtonHover = Toast = GUI.skin.box;
                TitleHint = Name = Dim = Warn = RowName = RowNameSel = RowNameChanged = Info = InfoTitle = Help = Flash = GUI.skin.label;
            }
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

        /// <summary>A flat coloured block (stands in for GUI.DrawTexture, which is broken in this build).</summary>
        private static GUIStyle Plain(Texture2D tex)
        {
            var s = new GUIStyle(GUI.skin.label);
            s.normal.background = tex;
            s.padding = Pad(0, 0, 0, 0);
            s.margin = Pad(0, 0, 0, 0);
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
}
