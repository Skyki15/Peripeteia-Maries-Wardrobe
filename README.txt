Marie's Wardrobe 1.0.7 (Peripeteia)
====================================

Change Marie's outfit at any time with one key, in a skin menu with a 3D
preview, and wear skins made by other players. Two kinds of skins:

  - texture skins: one of her outfits with new paint (PNG pictures);
  - model skins: new clothes or a whole new outfit made in Blender on
    her skeleton, moving with her like her own clothes.

Works in first and third person. The choice is remembered and put back
on after loading a save, a new level and respawning.


HOW TO USE
----------
Press L in game to open the skin menu (L or Esc closes it).

  - Current (left): the outfit she wears, slowly turning. Drag it with
    the mouse to turn her yourself.
  - Library (right): the game's six outfits, then every installed skin.
    Click a card to wear it. With more than six, use the < > buttons or
    the Left/Right arrow keys to turn the page.

The game is paused while the menu is open.


SLEEVE EDITOR
-------------
Off by default: switch on SleeveEditor in the settings (below) to use
it. Then, in first person with her arms in view (hold a gun), press End
to place the sleeves of the outfit she wears on her forearms yourself
(End or Esc closes it). The game keeps running behind it (T stops
time).

  - Drag in the view to change the picked line. Left button: move the
    sleeve on the screen, turn it round her forearm (left-right) and
    tilt it (up-down), or stretch it (left-right = length, up-down =
    width). Right button: move it toward or away from you, or tilt it
    the other way.
  - Shift = 10x faster, Alt = 50x, Ctrl = 10x slower.
  - Click X, Y or Z to change only that number (drag up/down, or +/-);
    click it again or press Enter to type a number.
  - Arm turn turns her arm round inside the sleeve, so a turned sleeve
    still has her arm in it (her hand stays as the game holds it).
  - R resets the picked line, Ctrl+S saves (per outfit, to
    BepInEx\config\MariesWardrobe-sleeves.txt).


INSTALLING SKINS
----------------
Unzip a skin into
    BepInEx\plugins\MariesWardrobe\Skins
so that each skin has its own folder there, with its skin.txt inside,
for example Skins\Black Maid\skin.txt. Open the menu: the skin is in
the Library (no restart needed).


MAKING SKINS
------------
SKINS-GUIDE.txt (next to the DLL) explains it step by step: exporting
the game's outfit pictures and Marie's model as templates, painting a
texture skin, and making a model skin in Blender.


SETTINGS
--------
BepInEx\config\community.peripeteia.characterskinchanger.cfg (also in
the Peripeteia Mod Configurator mod, F9):
[Menu]
- OpenKey          Key that opens and closes the skin menu. Default L.
- SleeveEditor     Switch the sleeve editor on. Default off.
- SleeveEditorKey  Key that opens and closes the sleeve editor.
                   Default End.
- UIScale          Size of the menu. 1 = scaled to your screen. 0.6-2.
- PauseGame        Pause the game while the menu is open. Default on.
[Outfit]
- Outfit           The outfit or skin she wears, by name. Set by the
                   menu; empty = the game's own choice.
[Modding]
- ExportTemplates  Write the skin templates in the next level, then
                   switch off again (see SKINS-GUIDE.txt). Default off.


REQUIREMENTS
------------
- Peripeteia (Steam, PC).
- BepInEx 6 bleeding edge, build 793, Unity IL2CPP x64:
      BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip
  from https://builds.bepinex.dev/projects/bepinex_be
  The first start with BepInEx needs internet (it downloads Unity
  libraries once).
- The template export and the first person look of some outfits read
  meshes from the graphics card and need the game to run on Direct3D 11
  (the game's default).
- Proton/Steam Deck: set the launch option
      WINEDLLOVERRIDES="winhttp=n,b" %command%


INSTALLATION
------------
Extract the zip into the Peripeteia game folder, so the mod ends up at
    Peripeteia\BepInEx\plugins\MariesWardrobe\MariesWardrobe.dll


UNINSTALL
---------
Delete the folder BepInEx\plugins\MariesWardrobe (that also removes
the skins and templates inside it). Marie then wears the game's own
outfit choice again.


CHANGELOG
---------
1.0.7  SKINS-GUIDE.txt: the export step warns not to export her
       template meshes with your own (they replace her real parts).
1.0.6  Model skins: her pupils move again when the model has its
       own copy of them (a model mesh that replaces one of her
       non-rigged parts now moves with that part). The template
       exports her pupils looking straight ahead.
1.0.5  Model skins: her eyes, lashes and pupils are see-through again.
       The template (Marie.gltf) now marks them see-through, so
       Blender shows them right, and a model material named like
       one of hers is drawn with her own material (her eyes no
       longer turn black in game).
1.0.4  Works with the Metanoia game update of December 2026: the skin
       menu opens again. Far out in the biggest levels her sleeves stay
       on and hidden parts stay hidden. Needs that game version or
       newer.
1.0.3  - Sneaky, first person: no more second coat in front of her
         after she dies and respawns.
1.0.2  - Balanced: no more second, rolled-up sleeve clipping out of
         the jacket's sleeves (the game also switches on a short
         sleeved copy of the jacket; it's now kept hidden, in game
         and in the menu's picture).
       - Balanced, first person: the left sleeve sits better on her
         arm (new default turn).
1.0.1  - SKINS-GUIDE.txt: the Mod Configurator lists the mod as
         Marie's Wardrobe (the guide still said Character Skin
         Changer). Templates exported by builds before 1.0.0 still
         name the old Skins folder: use
         BepInEx\plugins\MariesWardrobe\Skins, or export again.
1.0.0  - First person: her arm no longer pokes out of the sleeves; the
         sleeves fit over her arm without bulging out.
       - First person: Balanced's left sleeve sits turned so its white
         stripe shows on top of her forearm, as in third person.
       - New sleeve editor (off by default, setting SleeveEditor; End
         opens it): move, turn and size the first person sleeves with
         the mouse, like the Weapon HUD Editor, saved per outfit.
       - Fix: after loading a save, changing outfits could stop halfway
         and leave parts of the old outfit on (such as Balanced's red
         sleeves in first person).
0.6.5  Fixed a bug that made her outfits appear on the main menu.
0.6.4  First release.
