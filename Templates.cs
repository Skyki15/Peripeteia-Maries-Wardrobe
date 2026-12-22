using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace MariesWardrobe;

/// <summary>
/// The skin templates ([Modding] ExportTemplates): for every outfit a folder in
/// BepInEx\plugins\MariesWardrobe\Templates with its colour textures and Marie's own (hair, face, body) as PNG
/// pictures, named the way a skin must name its repainted ones, a list of every texture (also the normal and mask
/// maps, which a skin can replace too), and a skin.txt to start from. Written a couple of pictures per frame, then the
/// switch turns itself off. The pictures are the game's own artwork: for painting skins, not for sharing.
/// </summary>
internal static class Templates
{
    private static readonly Queue<Action> Work = new();
    private static bool _running, _modelStarted;
    private static int _frame, _pictures;
    private static playerSkins _ps;

    public static void Tick()
    {
        if (_running)
        {
            if (Work.Count > 0)
            {
                var job = Work.Dequeue();
                try { job(); }
                catch (Exception e) { Util.Warn("template", e); }
                return;
            }
            // The pictures are written: then the model template (its textures are those pictures).
            if (!_modelStarted)
            {
                _modelStarted = true;
                try { if (Util.Alive(_ps)) ModelTemplate.Begin(_ps); }
                catch (Exception e) { Util.Warn("model-template", e); }
                return;
            }
            if (ModelTemplate.Running)
            {
                try { ModelTemplate.Tick(); }
                catch (Exception e) { Util.Warn("model-template", e); }
                return;
            }
            Finish();
            return;
        }
        if (!Plugin.ExportTemplates.Value || ++_frame % 30 != 0) return;
        var ps = Outfits.Current();
        if (ps is null || Outfits.PlayerAnimator() is null || Outfits.Count(ps) == 0) return;
        Begin(ps);
    }

    private static void Begin(playerSkins ps)
    {
        _running = true;
        _modelStarted = false;
        _ps = ps;
        _pictures = 0;
        Directory.CreateDirectory(Skins.TemplatesDir);
        int n = Outfits.Count(ps);
        var names = new List<string>();
        for (int k = 0; k < n; k++)
        {
            string outfit = Outfits.NameOf(ps, k);
            names.Add(outfit);
            var scope = Skins.ScopeOf(ps, k);
            string dir = Path.Combine(Skins.TemplatesDir, Util.SafeFileName(outfit));
            Directory.CreateDirectory(dir);
            foreach (var e in scope.Entries)
            {
                if (Skins.IsLinear(e.prop)) continue; // normal and mask maps: listed, not drawn
                var tex = e.tex;
                string file = Path.Combine(dir, e.key + ".png");
                Work.Enqueue(() =>
                {
                    if (Png(tex, file)) _pictures++;
                });
            }
            Work.Enqueue(() => List(dir, outfit, scope));
            Work.Enqueue(() => SkinTxt(dir, outfit));
        }
        Work.Enqueue(() => Readme(names));
        Plugin.L.LogInfo($"Writing skin templates for {n} outfits to {Skins.TemplatesDir} ...");
    }

    private static void Finish()
    {
        _running = false;
        Plugin.ExportTemplates.Value = false;
        Plugin.L.LogInfo($"Skin templates written: {_pictures} pictures in {Skins.TemplatesDir}, a folder per outfit (see SKINS-GUIDE.txt).");
    }

