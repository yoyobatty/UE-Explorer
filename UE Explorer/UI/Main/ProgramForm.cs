using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;
using Storm.TabControl;
using UEExplorer.Properties;
using UEExplorer.UI.Forms;
using UEExplorer.UI.Themes;
using OpenFileDialog = System.Windows.Forms.OpenFileDialog;

namespace UEExplorer.UI
{
    using Development;
    using Dialogs;
    using Tabs;
    using UELib;

    public partial class ProgramForm : Form
    {
        public TabsCollection Tabs;

        internal ProgramForm()
        {
            InitializeComponent();

            WindowState = Settings.Default.WindowState;
            Size = Settings.Default.WindowSize;
            Location = GetVisibleLocation(Settings.Default.WindowLocation, Size);
        }

        /// <summary>
        /// A window can't be reached when it was last closed on a screen that's gone.
        /// </summary>
        internal static Point GetVisibleLocation(Point location, Size size)
        {
            var titleBar = new Rectangle(location.X, location.Y, size.Width, SystemInformation.CaptionHeight);
            foreach (var screen in Screen.AllScreens)
            {
                var visible = Rectangle.Intersect(screen.WorkingArea, titleBar);
                if (visible is { Width: >= 100, Height: > 0 })
                {
                    return location;
                }
            }

            return Screen.PrimaryScreen.WorkingArea.Location;
        }

        public static string Version => Assembly.GetExecutingAssembly().GetName().Version.ToString();

        private void ProgramForm_Load(object sender, EventArgs e)
        {
            InitializeConfig();
            InitializeUI();

            Tabs = new TabsCollection(TabComponentsStrip);
            Tabs.InsertTab(typeof(UC_Default), Resources.Homepage);

            string[] args = Environment.GetCommandLineArgs();
            for (int i = 1; i < args.Length; ++i)
            {
                if (!File.Exists(args[i]))
                {
                    continue;
                }

                string filePath = args[i];
                BeginInvoke((MethodInvoker)(() => LoadFromFile(filePath)));
            }
        }

        private void InitializeUI()
        {
            ProgressStatus.Status = progressStatusLabel;
            ProgressStatus.Loading = loadingProgressBar;

            Text = Application.ProductName;

            nativeTableDropDownButton.Text = Program.Options.NTLPath;
            platformMenuItem.Text = Program.Options.Platform;

            AddToolsOption("&Dark Mode", Theme.IsDark, isChecked =>
            {
                Program.Options.DarkMode = isChecked;
                Theme.Switch(isChecked);
            });
            AddToolsOption("Show Decompiler &Notes", Program.Options.bShowDecompilerNotes, isChecked =>
            {
                Program.Options.bShowDecompilerNotes = isChecked;
                UnrealConfig.ShowDecompilerNotes = isChecked;
            }).ToolTipText = "Adds comments with the position in the bytecode, e.g. // End:0x00";
            AddToolsOption("Show &Original Source", Program.Options.bShowOriginalSource, isChecked =>
            {
                Program.Options.bShowOriginalSource = isChecked;
                foreach (var explorer in Tabs.GetTabs<UC_PackageExplorer>())
                {
                    explorer.RefreshClass();
                }
            }).ToolTipText = "Shows the source that a class was compiled from, if the package has it. Decompiles the class if not.";
            Theme.Apply(this);
#if DEBUG
            cacheExtractorMenuItem.Enabled = true;
#endif
        }

        private ToolStripMenuItem AddToolsOption(string text, bool isChecked, Action<bool> onChanged)
        {
            var item = new ToolStripMenuItem(text) { Checked = isChecked, CheckOnClick = true };
            item.CheckedChanged += (_, _) =>
            {
                onChanged(item.Checked);
                Program.SaveConfig();
            };
            toolsMenuItem.DropDownItems.Add(item);

            return item;
        }

        private void PushRecentOpenedFile(string filePath)
        {
            var filePaths = UserHistory.Default.RecentFiles;
            // If we have one already, we'd like to move it to the most recent.
            filePaths.Remove(filePath);
            filePaths.Add(filePath);
            if (filePaths.Count > 15)
            {
                filePaths.RemoveAt(0);
            }

            mostRecentMenuItem.Enabled = true;
            UserHistory.Default.Save();
        }

        private void InitializeConfig()
        {
            Program.LoadConfig();
            Theme.Initialize(Program.Options.DarkMode ?? Theme.IsWindowsDark());
        }

