using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// Opening and closing the skin menu, and keeping the game (and other mods) from reacting to the mouse and keys used
/// in it (the same as the Mod Configurator). While it's open:
///  - the game's controls read nothing (Keybind down/justNowDown/justNowUp, GetKey*Virt, Axisbind values);
///  - Unity's Input.GetKey*/GetMouseButton*/GetAxis* answer "not pressed" too, for mods that read keys directly;
///    the menu itself reads with Bypass set;
///  - the mouse is free (CameraPivot.FreeMouse/LockLook), the player can't shoot, and the game is paused.
/// Blocking lasts one frame past closing, so the Esc that closed the menu doesn't also open the game's pause menu.
///
/// The sleeve editor (SleeveEditor) only blocks Unity's input and frees the mouse: the game's controls read through
/// Unity's input, so they read nothing either, and the game goes on drawing and playing behind it as usual (the Weapon
/// HUD Editor found that hooking the game's controls or freeing its mouse can black out the world).
/// </summary>
internal static class Blocker
{
    public static bool Open { get; private set; }

    /// <summary>The menu itself is reading the keyboard and mouse.</summary>
    public static bool Bypass;

    private static int _closedFrame = -100;
    private static Harmony _harmony;
    private static CameraPivot _cam;
    private static PlayerShootScript _shoot;
    private static float _pausedFrom = -1f;

    public static bool Blocking => Open || Time.frameCount <= _closedFrame + 1;

    /// <summary>The sleeve editor is open.</summary>
    public static bool EditorOpen { get; private set; }
    private static int _editorClosedFrame = -100;

    private static bool BlockUnityInput => (Blocking || EditorOpen || Time.frameCount <= _editorClosedFrame + 1) && !Bypass;

    // ------------------------------------------------------------------ hooks

    public static void Patch()
    {
        _harmony = new Harmony(Plugin.Guid + ".input");
        int game = 0, unity = 0;

        var bind = new HarmonyMethod(typeof(Blocker), nameof(BindPrefix)) { priority = Priority.First };
        foreach (var n in new[] { "down", "justNowDown", "justNowUp" })
            if (TryPatch(AccessTools.Method(typeof(Keybind), n, Type.EmptyTypes), bind)) game++;
        foreach (var n in new[] { "GetKeyVirt", "GetKeyDownVirt", "GetKeyUpVirt" })
            if (TryPatch(AccessTools.Method(typeof(Keybind), n, new[] { typeof(KeyCode) }), bind)) game++;
        var axis = new HarmonyMethod(typeof(Blocker), nameof(AxisPrefix)) { priority = Priority.First };
        foreach (var n in new[] { "getValue", "digitalOnly", "digitalAndAnalog" })
            if (TryPatch(AccessTools.Method(typeof(Axisbind), n, Type.EmptyTypes), axis)) game++;

        var key = new HarmonyMethod(typeof(Blocker), nameof(InputPrefix)) { priority = Priority.First };
        foreach (var n in new[] { "GetKey", "GetKeyDown", "GetKeyUp" })
            if (TryPatch(AccessTools.Method(typeof(Input), n, new[] { typeof(KeyCode) }), key)) unity++;
        foreach (var n in new[] { "GetMouseButton", "GetMouseButtonDown", "GetMouseButtonUp" })
            if (TryPatch(AccessTools.Method(typeof(Input), n, new[] { typeof(int) }), key)) unity++;
        var axisIn = new HarmonyMethod(typeof(Blocker), nameof(InputAxisPrefix)) { priority = Priority.First };
        foreach (var n in new[] { "GetAxis", "GetAxisRaw" })
            if (TryPatch(AccessTools.Method(typeof(Input), n, new[] { typeof(string) }), axisIn)) unity++;

        bool cursor = TryPatch(typeof(Cursor).GetProperty(nameof(Cursor.lockState))?.GetSetMethod(),
                          new HarmonyMethod(typeof(Blocker), nameof(LockStatePrefix)))
                      & TryPatch(typeof(Cursor).GetProperty(nameof(Cursor.visible))?.GetSetMethod(),
                          new HarmonyMethod(typeof(Blocker), nameof(VisiblePrefix)));

        if (game < 9 || unity < 8 || !cursor)
            Plugin.L.LogWarning($"Input hooks: game controls {game}/9, Unity input {unity}/8, cursor {cursor}");
    }

