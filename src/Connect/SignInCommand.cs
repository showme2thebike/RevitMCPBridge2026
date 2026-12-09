using System;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCPBridge.AgentFramework;
using RevitMCPBridge2026.AgentFramework;

namespace RevitMCPBridge2026.Connect
{
    /// <summary>
    /// Sign in to BIM Monkey from inside Revit. The App Store package installs the add-in only, so this is the one
    /// place a new user gives Connect their key. The key is checked with the server before it is stored
    /// (ConnectKeyStore, DPAPI); a key that is not accepted is never saved.
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class SignInCommand : IExternalCommand
    {
        public const string SessionUrl = "https://bimmonkey-production.up.railway.app/api/auth/session";
        public const string CreateAccountUrl = "https://bimmonkey.ai/start";
        public const string KeyHelpUrl = "https://app.bimmonkey.ai";

        /// <summary>Shown by the other Connect commands when there is no key yet.</summary>
        public const string SignInFirst =
            "Sign in first: on the BIM Monkey Connect tab, click Sign In and paste your BIM Monkey key.";

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            RibbonTelemetry.Click("SignIn");
            try
            {
                var dlg = new SignInDialog();
                try { new System.Windows.Interop.WindowInteropHelper(dlg).Owner = commandData.Application.MainWindowHandle; } catch { }
                dlg.ShowDialog();
                return Result.Succeeded;
            }
            catch (Exception ex) { message = ex.Message; return Result.Failed; }
        }

        /// <summary>What the server said about a key. Pure mapping, kept apart from the dialog so it can be tested.</summary>
        public static (bool ok, string text) Describe(int httpStatus, string serverError)
        {
            if (httpStatus == 200) return (true, "Signed in. BIM Monkey Connect is ready.");
            if (httpStatus == 401) return (false, "That key was not accepted. Copy it again from the web app (Settings) or from your welcome email.");
            if (httpStatus == 402) return (false, string.IsNullOrWhiteSpace(serverError)
                ? "This account's trial or subscription has ended. Open the web app to continue."
                : serverError);
            if (httpStatus == 0) return (false, "Could not reach BIM Monkey. Check your internet connection and try again. Nothing was saved.");
            return (false, $"BIM Monkey could not sign you in right now ({httpStatus}). Try again in a minute. Nothing was saved.");
        }

