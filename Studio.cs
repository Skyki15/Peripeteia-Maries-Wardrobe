using System;
using System.Collections.Generic;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;

namespace MariesWardrobe;

/// <summary>
/// The menu's pictures of Marie.
///
/// The model: a copy of her mesh root (her body, every outfit's meshes and her skeleton), made under a switched-off
/// object and stripped of all the game's scripts, colliders, joints and anything else that isn't a mesh before it
/// ever wakes up, so nothing of it can reach the game's logic or a save. Anything she carries (guns, holsters) is
/// left out. It stands far above the level on the UI layer, animated by her own animation controller (standing), with
/// her own third person materials and look.
///
/// The pictures: a copy of the game's inventory-icon camera renders only that layer into a render texture, which is
/// read back into textures the menu paints (GUI.DrawTexture is broken in this game build). This camera gets no
/// exposure from the game's HDRP setup (it shows light as is), so the level's sun burns her white wherever she is.
/// She is lit by three studio lights of the menu's own (key, fill, rim), with the sun kept off her:
///  1. the first time, a check with the studio lights off: is she dark? Then the sun doesn't reach her;
///  2. if not: her copy goes on a light layer of its own (HDRP light layers, if the game has them on);
///  3. if not: the level's directional lights are switched off while the menu is open;
///  4. if nothing helps: she's drawn unlit (each material's colour texture), as before.
/// The studio lights' strength (or the unlit brightness) is steered so the brightest tenth of her sits at a normal
/// brightness. When the menu opens: lighting, one picture per outfit (the page shown first), then the live picture
/// of the worn outfit, slowly turning (drag to turn).
/// </summary>
internal static class Studio
{
    public const int TexW = 300, TexH = 500;
    private const float Fov = 22f;
    private const float FrontYaw = 200f;       // she faces +Z and the camera looks along +Z: 180 = facing the camera
    private const float TargetTop = 0.86f;     // her brightest parts (98th percentile: white hair, pale skin) in the picture
    private const float HotShare = 0.02f;      // more of her burnt white than this: darker
    private const float DarkEnough = 0.12f;    // with the studio lights off, most of her (90th percentile) this dark: no other light reaches her
    private const uint OwnLightLayer = 1u << 7;
    private static readonly Vector3 Home = new(400f, 4000f, 400f);
    private static readonly Color Background = new(0.016f, 0.016f, 0.018f, 1f);
    private static readonly Color CheckBackground = new(0.25f, 0.25f, 0.25f, 1f);

    private static GameObject _rig, _turn, _holder;
    private static Camera _cam;
    private static HDAdditionalCameraData _camHd;
    private static RenderTexture _rt;
    private static int _layer = -1;
    private static bool _rigFailed;

    // Studio lights: key (front left, above), fill (front right), rim (behind). Strength = _lumens x share.
    private static readonly List<(Light light, HDAdditionalLightData hd, float share)> Lamps = new();
    private static float _lumens = 250f;

    private static IntPtr _builtFor;          // the mesh root the copy was made from
    private static Transform _copyRoot;       // the copy's mesh root
    private static Animator _anim;
    // Model skins on the copy (made when their look is first shown), and the copy's parts the shown one hides.
    private static readonly Dictionary<Skin, List<Renderer>> ModelParts = new();
    private static readonly Dictionary<Skin, List<Renderer>> ModelHides = new();
    private static readonly List<Renderer> HiddenNow = new();
    private static bool _ownLayerOn;
    private static readonly List<List<GameObject>> Parts = new();           // per outfit: the copy's models
    private static readonly List<(Renderer r, Il2CppReferenceArray<Material> lit, uint mask)> Meshes = new();
    private static int _shown = -1;

    private enum Lighting { Unknown, Lit, LitOwnLayer, LitSunOff, Unlit }
    private static Lighting _lighting = Lighting.Unknown;
    private static readonly List<Light> SunsOff = new();
    private static readonly List<string> CheckNotes = new();
    private static int _checkStep;
    private static bool _loggedLighting, _loggedClips;

    public static Texture2D Big;
    public static readonly List<Texture2D> Thumbs = new();
    private static readonly List<bool> ThumbDone = new();
    public static bool BigReady;
    public static Color BackgroundSample = new(0.1f, 0.1f, 0.105f, 1f);
    private static bool _sampled;
    public static string Problem { get; private set; }

    private enum Phase { Off, Check, Light, Run }
    private static Phase _phase = Phase.Off;
    private static int _frames, _wait, _stable;
    private static int _read = -2;            // what Paint reads this frame: -1 the big picture, >= 0 an outfit's, -2 nothing
    private static int _thumbPending = -1;    // the outfit shown for its picture this frame
    private static bool _measured;
    private static int _measureN;
    private static float _measureTop;
    private static float _yaw = FrontYaw;
    public static bool Dragging;

    public static bool ThumbReady(int i) => i >= 0 && i < ThumbDone.Count && ThumbDone[i] && Util.Alive(Thumbs[i]);

    // ------------------------------------------------------------------ open / close / every frame

    public static void Open(playerSkins ps, List<Look> looks, int worn)
    {
        _phase = Phase.Off;
        BigReady = false;
        Dragging = false;
        _thumbPending = -1;
        _ps = ps;
        _looks = looks ?? new List<Look>();
        if (_rigFailed) return;
        try
        {
            if (!Util.Alive(_rig) && !BuildRig()) return;
            var root = Outfits.MeshRoot(ps);
            if (root is null)
            {
                Problem = "Preview unavailable (Marie's mesh wasn't found)";
                return;
            }
            if (_builtFor != root.Pointer || !Util.Alive(_holder))
            {
                if (!BuildCopy(ps, root)) return;
            }
            else ClearModels(); // skins may have changed since: their models are made again when shown
            int n = _looks.Count;
            while (Thumbs.Count < n)
            {
                Thumbs.Add(new Texture2D(TexW, TexH, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave });
                ThumbDone.Add(false);
            }
            for (int i = 0; i < ThumbDone.Count; i++) ThumbDone[i] = false;
            if (!Util.Alive(Big)) Big = new Texture2D(TexW, TexH, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };

            _yaw = FrontYaw;
            SetYaw(FrontYaw);
            _shown = -1;
            Show(Math.Max(0, worn));
            _holder.SetActive(true);
            _cam.enabled = true;
            _frames = _stable = 0;
            _read = -2;
            _measured = false;
            if (_lighting == Lighting.Unknown)
            {
                CheckNotes.Clear();
                _checkStep = 0;
                Lamp(false);
                SetBackground(CheckBackground);
                _wait = 3;
                _phase = Phase.Check;
            }
            else
            {
                if (_lighting == Lighting.LitSunOff) SunOff();
                StartLight();
            }
            Problem = null;
        }
        catch (Exception e)
        {
            Util.Warn("preview-open", e);
            Problem = "Preview unavailable (see the log)";
            Close();
        }
    }