    private static bool TryPatch(MethodBase method, HarmonyMethod prefix)
    {
        if (method == null) return false;
        try
        {
            _harmony.Patch(method, prefix);
            return true;
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning($"Could not hook {method.DeclaringType?.Name}.{method.Name}: {e.Message}");
            return false;
        }
    }

    private static bool BindPrefix(ref bool __result)
    {
        if (!Blocking) return true;
        __result = false;
        return false;
    }

    private static bool AxisPrefix(ref float __result)
    {
        if (!Blocking) return true;
        __result = 0f;
        return false;
    }

    private static bool InputPrefix(ref bool __result)
    {
        if (!BlockUnityInput) return true;
        __result = false;
        return false;
    }

    private static bool InputAxisPrefix(ref float __result)
    {
        if (!BlockUnityInput) return true;
        __result = 0f;
        return false;
    }

    private static void LockStatePrefix(ref CursorLockMode value)
    {
        if (Open || EditorOpen) value = CursorLockMode.None;
    }

    private static void VisiblePrefix(ref bool value)
    {
        if (Open || EditorOpen) value = true;
    }

    // ------------------------------------------------------------------ open / close

    public static void SetOpen(bool open)
    {
        if (open == Open) return;
        if (open)
        {
            Open = true;
            Grab();
        }
        else
        {
            Open = false;
            _closedFrame = Time.frameCount;
            Release();
        }
        Plugin.RefreshWindow();
    }

    /// <summary>The sleeve editor opens or closes: Unity's input blocked (but the game's controls not hooked), the mouse free.</summary>
    public static void SetEditorOpen(bool open)
    {
        if (open == EditorOpen) return;
        EditorOpen = open;
        if (open)
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            return;
        }
        _editorClosedFrame = Time.frameCount;
        try
        {
            // Back in gameplay (not a menu): hand the mouse back to the camera.
            if (!Open && Player() is not null && Time.timeScale > 0f)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
        }
        catch (Exception e) { Util.Warn("editor-close", e); }
    }

    private static void Grab()
    {
        var key = Plugin.Root;
        try
        {
            var pm = Player();
            if (pm is not null)
            {
                var cam = pm.camPivot;
                if (Util.Alive(cam))
                {
                    cam.FreeMouse(key);
                    cam.LockLook(key);
                    _cam = cam;
                }
                var sh = pm.playerShoot;
                if (Util.Alive(sh))
                {
                    sh.cantShoot(key);
                    _shoot = sh;
                }
            }
        }
        catch (Exception e) { Util.Warn("open", e); }
        if (Plugin.PauseGame.Value && Time.timeScale > 0f)
        {
            _pausedFrom = Time.timeScale;
            Time.timeScale = 0f;
        }
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    private static void Release()
    {
        var key = Plugin.Root;
        try
        {
            if (Util.Alive(_cam))
            {
                _cam.LockMouse(key);
                _cam.UnlockLook(key);
            }
            if (Util.Alive(_shoot)) _shoot.allowShoot(key);
            if (_pausedFrom > 0f && Time.timeScale == 0f) Time.timeScale = _pausedFrom;
            // Back in gameplay (not the game's own pause menu): hand the mouse back to the camera.
            if (Player() is not null && Time.timeScale > 0f)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
        }
        catch (Exception e) { Util.Warn("close", e); }
        finally
        {
            _cam = null;
            _shoot = null;
            _pausedFrom = -1f;
        }
    }

    public static void LateTick()
    {
        if (!Open && !EditorOpen) return;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
    }

    /// <summary>The player in a level (not the main menu's), or null.</summary>
    public static PlayerMovement Player()
    {
        try
        {
            foreach (var pm in UnityEngine.Object.FindObjectsOfType<PlayerMovement>())
                if (Util.Alive(pm) && !pm.onMainMenu) return pm;
        }
        catch { }
        return null;
    }
}
