using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NetCheck;

namespace UEExplorer.UI.Tabs
{
    /// <summary>
    /// The list with what the network checker found, and what the selected one is about.
    /// </summary>
    internal sealed class NetworkCheckPanel : UserControl
    {
        private readonly List<Finding> _Findings;
        private readonly string _Summary;
        private readonly ICollection<string> _Skipped;
        private readonly TreeView _Tree = new() { Name = "TreeView_Network", Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
        private readonly TextBox _Details = new() { Name = "NetworkDetails", Dock = DockStyle.Bottom, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical };
        private readonly CheckBox _ShowHints = new() { Name = "ShowHints", Dock = DockStyle.Top, AutoSize = true, Checked = true, Padding = new Padding( 4, 0, 0, 0 ) };

        /// <summary>Someone picked a line to look at.</summary>
        public event Action<TreeNode, ScriptClass, int, int>? Picked;

        public NetworkCheckPanel( List<Finding> findings, string summary, ICollection<string> skipped )
        {
            _Findings = findings;
            _Summary = summary;
            _Skipped = skipped;
            _Details.Height = LogicalToDeviceUnits( 170 );
            int hints = findings.Count( f => f.Severity == Severity.Hint );
            _ShowHints.Text = hints == 1 ? "Show the less certain one too" : $"Show the {hints} less certain ones too";
            _ShowHints.Visible = hints > 0;
            _ShowHints.CheckedChanged += (_, _) =>
            {
                _Details.Text = _Summary;
                Fill();
            };
            _Details.Text = summary;
            _Tree.AfterSelect += OnSelected;
            // The last one gets its place first.
            Controls.Add( _Tree );
            Controls.Add( _ShowHints );
            Controls.Add( new Splitter { Dock = DockStyle.Bottom, Height = 5 } );
            Controls.Add( _Details );
            Fill();
        }

        /// <summary>Opens the results of one class.</summary>
        public void SelectClass( string name )
        {
            var node = _Tree.Nodes.Cast<TreeNode>().FirstOrDefault( n => n.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
            if( node == null )
            {
                bool isSkipped = _Skipped.Contains( name, StringComparer.OrdinalIgnoreCase );
                _Details.Text = (isSkipped ? $"Couldn't read {name}, so it wasn't checked." : $"Nothing found in {name}.") + "\r\n\r\n" + _Summary;
                return;
            }

            node.Expand();
            _Tree.SelectedNode = node.FirstNode;
        }

        private void Fill()
        {
            _Tree.BeginUpdate();
            _Tree.Nodes.Clear();
            var shown = _Findings.Where( f => _ShowHints.Checked || f.Severity != Severity.Hint );
            foreach( var group in shown.GroupBy( f => f.Class ).OrderBy( g => g.Min( f => f.Severity ) ).ThenBy( g => g.Key.Name, StringComparer.OrdinalIgnoreCase ) )
            {
                string name = GetTitle( group.Key );
                var classNode = _Tree.Nodes.Add( name, $"{name} ({group.Count()})" );
                foreach( var finding in group.OrderBy( f => f.Severity ).ThenBy( f => f.Pos ) )
                {
                    var node = classNode.Nodes.Add( $"{GetMark( finding.Severity )}line {finding.Line}: {finding.Class.Source.Substring( finding.Pos, finding.Length )}, {finding.Title}" );
                    node.Tag = finding;
                    foreach( var (related, pos, text) in finding.Related )
                    {
                        node.Nodes.Add( $"{GetTitle( related )} line {related.LineOf( pos )}: {text}" ).Tag = (related, pos);
                    }
                }
            }

            if( _Tree.Nodes.Count == 1 )
            {
                _Tree.Nodes[0].Expand();
            }

            _Tree.EndUpdate();
        }

        // The decompiled classes have their real name in the path, the parsed one is in lower case.
        private static string GetTitle( ScriptClass script ) => script.Path;

        private static string GetMark( Severity severity ) => severity switch
        {
            Severity.Error => "[!!] ",
            Severity.Warning => "[!] ",
            _ => ""
        };

        private void OnSelected( object sender, TreeViewEventArgs e )
        {
            switch( e.Node.Tag )
            {
                case Finding finding:
                    _Details.Text = $"{finding.Message}\r\n\r\n{finding.Fix}";
                    Picked?.Invoke( e.Node, finding.Class, finding.Pos, finding.Length );
                    break;

                case ValueTuple<ScriptClass, int> place:
                    if( e.Node.Parent.Tag is Finding parent )
                    {
                        _Details.Text = $"{parent.Message}\r\n\r\n{parent.Fix}";
                    }

                    Picked?.Invoke( e.Node, place.Item1, place.Item2, 0 );
                    break;
            }
        }
    }
}
