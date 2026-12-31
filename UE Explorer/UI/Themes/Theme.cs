using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using Microsoft.Win32;
using Storm.TabControl;
using UEExplorer.UI.Tabs;

namespace UEExplorer.UI.Themes
{
    /// <summary>
    /// Applies the dark theme to all controls. Restores the original colors when switching back.
    /// </summary>
    internal static class Theme
    {
        public static readonly Color DarkBack = Color.FromArgb(45, 45, 48);
        public static readonly Color DarkField = Color.FromArgb(30, 30, 30);
        public static readonly Color DarkButton = Color.FromArgb(63, 63, 70);
        public static readonly Color DarkBorder = Color.FromArgb(67, 67, 70);
        public static readonly Color DarkSelection = Color.FromArgb(9, 71, 113);
        public static readonly Color DarkText = Color.FromArgb(220, 220, 220);
        public static readonly Color DarkMutedText = Color.FromArgb(150, 150, 150);

        /// Callbacks to restore the original look of each control.
        private static readonly ConditionalWeakTable<Control, List<Action>> s_undo = new();

        private static readonly List<WeakReference<Control>> s_roots = new();
        private static readonly ToolStripProfessionalRenderer s_darkRenderer = new DarkToolStripRenderer();

        public static bool IsDark { get; private set; }

        public static Color Text => Pick(SystemColors.ControlText, DarkText);
        public static Color FaintText => Pick(SystemColors.ControlLight, Color.FromArgb(90, 90, 90));
        public static Color Border => Pick(Color.FromArgb(237, 237, 237), DarkBorder);
        public static Color Field => Pick(Color.White, DarkBack);

        public static Color Pick(Color light, Color dark) => IsDark ? dark : light;

        /// <summary>
        /// Checks if Windows uses the dark app mode. Used until the user picks a theme in the Tools menu.
        /// </summary>
        public static bool IsWindowsDark()
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is 0;
        }

        /// <summary>
        /// Must be called before creating the first window.
        /// </summary>
        public static void Initialize(bool isDark)
        {
            IsDark = isDark;
            UpdateApplication();
        }

        public static void Switch(bool isDark)
        {
            if (IsDark == isDark)
            {
                return;
            }

            IsDark = isDark;
            UpdateApplication();

            s_roots.RemoveAll(reference => !reference.TryGetTarget(out var root) || root.IsDisposed);
            foreach (var reference in s_roots.ToArray())
            {
                if (reference.TryGetTarget(out var root))
                {
                    Update(root);
                    root.Refresh();
                }
            }
        }

        /// <summary>
        /// Applies the theme to a window and to all controls that get added to it later.
        /// </summary>
        public static void Apply(Form form)
        {
            s_roots.Add(new WeakReference<Control>(form));
            Watch(form);
            Update(form);
        }

        private static void Watch(Control control)
        {
            control.ControlAdded += (_, e) =>
            {
                Watch(e.Control);
                if (IsDark)
                {
                    Update(e.Control);
                }
            };

            foreach (Control child in control.Controls)
            {
                Watch(child);
            }
        }

        private static void Update(Control control)
        {
            if (IsDark)
            {
                Darken(control);
            }
            else if (s_undo.TryGetValue(control, out var actions))
            {
                s_undo.Remove(control);
                for (int i = actions.Count - 1; i >= 0; --i)
                {
                    actions[i]();
                }
            }

            foreach (Control child in control.Controls.Cast<Control>().ToArray())
            {
                if (control is UpDownBase && child is TextBox)
                {
                    // Inherits its colors from the NumericUpDown
                    continue;
                }

                Update(child);
            }

            // Text boxes and combo boxes inside toolbars
            if (control is ToolStrip toolStrip)
            {
                foreach (var host in toolStrip.Items.OfType<ToolStripControlHost>())
                {
                    Update(host.Control);
                }
            }

            if (control is ElementHost { Child: TextEditorPanel editorPanel })
            {
                editorPanel.UpdateTheme();
            }
        }

