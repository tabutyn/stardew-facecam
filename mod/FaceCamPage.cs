using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using StardewValley;
using StardewValley.Menus;

namespace FarmerFaceCam;

internal sealed class FaceCamPage : IClickableMenu
{
    private const int First = FaceCamTab.Id + 1;
    private const int TrackX = 276, TrackWidth = 166;
    private static readonly int[] Centers = { 130, 396, 448, 500, 552, 604 };
    private static readonly string[] Labels =
        { "Camera", "Video scale", "Hair scale", "Hat scale", "Hat height", "Hair height" };
    private readonly ModEntry mod;
    private Settings Options => mod.Options;
    private readonly List<ClickableComponent> rows = new();
    private int drag = -1, hover = -1;

    internal FaceCamPage(GameMenu menu, ModEntry owner)
        : base(menu.xPositionOnScreen, menu.yPositionOnScreen, menu.width, menu.height)
    {
        mod = owner;
        for (int i = 0; i < Centers.Length; i++)
        {
            var r = new Rectangle(xPositionOnScreen + 70, yPositionOnScreen + Centers[i] - 24, i == 0 ? width - 140 : 516, 48);
            rows.Add(new ClickableComponent(r, Labels[i])
            {
                myID = First + i, upNeighborID = i == 0 ? FaceCamTab.Id : First + i - 1,
                downNeighborID = i + 1 < Centers.Length ? First + i + 1 : -1, fullyImmutable = true
            });
        }
    }

    public override void populateClickableComponentList() => allClickableComponents = new(rows);

    public override void snapToDefaultClickableComponent()
    {
        currentlySnappedComponent = rows[0];
        snapCursorToCurrentSnappedComponent();
    }

    private int Hit(int x, int y) => rows.FindIndex(row => row.bounds.Contains(x, y));
    internal static int FromTrack(int i, int x)
    {
        float t = Math.Clamp((x - TrackX - 20f) / (TrackWidth - 40), 0, 1);
        return Settings.Min(i) + (int)MathF.Round(t * (Settings.Max(i) - Settings.Min(i)));
    }

    private void Change(int i, int value)
    {
        int old = Options.Get(i);
        Options.Set(i, value);
        if (Options.Get(i) != old) mod.OptionsChanged();
    }

    public override void applyMovementKey(int direction)
    {
        int i = (currentlySnappedComponent?.myID ?? -1) - First;
        if (i >= 1 && i < Centers.Length && direction is 1 or 3)
            Change(i, Options.Get(i) + (direction == 1 ? 1 : -1));
        else base.applyMovementKey(direction);
    }

    public override void receiveKeyPress(Keys key)
    {
        // GameMenu itself owns closing. Avoid a second close on the child page.
        if (!Game1.options.doesInputListContain(Game1.options.menuButton, key)) base.receiveKeyPress(key);
    }

    public override void performHoverAction(int x, int y) => hover = Hit(x, y);

    public override void receiveLeftClick(int x, int y, bool playSound = true)
    {
        drag = -1;
        int i = Hit(x, y);
        if (i == -1) return;
        int localX = x - xPositionOnScreen;
        if (i == 0) mod.ToggleCamera();
        else if (localX >= TrackX && localX < TrackX + TrackWidth)
        {
            drag = i;
            Change(i, FromTrack(i, localX));
        }
        else if (localX >= TrackX - 54 && localX < TrackX)
            Change(i, Options.Get(i) - 1);
        else if (localX >= TrackX + TrackWidth && localX < TrackX + TrackWidth + 54)
            Change(i, Options.Get(i) + 1);
        else return;
        if (playSound) Game1.playSound("drumkit6");
    }

    public override void leftClickHeld(int x, int y)
    {
        if (drag >= 1) Change(drag, FromTrack(drag, x - xPositionOnScreen));
    }

    public override void releaseLeftClick(int x, int y)
    {
        drag = -1;
        mod.FlushOptions();
    }

    public override void receiveRightClick(int x, int y, bool playSound = true)
    {
        int i = Hit(x, y);
        if (i < 1) return;
        Change(i, Settings.Default(i));
        if (playSound) Game1.playSound("smallSelect");
    }

