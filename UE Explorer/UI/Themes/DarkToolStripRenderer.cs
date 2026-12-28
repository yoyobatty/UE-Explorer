using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace UEExplorer.UI.Themes
{
    internal sealed class DarkToolStripRenderer : ToolStripProfessionalRenderer
    {
        private readonly ConditionalWeakTable<Image, Image> _icons = new();

        public DarkToolStripRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            // Some of the items have their own text color, all of them are too dark.
            e.TextColor = e.Item.Enabled ? Theme.DarkText : Color.FromArgb(110, 110, 110);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.DarkText;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e)
        {
            if (e.Image != null)
            {
                e = new ToolStripItemImageRenderEventArgs(e.Graphics, e.Item, _icons.GetValue(e.Image, GetVisibleIcon),
                    e.ImageRectangle);
            }

            base.OnRenderItemImage(e);
        }

        /// <summary>
        /// Black icons can't be seen on a dark tool bar, so those are inverted.
        /// </summary>
        private static Image GetVisibleIcon(Image image)
        {
            using var pixels = new Bitmap(image);
            for (int y = 0; y < pixels.Height; ++y)
            {
                for (int x = 0; x < pixels.Width; ++x)
                {
                    var color = pixels.GetPixel(x, y);
                    if (color.A > 64 && color.GetBrightness() > 0.4f)
                    {
                        return image;
                    }
                }
            }

            var inverted = new Bitmap(image.Width, image.Height);
            using var graphics = Graphics.FromImage(inverted);
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix
            {
                Matrix00 = -1, Matrix11 = -1, Matrix22 = -1,
                Matrix40 = 1, Matrix41 = 1, Matrix42 = 1
            });
            graphics.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height), 0, 0, image.Width, image.Height,
                GraphicsUnit.Pixel, attributes);
            return inverted;
        }

        private sealed class DarkColorTable : ProfessionalColorTable
        {
            private static readonly Color Back = Theme.DarkBack;
            private static readonly Color Hover = Color.FromArgb(62, 62, 66);
            private static readonly Color Menu = Color.FromArgb(37, 37, 38);

            public DarkColorTable() => UseSystemColors = false;

            public override Color MenuStripGradientBegin => Back;
            public override Color MenuStripGradientEnd => Back;
            public override Color MenuItemSelected => Hover;
            public override Color MenuItemBorder => Hover;
            public override Color MenuItemSelectedGradientBegin => Hover;
            public override Color MenuItemSelectedGradientEnd => Hover;
            public override Color MenuItemPressedGradientBegin => Menu;
            public override Color MenuItemPressedGradientMiddle => Menu;
            public override Color MenuItemPressedGradientEnd => Menu;
            public override Color MenuBorder => Theme.DarkBorder;
            public override Color ToolStripDropDownBackground => Menu;
            public override Color ImageMarginGradientBegin => Menu;
            public override Color ImageMarginGradientMiddle => Menu;
            public override Color ImageMarginGradientEnd => Menu;
            public override Color SeparatorDark => Theme.DarkBorder;
            public override Color SeparatorLight => Color.Transparent;
            public override Color ToolStripBorder => Back;
            public override Color ToolStripGradientBegin => Back;
            public override Color ToolStripGradientMiddle => Back;
            public override Color ToolStripGradientEnd => Back;
            public override Color ToolStripContentPanelGradientBegin => Back;
            public override Color ToolStripContentPanelGradientEnd => Back;
            public override Color ToolStripPanelGradientBegin => Back;
            public override Color ToolStripPanelGradientEnd => Back;
            public override Color StatusStripGradientBegin => Back;
            public override Color StatusStripGradientEnd => Back;
            public override Color GripDark => Theme.DarkBorder;
            public override Color GripLight => Back;
            public override Color OverflowButtonGradientBegin => Hover;
            public override Color OverflowButtonGradientMiddle => Hover;
            public override Color OverflowButtonGradientEnd => Hover;
            public override Color ButtonSelectedBorder => Theme.DarkBorder;
            public override Color ButtonSelectedGradientBegin => Hover;
            public override Color ButtonSelectedGradientMiddle => Hover;
            public override Color ButtonSelectedGradientEnd => Hover;
            public override Color ButtonPressedBorder => Theme.DarkBorder;
            public override Color ButtonPressedGradientBegin => Theme.DarkSelection;
            public override Color ButtonPressedGradientMiddle => Theme.DarkSelection;
            public override Color ButtonPressedGradientEnd => Theme.DarkSelection;
            public override Color ButtonCheckedGradientBegin => Theme.DarkSelection;
            public override Color ButtonCheckedGradientMiddle => Theme.DarkSelection;
            public override Color ButtonCheckedGradientEnd => Theme.DarkSelection;
            public override Color CheckBackground => Color.FromArgb(0, 122, 204);
            public override Color CheckSelectedBackground => Color.FromArgb(28, 151, 234);
            public override Color CheckPressedBackground => Color.FromArgb(28, 151, 234);
        }
    }
}
