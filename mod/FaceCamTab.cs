using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;

namespace FarmerFaceCam;

// Append in memory so GameMenu.exitTab and every vanilla page retain their IDs.
// Only the screen position and navigation order put FaceCam before Exit.
internal static class FaceCamTab
{
    internal const int Id = 785401;
    internal const string Name = "BallRoller.FarmerFaceCam";
    private static ModEntry mod = null!;

    internal static void Install(Harmony harmony, ModEntry owner)
    {
        mod = owner;
        HarmonyMethod Hook(string name) => new(typeof(FaceCamTab), name);
        var menu = typeof(GameMenu);
        harmony.Patch(AccessTools.Method(menu, nameof(GameMenu.draw), new[] { typeof(SpriteBatch) }),
            transpiler: Hook(nameof(DrawHook)));
        harmony.Patch(AccessTools.Method(menu, nameof(GameMenu.getTabNumberFromName)),
            postfix: Hook(nameof(Resolve)));
        harmony.Patch(AccessTools.Method(menu, nameof(GameMenu.receiveGamePadButton)),
            prefix: Hook(nameof(Trigger)));
        harmony.Patch(AccessTools.Constructor(menu, new[] { typeof(bool) }), postfix: Hook(nameof(Add)));
    }

    private static void Add(GameMenu __instance)
    {
        var menu = __instance;
        if (menu.tabs.Count != menu.pages.Count || menu.tabs.Count <= GameMenu.exitTab ||
            menu.tabs[GameMenu.exitTab].name != "exit" || menu.tabs.Any(t => t.name == Name)) return;
        var exit = menu.tabs[GameMenu.exitTab];
        var options = menu.tabs[GameMenu.optionsTab];
        var tab = new ClickableComponent(exit.bounds, Name, "FaceCam")
        {
            myID = Id, leftNeighborID = options.myID, rightNeighborID = exit.myID,
            downNeighborID = GameMenu.exitTab, tryDefaultIfNoDownNeighborExists = true, fullyImmutable = true
        };
        var page = new FaceCamPage(menu, mod);
        foreach (var other in menu.tabs)
            if (other.bounds.X >= tab.bounds.X) other.bounds.X += tab.bounds.Width;
        exit.leftNeighborID = options.rightNeighborID = Id;
        exit.downNeighborID = menu.tabs.Count;
        menu.tabs.Add(tab);
        menu.pages.Add(page);
        menu.GetCurrentPage()?.allClickableComponents?.Add(tab);
    }

    private static void Resolve(GameMenu __instance, string name, ref int __result)
    {
        if (name == Name) __result = __instance.tabs.FindIndex(t => t.name == Name);
    }

    internal static int Neighbor(int current, int cam, Buttons button)
    {
        if (cam < 0) return -1;
        if (button == Buttons.RightTrigger)
        {
            if (current == GameMenu.optionsTab) return cam;
            if (current == cam) return GameMenu.exitTab;
        }
        if (button == Buttons.LeftTrigger)
        {
            if (current == GameMenu.exitTab) return cam;
            if (current == cam) return GameMenu.optionsTab;
        }
        return -1;
    }

    private static bool Trigger(GameMenu __instance, Buttons button)
    {
        if (button is not (Buttons.LeftTrigger or Buttons.RightTrigger)) return true;
        int next = Neighbor(__instance.currentTab, __instance.tabs.FindIndex(t => t.name == Name), button);
        if (next < 0) return true;
        if (__instance.readyToClose()) __instance.changeTab(next);
        return false;
    }

    // Draw on the same parchment as the other tabs, below tooltips and the cursor.
    internal static IEnumerable<CodeInstruction> DrawHook(IEnumerable<CodeInstruction> code)
    {
        int matches = 0;
        foreach (var instruction in code)
        {
            yield return instruction;
            if (instruction.operand is not MethodInfo method || method.DeclaringType != typeof(Game1) ||
                method.Name != nameof(Game1.drawDialogueBox)) continue;
            ++matches;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldarg_1);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FaceCamTab), nameof(DrawTab)));
        }
        if (matches != 1) throw new InvalidOperationException("Unexpected GameMenu tab drawing layout.");
    }

    private static void DrawTab(GameMenu menu, SpriteBatch b)
    {
        int index = menu.tabs.FindIndex(t => t.name == Name);
        if (index < 0) return;
        var r = menu.tabs[index].bounds;
        if (menu.currentTab == index) r.Y += 8;
        b.Draw(Game1.mouseCursors, r, new Rectangle(16, 368, 16, 16), Color.White);
        // Pixel camera on the empty portrait-tab background.
        void Rect(int x, int y, int w, int h, Color c) =>
            b.Draw(Game1.staminaRect, new Rectangle(r.X+8+x*3, r.Y+6+y*3, w*3, h*3), c);
        var ink = new Color(76, 40, 39);
        var blue = new Color(64, 104, 121);
        Rect(4, 4, 3, 2, ink);
        Rect(3, 5, 10, 8, ink);
        Rect(2, 6, 12, 6, ink);
        Rect(3, 6, 10, 6, blue);
        Rect(3, 6, 10, 1, new Color(161, 207, 210));
        Rect(6, 7, 5, 5, ink);
        Rect(7, 8, 3, 3, new Color(95, 186, 210));
        Rect(7, 8, 1, 1, Color.White);
        Rect(4, 8, 1, 1, mod.CameraOn ? Color.LawnGreen : new Color(246, 187, 114));
    }
}