        private static void Darken(Control control)
        {
            if (s_undo.TryGetValue(control, out _))
            {
                return;
            }

            var undo = new List<Action>();
            s_undo.Add(control, undo);

            var back = control.BackColor;
            var fore = control.ForeColor;
            // Most controls inherit the colors of their parent, which might already be dark
            bool hasOwnBack = IsPropertySet(control, nameof(Control.BackColor));
            bool hasOwnFore = IsPropertySet(control, nameof(Control.ForeColor));
            undo.Add(() =>
            {
                control.BackColor = hasOwnBack ? back : Color.Empty;
                control.ForeColor = hasOwnFore ? fore : Color.Empty;
            });

            // Transparent labels and panels
            if (back != Color.Transparent)
            {
                control.BackColor = DarkBack;
            }

            control.ForeColor = DarkText;

            switch (control)
            {
                case Form form:
                    WhenCreated(form, undo, SetTitleBar);
                    break;

                case TabStrip tabStrip:
                    DarkenTabStrip(tabStrip, undo);
                    break;

                case TabPage tabPage:
                    // Setting BackColor resets this
                    undo.Add(() => tabPage.UseVisualStyleBackColor = back == Color.Transparent);
                    tabPage.BackColor = DarkBack;
                    break;

                case TabControl tabControl:
                    DarkTabControl.Attach(tabControl, undo);
                    break;

                case ToolStrip { RenderMode: not ToolStripRenderMode.ManagerRenderMode } toolStrip:
                    var renderMode = toolStrip.RenderMode;
                    undo.Add(() => toolStrip.RenderMode = renderMode);
                    toolStrip.Renderer = s_darkRenderer;
                    break;

                case DataGridView grid:
                    DarkenGrid(grid, undo);
                    break;

                case TreeView treeView:
                    var lineColor = treeView.LineColor;
                    undo.Add(() => treeView.LineColor = lineColor);
                    treeView.LineColor = DarkMutedText;
                    treeView.BackColor = DarkField;
                    WhenCreated(treeView, undo, SetExplorerTheme);
                    break;

                case ComboBox comboBox:
                    comboBox.BackColor = DarkField;
                    WhenCreated(comboBox, undo, _ => SetWindowTheme(comboBox.Handle, IsDark ? "DarkMode_CFD" : "Explorer", null));
                    break;

                case TextBox { Multiline: false }:
                    control.BackColor = DarkField;
                    // This is the only border style that supports dark colors
                    WhenCreated(control, undo, _ => SetWindowTheme(control.Handle, IsDark ? "DarkMode_CFD" : "Explorer", null));
                    break;

                case TextBoxBase or ListBox or ListView or UpDownBase:
                    control.BackColor = DarkField;
                    WhenCreated(control, undo, SetExplorerTheme);
                    break;

                // Up and down buttons of a NumericUpDown
                case var _ when control.GetType().Name == "UpDownButtons":
                    control.Paint += PaintUpDownButtons;
                    undo.Add(() => control.Paint -= PaintUpDownButtons);
                    break;

                case ScrollBar:
                    WhenCreated(control, undo, SetExplorerTheme);
                    break;

                case LinkLabel linkLabel:
                    var linkColor = linkLabel.LinkColor;
                    undo.Add(() => linkLabel.LinkColor = linkColor);
                    linkLabel.LinkColor = Color.FromArgb(86, 156, 214);
                    break;

                case Button button:
                    var buttonStyle = button.FlatStyle;
                    var borderColor = button.FlatAppearance.BorderColor;
                    undo.Add(() =>
                    {
                        button.FlatAppearance.BorderColor = borderColor;
                        button.FlatStyle = buttonStyle;
                        button.UseVisualStyleBackColor = true;
                    });
                    button.FlatStyle = FlatStyle.Flat;
                    button.FlatAppearance.BorderColor = DarkBorder;
                    button.BackColor = DarkButton;
                    break;
            }
        }

        private static bool IsPropertySet(Control control, string name) =>
            TypeDescriptor.GetProperties(control)[name].ShouldSerializeValue(control);

        private static void DarkenTabStrip(TabStrip tabStrip, List<Action> undo)
        {
            var colors = typeof(TabStrip)
                .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(property => property.PropertyType == typeof(Color) && property.CanWrite && property.CanRead);
            foreach (var property in colors)
            {
                object value = property.GetValue(tabStrip);
                undo.Add(() => property.SetValue(tabStrip, value));
            }

            tabStrip.SelectedColorStart = DarkButton;
            tabStrip.SelectedColorEnd = DarkButton;
            tabStrip.SelectedBorderColor = DarkBorder;
            tabStrip.SelectedForeColor = Color.White;
            tabStrip.NormalColorStart = DarkBack;
            tabStrip.NormalColorEnd = DarkBack;
            tabStrip.NormalBorderColor = DarkBorder;
            tabStrip.NormalForeColor = DarkMutedText;
        }

