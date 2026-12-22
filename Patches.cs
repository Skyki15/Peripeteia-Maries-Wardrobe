using System;
using HarmonyLib;

namespace MariesWardrobe;

internal static class Patches
{
    public static void Apply(Harmony h)
    {
        Patch(h, typeof(playerSkins), nameof(playerSkins.onStart), postfix: nameof(OnStartPostfix));
        Patch(h, typeof(InventoryAndPlayerInfoAdapter), nameof(InventoryAndPlayerInfoAdapter.deserialize), postfix: nameof(DeserializePostfix));
        Patch(h, typeof(playerSkins), nameof(playerSkins.setFirstThirdPerson), postfix: nameof(ViewPostfix));
        Patch(h, typeof(CameraPivot), nameof(CameraPivot.LoadInNewPlayer), prefix: nameof(CameraListsPrefix), postfix: nameof(CameraListsPostfix));
        Patch(h, typeof(LocalSpaceSkin), nameof(LocalSpaceSkin.Bake), postfix: nameof(BakePostfix));
        Patch(h, typeof(LocalSpaceSkin), nameof(LocalSpaceSkin.Off), postfix: nameof(BakePostfix));
    }

    private static void Patch(Harmony h, Type type, string method, string prefix = null, string postfix = null)
    {
        var m = AccessTools.Method(type, method);
        if (m == null)
        {
            Plugin.L.LogError($"{type.Name}.{method} not found.");
            return;
        }
        h.Patch(m,
            prefix: prefix != null ? new HarmonyMethod(typeof(Patches), prefix) : null,
            postfix: postfix != null ? new HarmonyMethod(typeof(Patches), postfix) : null);
    }

    // Far from the level's origin the game draws copies of her arms: not of those the worn skin hides.
    private static void BakePostfix(LocalSpaceSkin __instance)
    {
        try { FarArms.KeepHidden(__instance); }
        catch (Exception e) { Util.Warn("far-arms", e); }
    }

    // Marie's outfits are set up: when a level starts, and again after respawning.
    private static void OnStartPostfix(playerSkins __instance)
    {
        try { Outfits.OnPlayerStart(__instance); }
        catch (Exception e) { Util.Warn("outfits-start", e); }
    }

    // The game set the worn outfit up for a view - from the camera code, often for third person while the camera is
    // in first person (with empty hands): put it right for the view she's really in, in the same frame.
    private static void ViewPostfix(playerSkins __instance)
    {
        try { Outfits.KeepViewRight(__instance); }
        catch (Exception e) { Util.Warn("view", e); }
    }

    // The camera builds its material lists from Marie's parts (when a level starts and after respawning): they must
    // hold the game's own materials, with the worn skin's put into them afterwards.
    private static void CameraListsPrefix()
    {
        try { Skins.BeforeCameraLists(); }
        catch (Exception e) { Util.Warn("camera-lists", e); }
    }

    private static void CameraListsPostfix()
    {
        try { Skins.AfterCameraLists(); }
        catch (Exception e) { Util.Warn("camera-lists", e); }
    }

    // A save was loaded (the game's own outfit restore doesn't bring the saved outfit back): the remembered one.
    private static void DeserializePostfix(playerSkins playerskins)
    {
        try { Outfits.ApplyRemembered(playerskins, "save loaded"); }
        catch (Exception e) { Util.Warn("load", e); }
    }
}