        private void InitializeExtensions()
        {
            string extensionsPath = Path.Combine(Application.StartupPath, "Extensions");
            if (!Directory.Exists(extensionsPath))
            {
                return;
            }

            string[] files = Directory.GetFiles(extensionsPath);
            foreach (string file in files)
            {
                if (Path.GetExtension(file) != ".dll")
                {
                    continue;
                }

                try
                {
                    var assembly = Assembly.LoadFile(file);
                    var types = assembly.GetExportedTypes();
                    foreach (var t in types)
                    {
                        var i = t.GetInterface("IExtension");
                        if (i == null)
                        {
                            continue;
                        }

                        var ext = (IExtension)Activator.CreateInstance(t);
                        ext.Initialize(this);

                        var extensionTitleAttribute = t
                            .GetCustomAttribute<ExtensionTitleAttribute>(false);
                        if (extensionTitleAttribute == null)
                        {
                            throw new NotSupportedException("Missing ExtensionTitleAttribute on extension class");
                        }

                        string extensionName = extensionTitleAttribute.Title;
                        var item = menuItem13.DropDownItems.Add(extensionName);
                        item.Click += ext.OnActivate;
                    }
                }
                catch (Exception exception)
                {
                    var item = menuItem13.DropDownItems.Add(Path.GetFileNameWithoutExtension(file));
                    item.Enabled = false;
                    item.ToolTipText = exception.Message;
                }
            }

            if (files.Length > 0)
            {
                menuItem13.Enabled = true;
            }
        }

        private void NativeTableDropDownButton_DropDownOpening(object sender, EventArgs e)
        {
            // Rebuild it, to reflect the changes made to the current directory of NTL files.
            nativeTableDropDownButton.DropDown.Items.Clear();
            foreach (string filePath in UC_Options.GetNativeTables())
            {
                nativeTableDropDownButton.DropDown.Items.Add(Path.GetFileNameWithoutExtension(filePath));
            }

            // In case it got changed!
            nativeTableDropDownButton.Text = Program.Options.NTLPath;
        }

        private void NativeTableDropDownButton_DropDownItemClicked(object sender, ToolStripItemClickedEventArgs e)
        {
            nativeTableDropDownButton.Text = e.ClickedItem.Text;

            Program.Options.NTLPath = nativeTableDropDownButton.Text;
            Program.SaveConfig();
        }

        private void ToolsMenuItem_DropDownOpening(object sender, EventArgs e)
        {
            toggleFilesAssociationMenuItem.Checked = Program.AreFileTypesRegistered();

            if (menuItem13.Enabled)
            {
                return;
            }

            InitializeExtensions();
        }

        public void LoadFromFile(string filePath)
        {
            filePath = Path.GetFullPath(filePath);
            if (Tabs.GetTab(filePath) is { } openTab)
            {
                TabComponentsStrip.SelectedItem = openTab;
                return;
            }

            PushRecentOpenedFile(filePath);
            switch (Path.GetExtension(filePath).ToLowerInvariant())
            {
                case ".uc":
                case ".uci":
                    var classFileTab = new UC_UClassFile();
                    Tabs.AddTab(classFileTab, Path.GetFileName(filePath), filePath);

                    classFileTab.FileName = filePath;
                    classFileTab.PostInitialize();

                    break;

                default:
                    var packageExplorer = new UC_PackageExplorer();
                    Tabs.AddTab(packageExplorer, Path.GetFileName(filePath), filePath);

                    packageExplorer.FileName = filePath;
                    BeginInvoke((MethodInvoker)(() => OpenPackage(packageExplorer, filePath)));

                    break;
            }
        }

