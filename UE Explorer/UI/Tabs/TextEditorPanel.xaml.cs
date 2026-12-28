using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;
using ICSharpCode.AvalonEdit.Search;
using UEExplorer.UI.Themes;

namespace UEExplorer.UI.Tabs
{
	/// <summary>
	/// Interaction logic for MyTextEditor.xaml
	/// </summary>
	public partial class TextEditorPanel : UserControl
	{
        /// The colors of UnrealScript.xshd that are too dark on a dark background.
        private static readonly Dictionary<Color, Color> s_darkColors = new()
        {
            { Colors.DarkGreen, Color.FromRgb(106, 153, 85) },
            { Colors.DarkRed, Color.FromRgb(206, 145, 120) },
            { Colors.Red, Color.FromRgb(244, 135, 113) },
            { Colors.DarkCyan, Color.FromRgb(78, 201, 176) },
            { Colors.Gray, Color.FromRgb(220, 220, 170) },
            { Colors.Blue, Color.FromRgb(86, 156, 214) },
            { Colors.DarkBlue, Color.FromRgb(197, 134, 192) }
        };

        private readonly SearchPanel _SearchPanel;
        private ResourceDictionary? _DarkResources;

		public TextEditorPanel()
		{
			InitializeComponent();

            _SearchPanel = SearchPanel.Install(TextEditor);
            _SearchPanel.RegisterCommands(TextEditor.CommandBindings);
            UpdateTheme();
        }

        internal void UpdateTheme()
        {
            TextEditor.SyntaxHighlighting = LoadHighlighting(Theme.IsDark);

            if (_DarkResources != null)
            {
                Resources.MergedDictionaries.Remove(_DarkResources);
                _DarkResources = null;
            }

            if (!Theme.IsDark)
            {
                TextEditor.SetResourceReference(BackgroundProperty, SystemColors.InfoBrushKey);
                TextEditor.SetResourceReference(ForegroundProperty, SystemColors.InfoTextBrushKey);
                TextEditor.SetResourceReference(FoldingMargin.FoldingMarkerBackgroundBrushProperty, SystemColors.WindowBrushKey);
                TextEditor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, SystemColors.WindowBrushKey);
                TextEditor.ClearValue(ICSharpCode.AvalonEdit.TextEditor.LineNumbersForegroundProperty);
                foreach (var control in new Control[] { contextMenu, _SearchPanel })
                {
                    control.ClearValue(BackgroundProperty);
                    control.ClearValue(ForegroundProperty);
                }

                return;
            }

            _DarkResources = new ResourceDictionary
            {
                Source = new Uri("/UEExplorer;component/UI/Themes/DarkScrollBar.xaml", UriKind.Relative)
            };
            Resources.MergedDictionaries.Add(_DarkResources);

            var back = CreateBrush(Theme.DarkField);
            var text = CreateBrush(Theme.DarkText);
            TextEditor.Background = back;
            TextEditor.Foreground = text;
            TextEditor.LineNumbersForeground = CreateBrush(Theme.DarkMutedText);
            FoldingMargin.SetFoldingMarkerBackgroundBrush(TextEditor, back);
            FoldingMargin.SetSelectedFoldingMarkerBackgroundBrush(TextEditor, back);
            foreach (var control in new Control[] { contextMenu, _SearchPanel })
            {
                control.Background = CreateBrush(Theme.DarkBack);
                control.Foreground = text;
            }
        }

        private static IHighlightingDefinition? LoadHighlighting(bool isDark)
        {
            string path = Path.Combine(System.Windows.Forms.Application.StartupPath, "Config", "UnrealScript.xshd");
            if (!File.Exists(path))
            {
                return null;
            }

            using var reader = new XmlTextReader(path);
            var syntax = HighlightingLoader.LoadXshd(reader);
            if (isDark)
            {
                foreach (var color in syntax.Elements.OfType<XshdColor>())
                {
                    if (color.Foreground?.GetColor(null) is { } light && s_darkColors.TryGetValue(light, out var dark))
                    {
                        color.Foreground = new SimpleHighlightingBrush(dark);
                    }
                }
            }

            return HighlightingLoader.Load(syntax, HighlightingManager.Instance);
        }

        private static Brush CreateBrush(System.Drawing.Color color)
        {
            var brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }
    }
}