    public static void Close()
    {
        _phase = Phase.Off;
        _read = -2;
        _thumbPending = -1;
        Dragging = false;
        try
        {
            Lamp(false);
            RestoreSuns();
            if (Util.Alive(_cam)) _cam.enabled = false;
            if (Util.Alive(_holder)) _holder.SetActive(false);
        }
        catch (Exception e) { Util.Warn("preview-close", e); }
    }

    /// <summary>
    /// Every frame while the menu is open (Update): what the camera shows this frame and what to read. Missing
    /// pictures of the outfits from <paramref name="first"/> (the page shown) are made first.
    /// </summary>
    public static void Tick(int worn, int first, int count)
    {
        if (_phase == Phase.Off || !Util.Alive(_holder) || !Util.Alive(_cam)) return;
        switch (_phase)
        {
            case Phase.Check:
                _frames++;
                if (_frames == 2) Frame(); // after her animation has posed her
                if (_measured)
                {
                    _measured = false;
                    Decide();
                    _read = -2;
                }
                else if (_wait > 0)
                {
                    _wait--;
                    _read = -2;
                }
                else _read = -1;
                break;

            case Phase.Light:
                _frames++;
                if (_frames == 2) Frame();
                _read = -1;
                if ((_frames >= 6 && _stable >= 2) || _frames >= 40)
                {
                    Frame();
                    LogLighting();
                    LogClips();
                    _phase = Phase.Run;
                    _read = -2;
                }
                break;

            case Phase.Run:
                if (_thumbPending >= 0)
                {
                    _read = _thumbPending; // its picture is on screen this frame
                    break;
                }
                int k = NextThumb(first, count);
                if (k >= 0)
                {
                    SetYaw(FrontYaw);
                    Show(k);               // drawn this frame, read next frame
                    _thumbPending = k;
                    _read = -2;
                    break;
                }
                if (worn >= 0 && _shown != worn) Show(worn);
                if (!Dragging) _yaw += 20f * Time.unscaledDeltaTime;
                SetYaw(_yaw);
                _read = -1;
                break;
        }
    }

    private static int NextThumb(int first, int count)
    {
        int n = Math.Min(_looks.Count, ThumbDone.Count);
        for (int i = Mathf.Max(0, first); i < Mathf.Min(n, first + count); i++)
            if (!ThumbDone[i]) return i;
        for (int i = 0; i < n; i++)
            if (!ThumbDone[i]) return i;
        return -1;
    }

    private static playerSkins _ps;
    private static List<Look> _looks = new();

    /// <summary>Drag to turn (mouse movement in menu units).</summary>
    public static void Turn(float dx) => _yaw -= dx * 0.6f;