        private void OpenPackage(UC_PackageExplorer packageExplorer, string filePath)
        {
            try
            {
                packageExplorer.InitializeFromFile(filePath);
            }
            catch (Exception exception)
            {
                // There's nothing to see in the tab of a package that didn't open.
                if (packageExplorer.Parent is TabStripItem tab)
                {
                    Tabs.CloseTab(tab);
                }

                var cause = exception.GetBaseException();
                if (cause is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    MessageBox.Show(this, $"Couldn't open {filePath}\r\n\r\n{cause.Message}",
                        Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                ExceptionDialog.Show("Couldn't open " + filePath, exception);
            }
        }

        private void DonateMenuItem_Click(object sender, EventArgs e) => Process.Start(Program.Donate_URL);

        private void CheckForUpdatesMenuItem_Click(object sender, EventArgs e)
        {
            // The updater of the original would replace this version with the original one.
            Process.Start(Program.Fork_URL + "releases");
        }

        private void OptionsMenuItem_Click(object sender, EventArgs e) =>
            Tabs.InsertTab(typeof(UC_Options), Resources.Options);

        private void ForumMenuItem_Click(object sender, EventArgs e) => Process.Start(Program.Forum_URL);

        private void WebMenuItem_Click(object sender, EventArgs e) => Process.Start(Program.WEBSITE_URL);

        private void platformMenuItem_DropDownItemClicked(object sender, ToolStripItemClickedEventArgs e)
        {
            platformMenuItem.Text = e.ClickedItem.Text;
            Program.Options.Platform = platformMenuItem.Text;
            Program.SaveConfig();
        }

        private void ContactMenuItem_Click(object sender, EventArgs e) => Process.Start(Program.Contact_URL);

        private void OpenHomeButton_Click(object sender, EventArgs e) =>
            Tabs.InsertTab(typeof(UC_Default), Resources.Homepage);

        private void SocialMenuItem_Click(object sender, EventArgs e) =>
            Process.Start("https://www.facebook.com/UE.Explorer");

        private void OnClosed(object sender, FormClosedEventArgs e) => Program.LogManager.EndLogStream();

        private void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (WindowState != FormWindowState.Normal)
            {
                Settings.Default.WindowLocation = RestoreBounds.Location;
                Settings.Default.WindowSize = RestoreBounds.Size;
            }
            else
            {
                Settings.Default.WindowLocation = Location;
                Settings.Default.WindowSize = Size;
            }

            Settings.Default.WindowState =
                WindowState == FormWindowState.Minimized ? FormWindowState.Normal : WindowState;
            Settings.Default.Save();
        }

        /// <summary>
        ///     Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ProgressStatus.Dispose();
                components?.Dispose();

                if (Tabs != null)
                {
                    Tabs.Dispose();
                    Tabs = null;
                }
            }

            base.Dispose(disposing);
        }

        private void ReportAnIssue(object sender, EventArgs e) =>
            Process.Start(Program.Fork_URL + "issues");

        private void AboutMenuItem_Click(object sender, EventArgs e)
        {
            using (var about = new AboutDialog())
            {
                about.ShowDialog();
            }
        }

        private void OpenFileMenuItem_Click(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog())
            {
                ofd.DefaultExt = "u";
                ofd.Filter = UnrealExtensions.FormatUnrealExtensionsAsFilter();
                ofd.FilterIndex = 1;
                ofd.Title = Resources.Open_File;
                ofd.Multiselect = true;

                if (ofd.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                foreach (string filePath in ofd.FileNames)
                {
                    BeginInvoke((MethodInvoker)(() => LoadFromFile(filePath)));
                }
            }
        }

        private void ColorGeneratorMenuItem_Click(object sender, EventArgs e)
        {
            // open a tool dialog!
            var cgf = new ColorGeneratorForm();
            cgf.Show();
        }

        private void CacheExtractorMenuItem_Click(object sender, EventArgs e) =>
            Tabs.InsertTab(typeof(UC_CacheExtractor), Resources.ProgramForm_Cache_Extractor);

        private void TabComponentsStrip_TabStripItemClosing(TabStripItemClosingEventArgs e) => e.Item.Dispose();

        private void TabComponentsStrip_TabStripItemClosed(object sender, EventArgs e)
        {
            //TabComponentsStrip.Visible = TabComponentsStrip.Items.Count > 0;
            //openHomeButton.Visible = !TabComponentsStrip.Visible;
        }

        private void ExitMenuItem_Click(object sender, EventArgs e) => Application.Exit();

