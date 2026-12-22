using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// Her arms far from the level's origin (game build of 2026-12-17). More than 500 m away the game draws her hands and
/// coat arms as copies baked at the origin (LocalSpaceSkin): her own renderer is then switched off with
/// forceRenderingOff and the copy, a child of it called "... (local skin)", shows instead.
/// </summary>
internal static class FarArms
{
    /// <summary>How the game names the copies.</summary>
    public const string CopySuffix = " (local skin)";

    /// <summary>This part of hers is only off because the game draws its copy.</summary>
    public static bool Drawn(Renderer r)
    {
        if (!Util.Alive(r) || Models.Hides(r)) return false;
        var skin = r.GetComponent<LocalSpaceSkin>();
        return Util.Alive(skin) && Time.frameCount - skin.bakedFrame <= 1; // (last frame's: the game may not have got to it yet)
    }

    /// <summary>LocalSpaceSkin.Bake and Off postfix: a part the worn skin hides stays hidden, and so does its copy.</summary>
    public static void KeepHidden(LocalSpaceSkin skin)
    {
        var source = skin.source;
        if (!Util.Alive(source) || !Models.Hides(source)) return;
        source.forceRenderingOff = true;
        if (Util.Alive(skin.output)) skin.output.enabled = false;
    }
}