    public override void draw(SpriteBatch b)
    {
        int x = xPositionOnScreen, y = yPositionOnScreen;
        void Text(string value, SpriteFont font, int left, int center, Color color, float maxWidth)
        {
            Vector2 size = font.MeasureString(value);
            float scale = Math.Min(1f, maxWidth / Math.Max(1, size.X));
            b.DrawString(font, value, new Vector2(x+left, y+center-(int)(size.Y*scale/2)),
                color, 0, Vector2.Zero, scale, SpriteEffects.None, 1);
        }
        void Inset(Rectangle r, Color fill)
        {
            b.Draw(Game1.staminaRect, r, new Color(117, 62, 39));
            r.Inflate(-3, -3);
            b.Draw(Game1.staminaRect, r, new Color(200, 125, 71));
            r.Inflate(-3, -3);
            b.Draw(Game1.staminaRect, r, fill);
        }
        void MonitorBox(int left, Texture2D? texture, string title)
        {
            var box = new Rectangle(x + left, y + 164, 332, 184);
            Inset(box, new Color(28, 40, 53));
            if (texture != null)
            {
                // All raw camera aspect ratios were fitted to 16:9 at capture.
                var target = new Rectangle(box.Center.X - 152, box.Center.Y - 85, 304, 171);
                b.Draw(texture, target, Color.White);
            }
            else
            {
                float label = Game1.smallFont.MeasureString(title).X;
                Text(title, Game1.smallFont, left + (332 - (int)label) / 2, 256,
                    new Color(217, 229, 224), 300);
            }
        }

        mod.RefreshPage();
        var ink = Game1.textColor;
        var muted = new Color(120, 66, 42);
        if (hover == 0)
            b.Draw(Game1.staminaRect, rows[0].bounds, new Color(255, 245, 196) * .38f);
        var check = mod.CameraOn ? OptionsCheckbox.sourceRectChecked : OptionsCheckbox.sourceRectUnchecked;
        b.Draw(Game1.mouseCursors, new Rectangle(x + 84, y + Centers[0] - 18, 36, 36), check, Color.White);
        Text(Labels[0], Game1.dialogueFont, 136, Centers[0], ink, 186);
        string status = mod.SaveFailed ? "Could not store settings" : mod.CameraStatus();
        int span = Math.Min(464, (int)Math.Ceiling(Game1.smallFont.MeasureString(status).X));
        Text(status, Game1.smallFont, 792 - span, Centers[0], mod.CameraOn ? new Color(39, 99, 55) : muted, 464);
        MonitorBox(84, mod.Preview.Raw, "Raw camera");
        MonitorBox(width - 416, mod.Preview.Mesh, "Face mesh");
        drawHorizontalPartition(b, y + 329, small: true);
        for (int i = 1; i < Centers.Length; i++)
        {
            int cy = Centers[i];
            if (hover == i || drag == i)
                b.Draw(Game1.staminaRect, rows[i].bounds, new Color(255, 245, 196) * .38f);
            Text(Labels[i], Game1.smallFont, 84, cy, ink, 144);
            int n = Options.Get(i);
            int left = x + TrackX, top = y + cy - 12;
            drawTextureBox(b, Game1.mouseCursors, OptionsSlider.sliderBGSource,
                left, top, TrackWidth, 24, Color.White, 4f, drawShadow: false);
            int delta = (TrackWidth - 40) * (n - Settings.Min(i)) / (Settings.Max(i) - Settings.Min(i));
            b.Draw(Game1.mouseCursors, new Rectangle(left + delta, top, 40, 24),
                OptionsSlider.sliderButtonRect, Color.White);
            b.Draw(Game1.mouseCursors, new Rectangle(left - 42, top - 4, 28, 32),
                OptionsPlusMinus.minusButtonSource, Color.White * (n <= Settings.Min(i) ? .45f : 1));
            b.Draw(Game1.mouseCursors, new Rectangle(left + TrackWidth + 14, top - 4, 28, 32),
                OptionsPlusMinus.plusButtonSource, Color.White * (n >= Settings.Max(i) ? .45f : 1));
            string value = i <= 3 ? $"{n}%" : $"{n:+0;-0;0} px";
            Text(value, Game1.smallFont, 498, cy, ink, 84);
        }
        var portrait = new Rectangle(x + width - 286, y + 378, 202, 246);
        Inset(portrait, new Color(55, 83, 103));
        var backdrop = Game1.timeOfDay >= 1900 ? Game1.nightbg : Game1.daybg;
        b.Draw(backdrop, new Rectangle(portrait.X + 6, portrait.Y + 6, portrait.Width - 12,
            portrait.Height - 12), Color.White);
        mod.Preview.DrawFarmer(b, portrait, Options);
    }
}
