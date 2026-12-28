using System;
using System.Diagnostics;
using System.Windows.Forms;
using UEExplorer.Properties;

namespace UEExplorer.UI.Dialogs
{
    public partial class ExceptionDialog : Form
    {
        private ExceptionDialog()
        {
            InitializeComponent();
            Themes.Theme.Apply( this );
        }

        public static void Show( string error, Exception exception )
        {
            using( var exceptionDialog = new ExceptionDialog() )
            {
                exceptionDialog.ExceptionStack.Text = String.Format( "Thrown by:{0}\r\n{1}{2}", 
                    exception.TargetSite?.Name, exception.StackTrace, exception.InnerException 
                );
                exceptionDialog.ExceptionStack.Text = exceptionDialog.ExceptionStack.Text.Replace( 
                    @"C:\Users\Eliot\Documents\Visual Studio 2010\Projects\", 
                    String.Empty 
                );
                exceptionDialog.ExceptionMessage.Text = exception.Message.Replace( 
                    @"C:\Users\Eliot\Documents\Visual Studio 2010\Projects\", 
                    String.Empty 
                );
                exceptionDialog.ExceptionError.Text = error;
                if( exceptionDialog.ShowDialog() == DialogResult.OK )
                {
                    exceptionDialog.SendReport();
                }
            }
        }

        private void SendReport()
        {
            // Reports about this fork shouldn't end up at the original author.
            Clipboard.SetText( ExceptionError.Text + "\r\n\r\n" + ExceptionMessage.Text + "\r\n\r\n" + ExceptionStack.Text );
            MessageBox.Show( "The details are on your clipboard. Paste them in a new issue on the page that opens now.",
                Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information
            );
            Process.Start( Program.Fork_URL + "issues" );
        }
    }
}