        internal static async Task<(int status, string error)> CheckKeyAsync(string key)
        {
            try
            {
                using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
                {
                    client.DefaultRequestHeaders.Add("Authorization", "Bearer " + key);
                    PluginIdentity.Stamp(client.DefaultRequestHeaders);
                    using (var resp = await client.PostAsync(SessionUrl, new StringContent("{}", System.Text.Encoding.UTF8, "application/json")).ConfigureAwait(true))
                    {
                        string error = null;
                        if (!resp.IsSuccessStatusCode)
                        {
                            try
                            {
                                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(true);
                                error = Newtonsoft.Json.Linq.JObject.Parse(body)["error"]?.ToString();
                            }
                            catch { }
                        }
                        return ((int)resp.StatusCode, error);
                    }
                }
            }
            catch { return (0, null); }
        }
    }

    /// <summary>Code-only WPF dialog (no XAML, same as the rest of the plugin's windows).</summary>
    internal class SignInDialog : Window
    {
        private readonly PasswordBox _key = new PasswordBox { Margin = new Thickness(0, 4, 0, 8), Padding = new Thickness(4) };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        private readonly Button _signIn = new Button { Content = "Sign in", Width = 96, Height = 28, IsDefault = true };
        private readonly Button _signOut = new Button { Content = "Sign out", Width = 96, Height = 28, Margin = new Thickness(8, 0, 0, 0) };
        private readonly Button _close = new Button { Content = "Close", Width = 96, Height = 28, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };

        public SignInDialog()
        {
            Title = "BIM Monkey Connect — Sign in";
            Width = 460; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterScreen; ResizeMode = ResizeMode.NoResize;
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"); FontSize = 12;

            var root = new StackPanel { Margin = new Thickness(16) };
            root.Children.Add(new TextBlock
            {
                Text = "Paste your BIM Monkey key. It starts with bm_ and is in the web app under Settings, and in your welcome email.\n\n" +
                       "BIM Monkey Connect and the web app use the same account. There is nothing separate to create for Revit.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6),
            });
            root.Children.Add(new TextBlock { Text = "BIM Monkey key" });
            root.Children.Add(_key);
            root.Children.Add(_status);

            var links = new TextBlock { Margin = new Thickness(0, 0, 0, 14) };
            links.Inlines.Add(Link("New to BIM Monkey? Create an account", SignInCommand.CreateAccountUrl));
            links.Inlines.Add(new System.Windows.Documents.Run("     "));
            links.Inlines.Add(Link("Find my key in the web app", SignInCommand.KeyHelpUrl));
            root.Children.Add(links);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(_signIn); buttons.Children.Add(_signOut); buttons.Children.Add(_close);
            root.Children.Add(buttons);
            Content = root;

            _signIn.Click += async (s, e) => await SignInAsync();
            _signOut.Click += (s, e) => SignOut();
            _close.Click += (s, e) => Close();
            ShowCurrentState();
        }

        private static System.Windows.Documents.Hyperlink Link(string text, string url)
        {
            var h = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text)) { NavigateUri = new Uri(url) };
            h.RequestNavigate += (s, e) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                e.Handled = true;
            };
            return h;
        }

        private void ShowCurrentState()
        {
            var signedInHere = !string.IsNullOrEmpty(ConnectKeyStore.Read());
            var anyKey = !string.IsNullOrEmpty(SessionTokenManager.ReadBimMonkeyApiKey());
            _signOut.IsEnabled = signedInHere;
            if (signedInHere) SetStatus("You are signed in on this computer. Paste a different key to switch accounts.", ok: true);
            else if (anyKey) SetStatus("BIM Monkey Connect is using the key saved by the BIM Monkey installer. Paste a key here to use a different account.", ok: true);
            else SetStatus("Not signed in yet.", ok: false);
        }

        private void SetStatus(string text, bool ok)
        {
            _status.Text = text;
            _status.Foreground = new System.Windows.Media.SolidColorBrush(ok
                ? System.Windows.Media.Color.FromRgb(0x15, 0x80, 0x3D)
                : System.Windows.Media.Color.FromRgb(0x44, 0x44, 0x44));
        }

        private async Task SignInAsync()
        {
            var key = (_key.Password ?? "").Trim();
            if (!ConnectKeyStore.LooksLikeKey(key))
            {
                SetStatus("That does not look like a BIM Monkey key. It starts with bm_ and has no spaces.", ok: false);
                return;
            }
            _signIn.IsEnabled = false;
            SetStatus("Checking the key…", ok: false);
            try
            {
                var (status, error) = await SignInCommand.CheckKeyAsync(key);
                var (ok, text) = SignInCommand.Describe(status, error);
                if (ok)
                {
                    if (!ConnectKeyStore.Save(key)) { SetStatus("The key was accepted but could not be saved on this computer.", ok: false); return; }
                    // Same refresh the Connect Assistant button does: new key, new session.
                    try { SessionTokenManager.Stop(); SessionTokenManager.Start(key); } catch { }
                    _key.Clear();
                    _signOut.IsEnabled = true;
                }
                SetStatus(text, ok);
            }
            finally { _signIn.IsEnabled = true; }
        }

        private void SignOut()
        {
            ConnectKeyStore.Clear();
            try { SessionTokenManager.Stop(); SessionTokenManager.Start(SessionTokenManager.ReadBimMonkeyApiKey()); } catch { }
            ShowCurrentState();
        }
    }
}