    private static void SetYaw(float yaw) => _turn.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);

    /// <summary>OnGUI (Repaint), before the menu draws: this frame's picture into its texture.</summary>
    public static void Paint()
    {
        if (_phase == Phase.Off || _read == -2 || !Util.Alive(_rt)) return;
        int target = _read;
        _read = -2;
        try
        {
            var tex = target == -1 ? Big : Thumbs[target];
            var prev = RenderTexture.active;
            RenderTexture.active = _rt;
            tex.ReadPixels(new Rect(0f, 0f, TexW, TexH), 0, 0, false);
            tex.Apply(false);
            RenderTexture.active = prev;
            if (target >= 0)
            {
                ThumbDone[target] = true;
                _thumbPending = -1;
                return;
            }
            if (_phase == Phase.Check)
            {
                Measure(tex, out _measureN, out _measureTop, out _, out _);
                _measured = true;
                return;
            }
            BigReady = true;
            if (!_sampled)
            {
                _sampled = true;
                BackgroundSample = tex.GetPixel(2, 2);
            }
            if (_phase == Phase.Light)
            {
                float step = Meter(tex);
                if (Mathf.Abs(step) < 0.05f) _stable++;
                else _stable = 0;
            }
        }
        catch (Exception e)
        {
            Util.Warn("preview-paint", e);
        }
    }

    /// <summary>
    /// Puts look <paramref name="look"/> on the copy, the way the game puts its outfit on Marie: the outfit's models
    /// on and the others' off (setMeshes), then, outfit by outfit, every part under her mesh root and her head whose
    /// name contains one of the outfit's model names (setGlobalMeshes; parts that are no outfit's model, like
    /// "JacketRolledUpSleeve" with Balanced, stay off); and the look's skin's materials.
    /// </summary>
    private static void Show(int look)
    {
        if (look < 0 || look >= _looks.Count) return;
        int index = _looks[look].Outfit;
        for (int k = 0; k < Parts.Count; k++)
            foreach (var go in Parts[k])
                if (Util.Alive(go)) go.SetActive(k == index);
        // Parts that only come on by name (JacketRolledUpSleeve) stay off, as the mod keeps them in game.
        var models = new HashSet<IntPtr>();
        foreach (var list in Parts)
            foreach (var go in list)
                if (Util.Alive(go)) models.Add(go.Pointer);
        for (int k = 0; k < ModelNames.Count; k++)
            foreach (var name in ModelNames[k])
                foreach (var t in NameTargets)
                    if (Util.Alive(t) && t.name.Contains(name))
                        t.gameObject.SetActive(k == index && models.Contains(t.gameObject.Pointer));
        ShowModel(_looks[look].Skin);
        _shown = look;
        Dress();
    }

    /// <summary>A model skin's parts on the copy for its look (the others' off), and the copy's parts it hides.</summary>
    private static void ShowModel(Skin skin)
    {
        foreach (var r in HiddenNow)
            if (Util.Alive(r)) r.forceRenderingOff = false;
        HiddenNow.Clear();
        bool model = skin is not null && (skin.Model is not null || skin.Hide.Count > 0) && Util.Alive(_copyRoot);
        if (model && !ModelParts.ContainsKey(skin))
        {
            var hide = new List<Renderer>();
            List<Renderer> parts;
            try { parts = Models.PlaceOnCopy(_ps, skin, _copyRoot, _layer, Meshes.Select(m => m.r).ToList(), hide); }
            catch (Exception e)
            {
                Util.Warn("preview-model", e);
                parts = new List<Renderer>();
            }
            foreach (var r in parts)
            {
                if (!Util.Alive(r)) continue;
                uint mask = r.renderingLayerMask;
                Meshes.Add((r, r.sharedMaterials, mask));
                if (_ownLayerOn) r.renderingLayerMask = OwnLightLayer;
            }
            ModelParts[skin] = parts;
            ModelHides[skin] = hide;
        }
        foreach (var kv in ModelParts)
            foreach (var r in kv.Value)
                if (Util.Alive(r)) r.enabled = ReferenceEquals(kv.Key, skin);
        if (model && ModelHides.TryGetValue(skin, out var hidden))
            foreach (var r in hidden)
                if (Util.Alive(r))
                {
                    r.forceRenderingOff = true;
                    HiddenNow.Add(r);
                }
    }

    /// <summary>The model skins' parts off the copy (made again when shown: the skins may have changed).</summary>
    private static void ClearModels()
    {
        foreach (var r in HiddenNow)
            if (Util.Alive(r)) r.forceRenderingOff = false;
        HiddenNow.Clear();
        var gone = new HashSet<IntPtr>();
        foreach (var list in ModelParts.Values)
            foreach (var r in list)
                if (Util.Alive(r))
                {
                    gone.Add(r.Pointer);
                    var holder = r.transform.parent;
                    Object.Destroy(r.gameObject);
                    if (Util.Alive(holder) && holder.name == "CSC models") Object.Destroy(holder.gameObject);
                }
        Meshes.RemoveAll(m => !Util.Alive(m.r) || gone.Contains(m.r.Pointer));
        ModelParts.Clear();
        ModelHides.Clear();
    }

    /// <summary>The copy's materials for the shown look: the game's own or its skin's, drawn lit or unlit.</summary>
    private static void Dress()
    {
        if (_shown < 0 || _shown >= _looks.Count) return;
        var look = _looks[_shown];
        Scope scope = null;
        if (look.Skin is not null && Util.Alive(_ps))
            try { scope = Skins.ScopeOf(_ps, look.Outfit); }
            catch (Exception e) { Util.Warn("preview-skin", e); }
        bool unlit = _lighting == Lighting.Unlit;
        foreach (var (r, litMats, _) in Meshes)
        {
            if (!Util.Alive(r)) continue;
            var mats = scope is null ? litMats : Skins.MaterialsFor(litMats, look.Skin, scope);
            r.sharedMaterials = unlit ? Unlit.Copies(mats) : mats;
        }
    }

    private static readonly List<List<string>> ModelNames = new();   // per outfit: its models' names, as the game matches them
    private static readonly List<Transform> NameTargets = new();     // the copy's parts under the mesh root and the head

    /// <summary>Centres her on the turning point, backs the camera off to fit her, and places the studio lights.</summary>
    private static void Frame()
    {
        bool any = false;
        var b = new Bounds();
        foreach (var r in _holder.GetComponentsInChildren<Renderer>(false))
        {
            if (!Util.Alive(r) || !r.enabled) continue;
            var rb = r.bounds;
            if (!any)
            {
                b = rb;
                any = true;
            }
            else b.Encapsulate(rb);
        }
        if (!any) return;
        var t = _turn.transform;
        _holder.transform.localPosition += t.InverseTransformVector(t.position - b.center);
        float h = Mathf.Max(0.1f, b.size.y), w = Mathf.Max(0.1f, Mathf.Max(b.size.x, b.size.z));
        float tan = Mathf.Tan(Fov * 0.5f * Mathf.Deg2Rad);
        float aspect = (float)TexW / TexH;
        float dist = Mathf.Max(h * 0.5f * 1.06f / tan, w * 0.5f * 1.06f / (tan * aspect)) + w * 0.5f;
        _cam.transform.localPosition = new Vector3(0f, 0f, -dist);
        _cam.nearClipPlane = Mathf.Max(0.02f, dist - w * 2f);
        _cam.farClipPlane = dist + w * 2f + 1f;

        // The lights stay with the camera while she turns, like a photo studio's.
        var at = new[] { new Vector3(-0.85f, 0.75f, -1.25f), new Vector3(1.0f, 0.15f, -1.0f), new Vector3(0.35f, 0.95f, 1.1f) };
        for (int i = 0; i < Lamps.Count && i < at.Length; i++)
        {
            var (light, hd, _) = Lamps[i];
            if (!Util.Alive(light)) continue;
            light.transform.localPosition = at[i] * h;
            light.range = h * 5f;
            if (Util.Alive(hd)) hd.SetRange(h * 5f);
        }
    }

    // ------------------------------------------------------------------ lighting

    /// <summary>The check's result (her brightest tenth with the studio lights off): the next way to keep the sun off her.</summary>
    private static void Decide()
    {
        bool dark = _measureN < 12 || _measureTop <= DarkEnough;
        string what = _checkStep == 0 ? "as she is" : _checkStep == 1 ? "on a light layer of her own" : "with the level's sun off";
        CheckNotes.Add($"{what} {(_measureN < 12 ? "not seen" : _measureTop.ToString("0.00"))}");
        if (dark)
        {
            _lighting = _checkStep == 0 ? Lighting.Lit : _checkStep == 1 ? Lighting.LitOwnLayer : Lighting.LitSunOff;
            StartLight();
            return;
        }
        if (_checkStep == 0)
        {
            OwnLayer(true);
            _checkStep = 1;
            _wait = 3;
            return;
        }
        if (_checkStep == 1)
        {
            SunOff();
            _checkStep = 2;
            _wait = 3;
            if (SunsOff.Count > 0) return;
            CheckNotes.Add("no directional light to switch off");
        }
        RestoreSuns();
        _lighting = Lighting.Unlit;
        StartLight();
    }

    private static void StartLight()
    {
        bool lit = _lighting != Lighting.Unlit;
        Dress();
        Lamp(lit);
        if (lit) SetLumens(_lumens);
        SetBackground(Background);
        _sampled = false;
        _frames = _stable = 0;
        _read = -2;
        _phase = Phase.Light;
    }

    private static void LogLighting()
    {
        if (_loggedLighting) return;
        _loggedLighting = true;
        string how = _lighting switch
        {
            Lighting.Lit => "nothing else reaches her: lit by the studio lights",
            Lighting.LitOwnLayer => "lit by the studio lights on a light layer of her own",
            Lighting.LitSunOff => "lit by the studio lights, the level's sun off while the menu is open",
            _ => "drawn unlit (the level's light couldn't be kept off her)"
        };
        Plugin.L.LogInfo($"Preview lighting: with the studio lights off she showed {string.Join(", then ", CheckNotes)} " +
                         $"(0 = dark, 1 = burnt white); {how}" +
                         (_lighting == Lighting.Unlit ? "." : $", key light {_lumens:0.###} lm."));
    }

    private static void OwnLayer(bool on)
    {
        _ownLayerOn = on;
        foreach (var (r, _, mask) in Meshes)
            if (Util.Alive(r)) r.renderingLayerMask = on ? OwnLightLayer : mask;
    }

    /// <summary>Switches off the level's directional lights (they light everything, however far away).</summary>
    private static void SunOff()
    {
        foreach (var l in Object.FindObjectsOfType<Light>())
        {
            if (!Util.Alive(l) || !l.enabled || l.type != LightType.Directional) continue;
            if (Lamps.Any(x => Util.Alive(x.light) && x.light.Pointer == l.Pointer)) continue;
            l.enabled = false;
            SunsOff.Add(l);
        }
    }

    private static void RestoreSuns()
    {
        foreach (var l in SunsOff)
            if (Util.Alive(l)) l.enabled = true;
        SunsOff.Clear();
    }

    private static void Lamp(bool on)
    {
        foreach (var (light, _, _) in Lamps)
            if (Util.Alive(light) && light.enabled != on) light.enabled = on;
    }

    private static void SetLumens(float lm)
    {
        _lumens = Mathf.Clamp(lm, 1e-3f, 1e7f);
        foreach (var (light, hd, share) in Lamps)
        {
            if (Util.Alive(hd)) hd.SetIntensity(_lumens * share, LightUnit.Lumen);
            else if (Util.Alive(light)) light.intensity = _lumens * share / 12.6f;
        }
    }

    private static void SetBackground(Color c)
    {
        if (Util.Alive(_cam)) _cam.backgroundColor = c;
        if (Util.Alive(_camHd)) _camHd.backgroundColorHDR = c;
    }

    /// <summary>Brightness: positive = darker.</summary>
    private static void Step(float step)
    {
        if (_lighting == Lighting.Unlit) Unlit.Step(step);
        else SetLumens(_lumens * Mathf.Pow(2f, -step));
    }

    /// <summary>
    /// Her pixels in the picture (those that differ from the background): how many, the 90th and 98th percentile of
    /// their brightness, and how many are burnt white.
    /// </summary>
    private static void Measure(Texture2D tex, out int n, out float p90, out float p98, out int hot)
    {
        n = hot = 0;
        p90 = p98 = 0f;
        var px = tex.GetPixels32();
        if (px is null || px.Length < TexW * TexH) return;
        float bg = Lum(px[2 * TexW + 2]);
        var lums = new List<float>(4096);
        for (int y = 3; y < TexH - 3; y += 4)
            for (int x = 3; x < TexW - 3; x += 4)
            {
                float l = Lum(px[y * TexW + x]);
                if (Mathf.Abs(l - bg) < 0.03f) continue;
                lums.Add(l);
                if (l > 0.97f) hot++;
            }
        n = lums.Count;
        if (n == 0) return;
        lums.Sort();
        p90 = lums[Mathf.Min(n - 1, (int)(n * 0.90f))];
        p98 = lums[Mathf.Min(n - 1, (int)(n * 0.98f))];
    }

    /// <summary>
    /// Steers the brightness so her brightest parts (white hair, pale skin, a white dress) sit just below white, and
    /// darkens as soon as more than a sliver of her is burnt: dark clothes may come out dark, as they are.
    /// </summary>
    private static float Meter(Texture2D tex)
    {
        Measure(tex, out int n, out _, out float top, out int hot);
        if (n < 12) return 0f;
        float step = Mathf.Log(Mathf.Max(0.005f, top) / TargetTop, 2f) * 0.7f;
        if (hot > n * HotShare) step = Mathf.Max(step, 0.5f);
        step = Mathf.Clamp(step, -2f, 2f);
        if (Mathf.Abs(step) < 0.04f) return 0f;
        Step(step);
        return step;
    }

    private static float Lum(Color32 c) => (0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b) / 255f;

    // ------------------------------------------------------------------ the rig (camera, picture, volume, lights)

    private static bool BuildRig()
    {
        _layer = LayerMask.NameToLayer("UI");
        if (_layer < 0) _layer = 5;

        _rig = new GameObject("MariesWardrobe preview") { hideFlags = HideFlags.HideAndDontSave };
        Object.DontDestroyOnLoad(_rig);
        _rig.transform.position = Home;
        _turn = new GameObject("turn") { hideFlags = HideFlags.HideAndDontSave };
        _turn.transform.SetParent(_rig.transform, false);

        // A copy of the game's inventory-icon camera, with its custom render settings off (with them it draws flat
        // silhouettes: the game works out inventory shapes with it). Without one, a camera of our own.
        var gen = Object.FindObjectOfType<IconGenerator>();
        Camera source = Util.Alive(gen) ? (Util.Alive(gen.cam) ? gen.cam : gen.GetComponentInChildren<Camera>(true)) : null;
        GameObject camGo = null;
        string camNote;
        if (Util.Alive(source))
        {
            camGo = Object.Instantiate(source.gameObject.Cast<Object>())?.TryCast<GameObject>();
            if (Util.Alive(camGo))
            {
                foreach (var g in camGo.GetComponentsInChildren<IconGenerator>(true)) Object.DestroyImmediate(g);
                foreach (var a in camGo.GetComponentsInChildren<AudioListener>(true)) Object.DestroyImmediate(a);
                foreach (var l in camGo.GetComponentsInChildren<Light>(true)) Object.DestroyImmediate(l);
                for (int i = camGo.transform.childCount - 1; i >= 0; i--) Object.DestroyImmediate(camGo.transform.GetChild(i).gameObject);
            }
        }
        if (Util.Alive(camGo))
        {
            _cam = camGo.GetComponent<Camera>();
            camNote = $"copy of '{source.name}'";
        }
        else
        {
            camGo = new GameObject();
            _cam = camGo.AddComponent<Camera>();
            camGo.AddComponent<HDAdditionalCameraData>();
            camNote = "of its own";
        }
        if (!Util.Alive(_cam)) return RigFail("no camera");
        camGo.name = "preview camera";
        camGo.hideFlags = HideFlags.HideAndDontSave;
        camGo.transform.SetParent(_rig.transform, false);
        camGo.transform.localPosition = new Vector3(0f, 0f, -4f);
        camGo.transform.localRotation = Quaternion.identity;
        camGo.SetActive(true);
        _camHd = camGo.GetComponent<HDAdditionalCameraData>();
        if (Util.Alive(_camHd))
        {
            _camHd.customRenderingSettings = false;
            _camHd.clearColorMode = HDAdditionalCameraData.ClearColorMode.Color;
        }
        _rt = new RenderTexture(TexW, TexH, 24, RenderTextureFormat.ARGB32) { hideFlags = HideFlags.HideAndDontSave };
        _rt.Create();
        _cam.clearFlags = CameraClearFlags.SolidColor;
        SetBackground(Background);
        _cam.orthographic = false;
        _cam.fieldOfView = Fov;
        _cam.nearClipPlane = 0.05f;
        _cam.farClipPlane = 30f;
        _cam.cullingMask = 1 << _layer;
        _cam.targetTexture = _rt;
        _cam.enabled = false;
        string volumeNote = MakeVolume();

        foreach (var (name, share) in new[] { ("key light", 1f), ("fill light", 0.45f), ("rim light", 0.6f) })
        {
            var go = new GameObject(name) { hideFlags = HideFlags.HideAndDontSave, layer = _layer };
            go.transform.SetParent(_rig.transform, false);
            var l = go.AddComponent<Light>();
            if (!Util.Alive(l)) continue;
            l.type = LightType.Point;
            l.shadows = LightShadows.None;
            l.range = 10f;
            var hd = go.AddComponent<HDAdditionalLightData>();
            if (Util.Alive(hd))
            {
                hd.SetRange(10f);
                hd.lightlayersMask = LightLayerEnum.Everything;
            }
            l.enabled = false;
            Lamps.Add((l, hd, share));
        }

        Plugin.L.LogInfo($"Preview: camera {camNote}, layer {_layer}, {Lamps.Count} studio lights, volume {volumeNote}.");
        return true;
    }

    /// <summary>
    /// A local volume around the rig, seen by the preview camera alone: fixed exposure, no fog, and no light from the
    /// level's sky (indirect light and reflections off).
    /// </summary>
    private static string MakeVolume()
    {
        try
        {
            int layer = 31;
            while (layer > 8 && !string.IsNullOrEmpty(LayerMask.LayerToName(layer))) layer--;
            if (Util.Alive(_camHd)) _camHd.volumeLayerMask = 1 << layer;
            var vgo = new GameObject("preview volume") { hideFlags = HideFlags.HideAndDontSave, layer = layer };
            vgo.transform.SetParent(_rig.transform, false);
            var box = vgo.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.size = new Vector3(40f, 40f, 40f);
            var vol = vgo.AddComponent<Volume>();
            vol.isGlobal = false;
            vol.priority = 10000f;
            vol.weight = 1f;
            vol.blendDistance = 0f;
            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            profile.hideFlags = HideFlags.HideAndDontSave;
            var parts = new List<string>();
            try
            {
                var exposure = profile.Add(Il2CppType.Of<Exposure>(), true)?.TryCast<Exposure>();
                if (exposure is not null)
                {
                    exposure.active = true;
                    exposure.mode.overrideState = true;
                    exposure.mode.value = ExposureMode.Fixed;
                    exposure.fixedExposure.overrideState = true;
                    exposure.fixedExposure.value = 0f;
                    parts.Add("exposure");
                }
            }
            catch { }
            try
            {
                var fog = profile.Add(Il2CppType.Of<Fog>(), true)?.TryCast<Fog>();
                if (fog is not null)
                {
                    fog.enabled.overrideState = true;
                    fog.enabled.value = false;
                    parts.Add("no fog");
                }
            }
            catch { }
            try
            {
                // Bright parts roll off softly instead of clipping to flat white.
                var tm = profile.Add(Il2CppType.Of<Tonemapping>(), true)?.TryCast<Tonemapping>();
                if (tm is not null)
                {
                    tm.mode.overrideState = true;
                    tm.mode.value = TonemappingMode.Neutral;
                    parts.Add("soft highlights");
                }
            }
            catch { }
            try
            {
                var ind = profile.Add(Il2CppType.Of<IndirectLightingController>(), true)?.TryCast<IndirectLightingController>();
                if (ind is not null)
                {
                    ind.indirectDiffuseLightingMultiplier.overrideState = true;
                    ind.indirectDiffuseLightingMultiplier.value = 0f;
                    ind.reflectionLightingMultiplier.overrideState = true;
                    ind.reflectionLightingMultiplier.value = 0f;
                    parts.Add("no sky light");
                }
            }
            catch { }
            vol.sharedProfile = profile;
            return $"layer {layer}: {string.Join(", ", parts)}";
        }
        catch (Exception e)
        {
            Util.Warn("preview-volume", e);
            return $"failed ({e.GetType().Name})";
        }
    }

    private static bool RigFail(string why)
    {
        _rigFailed = true;
        Problem = "Preview unavailable (see the log)";
        Plugin.L.LogWarning($"Preview: {why}; the menu works without pictures.");
        if (Util.Alive(_rig)) Object.Destroy(_rig);
        return false;
    }

    // ------------------------------------------------------------------ the copy of Marie

    private static void DestroyCopy()
    {
        if (Util.Alive(_holder)) Object.Destroy(_holder);
        _holder = null;
        _copyRoot = null;
        _anim = null;
        ModelParts.Clear();
        ModelHides.Clear();
        HiddenNow.Clear();
        _ownLayerOn = false;
        Parts.Clear();
        ModelNames.Clear();
        NameTargets.Clear();
        Meshes.Clear();
        _builtFor = IntPtr.Zero;
        _shown = -1;
        _lighting = Lighting.Unknown;
        _loggedClips = _loggedLighting = false;
    }

    private static bool BuildCopy(playerSkins ps, Transform root)
    {
        DestroyCopy();
        var anim = Outfits.PlayerAnimator();

        _holder = new GameObject("Marie (preview copy)") { hideFlags = HideFlags.HideAndDontSave };
        _holder.SetActive(false); // nothing in the copy wakes up before the game's scripts are off it
        _holder.transform.SetParent(_turn.transform, false);

        // Her animator may sit above the mesh root (on the player): the copy gets the same chain of names above it,
        // so the animation finds her bones by the same paths.
        Transform parent = _holder.transform;
        GameObject animHost = null;
        bool above = Util.Alive(anim) && root.Pointer != anim.transform.Pointer && Util.IsUnder(root, anim.transform);
        if (above)
        {
            var host = new GameObject(anim.gameObject.name);
            host.transform.SetParent(parent, false);
            host.transform.localScale = anim.transform.lossyScale;
            animHost = host;
            parent = host.transform;
            var links = new List<Transform>();
            for (var t = root.parent; Util.Alive(t) && t.Pointer != anim.transform.Pointer; t = t.parent) links.Add(t);
            links.Reverse();
            foreach (var t in links)
            {
                var g = new GameObject(t.name);
                g.transform.SetParent(parent, false);
                g.transform.localPosition = t.localPosition;
                g.transform.localRotation = t.localRotation;
                g.transform.localScale = t.localScale;
                parent = g.transform;
            }
        }
        var copy = Object.Instantiate(root.gameObject.Cast<Object>(), parent)?.TryCast<GameObject>();
        if (!Util.Alive(copy))
        {
            DestroyCopy();
            Problem = "Preview unavailable (see the log)";
            Plugin.L.LogWarning("Preview: Marie couldn't be copied.");
            return false;
        }
        copy.name = root.name;
        var ct = copy.transform;
        _copyRoot = ct;
        if (above)
        {
            ct.localPosition = root.localPosition;
            ct.localRotation = root.localRotation;
            ct.localScale = root.localScale;
        }
        else
        {
            ct.localPosition = Vector3.zero;
            ct.localRotation = root.localRotation;
            ct.localScale = root.lossyScale;
        }

        // Off with everything that isn't a mesh: scripts first, joints before the bodies they hang on.
        int removed = 0;
        foreach (var mb in copy.GetComponentsInChildren<MonoBehaviour>(true))
            if (Util.Alive(mb))
            {
                Object.DestroyImmediate(mb);
                removed++;
            }
        for (int pass = 0; pass < 4; pass++)
        {
            int before = removed;
            foreach (var c in copy.GetComponentsInChildren<Component>(true))
            {
                if (!Util.Alive(c) || Keep(c)) continue;
                bool joint = c.TryCast<Joint>() is not null;
                bool body = c.TryCast<Rigidbody>() is not null;
                if ((pass == 0 && !joint) || (pass == 1 && body)) continue;
                Object.DestroyImmediate(c);
                if (!Util.Alive(c)) removed++;
            }
            if (pass >= 2 && removed == before) break;
        }

        // Each outfit's models in the copy (same paths under the mesh root).
        var outfitPaths = new HashSet<string>();
        int n = Outfits.Count(ps);
        for (int i = 0; i < n; i++)
        {
            var list = new List<GameObject>();
            var names = new List<string>();
            ModelNames.Add(names);
            try
            {
                var m = ps.playModelList[i];
                foreach (var arr in new[] { m.thirdPersonModels, m.firstPersonModels })
                {
                    if (arr is null) continue;
                    for (int j = 0; j < arr.Length; j++)
                    {
                        var go = arr[j];
                        if (!Util.Alive(go)) continue;
                        if (!string.IsNullOrEmpty(go.name)) names.Add(go.name);
                        string rel = Util.RelPath(root, go.transform);
                        if (string.IsNullOrEmpty(rel)) continue;
                        var t = ct.Find(rel);
                        if (t is null) continue;
                        outfitPaths.Add(rel);
                        list.Add(t.gameObject);
                    }
                }
            }
            catch (Exception e) { Util.Warn("preview-outfit", e); }
            Parts.Add(list);
        }
        for (int c = 0; c < ct.childCount; c++) NameTargets.Add(ct.GetChild(c));
        var copyHead = Util.FindDeep(ct, "Marie_Head");
        if (copyHead is not null)
            for (int c = 0; c < copyHead.childCount; c++) NameTargets.Add(copyHead.GetChild(c));

        // Her third person materials for the parts the game swaps in first person (her arms).
        var defaults = new Dictionary<string, Il2CppReferenceArray<Material>>();
        try
        {
            var hub = GameObjects.Instance;
            var cam = Util.Alive(hub) ? hub.CameraPivot : null;
            var defs = Util.Alive(cam) ? cam.marieDefMaterials : null;
            if (defs is not null)
                for (int i = 0; i < defs.Length; i++)
                {
                    var d = defs[i];
                    if (d is null || !Util.Alive(d.assignedRenderer) || d.materials is null || d.materials.Length == 0) continue;
                    string rel = Util.RelPath(root, d.assignedRenderer.transform);
                    if (!string.IsNullOrEmpty(rel)) defaults[rel] = d.materials;
                }
        }
        catch (Exception e) { Util.Warn("preview-materials", e); }

        // Her meshes only: what hangs right under the mesh root (body, outfits), her head, and the outfits' models.
        // Her third person look where the mod has seen it.
        var look = Outfits.ThirdPersonLookFor == root.Pointer && Outfits.ThirdPersonLook.Count > 0 ? Outfits.ThirdPersonLook : null;
        int kept = 0, others = 0;
        foreach (var r in copy.GetComponentsInChildren<Renderer>(true))
        {
            if (!Util.Alive(r)) continue;
            string rel = Util.RelPath(ct, r.transform) ?? "";
            bool hers = rel.Length > 0 && (rel.IndexOf('/') < 0 || rel.Contains("Marie_Head") || outfitPaths.Contains(rel)) &&
                        !r.name.StartsWith("CSC ", StringComparison.Ordinal); // not the worn model skin's (made per look)
            if (!hers)
            {
                var mf = r.GetComponent<MeshFilter>();
                Object.DestroyImmediate(r);
                if (Util.Alive(mf)) Object.DestroyImmediate(mf);
                others++;
                continue;
            }
            kept++;
            // The game's own materials (not a worn skin's): skins are put on per look.
            var own = Skins.Unskinned(defaults.TryGetValue(rel, out var def) ? def : r.sharedMaterials);
            r.sharedMaterials = own;
            Meshes.Add((r, own, r.renderingLayerMask));
            r.shadowCastingMode = ShadowCastingMode.Off;
            r.receiveShadows = false;
            if (r.forceRenderingOff) r.forceRenderingOff = false; // (her arms far from the level's origin, see FarArms)
            var smr = r.TryCast<SkinnedMeshRenderer>();
            if (smr is not null) smr.updateWhenOffscreen = true;
            if (outfitPaths.Contains(rel)) r.enabled = true;
            else if (look is not null && look.TryGetValue(rel, out var v))
            {
                r.enabled = v.visible;
                r.gameObject.SetActive(v.active);
            }
            else r.enabled = true;
        }
        if (look is not null)
            foreach (var kv in look)
            {
                if (outfitPaths.Contains(kv.Key) || kv.Key.Length == 0) continue;
                var t = ct.Find(kv.Key);
                if (t is not null && t.GetComponent<Renderer>() is null) t.gameObject.SetActive(kv.Value.active);
            }

        // Her head where it sits in third person (in first person the game pushes it forward every frame, so the
        // camera doesn't see inside it).
        string headNote = "head as it was";
        try
        {
            var hub = GameObjects.Instance;
            var pm = Util.Alive(hub) ? hub.playerMovement : null;
            var mh = Util.Alive(pm) ? pm.mariesHead : null;
            string rel = Util.Alive(mh) ? Util.RelPath(root, mh) : null;
            var head = string.IsNullOrEmpty(rel) ? null : ct.Find(rel);
            if (head is not null)
            {
                bool seen = Outfits.ThirdPersonLookFor == root.Pointer && Outfits.HeadThirdPerson.HasValue;
                var was = head.localPosition;
                var p = seen ? Outfits.HeadThirdPerson.Value : Outfits.HeadThirdPersonDefault;
                head.localPosition = p;
                headNote = $"head '{head.name}' from ({was.x:0.###}, {was.y:0.###}, {was.z:0.###}) to ({p.x:0.###}, {p.y:0.###}, {p.z:0.###}) " +
                           $"({(seen ? "as seen in third person" : "the game's third person place")})";
            }
        }
        catch (Exception e) { Util.Warn("preview-head", e); }

        foreach (var t in _holder.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = _layer;

        // Her animation: the game's own controller and avatar, on the copy (no events, no root motion, runs while
        // the game is paused).
        string animNote;
        if (Util.Alive(anim))
        {
            if (animHost is null)
            {
                if (root.Pointer == anim.transform.Pointer) animHost = copy;
                else if (Util.IsUnder(anim.transform, root))
                {
                    var t = ct.Find(Util.RelPath(root, anim.transform));
                    if (t is not null) animHost = t.gameObject;
                }
            }
            if (animHost is not null)
            {
                var a = animHost.AddComponent<Animator>();
                a.avatar = anim.avatar;
                a.runtimeAnimatorController = anim.runtimeAnimatorController;
                a.applyRootMotion = false;
                a.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                a.updateMode = AnimatorUpdateMode.UnscaledTime;
                a.fireEvents = false;
                _anim = a;
                animNote = $"animated by '{(Util.Alive(a.runtimeAnimatorController) ? a.runtimeAnimatorController.name : "?")}'";
            }
            else animNote = $"standing as she stood (her animator on '{anim.gameObject.name}' isn't above or under the mesh root)";
        }
        else animNote = "standing as she stood (her animator wasn't found)";

        _builtFor = root.Pointer;
        _holder.transform.localPosition = Vector3.zero;
        Plugin.L.LogInfo($"Preview: a copy of Marie with {kept} meshes ({others} other meshes and {removed} game components left off, " +
                         $"{defaults.Count} third person material sets), {n} outfits, third person look {(look is not null ? "as seen" : "not seen yet")}, " +
                         $"{headNote}; {animNote}.");
        return true;
    }

    private static bool Keep(Component c) =>
        c.TryCast<Transform>() is not null || c.TryCast<MeshFilter>() is not null ||
        c.TryCast<MeshRenderer>() is not null || c.TryCast<SkinnedMeshRenderer>() is not null;

    /// <summary>Once per copy: which animation her copy stands in (to tell her pose from the log).</summary>
    private static void LogClips()
    {
        if (_loggedClips) return;
        _loggedClips = true;
        try
        {
            if (!Util.Alive(_anim)) return;
            var parts = new List<string>();
            for (int l = 0; l < _anim.layerCount; l++)
            {
                var clips = new List<string>();
                try
                {
                    var infos = _anim.GetCurrentAnimatorClipInfo(l);
                    for (int i = 0; i < infos.Length; i++)
                    {
                        var clip = infos[i].clip;
                        clips.Add(Util.Alive(clip) ? clip.name : "?");
                    }
                }
                catch { clips.Add("?"); }
                parts.Add($"{_anim.GetLayerName(l)} ({_anim.GetLayerWeight(l):0.##}): {(clips.Count > 0 ? string.Join(", ", clips) : "nothing")}");
            }
            Plugin.L.LogInfo($"Preview: her copy plays {string.Join("; ", parts)}.");
        }
        catch (Exception e) { Util.Warn("preview-clips", e); }
    }
}

