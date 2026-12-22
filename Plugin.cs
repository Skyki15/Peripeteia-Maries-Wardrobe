using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// Marie's Wardrobe: a skin menu (one key) to change Marie's outfit in game, with a 3D preview of every outfit.
/// The game already carries all its outfits on the player (playerSkins.playModelList, switched by turning models on
/// and off); the menu picks one, and the mod remembers it and puts it back on after loading, level changes and
/// respawning. Skins: outfits with repainted textures, made by modders from exported templates (see SKINS-GUIDE.txt).
/// </summary>
[BepInPlugin(Guid, Name, Version)]
public class Plugin : BasePlugin
{
    public const string Guid = "community.peripeteia.characterskinchanger";
    public const string Name = "Marie's Wardrobe";
    public const string Version = "1.0.7";

    internal static ManualLogSource L;
    internal static string Dir;
    internal static ConfigEntry<KeyCode> OpenKey;
    internal static ConfigEntry<bool> SleeveEditorOn;
    internal static ConfigEntry<KeyCode> SleeveEditorKey;
    internal static ConfigEntry<float> UiScale;
    internal static ConfigEntry<bool> PauseGame;
    internal static ConfigEntry<string> Outfit;
    internal static ConfigEntry<bool> ExportTemplates;

    internal static GameObject Root;
    internal static SkinMenuWindow Window;

    public override void Load()
    {
        L = Log;
        try { Dir = System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location); } catch { Dir = null; }
        if (string.IsNullOrEmpty(Dir)) Dir = System.IO.Path.Combine(Paths.PluginPath, "MariesWardrobe");

        OpenKey = Config.Bind("Menu", "OpenKey", KeyCode.L,
            "Key that opens and closes the skin menu.");
        SleeveEditorOn = Config.Bind("Menu", "SleeveEditor", false,
            "Switch on to use the sleeve editor (SleeveEditorKey, in first person): move, turn and size her first person sleeves " +
            "with the mouse, per outfit. Off: the key does nothing, and the sleeves sit as the mod sets them (or as you saved them).");
        SleeveEditorKey = Config.Bind("Menu", "SleeveEditorKey", KeyCode.End,
            "Key that opens and closes the sleeve editor (when SleeveEditor is on).");
        UiScale = Config.Bind("Menu", "UIScale", 1f, new ConfigDescription(
            "Size of the skin menu. 1 = scaled to your screen resolution.", new AcceptableValueRange<float>(0.6f, 2f)));
        PauseGame = Config.Bind("Menu", "PauseGame", true,
            "Pause the game while the skin menu is open.");
        Outfit = Config.Bind("Outfit", "Outfit", "",
            "The outfit or skin Marie wears, by name (picked in the skin menu). Empty = the game's own choice.");
        Outfit.SettingChanged += (_, _) => Outfits.OnSettingChanged();
        ExportTemplates = Config.Bind("Modding", "ExportTemplates", false,
            "Switch on to write every outfit's textures as PNG templates to BepInEx\\plugins\\MariesWardrobe\\Templates " +
            "(in the next level you're in; it switches itself off afterwards). Paint over them to make skins: see SKINS-GUIDE.txt.");

        Skins.Scan();
        SleeveEditor.Load();
        Patches.Apply(new Harmony(Guid));
        Blocker.Patch();

        ClassInjector.RegisterTypeInIl2Cpp<SkinMenuController>();
        ClassInjector.RegisterTypeInIl2Cpp<SkinMenuWindow>();
        Root = new GameObject("MariesWardrobe");
        UnityEngine.Object.DontDestroyOnLoad(Root);
        Root.hideFlags = HideFlags.HideAndDontSave;
        Root.AddComponent<SkinMenuController>();
        Window = Root.AddComponent<SkinMenuWindow>();
        Window.enabled = false; // OnGUI only runs while the menu is open

        Log.LogInfo($"{Name} {Version} loaded - press {OpenKey.Value} in game to open the skin menu" +
                    (SleeveEditorOn.Value ? $", {SleeveEditorKey.Value} for the sleeve editor." : " (the sleeve editor is off)."));
    }

    /// <summary>The painting component is on only while the menu or the sleeve editor shows.</summary>
    internal static void RefreshWindow()
    {
        try
        {
            if (!Util.Alive(Window)) return;
            bool want = Blocker.Open || SleeveEditor.NeedsPaint;
            if (Window.enabled != want) Window.enabled = want;
        }
        catch { }
    }
}

/// <summary>Always on: the menu key, the menu's input, and keeping the remembered outfit on.</summary>
public class SkinMenuController : MonoBehaviour
{
    public SkinMenuController(IntPtr ptr) : base(ptr) { }

    public void Update()
    {
        try { Outfits.Tick(); } catch (Exception e) { Util.Warn("outfits", e); }
        try { FirstPerson.Tick(); } catch (Exception e) { Util.Warn("first-person", e); }
        try { Templates.Tick(); } catch (Exception e) { Util.Warn("templates", e); }
        try { Menu.Tick(); } catch (Exception e) { Util.Warn("menu", e); }
        try { SleeveEditor.Tick(); } catch (Exception e) { Util.Warn("sleeve-editor", e); }
    }

    public void LateUpdate()
    {
        try { Blocker.LateTick(); } catch (Exception e) { Util.Warn("late", e); }
        try { FirstPerson.LateTick(); } catch (Exception e) { Util.Warn("first-person-late", e); }
    }
}

/// <summary>Paints the menu and the sleeve editor (only enabled while one of them shows).</summary>
public class SkinMenuWindow : MonoBehaviour
{
    public SkinMenuWindow(IntPtr ptr) : base(ptr) { }

    public void OnGUI()
    {
        Menu.Paint();
        SleeveEditor.Paint();
    }
}