        private static void DarkenGrid(DataGridView grid, List<Action> undo)
        {
            var background = grid.BackgroundColor;
            var gridColor = grid.GridColor;
            bool visualStyles = grid.EnableHeadersVisualStyles;
            var cells = grid.DefaultCellStyle;
            if (cells.ForeColor == DarkText)
            {
                // Inherited from the grid, which is already dark at this point
                cells.ForeColor = SystemColors.ControlText;
            }

            var columnHeaders = grid.ColumnHeadersDefaultCellStyle;
            var rowHeaders = grid.RowHeadersDefaultCellStyle;
            var columnBorder = grid.ColumnHeadersBorderStyle;
            var rowBorder = grid.RowHeadersBorderStyle;
            undo.Add(() =>
            {
                grid.BackgroundColor = background;
                grid.GridColor = gridColor;
                grid.EnableHeadersVisualStyles = visualStyles;
                grid.DefaultCellStyle = cells;
                grid.ColumnHeadersDefaultCellStyle = columnHeaders;
                grid.RowHeadersDefaultCellStyle = rowHeaders;
                grid.ColumnHeadersBorderStyle = columnBorder;
                grid.RowHeadersBorderStyle = rowBorder;
            });

            grid.BackgroundColor = DarkField;
            grid.GridColor = DarkBorder;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            grid.RowHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
            grid.DefaultCellStyle = GetDarkStyle(cells, DarkField);
            grid.ColumnHeadersDefaultCellStyle = GetDarkStyle(columnHeaders, DarkBack);
            grid.RowHeadersDefaultCellStyle = GetDarkStyle(rowHeaders, DarkBack);

            static DataGridViewCellStyle GetDarkStyle(DataGridViewCellStyle style, Color back) => new(style)
            {
                BackColor = back,
                ForeColor = DarkText,
                SelectionBackColor = DarkSelection,
                SelectionForeColor = Color.White
            };
        }

        private static void PaintUpDownButtons(object sender, PaintEventArgs e)
        {
            var bounds = ((Control)sender).ClientRectangle;
            e.Graphics.Clear(DarkButton);

            using var arrow = new SolidBrush(DarkText);
            using var border = new Pen(DarkBorder);
            int middle = bounds.Height / 2;
            int center = bounds.Width / 2;
            int top = middle / 2;
            int bottom = middle + (bounds.Height - middle) / 2;
            e.Graphics.FillPolygon(arrow, new Point[] { new(center - 3, top + 2), new(center + 4, top + 2), new(center, top - 2) });
            e.Graphics.FillPolygon(arrow, new Point[] { new(center - 3, bottom - 1), new(center + 4, bottom - 1), new(center, bottom + 3) });
            e.Graphics.DrawLine(border, 0, middle, bounds.Width, middle);
        }

        private static void UpdateApplication()
        {
            if (IsDark)
            {
                ToolStripManager.Renderer = s_darkRenderer;
            }
            else
            {
                ToolStripManager.RenderMode = ToolStripManagerRenderMode.Professional;
            }

            // Undocumented uxtheme call to enable dark scroll bars
            if (Environment.OSVersion.Version.Build >= 18362)
            {
                try
                {
                    SetPreferredAppMode(IsDark ? 2 : 0);
                }
                catch (EntryPointNotFoundException)
                {
                }
            }
        }

        private static void WhenCreated(Control control, List<Action> undo, Action<Control> action)
        {
            void OnHandleCreated(object sender, EventArgs e) => action(control);

            control.HandleCreated += OnHandleCreated;
            undo.Add(() =>
            {
                control.HandleCreated -= OnHandleCreated;
                if (control.IsHandleCreated)
                {
                    action(control);
                }
            });

            if (control.IsHandleCreated)
            {
                action(control);
            }
        }

        public static void SetExplorerTheme(Control control) =>
            SetWindowTheme(control.Handle, IsDark ? "DarkMode_Explorer" : "Explorer", null);

        private static void SetTitleBar(Control control)
        {
            const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

            int isDark = IsDark ? 1 : 0;
            DwmSetWindowAttribute(control.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref isDark, sizeof(int));
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        internal static extern int SetWindowTheme(IntPtr hWnd, string subAppName, string? subIdList);

        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        private static extern int SetPreferredAppMode(int mode);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
    }
}