/// <summary>
/// Unlit copies of materials (HDRP/Unlit showing each material's colour texture), with one brightness for all of
/// them: the fallback when the level's light can't be kept off her copy.
/// </summary>
internal static class Unlit
{
    private static Material _source;
    private static bool _searched;
    private static float _gain = 1f;
    private static Texture2D _white;
    private static readonly Dictionary<IntPtr, (Material mat, Color col)> Cache = new();

    private static readonly string[] ColorMaps =
        { "_BaseColorMap", "_MainTex", "_BaseMap", "_UnlitColorMap", "_Albedo", "_AlbedoMap", "_ColorMap", "_MainTexture", "_Diffuse", "_DiffuseMap" };
    private static readonly string[] Colors = { "_BaseColor", "_Color", "_UnlitColor", "_MainColor", "_Tint", "_TintColor" };
    private static readonly string[] NotColor = { "normal", "bump", "mask", "emiss", "detail", "height", "occlusion", "metal", "spec", "rough", "noise", "flow", "dissolve" };

    public static Il2CppReferenceArray<Material> Copies(Il2CppReferenceArray<Material> src)
    {
        if (!_searched) Find();
        if (src is null || !Util.Alive(_source)) return src;
        var res = new Il2CppReferenceArray<Material>(src.Length);
        for (int i = 0; i < src.Length; i++)
        {
            var m = src[i];
            if (!Util.Alive(m))
            {
                res[i] = m;
                continue;
            }
            if (!Cache.TryGetValue(m.Pointer, out var u) || !Util.Alive(u.mat))
            {
                u = Make(m);
                Cache[m.Pointer] = u;
            }
            res[i] = u.mat;
        }
        return res;
    }