        private void ToggleFilesAssociationMenuItem_Click(object sender, EventArgs e)
        {
            if (!toggleFilesAssociationMenuItem.Checked)
            {
                MessageBox.Show(
                    Resources.RegistryWarning,
                    Resources.Warning,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning
                );
            }

            try
            {
                Program.ToggleRegisterFileTypes(toggleFilesAssociationMenuItem.Checked);
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException)
            {
                MessageBox.Show(this, "Windows only lets an administrator change this. " +
                    "Close the program, right click it, pick \"Run as administrator\" and try again.",
                    Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ProgramForm_DragOver(object sender, DragEventArgs e) =>
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Link
                : DragDropEffects.None;

        private void ProgramForm_DragEnter(object sender, DragEventArgs e) =>
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Link
                : DragDropEffects.None;

        private void ProgramForm_DragDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }

            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            foreach (string filePath in files)
            {
                // Not a folder. Any kind of file goes, like in the open dialog.
                if (File.Exists(filePath))
                {
                    BeginInvoke((MethodInvoker)(() => LoadFromFile(filePath)));
                }
            }
        }

        private void SaveFileToolMenu(object sender, EventArgs e) => Tabs.SelectedComponent?.TabSave();

        private void FindMenuItem_Click(object sender, EventArgs e) => Tabs.SelectedComponent?.TabFind();

        private void fileMenuItem_DropDownOpening(object sender, EventArgs e)
        {
            var filePaths = UserHistory.Default.RecentFiles;
            mostRecentMenuItem.Enabled = filePaths.Count > 0;
            if (mostRecentMenuItem.Enabled)
            {
                mostRecentMenuItem.DropDownItems.Add("PLACEHOLDER");
            }
        }

        private void mostRecentMenuItem_DropDownOpening(object sender, EventArgs e)
        {
            var filePaths = UserHistory.Default.RecentFiles;

            // Rebuild all items
            mostRecentMenuItem.DropDownItems.Clear();
            for (int i = filePaths.Count - 1; i >= 0; --i)
            {
                if (filePaths[i] == string.Empty)
                {
                    filePaths.RemoveAt(i);
                    continue;
                }

                var itemText =
                    $"{filePaths.Count - i} {Path.GetFileName(filePaths[i])} ({Path.GetDirectoryName(filePaths[i])})";
                var item = mostRecentMenuItem.DropDownItems.Add(itemText);
                item.Tag = filePaths[i];
            }
        }

        private void mostRecentMenuItem_DropDownItemClicked(object sender, ToolStripItemClickedEventArgs e)
        {
            string filePath = e.ClickedItem.Tag as string;
            if (!File.Exists(filePath))
            {
                var filePaths = UserHistory.Default.RecentFiles;
                filePaths.Remove(filePath);
                UserHistory.Default.Save();
                MessageBox.Show(this, "This file doesn't exist anymore:\r\n" + filePath,
                    Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Unshift to the top
            BeginInvoke((MethodInvoker)(() => LoadFromFile(filePath)));
        }

        // Temporary solution for 1.4.2
        private void TabComponentsStrip_TabStripItemMouseEnter(TabStripItemMouseEventArgs e)
        {
            if (tabsToolTip.Active)
            {
                return;
            }

            tabsToolTip.Active = true;
            var r = e.Item.RectangleToClient(e.Item.ClientRectangle);
            tabsToolTip.Show(e.Item.Name, e.Item, r.X, r.Y);
        }

        // Temporary solution for 1.4.2
        private void TabComponentsStrip_TabStripItemMouseLeave(TabStripItemMouseEventArgs e)
        {
            tabsToolTip.Active = false;
            tabsToolTip.Hide(e.Item);
        }

        // Temporary solution for 1.4.2
        private void openInFileExplorerToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var tabItem = TabComponentsStrip.SelectedItem;
            var displayControl = tabItem?.Controls[0];
            if (displayControl is UC_PackageExplorer packageExplorer)
            {
                string filePath = packageExplorer.FileName;

                BeginInvoke((MethodInvoker)(() =>
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer", Arguments = $"/select, \"{filePath}\""
                    });
                }));
            }
        }

        // Temporary solution for 1.4.2
        private void tabsContextMenuStrip_Opening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            openInFileExplorerToolStripMenuItem.Enabled = false;

            var tabItem = TabComponentsStrip.SelectedItem;
            var displayControl = tabItem?.Controls[0];
            if (displayControl is UC_PackageExplorer)
            {
                openInFileExplorerToolStripMenuItem.Enabled = true;
            }
        }
    }

    public static class ProgressStatus
    {
        public static ToolStripProgressBar Loading;
        public static ToolStripStatusLabel Status;

        private static string _SavedStatus;

        public static void Dispose()
        {
            if (Loading != null)
            {
                Loading.Dispose();
                Loading = null;
            }

            if (Status != null)
            {
                Status.Dispose();
                Status = null;
            }
        }

        public static void SetStatus(string status)
        {
            // Disposed?
            if (Status == null)
            {
                return;
            }

            Status.Text = status;
            Status.Owner.Refresh();
        }

        public static void Reset()
        {
            ResetStatus();
            ResetValue();
        }

        public static void ResetStatus() => SetStatus(_SavedStatus);

        public static void SaveStatus() => _SavedStatus = Status.Text;

        public static void IncrementValue() => ++Loading.Value;

        public static void ResetValue()
        {
            if (Loading == null)
            {
                return;
            }

            Loading.Visible = false;
            Loading.Value = 0;
        }

        public static int GetProgress() => Loading.Value;

        public static void SetMaxProgress(int max) => Loading.Maximum = max;
    }
}
