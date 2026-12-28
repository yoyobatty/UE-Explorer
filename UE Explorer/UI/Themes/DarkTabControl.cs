using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace UEExplorer.UI.Themes
{
    /// <summary>
    /// Draws the tabs of a tab control, because Windows only has light ones.
    /// </summary>
    internal static class DarkTabControl
    {
        private const ControlStyles PaintStyles =
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer;

        public static void Attach(TabControl tabControl, List<Action> undo)
        {
            SetPaintStyles(tabControl, true);
            tabControl.Paint += OnPaint;
            tabControl.HandleCreated += OnHandleCreated;
            undo.Add(() =>
            {
                tabControl.Paint -= OnPaint;
                tabControl.HandleCreated -= OnHandleCreated;
                SetPaintStyles(tabControl, false);
                SetArrowTheme(tabControl, "Explorer");
            });

            if (tabControl.IsHandleCreated)
            {
                OnHandleCreated(tabControl, EventArgs.Empty);
            }
        }

        /// The arrows that show up when there's no room for all tabs
        private static void SetArrowTheme(TabControl tabControl, string theme)
        {
            if (!tabControl.IsHandleCreated)
            {
                return;
            }

            var arrows = FindWindowEx(tabControl.Handle, IntPtr.Zero, "msctls_updown32", null);
            if (arrows != IntPtr.Zero)
            {
                Theme.SetWindowTheme(arrows, theme, null);
            }
        }

        private static void SetPaintStyles(TabControl tabControl, bool value) =>
            typeof(Control)
                .GetMethod("SetStyle", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(tabControl, new object[] { PaintStyles, value });

        // A control that paints itself doesn't pass its font on to Windows, and then the tabs get the wrong size.
        private static void OnHandleCreated(object sender, EventArgs e)
        {
            const int WM_SETFONT = 0x30;
            const int WM_FONTCHANGE = 0x1D;

            var tabControl = (TabControl)sender;
            SendMessage(tabControl.Handle, WM_SETFONT, tabControl.Font.ToHfont(), new IntPtr(1));
            SendMessage(tabControl.Handle, WM_FONTCHANGE, IntPtr.Zero, IntPtr.Zero);
        }

        private static void OnPaint(object sender, PaintEventArgs e)
        {
            var tabControl = (TabControl)sender;
            e.Graphics.Clear(Theme.DarkBack);

            SetArrowTheme(tabControl, "DarkMode_Explorer");

            using var border = new Pen(Theme.DarkBorder);
            using var selected = new SolidBrush(Theme.DarkButton);

            var page = tabControl.DisplayRectangle;
            page.Inflate(1, 1);
            e.Graphics.DrawRectangle(border, page);

            for (int i = 0; i < tabControl.TabCount; ++i)
            {
                var bounds = tabControl.GetTabRect(i);
                bool isSelected = i == tabControl.SelectedIndex;
                if (isSelected)
                {
                    e.Graphics.FillRectangle(selected, bounds);
                }

                e.Graphics.DrawRectangle(border, bounds);
                TextRenderer.DrawText(e.Graphics, tabControl.TabPages[i].Text, tabControl.Font, bounds,
                    isSelected ? Color.White : Theme.DarkMutedText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int message, IntPtr wParam, IntPtr lParam);
    }
}