    private static (Material, Color) Make(Material m)
    {
        var copy = new Material(_source) { name = "preview " + m.name, hideFlags = HideFlags.HideAndDontSave };
        Texture tex = null;
        string from = null;
        foreach (var p in ColorMaps)
            if (m.HasProperty(p) && Util.Alive(m.GetTexture(p)))
            {
                tex = m.GetTexture(p);
                from = p;
                break;
            }
        if (tex is null)
        {
            try
            {
                foreach (var p in m.GetTexturePropertyNames())
                {
                    string low = p.ToLowerInvariant();
                    if (NotColor.Any(low.Contains)) continue;
                    var t = m.GetTexture(p);
                    if (!Util.Alive(t)) continue;
                    tex = t;
                    from = p;
                    break;
                }
            }
            catch { }
        }
        if (!Util.Alive(_white))
        {
            _white = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            _white.SetPixel(0, 0, Color.white);
            _white.Apply();
        }
        copy.SetTexture("_UnlitColorMap", Util.Alive(tex) ? tex : _white);
        if (from is not null)
        {
            copy.SetTextureScale("_UnlitColorMap", m.GetTextureScale(from));
            copy.SetTextureOffset("_UnlitColorMap", m.GetTextureOffset(from));
        }

        var col = Color.white;
        foreach (var p in Colors)
            if (m.HasProperty(p))
            {
                col = m.GetColor(p);
                break;
            }

        // Cut-out (hair, lace) stays cut out; see-through materials get a cut-out instead (unlit copies are opaque).
        bool cut = (m.HasProperty("_AlphaCutoffEnable") && m.GetFloat("_AlphaCutoffEnable") > 0.5f) || m.IsKeywordEnabled("_ALPHATEST_ON");
        bool clear = m.renderQueue >= 2500;
        if (cut || clear)
        {
            float cutoff = m.HasProperty("_AlphaCutoff") ? m.GetFloat("_AlphaCutoff") : 0.5f;
            if (copy.HasProperty("_AlphaCutoffEnable")) copy.SetFloat("_AlphaCutoffEnable", 1f);
            if (copy.HasProperty("_AlphaCutoff")) copy.SetFloat("_AlphaCutoff", cut ? cutoff : 0.5f);
            copy.EnableKeyword("_ALPHATEST_ON");
        }
        else
        {
            if (copy.HasProperty("_AlphaCutoffEnable")) copy.SetFloat("_AlphaCutoffEnable", 0f);
            copy.DisableKeyword("_ALPHATEST_ON");
            col.a = 1f;
        }
        // Two-sided cloth stays two-sided.
        bool twoSided = (m.HasProperty("_DoubleSidedEnable") && m.GetFloat("_DoubleSidedEnable") > 0.5f) ||
                        (m.HasProperty("_CullMode") && m.GetFloat("_CullMode") < 0.5f);
        foreach (var p in new[] { "_CullMode", "_CullModeForward" })
            if (copy.HasProperty(p)) copy.SetFloat(p, twoSided ? 0f : 2f);
        if (copy.HasProperty("_DoubleSidedEnable")) copy.SetFloat("_DoubleSidedEnable", twoSided ? 1f : 0f);
        if (twoSided) copy.EnableKeyword("_DOUBLESIDED_ON");
        else copy.DisableKeyword("_DOUBLESIDED_ON");
        if (copy.HasProperty("_EmissiveColor")) copy.SetColor("_EmissiveColor", Color.black);

        copy.SetColor("_UnlitColor", new Color(col.r * _gain, col.g * _gain, col.b * _gain, col.a));
        return (copy, col);
    }

    /// <summary>Brightness: positive = darker.</summary>
    public static void Step(float step)
    {
        _gain = Mathf.Clamp(_gain * Mathf.Pow(2f, -step), 1e-5f, 1e5f);
        foreach (var (mat, col) in Cache.Values)
            if (Util.Alive(mat)) mat.SetColor("_UnlitColor", new Color(col.r * _gain, col.g * _gain, col.b * _gain, col.a));
    }

    /// <summary>A loaded HDRP/Unlit material to copy (an opaque one if there is one).</summary>
    private static void Find()
    {
        _searched = true;
        Material best = null;
        foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppType.Of<Material>()))
        {
            var mat = obj?.TryCast<Material>();
            if (!Util.Alive(mat) || !Util.Alive(mat.shader) || mat.shader.name != "HDRP/Unlit") continue;
            if (best is null || (best.renderQueue >= 2500 && mat.renderQueue < 2500)) best = mat;
        }
        if (best is null)
        {
            var sh = Shader.Find("HDRP/Unlit");
            if (Util.Alive(sh)) best = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
        }
        _source = best;
        Plugin.L.LogInfo(Util.Alive(best) ? $"Preview: unlit copies of '{best.name}'." : "Preview: no HDRP/Unlit material found.");
    }
}
