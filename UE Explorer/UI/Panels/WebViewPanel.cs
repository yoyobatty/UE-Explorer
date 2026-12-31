using Microsoft.Web.WebView2.Core;
using System;
using System.Windows.Forms;

namespace UEExplorer.UI.Panels
{
    public partial class WebViewPanel : UserControl
    {
        public WebViewPanel()
        {
            InitializeComponent();
        }

        public string InitialUrl { get; set; }

        private async void WebViewPanel_Load(object sender, EventArgs e)
        {
            try
            {
                string dataFolder = Application.UserAppDataPath;
                var webViewEnvironment = await CoreWebView2Environment.CreateAsync(null, dataFolder);
                await webView2.EnsureCoreWebView2Async(webViewEnvironment);
                webView2.Source = new Uri(InitialUrl, UriKind.Absolute);
            }
            catch (Exception exception)
            {
                // WebView2 might not be installed. We only need it for the homepage
                Console.WriteLine("Couldn't show the homepage: " + exception.Message);
            }
        }
    }
}