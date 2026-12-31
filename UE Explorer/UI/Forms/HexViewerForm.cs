using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;
using UEExplorer.Properties;
using UELib;
using UELib.Core;

namespace UEExplorer.UI.Forms
{
    public partial class HexViewerForm : Form
    {
        private readonly string _PackagePath;

        /// Destination path for modified compressed packages.
        private string? _UnpackedPath;

        private string _FilePath => _UnpackedPath ?? _PackagePath;

        private HexViewerForm()
        {
            InitializeComponent();
            Themes.Theme.Apply( this );

            editToolStripMenuItem.ForeColor = Themes.Theme.Pick(editToolStripMenuItem.ForeColor, System.Drawing.Color.FromArgb(240, 110, 110));

            WindowState = Settings.Default.HexViewerState;
            Size = Settings.Default.HexViewerSize;
            Location = ProgramForm.GetVisibleLocation(Settings.Default.HexViewerLocation, Size);
            ViewASCIIItem.Checked = Settings.Default.HexViewer_ViewASCII;
            ViewByteItem.Checked = Settings.Default.HexViewer_ViewByte;
        }

        public HexViewerForm(IBuffered target, string filePath) : this()
        {
            if (target == null)
            {
                throw new NullReferenceException("No target for HexViewDialog()");
            }

            _PackagePath = filePath;

            HexPanel.OffsetChangedEvent += (selectedOffset, selectionLength) =>
            {
                int targetPosition = target.GetBufferPosition();
                positionToolStripStatusLabel.Text = $@"0x{targetPosition:X}:{targetPosition + (selectedOffset + selectionLength - 1):X}";

                selectionToolStripStatusLabel.Visible = selectedOffset != -1;
                selectionToolStripStatusLabel.Text = $@"0x{selectedOffset:X}:{selectedOffset + (selectionLength - 1):X} (0x{selectionLength:X} | {selectionLength})";
            };

            HexPanel.BufferModifiedEvent += () =>
            {
                SaveItem.Enabled = true;
            };

            HexPanel.TargetChangedEvent += (_, newTarget) =>
            {
                Text = $@"{Text} - {newTarget.GetBufferId()}";

                SizeLabel.Text = $@"0x{newTarget.GetBufferSize():X}";

                // The data of encrypted and big endian packages does not match the file contents
                var stream = newTarget.GetBuffer() as UPackageStream;
                bool canEdit = newTarget is not UnrealPackage && stream is { Decoder: null, BigEndianCode: false };
                ImportBinaryItem.Enabled = canEdit;
                HexPanel.CanEdit = canEdit;

                // External tools can't use these offsets if the package is compressed
                openInToolStripMenuItem.Enabled = stream?.IsDecompressed != true;
            };

            HexPanel.SetHexData(target);
        }

        private void HexViewerForm_Load(object sender, EventArgs e)
        {
        }

        private void HexViewDialog_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (SaveItem.Enabled)
            {
                var result = MessageBox.Show(this, "You have changes that aren't saved. Save them to the package?",
                    Resources.SAVE_QUESTION, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
                if (result == DialogResult.Cancel || (result == DialogResult.Yes && !SaveBuffer()))
                {
                    e.Cancel = true;
                    return;
                }
            }

            if (WindowState != FormWindowState.Normal)
            {
                Settings.Default.HexViewerLocation = RestoreBounds.Location;
                Settings.Default.HexViewerSize = RestoreBounds.Size;
            }
            else
            {
                Settings.Default.HexViewerLocation = Location;
                Settings.Default.HexViewerSize = Size;
            }

            Settings.Default.HexViewerState = WindowState == FormWindowState.Minimized
                ? FormWindowState.Normal
                : WindowState;
            Settings.Default.Save();
        }

        private void ViewASCIIToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            HexPanel.DrawASCII = !HexPanel.DrawASCII;
            Settings.Default.HexViewer_ViewASCII = HexPanel.DrawASCII;
            Settings.Default.Save();
        }

        private void ViewByteToolStripMenuItem_CheckedChanged(object sender, EventArgs e)
        {
            HexPanel.DrawByte = !HexPanel.DrawByte;
            Settings.Default.HexViewer_ViewByte = HexPanel.DrawByte;
            Settings.Default.Save();
        }

