using System.Text;
using GSGE;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace PyreP2P.Mod.UI
{
    /// <summary>
    /// Pure-C# MonoGame rendering primitives built on Pyre's DrawManager and Fonts (1920x1080 virtual space).
    /// </summary>
    internal static class OverlayRenderer
    {
        public static readonly Color PanelBg = new Color(14, 17, 26, 238);
        public static readonly Color PanelInnerBg = new Color(22, 27, 40, 235);
        public static readonly Color GoldBorder = new Color(204, 162, 86, 255);
        public static readonly Color SubtleBorder = new Color(82, 96, 124, 220);
        public static readonly Color TextPrimary = new Color(240, 236, 224, 255);
        public static readonly Color TextMuted = new Color(168, 176, 194, 255);
        public static readonly Color TextGold = new Color(238, 198, 114, 255);
        public static readonly Color TextGreen = new Color(110, 230, 145, 255);
        public static readonly Color TextRed = new Color(248, 102, 102, 255);
        public static readonly Color TextAmber = new Color(248, 196, 92, 255);

        public static void DrawPanel(SpriteBatch sb, RectangleF rect, Color fill, Color border, float borderThickness = 2f)
        {
            DrawManager.DrawRectangle(sb, rect, fill);
            if (borderThickness > 0f && border.A > 0)
            {
                // Top, Bottom, Left, Right
                DrawManager.DrawRectangle(sb, new RectangleF(rect.X, rect.Y, rect.Width, borderThickness), border);
                DrawManager.DrawRectangle(sb, new RectangleF(rect.X, rect.Y + rect.Height - borderThickness, rect.Width, borderThickness), border);
                DrawManager.DrawRectangle(sb, new RectangleF(rect.X, rect.Y, borderThickness, rect.Height), border);
                DrawManager.DrawRectangle(sb, new RectangleF(rect.X + rect.Width - borderThickness, rect.Y, borderThickness, rect.Height), border);
            }
        }

        public static void DrawButton(
            SpriteBatch sb,
            RectangleF rect,
            string label,
            bool hovered,
            bool enabled = true,
            bool accent = false,
            bool selected = false,
            float fontScale = 0.85f)
        {
            Color fill;
            Color border;
            Color textColor;

            if (!enabled)
            {
                fill = new Color(28, 32, 42, 200);
                border = new Color(64, 70, 86, 180);
                textColor = new Color(115, 122, 138, 220);
            }
            else if (accent)
            {
                fill = hovered ? new Color(176, 126, 46, 255) : new Color(138, 96, 34, 245);
                border = hovered ? new Color(255, 224, 148, 255) : GoldBorder;
                textColor = Color.White;
            }
            else if (selected)
            {
                fill = hovered ? new Color(64, 88, 132, 250) : new Color(48, 68, 104, 245);
                border = GoldBorder;
                textColor = TextGold;
            }
            else
            {
                fill = hovered ? new Color(50, 60, 84, 245) : new Color(32, 39, 56, 235);
                border = hovered ? GoldBorder : SubtleBorder;
                textColor = hovered ? Color.White : TextPrimary;
            }

            DrawPanel(sb, rect, fill, border, hovered || selected ? 2.5f : 1.5f);
            DrawText(
                sb,
                label,
                new Vector2(rect.X + rect.Width * 0.5f, rect.Y + rect.Height * 0.5f),
                textColor,
                Fonts.Menu,
                fontScale,
                Justification.CENTER);
        }

        public static void DrawText(
            SpriteBatch sb,
            string text,
            Vector2 location,
            Color color,
            string fontName = null,
            float scale = 1f,
            Justification justification = Justification.LEFT,
            bool shadow = true)
        {
            if (string.IsNullOrEmpty(text) || !Fonts.IsInitialized)
            {
                return;
            }

            FontHandle handle = Fonts.GetFont(fontName ?? Fonts.Menu);
            SpriteFont spriteFont = handle.GetSpriteFont();
            if (spriteFont == null)
            {
                return;
            }

            // Allocate a fresh StringBuilder per queued draw command because Pyre replays RenderCommands on the render thread.
            var textBuf = new StringBuilder(text);
            Vector2 size = spriteFont.MeasureString(textBuf);
            Vector2 origin;
            switch (justification)
            {
                case Justification.CENTER:
                    origin = size * 0.5f;
                    break;
                case Justification.RIGHT:
                    origin = new Vector2(size.X, size.Y * 0.5f);
                    break;
                default:
                    origin = new Vector2(0f, size.Y * 0.5f);
                    break;
            }

            DrawManager.StringDrawable drawable = DrawManager.getStringDrawable();
            drawable.Font = spriteFont;
            drawable.Text = textBuf;
            drawable.Location = location;
            drawable.Origin = origin;
            drawable.Color = color;
            drawable.Scale = handle.FontSizeRatio * scale;
            drawable.ScreenSpace = true;

            if (shadow)
            {
                drawable.OutlineColor = new Color(0, 0, 0, 210);
                drawable.OutlineThickness = 1.25f;
            }

            DrawManager.DrawString(sb, drawable);
        }

        public static bool Contains(RectangleF rect, Vector2 pt)
        {
            return pt.X >= rect.X && pt.X <= rect.X + rect.Width &&
                   pt.Y >= rect.Y && pt.Y <= rect.Y + rect.Height;
        }
    }
}