    /// <summary>The texture as a PNG at its own size (at most 4096 pixels).</summary>
    private static bool Png(Texture2D tex, string file)
    {
        if (!Util.Alive(tex)) return false;
        int w = Math.Max(1, tex.width), h = Math.Max(1, tex.height);
        float scale = Math.Min(1f, 4096f / Math.Max(w, h));
        int w2 = Math.Max(1, (int)(w * scale)), h2 = Math.Max(1, (int)(h * scale));
        var rt = RenderTexture.GetTemporary(w2, h2, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        var prev = RenderTexture.active;
        Texture2D read = null;
        try
        {
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;
            read = new Texture2D(w2, h2, TextureFormat.RGBA32, false, false);
            read.ReadPixels(new Rect(0, 0, w2, h2), 0, 0, false);
            read.Apply(false, false);
        }
        finally
        {
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
        }
        var png = ImageConversion.EncodeToPNG(read);
        UnityEngine.Object.Destroy(read);
        var bytes = new byte[png.Length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = png[i];
        File.WriteAllBytes(file, bytes);
        return true;
    }

    private static void List(string dir, string outfit, Scope scope)
    {
        var sb = new StringBuilder();
        sb.Append($"Marie's Wardrobe - the textures of {outfit} (and Marie's own)\r\n");
        sb.Append("\r\n");
        sb.Append("A skin replaces a texture with a picture of the same file name.\r\n");
        sb.Append("Pictures are written for the colour textures. The others (normal and\r\n");
        sb.Append("mask maps) can be replaced too: give a PNG the name listed here.\r\n");
        sb.Append("\r\n");
        sb.Append("file | size | texture slot | used by\r\n");
        foreach (var e in scope.Entries)
        {
            string size = Util.Alive(e.tex) ? $"{e.tex.width}x{e.tex.height}" : "?";
            string note = Skins.IsLinear(e.prop) ? " (not drawn)" : "";
            sb.Append($"{e.key}.png | {size} | {e.prop}{note} | {e.part}\r\n");
        }
        File.WriteAllText(Path.Combine(dir, "_textures.txt"), sb.ToString(), Encoding.ASCII);
    }

    private static void SkinTxt(string dir, string outfit)
    {
        var sb = new StringBuilder();
        sb.Append("# Marie's Wardrobe skin\r\n");
        sb.Append("# Copy this folder to BepInEx\\plugins\\MariesWardrobe\\Skins and\r\n");
        sb.Append("# give it your skin's name. See SKINS-GUIDE.txt.\r\n");
        sb.Append("#\r\n");
        sb.Append("# name   = how it's called in the skin menu\r\n");
        sb.Append("# base   = the outfit it's painted on (keep it as it is)\r\n");
        sb.Append("# author = you (optional)\r\n");
        sb.Append($"name = My {outfit}\r\n");
        sb.Append($"base = {outfit}\r\n");
        sb.Append("author =\r\n");
        File.WriteAllText(Path.Combine(dir, "skin.txt"), sb.ToString(), Encoding.ASCII);
    }

    private static void Readme(List<string> outfits)
    {
        var sb = new StringBuilder();
        sb.Append("Marie's Wardrobe - skin templates\r\n");
        sb.Append("=======================================\r\n");
        sb.Append("\r\n");
        sb.Append("A folder per outfit: its colour textures and Marie's own (hair, face,\r\n");
        sb.Append("body) as pictures, _textures.txt (every texture, also the ones not\r\n");
        sb.Append("drawn) and a skin.txt to start from.\r\n");
        sb.Append("\r\n");
        sb.Append("To make a skin, copy an outfit's folder to ..\\Skins, rename it, edit\r\n");
        sb.Append("skin.txt and paint the pictures. See SKINS-GUIDE.txt.\r\n");
        sb.Append("\r\n");
        sb.Append("Marie.gltf (with Marie.bin): her skeleton and every mesh of hers, for\r\n");
        sb.Append("making model skins in Blender (File > Import > glTF 2.0). _parts.txt:\r\n");
        sb.Append("the names of her parts (for \"hide =\") and of her bones.\r\n");
        sb.Append("\r\n");
        sb.Append("These pictures and meshes are the game's own artwork. Keep them on\r\n");
        sb.Append("your PC and share only your skins.\r\n");
        sb.Append("\r\n");
        sb.Append($"Outfits: {string.Join(", ", outfits)}\r\n");
        File.WriteAllText(Path.Combine(Skins.TemplatesDir, "_README.txt"), sb.ToString(), Encoding.ASCII);
    }
}