        private void CopyToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Clipboard.SetText(BitConverter.ToString(HexPanel.Buffer).Replace('-', ' '));
        }

        private void CopyAsViewToolStripMenuItem_Click(object sender, EventArgs e)
        {
            const int firstColumnWidth = 8;
            const int secondColumnWidth = 32;
            const int thirdColumnWidth = 16;
            const string columnMargin = "  ";
            const string byteValueWidth = "  ";
            const char charValueWidth = ' ';
            const char valueMargin = ' ';
            const int columnWidth = 16;

            byte[] buffer = HexPanel.Buffer;
            var input = new StringBuilder();
            input.Append(Resources.HexView_Offset.PadRight(firstColumnWidth, valueMargin) + columnMargin
                + "0  1  2  3  4  5  6  7  8  9  A  B  C  D  E  F ".PadRight(secondColumnWidth, valueMargin) +
                columnMargin
                + "0 1 2 3 4 5 6 7 8 9 A B C D E F ".PadRight(thirdColumnWidth, valueMargin)
                + "\r\n");

            var lines = (int)Math.Ceiling((double)buffer.Length / columnWidth);
            for (var i = 0; i < lines; ++i)
            {
                input.Append($"\r\n{i * columnWidth:X8}" + columnMargin);
                for (var j = 0; j < columnWidth; ++j)
                {
                    int index = i * columnWidth + j;
                    if (index >= buffer.Length)
                    {
                        input.Append(byteValueWidth);
                    }
                    else
                    {
                        input.Append($"{buffer[index]:X2}");
                    }

                    if (j < columnWidth - 1)
                    {
                        input.Append(valueMargin);
                    }
                }

                input.Append(columnMargin);

                for (var j = 0; j < columnWidth; ++j)
                {
                    int index = i * columnWidth + j;
                    if (index >= buffer.Length)
                    {
                        input.Append(charValueWidth);
                    }
                    else
                    {
                        input.Append(HexViewerControl.FilterByte(buffer[index]));
                    }

                    if (j < columnWidth - 1)
                    {
                        input.Append(valueMargin);
                    }
                }
            }

            Clipboard.SetText(input.ToString());
        }

        private void ExportBinaryFileToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var fsd = new SaveFileDialog { FileName = HexPanel.Target.GetBufferId() };
            if (fsd.ShowDialog() == DialogResult.OK)
            {
                File.WriteAllBytes(fsd.FileName, HexPanel.Buffer);
            }
        }

        private void ImportBinaryFileToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var target = HexPanel.Target;
            var osd = new OpenFileDialog { FileName = target.GetBufferId() };
            if (osd.ShowDialog() != DialogResult.OK)
            {
                return;
            }

            byte[] buffer = File.ReadAllBytes(osd.FileName);
            if (buffer.Length != HexPanel.Buffer.Length)
            {
                MessageBox.Show(Resources.CANNOT_IMPORT_BINARY_NOTEQUAL_LENGTH);
                return;
            }

            HexPanel.ReplaceBuffer(buffer);
            SaveItem.Enabled = true;

            var result = MessageBox.Show(
                Resources.SAVE_QUESTION_WARNING,
                Resources.SAVE_QUESTION,
                MessageBoxButtons.YesNo
            );
            if (result == DialogResult.Yes && SaveBuffer())
            {
                ReloadObject();
            }
        }

        private void SaveModificationsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            SaveBuffer();
        }

        private bool SaveBuffer()
        {
            if (!ReplaceBuffer(HexPanel.Target, HexPanel.Buffer))
            {
                return false;
            }

            HexPanel.ClearModifiedCells();
            SaveItem.Enabled = false;
            return true;
        }

        private void ReloadPackageToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ReloadPackage();
        }

        private void RedeserializeObjectOnlyUseAtOwnRiskToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ReloadObject();
            SaveItem.Enabled = false;
        }

        private void ReloadObject()
        {
            try
            {
                if (HexPanel.Target is UObject obj)
                {
                    obj.Load();
                    HexPanel.Reload();
                }
            }
            catch (Exception e)
            {
                MessageBox.Show(string.Format(Resources.COULDNT_RELOAD_OBJECT, e), Resources.Error,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void ReloadPackage()
        {
            var owner = (ProgramForm)Owner;
            string path = _FilePath;

            // Prompt for unsaved changes first
            Close();
            if (!IsDisposed)
            {
                return;
            }

            // TEMP: Hacky solution
            var tab = owner.Tabs.GetTab(path);
            if (tab != null)
            {
                owner.Tabs.CloseTab(tab);
            }
            owner.LoadFromFile(path);
        }

        /// <summary>
        /// We can't modify compressed packages in place, so ask where to save the decompressed copy.
        /// </summary>
        private bool SaveUnpackedCopy(UPackageStream stream)
        {
            MessageBox.Show(this,
                "This package is compressed, so your changes go in an unpacked copy of it. " +
                "Games can load that one too if it has the same file name.",
                Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);

            using var dialog = new SaveFileDialog
            {
                Title = "Save the unpacked package",
                FileName = Path.GetFileName(_PackagePath),
                Filter = "Unreal package|*" + Path.GetExtension(_PackagePath) + "|All files|*.*"
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                return false;
            }

            stream.SaveDecompressed(dialog.FileName);
            _UnpackedPath = dialog.FileName;
            openInToolStripMenuItem.Enabled = true;
            return true;
        }

        private bool ReplaceBuffer(IBuffered target, byte[] newBuffer)
        {
            var stream = (UPackageStream)target.GetBuffer();

            try
            {
                if (stream.IsDecompressed && _UnpackedPath == null && !SaveUnpackedCopy(stream))
                {
                    return false;
                }

                // The package is open in the main window as well
                using var fileStream = new FileStream(_FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                fileStream.Seek(target.GetBufferPosition(), SeekOrigin.Begin);
                fileStream.Write(newBuffer, 0, newBuffer.Length);
                fileStream.Flush();
                stream.Refresh(target.GetBufferPosition(), newBuffer);

                return true;
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, string.Format(Resources.COULDNT_SAVE_EXCEPTION, exc.Message));
            }

            return false;
        }

        private void HelpToolStripMenuItem_Click(object sender, EventArgs e)
        {
            FAQControl.Visible = !FAQControl.Visible;
        }

        private void CopyAddressToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Clipboard.SetText($"0x{HexPanel.Target.GetBufferPosition():X8}");
        }

        private void CopySizeInHexToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Clipboard.SetText($"0x{HexPanel.Target.GetBufferSize():X8}");
        }

        private void HEXWorkshopToolStripMenuItem_Click(object sender, EventArgs e)
        {
            bool appExists = File.Exists(Program.Options.HEXWorkshopAppPath);
            if (!appExists)
            {
                if (MessageBox.Show(string.Format(Resources.PLEASE_SELECT_PATH, "Hex Workshop"),
                        Resources.NOT_AVAILABLE, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) ==
                    DialogResult.Cancel)
                {
                    return;
                }

                var ofd = new OpenFileDialog
                {
                    Filter = "Hex Workshop(HWorks32.exe)|HWorks32.exe",
                    FileName = Path.Combine("%ProgramW6432%", "BreakPoint Software", "Hex Workshop v6", "HWorks32.exe")
                };
                if (ofd.ShowDialog() != DialogResult.OK)
                {
                    return;
                }

                Program.Options.HEXWorkshopAppPath = ofd.FileName;
                Program.SaveConfig();
            }

            string appPath = Program.Options.HEXWorkshopAppPath;
            string filePath = _FilePath;
            int pos = HexPanel.Target.GetBufferPosition();
            int size = HexPanel.Target.GetBufferSize();

            var appArguments = $"\"{filePath}\" /GOTO:{pos} /SELECT:{size}";
            var appInfo = new ProcessStartInfo(appPath, appArguments)
            {
                UseShellExecute = false
            };
            Process.Start(appInfo);
        }

        private void imHexToolStripMenuItem_Click(object sender, EventArgs e)
        {
            bool appExists = File.Exists(Program.Options.ImHexAppPath);
            if (!appExists)
            {
                if (MessageBox.Show(string.Format(Resources.PLEASE_SELECT_PATH, "ImHex"),
                        Resources.NOT_AVAILABLE, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) ==
                    DialogResult.Cancel)
                {
                    return;
                }

                var ofd = new OpenFileDialog
                {
                    Filter = "ImHex(imhex.exe)|imhex.exe",
                    FileName = Path.Combine("%ProgramW6432%", "ImHex", "imhex.exe")
                };
                if (ofd.ShowDialog() != DialogResult.OK)
                {
                    return;
                }

                Program.Options.ImHexAppPath = ofd.FileName;
                Program.SaveConfig();
            }

            string appPath = Program.Options.ImHexAppPath;
            string filePath = _FilePath;
            int pos = HexPanel.Target.GetBufferPosition();
            int size = HexPanel.Target.GetBufferSize();

            var appArguments = $"--open \"{filePath}\" --select 0x{pos:X} 0x{pos + (size - 1):X}";
            var appInfo = new ProcessStartInfo(appPath, appArguments)
            {
                UseShellExecute = false
            };
            Process.Start(appInfo);
        }
    }
}
